using System.Globalization;
using System.Xml.Linq;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates IEC 61131-3 Ladder Diagram (LD) in both Portable PLCopen XML TC6 2.01
/// and CODESYS V3.5 SP21 Patch 5 profiles.
/// </summary>
internal static class LadderDiagramGenerator
{
    private static readonly XNamespace Tc6 = PlcOpenXmlBuilder.Tc6;
    private static readonly XNamespace Xhtml = PlcOpenXmlBuilder.Xhtml;
    private const ulong CodesysRightRailId = 2147483646UL;

    public static string Generate(DesControlModel model, XmlProfile profile, XmlExportOptions? options)
    {
        var isCodesys = profile == XmlProfile.CodesysV35Sp21;
        var builder = new LdBuilder(isCodesys, model.Options.IncludeComments);
        var vars = CollectVariables(model);

        if (model.Options.UseLayeredArchitecture)
        {
            BuildLayeredLadder(model, builder);
        }
        else
        {
            BuildCompactLadder(model, builder);
        }

        var ldElement = builder.Build();
        var doc = PlcOpenXmlBuilder.BuildProject(profile, model.ProjectName, model.PouName, vars, ldElement, options);
        return PlcOpenXmlBuilder.SerializeToUtf8String(doc);
    }

    private static List<PlcVarDecl> CollectVariables(DesControlModel model)
    {
        var vars = new List<PlcVarDecl>();

        // Initial states first with initialValue="TRUE" (matching CODESYS reference S1_0).
        foreach (var sup in model.Supervisors)
        {
            foreach (var state in sup.States)
                vars.Add(PlcVarDecl.Bool(state.BoolVar, initialTrue: state.IsInitial));
            if (model.Options.EnableAntiAvalanche)
                vars.Add(PlcVarDecl.Bool($"{sup.CodeName}_moved"));
        }

        foreach (var plant in model.Plants)
        {
            foreach (var state in plant.States)
                vars.Add(PlcVarDecl.Bool(state.BoolVar, initialTrue: state.IsInitial));
            if (model.Options.EnableAntiAvalanche)
                vars.Add(PlcVarDecl.Bool($"{plant.CodeName}_moved"));
        }

        vars.Add(PlcVarDecl.Bool(model.StartVar));

        if (model.Options.UseLayeredArchitecture && model.Options.EnableAntiAvalanche)
            vars.Add(PlcVarDecl.Bool(model.TransitionFiredVar));

        foreach (var ev in model.UncontrollableEvents)
        {
            vars.Add(PlcVarDecl.Bool(ev.SignalVar));
            vars.Add(PlcVarDecl.Bool(ev.EventVar));
            if (ev.EdgeVar is not null)
                vars.Add(PlcVarDecl.Bool(ev.EdgeVar));
            if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue && ev.LatchedVar is not null)
                vars.Add(PlcVarDecl.Bool(ev.LatchedVar));
        }

        foreach (var ev in model.ControllableEvents)
        {
            vars.Add(PlcVarDecl.Bool(ev.EventVar));
            vars.Add(PlcVarDecl.Bool(ev.SignalVar));
            if (ev.DisableVar is not null)
                vars.Add(PlcVarDecl.Bool(ev.DisableVar));
        }

        if (!model.Options.UseLayeredArchitecture)
        {
            foreach (var ev in model.Events.Where(e => model.PlantEligibilities[e].Count >= 2))
                vars.Add(PlcVarDecl.Bool(SharedLatch(ev)));
        }

        if (model.DirectBdd is { } bdd)
            DirectBddCodeEmitter.AddDagVariables(bdd, vars);

        return vars;
    }

    private static void BuildLayeredLadder(DesControlModel model, LdBuilder b)
    {
        // Layer 0: Initialization (START resets all states, latches, and guards).
        b.BeginNetwork("Layer 0: Initialization (START)", label: "Initialization");
        var startContact = b.AddContact(model.StartVar, [0UL]);
        foreach (var sup in model.Supervisors)
        {
            foreach (var s in sup.States)
                b.AddCoil(s.BoolVar, s.IsInitial ? "set" : "reset", [startContact]);
            if (model.Options.EnableAntiAvalanche)
                b.AddCoil($"{sup.CodeName}_moved", "reset", [startContact]);
        }
        foreach (var plant in model.Plants)
        {
            foreach (var s in plant.States)
                b.AddCoil(s.BoolVar, s.IsInitial ? "set" : "reset", [startContact]);
            if (model.Options.EnableAntiAvalanche)
                b.AddCoil($"{plant.CodeName}_moved", "reset", [startContact]);
        }
        if (model.Options.EnableEventQueue)
        {
            foreach (var u in model.UncontrollableEvents)
                b.AddCoil(u.LatchedVar!, "reset", [startContact]);
        }
        if (model.Options.EnableAntiAvalanche)
            b.AddCoil(model.TransitionFiredVar, "reset", [startContact]);

        // Layer 1: Input Conditioning / Edge Detection (native edge="rising"|"falling" contacts).
        var edgeAttr = model.EffectiveEdgeMode switch
        {
            EdgeTriggerMode.Rising => "rising",
            EdgeTriggerMode.Falling => "falling",
            _ => "none"
        };

        var firstEdge = true;
        foreach (var u in model.UncontrollableEvents)
        {
            b.BeginNetwork(
                $"Layer 1: Edge detection for uncontrollable event {u.RawName} ({model.EffectiveEdgeMode})",
                label: firstEdge ? "EdgeDetection" : null);
            firstEdge = false;
            var edgeContact = b.AddContact(u.SignalVar, [0UL], edge: edgeAttr);
            b.AddCoil(u.EdgeVar!, "none", [edgeContact]);
        }

        // Layer 2: Uncontrollable Event Latching / Queueing.
        if (model.Options.EnableEventQueue)
        {
            var firstLatch = true;
            foreach (var u in model.UncontrollableEvents)
            {
                b.BeginNetwork(
                    $"Layer 2: Latch uncontrollable event {u.RawName}",
                    label: firstLatch ? "EventQueue" : null);
                firstLatch = false;
                var c = b.AddContact(u.EdgeVar!, [0UL]);
                b.AddCoil(u.LatchedVar!, "set", [c]);
            }
        }

        // Layer 3: Modular Supervisor Disablement (d_<ev> = OR of disabling supervisor states).
        if (model.DirectBdd is not null)
        {
            EmitDirectBddDag(model, b, "Layer 3: Direct BDD disablement (bottom-up node evaluation)");
        }
        else
        {
        var firstDisable = true;
        foreach (var c in model.ControllableEvents)
        {
            var disabling = model.DisablementStates[c];
            if (disabling.Count == 0)
                continue;

            b.BeginNetwork(
                $"Layer 3: Modular disablement {c.DisableVar} for controllable event {c.RawName}",
                label: firstDisable ? "Disablement" : null);
            firstDisable = false;

            var branchIds = new ulong[disabling.Count];
            for (var i = 0; i < disabling.Count; i++)
                branchIds[i] = b.AddContact(disabling[i].BoolVar, [0UL], rowOffset: i);

            b.AddCoil(c.DisableVar!, "none", branchIds);
        }
        }

        // Layer 4: Event Arbitration — Reset anti-avalanche guard at start of dispatch.
        if (model.Options.EnableAntiAvalanche)
        {
            b.BeginNetwork("Layer 4: Reset per-scan anti-avalanche guard", label: "EventArbitration");
            var fired = b.AddContact(model.TransitionFiredVar, [0UL]);
            b.AddCoil(model.TransitionFiredVar, "reset", [fired]);
        }

        // Layer 4a: Uncontrollable Event Dispatch (higher priority than controllable events).
        var firstUnc = true;
        foreach (var u in model.UncontrollableEvents)
        {
            // Synchronous composition: every plant having u in its alphabet must be in an enabling state.
            var eligibilities = model.PlantEligibilities[u];
            if (eligibilities.Any(e => e.EnablingStates.Count == 0))
                continue;

            b.BeginNetwork(
                $"Layer 4a: Dispatch uncontrollable event {u.RawName}",
                label: (!model.Options.EnableAntiAvalanche && firstUnc) ? "EventArbitration" : null);
            firstUnc = false;

            var srcVar = model.Options.EnableEventQueue ? u.LatchedVar! : u.EdgeVar!;
            var prev = b.AddContact(srcVar, [0UL]);
            if (model.Options.EnableAntiAvalanche)
                prev = b.AddContact(model.TransitionFiredVar, [prev], negated: true);

            var prevIds = AppendPlantEligibilityContacts(b, eligibilities, [prev]);

            b.AddCoil(u.EventVar, "none", prevIds);
            if (model.Options.EnableEventQueue)
                b.AddCoil(u.LatchedVar!, "reset", prevIds);
            if (model.Options.EnableAntiAvalanche)
                b.AddCoil(model.TransitionFiredVar, "set", prevIds);
        }

        // Layer 4b: Deterministic Controllable Event Priority Chain.
        var firstCtrl = true;
        foreach (var c in model.ControllableEvents)
        {
            var eligibilities = model.PlantEligibilities[c];
            var impossible = eligibilities.Any(e => e.EnablingStates.Count == 0);
            if (impossible)
                continue;

            b.BeginNetwork(
                $"Layer 4b: Controllable event priority arbitration for {c.RawName}",
                label: firstCtrl ? "ControllablePriority" : null);
            firstCtrl = false;

            var prevIds = new[] { b.AddContact(c.DisableVar!, [0UL], negated: true) };
            if (model.Options.EnableAntiAvalanche)
                prevIds = [b.AddContact(model.TransitionFiredVar, prevIds, negated: true)];

            foreach (var elig in eligibilities)
            {
                if (elig.EnablingStates.Count == 1)
                {
                    prevIds = [b.AddContact(elig.EnablingStates[0].BoolVar, prevIds)];
                }
                else
                {
                    var orIds = new ulong[elig.EnablingStates.Count];
                    for (var i = 0; i < elig.EnablingStates.Count; i++)
                        orIds[i] = b.AddContact(elig.EnablingStates[i].BoolVar, prevIds, rowOffset: i);
                    prevIds = orIds;
                }
            }

            b.AddCoil(c.EventVar, "none", prevIds);
            b.AddCoil(c.SignalVar, "none", prevIds);
            if (model.Options.EnableAntiAvalanche)
                b.AddCoil(model.TransitionFiredVar, "set", prevIds);
        }

        // Layer 5: Supervisor Transitions (with per-supervisor anti-avalanche guard).
        var firstSup = true;
        foreach (var sup in model.Supervisors)
        {
            var grouped = sup.StateChangeTransitions
                .GroupBy(t => (t.Origin, t.Destination))
                .ToArray();

            if (grouped.Length == 0)
                continue;

            var movedVar = $"{sup.CodeName}_moved";
            if (model.Options.EnableAntiAvalanche)
            {
                b.BeginNetwork(
                    $"Layer 5: Reset per-scan move guard for supervisor {sup.RawName}",
                    label: firstSup ? "Supervisors" : null);
                firstSup = false;
                var m = b.AddContact(movedVar, [0UL]);
                b.AddCoil(movedVar, "reset", [m]);
            }

            foreach (var group in grouped)
            {
                var (origin, dest) = group.Key;
                var triggers = group.Select(t => t.Trigger).Distinct().ToArray();

                b.BeginNetwork(
                    $"Supervisor {sup.RawName}: {origin.RawName} -> {dest.RawName}",
                    label: firstSup ? "Supervisors" : null);
                firstSup = false;

                var stateContact = b.AddContact(origin.BoolVar, [0UL]);
                var guardId = stateContact;
                if (model.Options.EnableAntiAvalanche)
                    guardId = b.AddContact(movedVar, [stateContact], negated: true);

                var trigIds = new ulong[triggers.Length];
                for (var i = 0; i < triggers.Length; i++)
                    trigIds[i] = b.AddContact(triggers[i].EventVar, [guardId], rowOffset: i);

                b.AddCoil(origin.BoolVar, "reset", trigIds);
                b.AddCoil(dest.BoolVar, "set", trigIds);
                if (model.Options.EnableAntiAvalanche)
                    b.AddCoil(movedVar, "set", trigIds);
            }
        }

        // Layer 6: Plant State Transitions (with per-plant anti-avalanche guard).
        var firstPlant = true;
        foreach (var plant in model.Plants)
        {
            var grouped = plant.StateChangeTransitions
                .GroupBy(t => (t.Origin, t.Destination))
                .ToArray();

            if (grouped.Length == 0)
                continue;

            var movedVar = $"{plant.CodeName}_moved";
            if (model.Options.EnableAntiAvalanche)
            {
                b.BeginNetwork(
                    $"Layer 6: Reset per-scan move guard for plant {plant.RawName}",
                    label: firstPlant ? "Plants" : null);
                firstPlant = false;
                var m = b.AddContact(movedVar, [0UL]);
                b.AddCoil(movedVar, "reset", [m]);
            }

            foreach (var group in grouped)
            {
                var (origin, dest) = group.Key;
                var triggers = group.Select(t => t.Trigger).Distinct().ToArray();

                b.BeginNetwork(
                    $"Plant {plant.RawName}: {origin.RawName} -> {dest.RawName}",
                    label: firstPlant ? "Plants" : null);
                firstPlant = false;

                var stateContact = b.AddContact(origin.BoolVar, [0UL]);
                var guardId = stateContact;
                if (model.Options.EnableAntiAvalanche)
                    guardId = b.AddContact(movedVar, [stateContact], negated: true);

                var trigIds = new ulong[triggers.Length];
                for (var i = 0; i < triggers.Length; i++)
                    trigIds[i] = b.AddContact(triggers[i].EventVar, [guardId], rowOffset: i);

                b.AddCoil(origin.BoolVar, "reset", trigIds);
                b.AddCoil(dest.BoolVar, "set", trigIds);
                if (model.Options.EnableAntiAvalanche)
                    b.AddCoil(movedVar, "set", trigIds);
            }
        }
    }


    /// <summary>
    /// Direct BDD mode: evaluates the shared BDD node table bottom-up as a Boolean DAG, one rung per bit / node,
    /// then assigns each d_&lt;ev&gt; from its root. No loops are required.
    /// </summary>
    private static void EmitDirectBddDag(DesControlModel model, LdBuilder b, string title)
    {
        var first = true;
        foreach (var a in DirectBddCodeEmitter.BuildDag(model))
        {
            b.BeginNetwork($"{title}: {a.Target}", label: first ? "Disablement" : null);
            first = false;
            switch (a.Kind)
            {
                case DagKind.Bit:
                {
                    var ids = new ulong[a.OrTerms.Length];
                    for (var i = 0; i < ids.Length; i++)
                        ids[i] = b.AddContact(a.OrTerms[i], [0UL], rowOffset: i);
                    b.AddCoil(a.Target, "none", ids);
                    break;
                }
                case DagKind.Node:
                {
                    // (bit AND high) OR (NOT bit AND low)
                    var ends = new List<ulong>();
                    void Branch(bool negatedBit, string? child, bool childConst, int row)
                    {
                        if (child is null && !childConst)
                            return; // child FALSE => branch never conducts
                        var c = b.AddContact(a.Bit!, [0UL], negated: negatedBit, rowOffset: row);
                        ends.Add(child is null ? c : b.AddContact(child, [c]));
                    }
                    Branch(false, a.High, a.HighConst, 0);
                    Branch(true, a.Low, a.LowConst, 1);
                    b.AddCoil(a.Target, "none", ends.ToArray());
                    break;
                }
                case DagKind.Root:
                {
                    if (a.Bit is not null)
                    {
                        var c = b.AddContact(a.Bit, [0UL]);
                        b.AddCoil(a.Target, "none", [c]);
                    }
                    else if (a.LowConst)
                    {
                        // Always disabled: drive the coil from a contact that is always closed is impossible without a TRUE
                        // literal, so use NOT START OR START.
                        var t = b.AddContact(model.StartVar, [0UL]);
                        var f = b.AddContact(model.StartVar, [0UL], negated: true, rowOffset: 1);
                        b.AddCoil(a.Target, "none", [t, f]);
                    }
                    else
                    {
                        var t = b.AddContact(model.StartVar, [0UL]);
                        var f = b.AddContact(model.StartVar, [t], negated: true);
                        b.AddCoil(a.Target, "none", [f]);
                    }
                    break;
                }
            }
        }
    }

    private static void BuildCompactLadder(DesControlModel model, LdBuilder b)
    {
        // Initialization rung.
        b.BeginNetwork("Initialization (START)", label: "Initialization");
        var start = b.AddContact(model.StartVar, [0UL]);
        foreach (var sup in model.Supervisors)
            foreach (var s in sup.States)
                b.AddCoil(s.BoolVar, s.IsInitial ? "set" : "reset", [start]);
        foreach (var plant in model.Plants)
            foreach (var s in plant.States)
                b.AddCoil(s.BoolVar, s.IsInitial ? "set" : "reset", [start]);

        // Edge detection (if enabled).
        var edgeAttr = model.EffectiveEdgeMode switch
        {
            EdgeTriggerMode.Rising => "rising",
            EdgeTriggerMode.Falling => "falling",
            _ => "none"
        };
        foreach (var u in model.UncontrollableEvents)
        {
            b.BeginNetwork($"Input signal for {u.RawName}");
            var c = b.AddContact(u.SignalVar, [0UL], edge: edgeAttr);
            b.AddCoil(u.EdgeVar!, "none", [c]);
        }

        // Supervisors.
        var firstSup = true;
        foreach (var sup in model.Supervisors)
        {
            var grouped = sup.StateChangeTransitions.GroupBy(t => (t.Origin, t.Destination));
            foreach (var group in grouped)
            {
                b.BeginNetwork($"Supervisor {sup.RawName}: {group.Key.Origin.RawName} -> {group.Key.Destination.RawName}",
                    label: firstSup ? "Supervisors" : null);
                firstSup = false;

                var stateId = b.AddContact(group.Key.Origin.BoolVar, [0UL]);
                var triggers = group.Select(t => t.Trigger).Distinct().ToArray();
                var trigIds = new ulong[triggers.Length];
                for (var i = 0; i < triggers.Length; i++)
                    trigIds[i] = b.AddContact(triggers[i].EventVar, [stateId], rowOffset: i);

                b.AddCoil(group.Key.Origin.BoolVar, "reset", trigIds);
                b.AddCoil(group.Key.Destination.BoolVar, "set", trigIds);
            }
        }

        // Modular disablement.
        if (model.DirectBdd is not null)
        {
            EmitDirectBddDag(model, b, "Direct BDD disablement (bottom-up node evaluation)");
        }
        else
        {
        var firstDis = true;
        foreach (var c in model.ControllableEvents)
        {
            var disabling = model.DisablementStates[c];
            if (disabling.Count == 0)
                continue;
            b.BeginNetwork($"Disablement {c.DisableVar}", label: firstDis ? "Disablement" : null);
            firstDis = false;
            var ids = new ulong[disabling.Count];
            for (var i = 0; i < disabling.Count; i++)
                ids[i] = b.AddContact(disabling[i].BoolVar, [0UL], rowOffset: i);
            b.AddCoil(c.DisableVar!, "none", ids);
        }
        }

        var sharedEvents = model.Events
            .Where(e => model.PlantEligibilities[e].Count >= 2)
            .ToHashSet();

        // Plants.
        var firstPlant = true;
        foreach (var plant in model.Plants)
        {
            foreach (var tr in plant.StateChangeTransitions)
            {
                // Shared events require every OTHER participating plant to be in an enabling state.
                var others = model.PlantEligibilities[tr.Trigger].Where(e => !ReferenceEquals(e.Plant, plant)).ToArray();
                if (others.Any(e => e.EnablingStates.Count == 0))
                    continue;

                b.BeginNetwork($"Plant {plant.RawName}: {tr.Origin.RawName} -({tr.Trigger.RawName})-> {tr.Destination.RawName}",
                    label: firstPlant ? "Plants" : null);
                firstPlant = false;

                var stateId = b.AddContact(tr.Origin.BoolVar, [0UL]);
                var trigId = tr.Trigger.IsControllable
                    ? b.AddContact(tr.Trigger.DisableVar!, [stateId], negated: true)
                    : b.AddContact(tr.Trigger.EdgeVar!, [stateId]);

                var trigIds = AppendPlantEligibilityContacts(b, others, [trigId]);

                if (sharedEvents.Contains(tr.Trigger))
                {
                    // Decide on the pre-transition snapshot: latch the shared event instead of moving this
                    // plant immediately, so that the other participating plants still see the old states.
                    b.AddCoil(SharedLatch(tr.Trigger), "set", trigIds);
                    continue;
                }

                if (tr.Trigger.IsControllable)
                    b.AddCoil(tr.Trigger.SignalVar, "none", trigIds);
                b.AddCoil(tr.Trigger.EventVar, "none", trigIds);
                b.AddCoil(tr.Destination.BoolVar, "set", trigIds);
                b.AddCoil(tr.Origin.BoolVar, "reset", trigIds);
            }
        }

        if (sharedEvents.Count == 0)
            return;

        // Apply latched shared events: drive the event coils and move every participating plant.
        foreach (var ev in model.Events.Where(sharedEvents.Contains))
        {
            b.BeginNetwork($"Shared event {ev.RawName}: apply latched occurrence");
            var latch = b.AddContact(SharedLatch(ev), [0UL]);
            if (ev.IsControllable)
                b.AddCoil(ev.SignalVar, "none", [latch]);
            b.AddCoil(ev.EventVar, "none", [latch]);

            foreach (var plant in model.Plants.Where(p => p.AlphabetSet.Contains(ev)))
            {
                foreach (var tr in plant.StateChangeTransitions.Where(t => ReferenceEquals(t.Trigger, ev)))
                {
                    b.BeginNetwork($"Shared event {ev.RawName}: plant {plant.RawName} {tr.Origin.RawName} -> {tr.Destination.RawName}");
                    var l = b.AddContact(SharedLatch(ev), [0UL]);
                    var o = b.AddContact(tr.Origin.BoolVar, [l]);
                    b.AddCoil(tr.Destination.BoolVar, "set", [o]);
                    b.AddCoil(tr.Origin.BoolVar, "reset", [o]);
                }
            }

            b.BeginNetwork($"Shared event {ev.RawName}: clear latch");
            var c = b.AddContact(SharedLatch(ev), [0UL]);
            b.AddCoil(SharedLatch(ev), "reset", [c]);
        }
    }

    private static string SharedLatch(DesEventModel ev) => $"sh_{ev.EventVar}";

    /// <summary>
    /// Appends, in series, the plant-eligibility guard (AND across plants, OR across each plant's enabling
    /// states) to a ladder rung, returning the ids feeding the coils.
    /// </summary>
    private static ulong[] AppendPlantEligibilityContacts(
        LdBuilder b,
        IReadOnlyList<PlantEventEligibility> eligibilities,
        ulong[] prevIds)
    {
        foreach (var elig in eligibilities)
        {
            if (elig.EnablingStates.Count == 1)
            {
                prevIds = [b.AddContact(elig.EnablingStates[0].BoolVar, prevIds)];
            }
            else
            {
                var orIds = new ulong[elig.EnablingStates.Count];
                for (var i = 0; i < elig.EnablingStates.Count; i++)
                    orIds[i] = b.AddContact(elig.EnablingStates[i].BoolVar, prevIds, rowOffset: i);
                prevIds = orIds;
            }
        }
        return prevIds;
    }

    private sealed class LdBuilder
    {
        private readonly bool _isCodesys;
        private readonly bool _includeComments;
        private readonly List<XNode> _nodes = [];
        private readonly List<ulong> _terminalCoils = [];
        private ulong _nextId = 1;
        private int _currentY = 20;
        private int _currentX = 40;
        private int _networkMaxRows = 1;
        private int _networkCoilCount;

        public LdBuilder(bool isCodesys, bool includeComments)
        {
            _isCodesys = isCodesys;
            _includeComments = includeComments;

            if (_isCodesys)
                _nodes.Add(new XComment("ObjectVersion: LD1"));

            _nodes.Add(new XElement(Tc6 + "leftPowerRail",
                new XAttribute("localId", "0"),
                Pos(0, 0),
                new XElement(Tc6 + "connectionPointOut",
                    new XAttribute("formalParameter", "none"))));
        }

        public void BeginNetwork(string title, string? label = null)
        {
            var rows = Math.Max(_networkMaxRows, Math.Max(1, _networkCoilCount));
            _currentY += (rows * 40) + 30;
            _currentX = 40;
            _networkMaxRows = 1;
            _networkCoilCount = 0;

            if (_isCodesys)
            {
                var commentContent = _includeComments ? title : string.Empty;
                _nodes.Add(new XElement(Tc6 + "comment",
                    new XAttribute("localId", NextId()),
                    new XAttribute("height", "0"),
                    new XAttribute("width", "0"),
                    Pos(0, 0),
                    new XElement(Tc6 + "content",
                        string.IsNullOrEmpty(commentContent)
                            ? new XElement(Xhtml + "xhtml")
                            : new XElement(Xhtml + "xhtml", commentContent))));

                if (!string.IsNullOrEmpty(label))
                {
                    _nodes.Add(new XElement(Tc6 + "label",
                        new XAttribute("localId", NextId()),
                        new XAttribute("label", label),
                        Pos(0, 0)));
                }

                _nodes.Add(new XElement(Tc6 + "vendorElement",
                    new XAttribute("localId", NextId()),
                    Pos(0, 0),
                    new XElement(Tc6 + "alternativeText",
                        new XElement(Xhtml + "xhtml")),
                    new XElement(Tc6 + "addData",
                        new XElement(Tc6 + "data",
                            new XAttribute("name", "http://www.3s-software.com/plcopenxml/fbdelementtype"),
                            new XAttribute("handleUnknown", "implementation"),
                            new XElement(XNamespace.None + "ElementType", "networktitle")))));
            }
            else
            {
                if (_includeComments && !string.IsNullOrEmpty(title))
                {
                    _nodes.Add(new XElement(Tc6 + "comment",
                        new XAttribute("localId", NextId()),
                        new XAttribute("height", "20"),
                        new XAttribute("width", "400"),
                        Pos(20, _currentY - 25),
                        new XElement(Tc6 + "content",
                            new XElement(Xhtml + "xhtml", title))));
                }

                if (!string.IsNullOrEmpty(label))
                {
                    _nodes.Add(new XElement(Tc6 + "label",
                        new XAttribute("localId", NextId()),
                        new XAttribute("label", label),
                        Pos(20, _currentY - 5)));
                }
            }
        }

        public ulong AddContact(
            string variable,
            ulong[] connectTo,
            bool negated = false,
            string edge = "none",
            int rowOffset = 0)
        {
            var id = NextId();
            var x = _isCodesys ? 0 : _currentX;
            var y = _isCodesys ? 0 : _currentY + (rowOffset * 40);

            if (rowOffset == 0 && connectTo.Length > 0 && !(connectTo.Length == 1 && connectTo[0] == 0UL))
                _currentX += 80;
            else if (rowOffset == 0)
                _currentX = 40;

            if (rowOffset + 1 > _networkMaxRows)
                _networkMaxRows = rowOffset + 1;

            x = _isCodesys ? 0 : _currentX;

            var connIn = new XElement(Tc6 + "connectionPointIn",
                connectTo.Select(r => new XElement(Tc6 + "connection",
                    new XAttribute("refLocalId", r.ToString(CultureInfo.InvariantCulture)))));

            _nodes.Add(new XElement(Tc6 + "contact",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("negated", negated ? "true" : "false"),
                new XAttribute("storage", "none"),
                new XAttribute("edge", edge),
                Pos(x, y),
                connIn,
                new XElement(Tc6 + "connectionPointOut"),
                new XElement(Tc6 + "variable", variable)));

            return id;
        }

        public ulong AddCoil(string variable, string storage, ulong[] connectTo)
        {
            var id = NextId();
            var x = _isCodesys ? 0 : Math.Max(_currentX + 100, 360);
            var y = _isCodesys ? 0 : _currentY + (_networkCoilCount * 35);
            _networkCoilCount++;

            var connIn = new XElement(Tc6 + "connectionPointIn",
                connectTo.Select(r => new XElement(Tc6 + "connection",
                    new XAttribute("refLocalId", r.ToString(CultureInfo.InvariantCulture)))));

            _nodes.Add(new XElement(Tc6 + "coil",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("negated", "false"),
                new XAttribute("storage", storage),
                Pos(x, y),
                connIn,
                new XElement(Tc6 + "connectionPointOut"),
                new XElement(Tc6 + "variable", variable)));

            _terminalCoils.Add(id);
            return id;
        }

        public XElement Build()
        {
            if (_isCodesys)
            {
                _nodes.Add(new XElement(Tc6 + "rightPowerRail",
                    new XAttribute("localId", CodesysRightRailId.ToString(CultureInfo.InvariantCulture)),
                    Pos(0, 0),
                    new XElement(Tc6 + "connectionPointIn")));
            }
            else
            {
                var rightRailId = NextId();
                var connIn = new XElement(Tc6 + "connectionPointIn",
                    _terminalCoils.Select(c => new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", c.ToString(CultureInfo.InvariantCulture)))));
                _nodes.Add(new XElement(Tc6 + "rightPowerRail",
                    new XAttribute("localId", rightRailId.ToString(CultureInfo.InvariantCulture)),
                    Pos(500, 0),
                    connIn));
            }

            return new XElement(Tc6 + "LD", _nodes);
        }

        private ulong NextId() => _nextId++;

        private static XElement Pos(int x, int y) =>
            new(Tc6 + "position",
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", y.ToString(CultureInfo.InvariantCulture)));
    }
}
