using System.Globalization;
using System.Text;
using System.Xml.Linq;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates IEC 61131-3 Sequential Function Chart (SFC) in both Portable PLCopen XML TC6 2.01
/// and CODESYS V3.5 SP21 Patch 5 profiles.
/// </summary>
internal static class SfcGenerator
{
    private static readonly XNamespace Tc6 = PlcOpenXmlBuilder.Tc6;
    private static readonly XNamespace Xhtml = PlcOpenXmlBuilder.Xhtml;

    public static string Generate(DesControlModel model, XmlProfile profile, XmlExportOptions? options)
    {
        var vars = StructuredTextGenerator.CollectVariables(model);
        var builder = new SfcBuilder(model.Options.IncludeComments);

        BuildSfcBody(model, builder);

        var sfcElement = builder.Build();
        var doc = PlcOpenXmlBuilder.BuildProject(profile, model.ProjectName, model.PouName, vars, sfcElement, options);
        return PlcOpenXmlBuilder.SerializeToUtf8String(doc);
    }

    private static void BuildSfcBody(DesControlModel model, SfcBuilder b)
    {
        if (model.Options.IncludeComments)
        {
            b.AddComment(
                $"UltraDES2PLC SFC — {model.Supervisors.Count} Supervisor(s), {model.Plants.Count} Plant(s), {model.Events.Count} Event(s)",
                x: 20, y: 10);
        }

        // Root initial step: initializes all supervisors, plants, and event queue on entry / START.
        var initActionCode = BuildInitActionSt(model);
        var initStepId = b.AddStep("SFC_INIT", initialStep: true, x: 40, y: 50, incomingRefIds: null);
        b.AddActionBlock(initStepId, "N", initActionCode, x: 160, y: 50);

        var tStartId = b.AddTransition(
            name: "T_START",
            stCondition: $"NOT {model.StartVar}",
            x: 40, y: 120,
            incomingRefId: initStepId,
            priority: 1);

        // Concurrent lanes: 1 Event Arbiter lane + 1 lane per Supervisor + 1 lane per Plant.
        var automata = new List<DesAutomatonModel>(model.Supervisors.Count + model.Plants.Count);
        automata.AddRange(model.Supervisors);
        automata.AddRange(model.Plants);

        var laneCount = 1 + automata.Count;
        var divId = b.AddSimultaneousDivergence("DIV_SCT", laneCount, x: 40, y: 170, incomingRefId: tStartId);

        var convergenceInputs = new List<ulong>(laneCount);

        // Lane 0: Event Conditioning, Queue, Modular Disablement & Deterministic Priority Arbiter.
        var arbLaneExit = BuildArbiterLane(model, b, divId, laneX: 40, startY: 230);
        convergenceInputs.Add(arbLaneExit);

        // Lanes 1..K: One parallel SFC automaton lane per supervisor and plant.
        var maxLaneBottomY = 480;
        for (var i = 0; i < automata.Count; i++)
        {
            var auto = automata[i];
            var laneX = 40 + ((i + 1) * 380);
            var (exitRefId, bottomY) = BuildAutomatonLane(model, auto, b, divId, laneX, startY: 230);
            convergenceInputs.Add(exitRefId);
            if (bottomY > maxLaneBottomY)
                maxLaneBottomY = bottomY;
        }

        // Simultaneous convergence for synchronized reset back to SFC_INIT when START is asserted.
        var convY = maxLaneBottomY + 60;
        var convId = b.AddSimultaneousConvergence(convergenceInputs, x: 40, y: convY);

        var tResetId = b.AddTransition(
            name: "T_RESET_DONE",
            stCondition: "TRUE",
            x: 40, y: convY + 50,
            incomingRefId: convId,
            priority: 1);

        b.AddJumpStep("SFC_INIT", x: 40, y: convY + 100, incomingRefId: tResetId);
    }

    private static ulong BuildArbiterLane(DesControlModel model, SfcBuilder b, ulong divId, int laneX, int startY)
    {
        var arbStepName = "STEP_CTRL_ARBITER";
        var arbStepId = b.AddStep(arbStepName, initialStep: false, x: laneX, y: startY, incomingRefIds: [divId]);
        b.AddActionBlock(arbStepId, "N", BuildArbiterActionSt(model), x: laneX + 120, y: startY);

        var selDivId = b.AddSelectionDivergence(2, x: laneX, y: startY + 70, incomingRefId: arbStepId);

        // Branch A: Normal cyclic execution loops back to STEP_CTRL_ARBITER.
        var tLoop = b.AddTransition(
            name: "T_ARB_RUN",
            stCondition: $"NOT {model.StartVar}",
            x: laneX, y: startY + 120,
            incomingRefId: selDivId,
            priority: 1);
        b.AddJumpStep(arbStepName, x: laneX, y: startY + 170, incomingRefId: tLoop);

        // Branch B: START asserted -> proceed to simultaneous convergence for full reset.
        var tReset = b.AddTransition(
            name: "T_ARB_RESET",
            stCondition: model.StartVar,
            x: laneX + 140, y: startY + 120,
            incomingRefId: selDivId,
            priority: 2);
        var waitStep = b.AddStep("STEP_ARB_RESET_WAIT", initialStep: false, x: laneX + 140, y: startY + 170, incomingRefIds: [tReset]);

        return waitStep;
    }

    private static (ulong ConvergenceInputId, int BottomY) BuildAutomatonLane(
        DesControlModel model,
        DesAutomatonModel auto,
        SfcBuilder b,
        ulong divId,
        int laneX,
        int startY)
    {
        if (model.Options.IncludeComments)
        {
            var kind = auto.IsSupervisor ? "Supervisor" : "Plant";
            b.AddComment($"{kind}: {auto.RawName}", x: laneX, y: startY - 30);
        }

        // BFS spanning tree from initial state so every reachable state has a clean incoming transition edge.
        var stepNameByState = auto.States.ToDictionary(s => s.Index, s => $"STEP_{s.BoolVar}");
        var stepIdByState = new Dictionary<int, ulong>();
        var parentEdgeByState = new Dictionary<int, (int ParentIdx, List<DesEventModel> Triggers)>();
        var visited = new HashSet<int> { auto.InitialState.Index };
        var queue = new Queue<DesStateModel>();
        queue.Enqueue(auto.InitialState);

        var groupedOutgoing = auto.States.ToDictionary(
            s => s.Index,
            s => auto.StateChangeTransitions
                .Where(t => t.Origin.Index == s.Index)
                .GroupBy(t => t.Destination.Index)
                .OrderBy(g => g.Key)
                .Select(g => (DestIdx: g.Key, Triggers: g.Select(t => t.Trigger).Distinct().ToList()))
                .ToList());

        var bfsOrder = new List<DesStateModel> { auto.InitialState };
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            foreach (var (destIdx, triggers) in groupedOutgoing[cur.Index])
            {
                if (visited.Add(destIdx))
                {
                    parentEdgeByState[destIdx] = (cur.Index, triggers);
                    var destState = auto.States[destIdx];
                    bfsOrder.Add(destState);
                    queue.Enqueue(destState);
                }
            }
        }

        // Add any unreachable states so every DES state is represented.
        foreach (var s in auto.States)
        {
            if (visited.Add(s.Index))
                bfsOrder.Add(s);
        }

        // Emit reset wait step for this automaton lane (target of START transitions feeding simultaneousConvergence).
        var resetWaitStepName = $"STEP_{auto.CodeName}_RESET_WAIT";

        var curY = startY;
        var treeChildrenTransitions = new Dictionary<int, ulong>(); // stateIdx -> incoming transition localId

        // Pass 1: Emit steps in BFS order; for each state, emit its outgoing transitions:
        // - If destination's spanning-tree parent is this state, hold the transition localId to connect directly to dest step.
        // - Otherwise, attach a jumpStep targeting dest's step name!
        // - Always include a START reset transition jumping to resetWaitStepName (for initial state) or jumping to reset wait.
        var resetIncomingTransitions = new List<ulong>();

        foreach (var state in bfsOrder)
        {
            var incomingIds = state.IsInitial
                ? new[] { divId }
                : treeChildrenTransitions.TryGetValue(state.Index, out var parentTransId)
                    ? new[] { parentTransId }
                    : Array.Empty<ulong>();

            var stepId = b.AddStep(stepNameByState[state.Index], initialStep: false, x: laneX, y: curY, incomingRefIds: incomingIds);
            stepIdByState[state.Index] = stepId;

            b.AddActionBlock(stepId, "N", BuildStateActionSt(auto, state), x: laneX + 120, y: curY);

            var outgoing = groupedOutgoing[state.Index];
            var branchCount = outgoing.Count + 1; // +1 for START reset branch

            var sourceOutId = stepId;
            if (branchCount > 1)
            {
                curY += 60;
                sourceOutId = b.AddSelectionDivergence(branchCount, x: laneX, y: curY, incomingRefId: stepId);
            }

            curY += 50;
            var branchCol = 0;
            var priority = 1UL;

            // Emit DES transitions from this state.
            foreach (var (destIdx, triggers) in outgoing)
            {
                var condSt = BuildSfcTransitionCondition(model, auto, triggers);
                var transName = $"T_{auto.CodeName}_{state.Index}_TO_{destIdx}";
                var transX = laneX + (branchCol * 110);
                var transId = b.AddTransition(transName, condSt, x: transX, y: curY, incomingRefId: sourceOutId, priority: priority++);

                var isTreeEdge = parentEdgeByState.TryGetValue(destIdx, out var p) && p.ParentIdx == state.Index;
                if (isTreeEdge)
                {
                    treeChildrenTransitions[destIdx] = transId;
                }
                else
                {
                    b.AddJumpStep(stepNameByState[destIdx], x: transX, y: curY + 45, incomingRefId: transId);
                }

                branchCol++;
            }

            // Emit START reset transition for this state.
            var resetTransX = laneX + (branchCol * 110);
            var resetTransId = b.AddTransition(
                name: $"T_{auto.CodeName}_{state.Index}_RST",
                stCondition: model.StartVar,
                x: resetTransX, y: curY,
                incomingRefId: sourceOutId,
                priority: priority);

            if (state.IsInitial)
            {
                resetIncomingTransitions.Add(resetTransId);
            }
            else
            {
                b.AddJumpStep(resetWaitStepName, x: resetTransX, y: curY + 45, incomingRefId: resetTransId);
            }

            curY += 100;
        }

        // Emit reset wait step feeding the simultaneousConvergence.
        var resetWaitStepId = b.AddStep(
            resetWaitStepName,
            initialStep: false,
            x: laneX + 120,
            y: curY,
            incomingRefIds: resetIncomingTransitions.ToArray());

        return (resetWaitStepId, curY + 40);
    }

    private static string BuildSfcTransitionCondition(
        DesControlModel model,
        DesAutomatonModel auto,
        IReadOnlyList<DesEventModel> triggers)
    {
        var triggerParts = new List<string>(triggers.Count);
        foreach (var ev in triggers)
        {
            if (ev.IsControllable)
            {
                // Include modular disablement guard directly in SFC transition condition.
                triggerParts.Add($"({ev.EventVar} AND NOT {ev.DisableVar})");
            }
            else
            {
                triggerParts.Add(ev.EventVar);
            }
        }

        var trigExpr = triggerParts.Count == 1
            ? triggerParts[0]
            : "(" + string.Join(" OR ", triggerParts) + ")";

        if (model.Options.UseLayeredArchitecture && model.Options.EnableAntiAvalanche)
            return $"NOT {model.StartVar} AND {trigExpr} AND {model.TransitionFiredVar}";

        return $"NOT {model.StartVar} AND {trigExpr}";
    }

    private static string BuildInitActionSt(DesControlModel model)
    {
        var sb = new StringBuilder();
        foreach (var sup in model.Supervisors)
        {
            sb.AppendLine($"{sup.StateIntVar} := 0;");
            foreach (var s in sup.States)
                sb.AppendLine($"{s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        foreach (var plant in model.Plants)
        {
            sb.AppendLine($"{plant.StateIntVar} := 0;");
            foreach (var s in plant.States)
                sb.AppendLine($"{s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        if (model.Options.UseLayeredArchitecture)
        {
            sb.AppendLine($"{model.TransitionFiredVar} := FALSE;");
            sb.AppendLine($"{model.ActiveEventVar} := 0;");
            if (model.Options.EnableEventQueue && model.UncontrollableEvents.Count > 0)
            {
                sb.AppendLine($"{model.EventHeadVar} := 0;");
                sb.AppendLine($"{model.EventTailVar} := 0;");
                sb.AppendLine($"{model.EventCountVar} := 0;");
                sb.AppendLine($"{model.QueueOverflowVar} := FALSE;");
            }
        }
        foreach (var ev in model.Events)
            sb.AppendLine($"{ev.EventVar} := FALSE;");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"{c.SignalVar} := FALSE;");
        return sb.ToString().TrimEnd();
    }

    private static string BuildArbiterActionSt(DesControlModel model)
    {
        var sb = new StringBuilder();
        var cap = model.Options.EventQueueCapacity;

        // Edge detection.
        var edgeMode = model.EffectiveEdgeMode;
        foreach (var u in model.UncontrollableEvents)
        {
            if (edgeMode is EdgeTriggerMode.Rising or EdgeTriggerMode.Falling)
            {
                sb.AppendLine($"{u.TrigInstance}(CLK := {u.SignalVar});");
                sb.AppendLine($"{u.EdgeVar} := {u.TrigInstance}.Q;");
            }
            else
            {
                sb.AppendLine($"{u.EdgeVar} := {u.SignalVar};");
            }
        }

        // Reset per-scan pulses.
        if (model.Options.UseLayeredArchitecture)
        {
            sb.AppendLine($"{model.TransitionFiredVar} := FALSE;");
            sb.AppendLine($"{model.ActiveEventVar} := 0;");
        }
        foreach (var ev in model.Events)
            sb.AppendLine($"{ev.EventVar} := FALSE;");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"{c.SignalVar} := FALSE;");

        // Event queue enqueue/dequeue.
        if (model.Options.UseLayeredArchitecture && model.UncontrollableEvents.Count > 0)
        {
            if (model.Options.EnableEventQueue)
            {
                foreach (var u in model.UncontrollableEvents)
                {
                    sb.AppendLine($"IF {u.EdgeVar} THEN");
                    sb.AppendLine($"    IF {model.EventCountVar} < {cap} THEN");
                    sb.AppendLine($"        {model.EventQueueVar}[{model.EventTailVar}] := {u.Id};");
                    sb.AppendLine($"        {model.EventTailVar} := ({model.EventTailVar} + 1) MOD {cap};");
                    sb.AppendLine($"        {model.EventCountVar} := {model.EventCountVar} + 1;");
                    sb.AppendLine("    ELSE");
                    sb.AppendLine($"        {model.QueueOverflowVar} := TRUE;");
                    sb.AppendLine("    END_IF;");
                    sb.AppendLine("END_IF;");
                }
                sb.AppendLine($"IF {model.EventCountVar} > 0 THEN");
                sb.AppendLine($"    {model.ActiveEventVar} := {model.EventQueueVar}[{model.EventHeadVar}];");
                sb.AppendLine($"    {model.EventHeadVar} := ({model.EventHeadVar} + 1) MOD {cap};");
                sb.AppendLine($"    {model.EventCountVar} := {model.EventCountVar} - 1;");
                sb.AppendLine("END_IF;");
            }
            else
            {
                var selectable = new List<(DesEventModel Ev, string Condition)>();
                foreach (var u in model.UncontrollableEvents)
                {
                    var plantExpr = StructuredTextGenerator.BuildPlantEligibilityExpression(model, u);
                    if (plantExpr == "FALSE")
                        continue;
                    selectable.Add((u, plantExpr == "TRUE" ? u.EdgeVar! : $"{u.EdgeVar} AND {plantExpr}"));
                }
                for (var i = 0; i < selectable.Count; i++)
                {
                    var (u, cond) = selectable[i];
                    sb.AppendLine($"{(i == 0 ? "IF" : "ELSIF")} {cond} THEN {model.ActiveEventVar} := {u.Id};");
                }
                if (selectable.Count > 0)
                    sb.AppendLine("END_IF;");
            }
        }

        // Modular disablement.
        if (model.DirectBdd is not null)
        {
            sb.Append(DirectBddCodeEmitter.BuildStEvaluation(model, string.Empty, model.Options.IncludeComments));
        }
        else
        foreach (var c in model.ControllableEvents)
        {
            var disabling = model.DisablementStates[c];
            var expr = disabling.Count == 0
                ? "FALSE"
                : string.Join(" OR ", disabling.Select(s => s.BoolVar));
            sb.AppendLine($"{c.DisableVar} := {expr};");
        }

        // Dispatch uncontrollable first, then controllable in deterministic priority order.
        if (model.UncontrollableEvents.Count > 0)
        {
            if (model.Options.UseLayeredArchitecture)
            {
                sb.AppendLine($"IF {model.ActiveEventVar} <> 0 THEN");
                sb.AppendLine($"    CASE {model.ActiveEventVar} OF");
                foreach (var u in model.UncontrollableEvents)
                {
                    // Plant eligibility re-checked at dispatch (queued events may become ineligible).
                    var plantExpr = StructuredTextGenerator.BuildPlantEligibilityExpression(model, u);
                    if (plantExpr == "TRUE")
                        sb.AppendLine($"        {u.Id}: {u.EventVar} := TRUE; {model.TransitionFiredVar} := TRUE;");
                    else if (plantExpr != "FALSE")
                        sb.AppendLine($"        {u.Id}: IF {plantExpr} THEN {u.EventVar} := TRUE; {model.TransitionFiredVar} := TRUE; END_IF;");
                    else
                        sb.AppendLine($"        {u.Id}: ; (* {u.RawName}: never enabled by all participating plants *)");
                }
                sb.AppendLine("    END_CASE;");
                sb.AppendLine("END_IF;");
            }
            else
            {
                foreach (var u in model.UncontrollableEvents)
                {
                    var plantExpr = StructuredTextGenerator.BuildPlantEligibilityExpression(model, u);
                    var rhs = plantExpr switch
                    {
                        "TRUE" => u.EdgeVar!,
                        "FALSE" => "FALSE",
                        _ => $"{u.EdgeVar} AND {plantExpr}"
                    };
                    sb.AppendLine($"{u.EventVar} := {rhs};");
                }
            }
        }

        if (model.ControllableEvents.Count > 0)
        {
            var eligible = new List<(DesEventModel Ev, string Cond)>();
            foreach (var c in model.ControllableEvents)
            {
                var pExpr = StructuredTextGenerator.BuildPlantEligibilityExpression(model, c);
                if (pExpr == "FALSE") continue;
                var cond = pExpr == "TRUE" ? $"NOT {c.DisableVar}" : $"(NOT {c.DisableVar}) AND {pExpr}";
                eligible.Add((c, cond));
            }

            if (eligible.Count > 0)
            {
                var guardWrap = model.Options.UseLayeredArchitecture && model.Options.EnableAntiAvalanche;
                var ind = guardWrap ? "    " : string.Empty;
                if (guardWrap) sb.AppendLine($"IF NOT {model.TransitionFiredVar} THEN");
                for (var i = 0; i < eligible.Count; i++)
                {
                    var (c, cond) = eligible[i];
                    sb.AppendLine($"{ind}{(i == 0 ? "IF" : "ELSIF")} {cond} THEN");
                    if (model.Options.UseLayeredArchitecture)
                    {
                        sb.AppendLine($"{ind}    {model.ActiveEventVar} := {c.Id};");
                        sb.AppendLine($"{ind}    {model.TransitionFiredVar} := TRUE;");
                    }
                    sb.AppendLine($"{ind}    {c.EventVar} := TRUE;");
                    sb.AppendLine($"{ind}    {c.SignalVar} := TRUE;");
                }
                sb.AppendLine($"{ind}END_IF;");
                if (guardWrap) sb.AppendLine("END_IF;");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildStateActionSt(DesAutomatonModel auto, DesStateModel activeState)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{auto.StateIntVar} := {activeState.Index};");
        foreach (var s in auto.States)
            sb.AppendLine($"{s.BoolVar} := {(s.Index == activeState.Index ? "TRUE" : "FALSE")};");
        return sb.ToString().TrimEnd();
    }

    private sealed class SfcBuilder
    {
        private readonly bool _includeComments;
        private readonly List<XElement> _elements = [];
        private ulong _nextId = 1;

        public SfcBuilder(bool includeComments)
        {
            _includeComments = includeComments;
        }

        public void AddComment(string text, int x, int y)
        {
            if (!_includeComments) return;
            _elements.Add(new XElement(Tc6 + "comment",
                new XAttribute("localId", NextId()),
                new XAttribute("height", "20"),
                new XAttribute("width", "320"),
                Pos(x, y),
                new XElement(Tc6 + "content",
                    new XElement(Xhtml + "xhtml", text))));
        }

        public ulong AddStep(string name, bool initialStep, int x, int y, ulong[]? incomingRefIds)
        {
            var id = NextId();
            var step = new XElement(Tc6 + "step",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "30"),
                new XAttribute("width", "100"),
                new XAttribute("name", name),
                new XAttribute("initialStep", initialStep ? "true" : "false"),
                Pos(x, y));

            if (incomingRefIds is { Length: > 0 })
            {
                step.Add(new XElement(Tc6 + "connectionPointIn",
                    incomingRefIds.Select(r => new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", r.ToString(CultureInfo.InvariantCulture))))));
            }
            else
            {
                step.Add(new XElement(Tc6 + "connectionPointIn"));
            }

            step.Add(new XElement(Tc6 + "connectionPointOut", new XAttribute("formalParameter", "sfc")));
            step.Add(new XElement(Tc6 + "connectionPointOutAction", new XAttribute("formalParameter", "sfc")));

            _elements.Add(step);
            return id;
        }

        public ulong AddActionBlock(ulong stepLocalId, string qualifier, string stCode, int x, int y)
        {
            var blockId = NextId();
            var actionId = NextId();

            var block = new XElement(Tc6 + "actionBlock",
                new XAttribute("localId", blockId.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "30"),
                new XAttribute("width", "160"),
                Pos(x, y),
                new XElement(Tc6 + "connectionPointIn",
                    new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", stepLocalId.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("formalParameter", "sfc"))),
                new XElement(Tc6 + "action",
                    new XAttribute("localId", actionId.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("qualifier", qualifier),
                    new XElement(Tc6 + "relPosition",
                        new XAttribute("x", "0"),
                        new XAttribute("y", "0")),
                    new XElement(Tc6 + "inline",
                        new XElement(Tc6 + "ST",
                            new XElement(Xhtml + "xhtml", stCode))),
                    new XElement(Tc6 + "connectionPointOut")));

            _elements.Add(block);
            return blockId;
        }

        public ulong AddTransition(string name, string stCondition, int x, int y, ulong incomingRefId, ulong priority)
        {
            var id = NextId();
            var transition = new XElement(Tc6 + "transition",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "4"),
                new XAttribute("width", "24"),
                new XAttribute("priority", priority.ToString(CultureInfo.InvariantCulture)),
                Pos(x, y),
                new XElement(Tc6 + "connectionPointIn",
                    new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", incomingRefId.ToString(CultureInfo.InvariantCulture)))),
                new XElement(Tc6 + "connectionPointOut"),
                new XElement(Tc6 + "condition",
                    new XElement(Tc6 + "inline",
                        new XAttribute("name", name),
                        new XElement(Tc6 + "ST",
                            new XElement(Xhtml + "xhtml", stCondition)))));

            _elements.Add(transition);
            return id;
        }

        public ulong AddJumpStep(string targetStepName, int x, int y, ulong incomingRefId)
        {
            var id = NextId();
            var jump = new XElement(Tc6 + "jumpStep",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "20"),
                new XAttribute("width", "100"),
                new XAttribute("targetName", targetStepName),
                Pos(x, y),
                new XElement(Tc6 + "connectionPointIn",
                    new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", incomingRefId.ToString(CultureInfo.InvariantCulture)))));

            _elements.Add(jump);
            return id;
        }

        public ulong AddSelectionDivergence(int branchCount, int x, int y, ulong incomingRefId)
        {
            var id = NextId();
            var div = new XElement(Tc6 + "selectionDivergence",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "4"),
                new XAttribute("width", (branchCount * 110).ToString(CultureInfo.InvariantCulture)),
                Pos(x, y),
                new XElement(Tc6 + "connectionPointIn",
                    new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", incomingRefId.ToString(CultureInfo.InvariantCulture)))));

            for (var i = 0; i < branchCount; i++)
            {
                div.Add(new XElement(Tc6 + "connectionPointOut",
                    new XAttribute("formalParameter", $"branch_{i}")));
            }

            _elements.Add(div);
            return id;
        }

        public ulong AddSimultaneousDivergence(string name, int branchCount, int x, int y, ulong incomingRefId)
        {
            var id = NextId();
            var div = new XElement(Tc6 + "simultaneousDivergence",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "6"),
                new XAttribute("width", (branchCount * 380).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("name", name),
                Pos(x, y),
                new XElement(Tc6 + "connectionPointIn",
                    new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", incomingRefId.ToString(CultureInfo.InvariantCulture)))));

            for (var i = 0; i < branchCount; i++)
            {
                div.Add(new XElement(Tc6 + "connectionPointOut",
                    new XAttribute("formalParameter", $"lane_{i}")));
            }

            _elements.Add(div);
            return id;
        }

        public ulong AddSimultaneousConvergence(IReadOnlyList<ulong> incomingRefIds, int x, int y)
        {
            var id = NextId();
            var conv = new XElement(Tc6 + "simultaneousConvergence",
                new XAttribute("localId", id.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("height", "6"),
                new XAttribute("width", (Math.Max(1, incomingRefIds.Count) * 380).ToString(CultureInfo.InvariantCulture)),
                Pos(x, y));

            foreach (var refId in incomingRefIds)
            {
                conv.Add(new XElement(Tc6 + "connectionPointIn",
                    new XElement(Tc6 + "connection",
                        new XAttribute("refLocalId", refId.ToString(CultureInfo.InvariantCulture)))));
            }

            conv.Add(new XElement(Tc6 + "connectionPointOut"));
            _elements.Add(conv);
            return id;
        }

        public XElement Build() => new(Tc6 + "SFC", _elements);

        private ulong NextId() => _nextId++;

        private static XElement Pos(int x, int y) =>
            new(Tc6 + "position",
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", y.ToString(CultureInfo.InvariantCulture)));
    }
}
