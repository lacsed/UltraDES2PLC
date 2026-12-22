using System.Globalization;
using System.Xml.Linq;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates IEC 61131-3 Function Block Diagram (FBD) in both Portable PLCopen XML TC6 2.01
/// and CODESYS V3.5 SP21 Patch 5 profiles, using standard R_TRIG/F_TRIG, SR/RS, AND/OR/NOT blocks.
/// </summary>
internal static class FbdGenerator
{
    private static readonly XNamespace Tc6 = PlcOpenXmlBuilder.Tc6;
    private static readonly XNamespace Xhtml = PlcOpenXmlBuilder.Xhtml;

    public static string Generate(DesControlModel model, XmlProfile profile, XmlExportOptions? options)
    {
        var vars = new List<PlcVarDecl>();
        var b = new FbdBuilder(model.Options.IncludeComments, vars);

        DeclareBaseVariables(model, vars);
        BuildFbdNetworks(model, b);

        var fbdElement = b.Build();
        var doc = PlcOpenXmlBuilder.BuildProject(profile, model.ProjectName, model.PouName, vars, fbdElement, options);
        return PlcOpenXmlBuilder.SerializeToUtf8String(doc);
    }

    private static void DeclareBaseVariables(DesControlModel model, List<PlcVarDecl> vars)
    {
        vars.Add(PlcVarDecl.Bool(model.StartVar));

        if (model.Options.EnableAntiAvalanche)
            vars.Add(PlcVarDecl.Bool(model.TransitionFiredVar));

        var trigType = model.EffectiveEdgeMode switch
        {
            EdgeTriggerMode.Rising => "R_TRIG",
            EdgeTriggerMode.Falling => "F_TRIG",
            _ => null
        };

        foreach (var u in model.UncontrollableEvents)
        {
            vars.Add(PlcVarDecl.Bool(u.SignalVar));
            vars.Add(PlcVarDecl.Bool(u.EventVar));
            if (u.EdgeVar is not null)
                vars.Add(PlcVarDecl.Bool(u.EdgeVar));
            if (trigType is not null && u.TrigInstance is not null)
                vars.Add(PlcVarDecl.Derived(u.TrigInstance, trigType));
            if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue && u.LatchedVar is not null)
            {
                vars.Add(PlcVarDecl.Bool(u.LatchedVar));
                vars.Add(PlcVarDecl.Derived($"sr_{u.LatchedVar}", "SR"));
            }
        }

        foreach (var c in model.ControllableEvents)
        {
            vars.Add(PlcVarDecl.Bool(c.EventVar));
            vars.Add(PlcVarDecl.Bool(c.SignalVar));
            if (c.DisableVar is not null)
                vars.Add(PlcVarDecl.Bool(c.DisableVar));
        }

        foreach (var sup in model.Supervisors)
        {
            foreach (var state in sup.States)
            {
                vars.Add(PlcVarDecl.Bool(state.BoolVar, initialTrue: state.IsInitial));
                vars.Add(PlcVarDecl.Derived(state.SrInstance, state.IsInitial ? "SR" : "RS"));
            }
        }

        foreach (var plant in model.Plants)
        {
            foreach (var state in plant.States)
            {
                vars.Add(PlcVarDecl.Bool(state.BoolVar, initialTrue: state.IsInitial));
                vars.Add(PlcVarDecl.Derived(state.SrInstance, state.IsInitial ? "SR" : "RS"));
            }
        }

        if (model.DirectBdd is { } bdd)
            DirectBddCodeEmitter.AddDagVariables(bdd, vars);
    }

    private static void EmitDirectBddDag(DesControlModel model, FbdBuilder b)
    {
        b.AddSectionComment("Layer 3: Direct BDD disablement (bottom-up Boolean DAG of BDD nodes)");
        foreach (var a in DirectBddCodeEmitter.BuildDag(model))
        {
            b.StartRow();
            switch (a.Kind)
            {
                case DagKind.Bit:
                {
                    if (a.OrTerms.Length == 0)
                    {
                        var f = b.AddInVariable("FALSE", col: 0);
                        b.AddOutVariable(a.Target, f, null, col: 4);
                    }
                    else if (a.OrTerms.Length == 1)
                    {
                        var x = b.AddInVariable(a.OrTerms[0], col: 0);
                        b.AddOutVariable(a.Target, x, null, col: 4);
                    }
                    else
                    {
                        var inputs = new List<(string Param, ulong RefId, string? RefParam)>();
                        for (var i = 0; i < a.OrTerms.Length; i++)
                            inputs.Add(($"IN{i + 1}", b.AddInVariable(a.OrTerms[i], col: 0, rowOffset: i), null));
                        var orId = b.AddOperatorBlock("OR", col: 1, rowOffset: 0, inputs: inputs);
                        b.AddOutVariable(a.Target, orId, "OUT", col: 4);
                    }
                    break;
                }
                case DagKind.Node:
                {
                    // (bit AND high) OR (NOT bit AND low)
                    var bitIn = b.AddInVariable(a.Bit!, col: 0, rowOffset: 0);
                    var highIn = b.AddInVariable(a.High ?? (a.HighConst ? "TRUE" : "FALSE"), col: 0, rowOffset: 1);
                    var bitIn2 = b.AddInVariable(a.Bit!, col: 0, rowOffset: 2);
                    var lowIn = b.AddInVariable(a.Low ?? (a.LowConst ? "TRUE" : "FALSE"), col: 0, rowOffset: 3);
                    var andHigh = b.AddOperatorBlock("AND", col: 1, rowOffset: 0,
                        inputs: [("IN1", bitIn, null), ("IN2", highIn, null)]);
                    var notBit = b.AddOperatorBlock("NOT", col: 1, rowOffset: 2, inputs: [("IN", bitIn2, null)]);
                    var andLow = b.AddOperatorBlock("AND", col: 2, rowOffset: 2,
                        inputs: [("IN1", notBit, "OUT"), ("IN2", lowIn, null)]);
                    var orId = b.AddOperatorBlock("OR", col: 3, rowOffset: 1,
                        inputs: [("IN1", andHigh, "OUT"), ("IN2", andLow, "OUT")]);
                    b.AddOutVariable(a.Target, orId, "OUT", col: 4);
                    break;
                }
                case DagKind.Root:
                {
                    var src = a.Bit ?? (a.LowConst ? "TRUE" : "FALSE");
                    var x = b.AddInVariable(src, col: 0);
                    b.AddOutVariable(a.Target, x, null, col: 4);
                    break;
                }
            }
        }
    }

    private static void BuildFbdNetworks(DesControlModel model, FbdBuilder b)
    {
        // Layer 1: Edge Detection (R_TRIG / F_TRIG) for uncontrollable events.
        var trigType = model.EffectiveEdgeMode switch
        {
            EdgeTriggerMode.Rising => "R_TRIG",
            EdgeTriggerMode.Falling => "F_TRIG",
            _ => null
        };

        if (model.UncontrollableEvents.Count > 0)
        {
            b.AddSectionComment($"Layer 1: Input Conditioning / Edge Detection ({model.EffectiveEdgeMode})");
            foreach (var u in model.UncontrollableEvents)
            {
                b.StartRow();
                var inId = b.AddInVariable(u.SignalVar, col: 0);
                if (trigType is not null && u.TrigInstance is not null)
                {
                    var trigId = b.AddFunctionBlock(trigType, u.TrigInstance, col: 1,
                        inputs: [("CLK", inId, null)],
                        outputParam: "Q");
                    b.AddOutVariable(u.EdgeVar!, trigId, "Q", col: 2);
                }
                else
                {
                    b.AddOutVariable(u.EdgeVar!, inId, null, col: 2);
                }
            }
        }

        // Layer 2: Event Latching via SR flip-flops (prevents losing simultaneous uncontrollable events).
        if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue && model.UncontrollableEvents.Count > 0)
        {
            b.AddSectionComment("Layer 2: Uncontrollable Event Latching (SR Flip-Flops)");
            foreach (var u in model.UncontrollableEvents)
            {
                b.StartRow();
                var edgeIn = b.AddInVariable(u.EdgeVar!, col: 0, rowOffset: 0);
                var consumedIn = b.AddInVariable(u.EventVar, col: 0, rowOffset: 1);
                var startIn = b.AddInVariable(model.StartVar, col: 0, rowOffset: 2);

                var rstOr = b.AddOperatorBlock("OR", col: 1, rowOffset: 1,
                    inputs: [("IN1", consumedIn, null), ("IN2", startIn, null)]);

                var srId = b.AddFunctionBlock("SR", $"sr_{u.LatchedVar}", col: 2, rowOffset: 0,
                    inputs: [("SET1", edgeIn, null), ("RESET", rstOr, "OUT")],
                    outputParam: "Q1");

                b.AddOutVariable(u.LatchedVar!, srId, "Q1", col: 3);
            }
        }

        // Layer 3: Modular Supervisor Disablement (OR blocks over disabling supervisor states).
        if (model.DirectBdd is not null)
        {
            EmitDirectBddDag(model, b);
        }
        else if (model.ControllableEvents.Count > 0)
        {
            b.AddSectionComment("Layer 3: Modular Supervisor Disablement (d_<ev>)");
            foreach (var c in model.ControllableEvents)
            {
                var disabling = model.DisablementStates[c];
                b.StartRow();
                if (disabling.Count == 0)
                {
                    var falseIn = b.AddInVariable("FALSE", col: 0);
                    b.AddOutVariable(c.DisableVar!, falseIn, null, col: 2);
                }
                else if (disabling.Count == 1)
                {
                    var stateIn = b.AddInVariable(disabling[0].BoolVar, col: 0);
                    b.AddOutVariable(c.DisableVar!, stateIn, null, col: 2);
                }
                else
                {
                    var inputs = new List<(string Param, ulong RefId, string? RefParam)>(disabling.Count);
                    for (var i = 0; i < disabling.Count; i++)
                    {
                        var stIn = b.AddInVariable(disabling[i].BoolVar, col: 0, rowOffset: i);
                        inputs.Add(($"IN{i + 1}", stIn, null));
                    }
                    var orId = b.AddOperatorBlock("OR", col: 1, rowOffset: 0, inputs: inputs);
                    b.AddOutVariable(c.DisableVar!, orId, "OUT", col: 2);
                }
            }
        }

        // Layer 4: Event Arbitration — Uncontrollable first, then Deterministic Controllable Priority with Anti-Avalanche.
        b.AddSectionComment("Layer 4: Event Arbitration (Uncontrollable First, Then Deterministic Controllable Priority)");
        string? priorFiredVar = null;
        var arbStepIndex = 0;

        foreach (var u in model.UncontrollableEvents)
        {
            // Synchronous composition: every plant having u in its alphabet must be in an enabling state.
            var uncEligibilities = model.PlantEligibilities[u];
            var uncImpossible = uncEligibilities.Any(e => e.EnablingStates.Count == 0);

            b.StartRow();
            if (uncImpossible)
            {
                var falseIn = b.AddInVariable("FALSE", col: 0);
                b.AddOutVariable(u.EventVar, falseIn, null, col: 2);
                continue;
            }

            var srcName = (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue)
                ? u.LatchedVar!
                : u.EdgeVar!;

            var srcIn = b.AddInVariable(srcName, col: 0, rowOffset: 0);
            var notStart = b.AddOperatorBlock("NOT", col: 1, rowOffset: 1,
                inputs: [("IN", b.AddInVariable(model.StartVar, col: 0, rowOffset: 1), null)]);

            var andInputs = new List<(string Param, ulong RefId, string? RefParam)>
            {
                ("IN1", srcIn, null),
                ("IN2", notStart, "OUT")
            };

            if (model.Options.EnableAntiAvalanche && priorFiredVar is not null)
            {
                var priorIn = b.AddInVariable(priorFiredVar, col: 0, rowOffset: 2);
                var notPrior = b.AddOperatorBlock("NOT", col: 1, rowOffset: 2,
                    inputs: [("IN", priorIn, null)]);
                andInputs.Add(("IN3", notPrior, "OUT"));
            }

            var eligRow = 3;
            foreach (var elig in uncEligibilities)
            {
                if (elig.EnablingStates.Count == 1)
                {
                    var stIn = b.AddInVariable(elig.EnablingStates[0].BoolVar, col: 0, rowOffset: eligRow++);
                    andInputs.Add(($"IN{andInputs.Count + 1}", stIn, null));
                }
                else
                {
                    var orStartRow = eligRow;
                    var orInputs = new List<(string Param, ulong RefId, string? RefParam)>(elig.EnablingStates.Count);
                    for (var i = 0; i < elig.EnablingStates.Count; i++)
                    {
                        var stIn = b.AddInVariable(elig.EnablingStates[i].BoolVar, col: 0, rowOffset: eligRow++);
                        orInputs.Add(($"IN{i + 1}", stIn, null));
                    }
                    var orId = b.AddOperatorBlock("OR", col: 1, rowOffset: orStartRow, inputs: orInputs);
                    andInputs.Add(($"IN{andInputs.Count + 1}", orId, "OUT"));
                }
            }

            var fireAnd = b.AddOperatorBlock("AND", col: 2, rowOffset: 0, inputs: andInputs);
            b.AddOutVariable(u.EventVar, fireAnd, "OUT", col: 3);

            if (model.Options.EnableAntiAvalanche)
            {
                priorFiredVar = EmitCumulativeFired(b, priorFiredVar, u.EventVar, ref arbStepIndex);
            }
        }

        foreach (var c in model.ControllableEvents)
        {
            var eligibilities = model.PlantEligibilities[c];
            var impossible = eligibilities.Any(e => e.EnablingStates.Count == 0);

            b.StartRow();
            if (impossible)
            {
                var falseIn = b.AddInVariable("FALSE", col: 0);
                b.AddOutVariable(c.EventVar, falseIn, null, col: 2);
                b.AddOutVariable(c.SignalVar, falseIn, null, col: 2, rowOffset: 1);
                continue;
            }

            var row = 0;
            var disIn = b.AddInVariable(c.DisableVar!, col: 0, rowOffset: row++);
            var notDis = b.AddOperatorBlock("NOT", col: 1, rowOffset: 0, inputs: [("IN", disIn, null)]);

            var startIn = b.AddInVariable(model.StartVar, col: 0, rowOffset: row++);
            var notStart = b.AddOperatorBlock("NOT", col: 1, rowOffset: 1, inputs: [("IN", startIn, null)]);

            var andInputs = new List<(string Param, ulong RefId, string? RefParam)>
            {
                ("IN1", notDis, "OUT"),
                ("IN2", notStart, "OUT")
            };

            if (model.Options.EnableAntiAvalanche && priorFiredVar is not null)
            {
                var priorRow = row++;
                var priorIn = b.AddInVariable(priorFiredVar, col: 0, rowOffset: priorRow);
                var notPrior = b.AddOperatorBlock("NOT", col: 1, rowOffset: priorRow, inputs: [("IN", priorIn, null)]);
                andInputs.Add(($"IN{andInputs.Count + 1}", notPrior, "OUT"));
            }

            foreach (var elig in eligibilities)
            {
                if (elig.EnablingStates.Count == 1)
                {
                    var stIn = b.AddInVariable(elig.EnablingStates[0].BoolVar, col: 0, rowOffset: row++);
                    andInputs.Add(($"IN{andInputs.Count + 1}", stIn, null));
                }
                else
                {
                    var orStartRow = row;
                    var orInputs = new List<(string Param, ulong RefId, string? RefParam)>(elig.EnablingStates.Count);
                    for (var i = 0; i < elig.EnablingStates.Count; i++)
                    {
                        var stIn = b.AddInVariable(elig.EnablingStates[i].BoolVar, col: 0, rowOffset: row++);
                        orInputs.Add(($"IN{i + 1}", stIn, null));
                    }
                    var orId = b.AddOperatorBlock("OR", col: 1, rowOffset: orStartRow, inputs: orInputs);
                    andInputs.Add(($"IN{andInputs.Count + 1}", orId, "OUT"));
                }
            }

            var fireAnd = b.AddOperatorBlock("AND", col: 2, rowOffset: 0, inputs: andInputs);
            b.AddOutVariable(c.EventVar, fireAnd, "OUT", col: 3, rowOffset: 0);
            b.AddOutVariable(c.SignalVar, fireAnd, "OUT", col: 3, rowOffset: 1);

            if (model.Options.EnableAntiAvalanche)
            {
                priorFiredVar = EmitCumulativeFired(b, priorFiredVar, c.EventVar, ref arbStepIndex);
            }
        }

        if (model.Options.EnableAntiAvalanche)
        {
            b.StartRow();
            var finalIn = b.AddInVariable(priorFiredVar ?? "FALSE", col: 0);
            b.AddOutVariable(model.TransitionFiredVar, finalIn, null, col: 2);
        }

        // Layer 5a: Supervisor State Machines (Race-free transition evaluation + SR/RS state memory).
        foreach (var sup in model.Supervisors)
        {
            EmitAutomatonFbd(model, sup, b);
        }

        // Layer 5b: Plant State Machines (Race-free transition evaluation + SR/RS state memory).
        foreach (var plant in model.Plants)
        {
            EmitAutomatonFbd(model, plant, b);
        }
    }

    private static string EmitCumulativeFired(FbdBuilder b, string? priorFiredVar, string currentEventVar, ref int stepIndex)
    {
        var nextVar = $"arb_fired_{stepIndex++}";
        b.EnsureBoolVar(nextVar);
        b.StartRow();
        if (priorFiredVar is null)
        {
            var curIn = b.AddInVariable(currentEventVar, col: 0);
            b.AddOutVariable(nextVar, curIn, null, col: 2);
        }
        else
        {
            var prevIn = b.AddInVariable(priorFiredVar, col: 0, rowOffset: 0);
            var curIn = b.AddInVariable(currentEventVar, col: 0, rowOffset: 1);
            var orId = b.AddOperatorBlock("OR", col: 1, rowOffset: 0,
                inputs: [("IN1", prevIn, null), ("IN2", curIn, null)]);
            b.AddOutVariable(nextVar, orId, "OUT", col: 2);
        }
        return nextVar;
    }

    private static void EmitAutomatonFbd(DesControlModel model, DesAutomatonModel auto, FbdBuilder b)
    {
        var kind = auto.IsSupervisor ? "Supervisor" : "Plant";
        b.AddSectionComment($"Layer 5: {kind} {auto.RawName} — Transition Pulses & SR/RS State Memory");

        var transitions = auto.StateChangeTransitions;
        var transVars = new List<(DesTransitionModel Tr, string PulseVar)>(transitions.Count);

        // Stage A: Evaluate all transition pulses from the current state snapshot (prevents SET/RESET ordering race).
        for (var i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            var pulseVar = $"tr_{auto.CodeName}_{i}";
            b.EnsureBoolVar(pulseVar);
            transVars.Add((tr, pulseVar));

            b.StartRow();
            var origIn = b.AddInVariable(tr.Origin.BoolVar, col: 0, rowOffset: 0);
            var trigIn = b.AddInVariable(tr.Trigger.EventVar, col: 0, rowOffset: 1);
            var andId = b.AddOperatorBlock("AND", col: 1, rowOffset: 0,
                inputs: [("IN1", origIn, null), ("IN2", trigIn, null)]);
            b.AddOutVariable(pulseVar, andId, "OUT", col: 2);
        }

        // Stage B: Update each state's SR (initial) or RS (non-initial) flip-flop.
        foreach (var state in auto.States)
        {
            var setSignals = new List<string>();
            var resetSignals = new List<string>();

            if (state.IsInitial)
                setSignals.Add(model.StartVar);
            else
                resetSignals.Add(model.StartVar);

            foreach (var (tr, pulseVar) in transVars)
            {
                if (tr.Destination.Index == state.Index)
                    setSignals.Add(pulseVar);
                if (tr.Origin.Index == state.Index)
                    resetSignals.Add(pulseVar);
            }

            b.StartRow();
            var rowCursor = 0;
            var (setRefId, setRefParam) = EmitOrOrSingle(b, setSignals, ref rowCursor);
            var (rstRefId, rstRefParam) = EmitOrOrSingle(b, resetSignals, ref rowCursor);

            if (state.IsInitial)
            {
                var srId = b.AddFunctionBlock("SR", state.SrInstance, col: 2, rowOffset: 0,
                    inputs: [("SET1", setRefId, setRefParam), ("RESET", rstRefId, rstRefParam)],
                    outputParam: "Q1");
                b.AddOutVariable(state.BoolVar, srId, "Q1", col: 3);
            }
            else
            {
                var rsId = b.AddFunctionBlock("RS", state.SrInstance, col: 2, rowOffset: 0,
                    inputs: [("SET", setRefId, setRefParam), ("RESET1", rstRefId, rstRefParam)],
                    outputParam: "Q1");
                b.AddOutVariable(state.BoolVar, rsId, "Q1", col: 3);
            }
        }
    }

    private static (ulong RefId, string? RefParam) EmitOrOrSingle(FbdBuilder b, List<string> signals, ref int rowCursor)
    {
        if (signals.Count == 0)
        {
            var id = b.AddInVariable("FALSE", col: 0, rowOffset: rowCursor++);
            return (id, null);
        }
        if (signals.Count == 1)
        {
            var id = b.AddInVariable(signals[0], col: 0, rowOffset: rowCursor++);
            return (id, null);
        }

        var startRow = rowCursor;
        var inputs = new List<(string Param, ulong RefId, string? RefParam)>(signals.Count);
        for (var i = 0; i < signals.Count; i++)
        {
            var inId = b.AddInVariable(signals[i], col: 0, rowOffset: rowCursor++);
            inputs.Add(($"IN{i + 1}", inId, null));
        }
        var orId = b.AddOperatorBlock("OR", col: 1, rowOffset: startRow, inputs: inputs);
        return (orId, "OUT");
    }

    private sealed class FbdBuilder
    {
        private readonly bool _includeComments;
        private readonly List<PlcVarDecl> _vars;
        private readonly HashSet<string> _declaredVarNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<XElement> _elements = [];
        private ulong _nextId = 1;
        private int _baseY = 20;
        private int _maxRowOffsetInCurrent = 0;

        private const int ColSpacing = 180;
        private const int RowSpacing = 36;

        public FbdBuilder(bool includeComments, List<PlcVarDecl> vars)
        {
            _includeComments = includeComments;
            _vars = vars;
        }

        public void EnsureBoolVar(string name)
        {
            if (_declaredVarNames.Add(name))
                _vars.Add(PlcVarDecl.Bool(name));
        }

        public void AddSectionComment(string text)
        {
            if (!_includeComments) return;
            AdvanceToNextRow(extraGap: 24);
            _elements.Add(new XElement(Tc6 + "comment",
                new XAttribute("localId", NextId()),
                new XAttribute("height", "24"),
                new XAttribute("width", "540"),
                Pos(20, _baseY),
                new XElement(Tc6 + "content",
                    new XElement(Xhtml + "xhtml", text))));
            _baseY += 36;
            _maxRowOffsetInCurrent = 0;
        }

        public void StartRow()
        {
            AdvanceToNextRow(extraGap: 18);
        }

        private void AdvanceToNextRow(int extraGap)
        {
            _baseY += ((_maxRowOffsetInCurrent + 1) * RowSpacing) + extraGap;
            _maxRowOffsetInCurrent = 0;
        }

        public ulong AddInVariable(string expression, int col, int rowOffset = 0)
        {
            TrackRow(rowOffset);
            var id = NextId();
            _elements.Add(new XElement(Tc6 + "inVariable",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "22"),
                new XAttribute("width", "120"),
                Pos(20 + (col * ColSpacing), _baseY + (rowOffset * RowSpacing)),
                new XElement(Tc6 + "connectionPointOut"),
                new XElement(Tc6 + "expression", expression)));
            return id;
        }

        public ulong AddOutVariable(string expression, ulong refLocalId, string? refFormalParam, int col, int rowOffset = 0)
        {
            TrackRow(rowOffset);
            var id = NextId();
            var conn = new XElement(Tc6 + "connection",
                new XAttribute("refLocalId", refLocalId.ToString(CultureInfo.InvariantCulture)));
            if (!string.IsNullOrEmpty(refFormalParam))
                conn.Add(new XAttribute("formalParameter", refFormalParam));

            _elements.Add(new XElement(Tc6 + "outVariable",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "22"),
                new XAttribute("width", "120"),
                Pos(20 + (col * ColSpacing), _baseY + (rowOffset * RowSpacing)),
                new XElement(Tc6 + "connectionPointIn", conn),
                new XElement(Tc6 + "expression", expression)));
            return id;
        }

        public ulong AddFunctionBlock(
            string typeName,
            string instanceName,
            int col,
            IReadOnlyList<(string Param, ulong RefId, string? RefParam)> inputs,
            string outputParam,
            int rowOffset = 0)
        {
            TrackRow(rowOffset + Math.Max(0, inputs.Count - 1));
            var id = NextId();
            var height = Math.Max(40, (inputs.Count * 22) + 20);

            var inputVars = new XElement(Tc6 + "inputVariables");
            foreach (var (param, refId, refParam) in inputs)
            {
                var conn = new XElement(Tc6 + "connection",
                    new XAttribute("refLocalId", refId.ToString(CultureInfo.InvariantCulture)));
                if (!string.IsNullOrEmpty(refParam))
                    conn.Add(new XAttribute("formalParameter", refParam));

                inputVars.Add(new XElement(Tc6 + "variable",
                    new XAttribute("formalParameter", param),
                    new XElement(Tc6 + "connectionPointIn", conn)));
            }

            var outputVars = new XElement(Tc6 + "outputVariables",
                new XElement(Tc6 + "variable",
                    new XAttribute("formalParameter", outputParam),
                    new XElement(Tc6 + "connectionPointOut")));

            _elements.Add(new XElement(Tc6 + "block",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("typeName", typeName),
                new XAttribute("instanceName", instanceName),
                new XAttribute("height", height.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("width", "90"),
                Pos(20 + (col * ColSpacing), _baseY + (rowOffset * RowSpacing)),
                inputVars,
                new XElement(Tc6 + "inOutVariables"),
                outputVars));

            return id;
        }

        public ulong AddOperatorBlock(
            string typeName,
            int col,
            int rowOffset,
            IReadOnlyList<(string Param, ulong RefId, string? RefParam)> inputs)
        {
            TrackRow(rowOffset + Math.Max(0, inputs.Count - 1));
            var id = NextId();
            var height = Math.Max(36, (inputs.Count * 20) + 16);

            var inputVars = new XElement(Tc6 + "inputVariables");
            foreach (var (param, refId, refParam) in inputs)
            {
                var conn = new XElement(Tc6 + "connection",
                    new XAttribute("refLocalId", refId.ToString(CultureInfo.InvariantCulture)));
                if (!string.IsNullOrEmpty(refParam))
                    conn.Add(new XAttribute("formalParameter", refParam));

                inputVars.Add(new XElement(Tc6 + "variable",
                    new XAttribute("formalParameter", param),
                    new XElement(Tc6 + "connectionPointIn", conn)));
            }

            var outputVars = new XElement(Tc6 + "outputVariables",
                new XElement(Tc6 + "variable",
                    new XAttribute("formalParameter", "OUT"),
                    new XElement(Tc6 + "connectionPointOut")));

            _elements.Add(new XElement(Tc6 + "block",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("typeName", typeName),
                new XAttribute("height", height.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("width", "70"),
                Pos(20 + (col * ColSpacing), _baseY + (rowOffset * RowSpacing)),
                inputVars,
                new XElement(Tc6 + "inOutVariables"),
                outputVars));

            return id;
        }

        public XElement Build() => new(Tc6 + "FBD", _elements);

        private void TrackRow(int rowOffset)
        {
            if (rowOffset > _maxRowOffsetInCurrent)
                _maxRowOffsetInCurrent = rowOffset;
        }

        private ulong NextId() => _nextId++;

        private static XElement Pos(int x, int y) =>
            new(Tc6 + "position",
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", y.ToString(CultureInfo.InvariantCulture)));
    }
}
