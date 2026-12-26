using System.Text;
using System.Xml.Linq;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates IEC 61131-3 Structured Text (ST) as standalone <c>.st</c> source,
/// Portable PLCopen XML TC6 2.01, and CODESYS V3.5 SP21 Patch 5 XML.
/// Applies the 6-layer SCT-to-PLC architecture (Fabian &amp; Hellgren 1998, Queiroz &amp; Cury 2002,
/// Malik/Åkesson Supremica ST).
/// </summary>
internal static class StructuredTextGenerator
{
    private static readonly XNamespace Tc6 = PlcOpenXmlBuilder.Tc6;
    private static readonly XNamespace Xhtml = PlcOpenXmlBuilder.Xhtml;

    public static string GenerateStandalone(DesControlModel model)
    {
        var sb = new StringBuilder();
        var vars = CollectVariables(model);

        if (model.Options.IncludeComments)
        {
            sb.AppendLine($"(* UltraDES2PLC — Supervisory Control Theory Structured Text *)");
            sb.AppendLine($"(* Architecture: {(model.Options.UseLayeredArchitecture ? "6-Layer SCT" : "Compact Direct")}, EdgeMode: {model.EffectiveEdgeMode}, EventQueue: {(model.Options.EnableEventQueue ? $"FIFO({model.Options.EventQueueCapacity})" : "Disabled")}, AntiAvalanche: {model.Options.EnableAntiAvalanche} *)");
        }

        sb.AppendLine($"PROGRAM {model.PouName}");
        sb.AppendLine("VAR");
        foreach (var v in vars)
        {
            sb.AppendLine($"    {FormatStVarDecl(v)}");
        }
        sb.AppendLine("END_VAR");
        sb.AppendLine();
        sb.Append(GenerateBodyStatements(model));
        sb.AppendLine("END_PROGRAM");
        return sb.ToString();
    }

    public static string GenerateXml(DesControlModel model, XmlProfile profile, XmlExportOptions? options)
    {
        var vars = CollectVariables(model);
        var bodyCode = GenerateBodyStatements(model);

        var stElement = new XElement(Tc6 + "ST",
            new XElement(Xhtml + "xhtml", bodyCode));

        var doc = PlcOpenXmlBuilder.BuildProject(profile, model.ProjectName, model.PouName, vars, stElement, options);
        return PlcOpenXmlBuilder.SerializeToUtf8String(doc);
    }

    internal static List<PlcVarDecl> CollectVariables(DesControlModel model)
    {
        var vars = new List<PlcVarDecl>
        {
            PlcVarDecl.Bool(model.StartVar)
        };

        if (model.Options.UseLayeredArchitecture)
        {
            vars.Add(PlcVarDecl.Bool(model.TransitionFiredVar));
            vars.Add(PlcVarDecl.Int(model.ActiveEventVar, 0));

            if (model.Options.EnableEventQueue && model.UncontrollableEvents.Count > 0)
            {
                vars.Add(PlcVarDecl.IntArray(model.EventQueueVar, model.Options.EventQueueCapacity));
                vars.Add(PlcVarDecl.Int(model.EventHeadVar, 0));
                vars.Add(PlcVarDecl.Int(model.EventTailVar, 0));
                vars.Add(PlcVarDecl.Int(model.EventCountVar, 0));
                vars.Add(PlcVarDecl.Bool(model.QueueOverflowVar));
            }
        }

        // Edge detector FB instances & conditioned edge booleans.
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
        }

        foreach (var c in model.ControllableEvents)
        {
            vars.Add(PlcVarDecl.Bool(c.EventVar));
            vars.Add(PlcVarDecl.Bool(c.SignalVar));
            if (c.DisableVar is not null)
                vars.Add(PlcVarDecl.Bool(c.DisableVar));
        }

        // Supervisor INT state variables (for CASE) + BOOL state flags (initial state = TRUE).
        foreach (var sup in model.Supervisors)
        {
            vars.Add(PlcVarDecl.Int(sup.StateIntVar, 0));
            foreach (var state in sup.States)
                vars.Add(PlcVarDecl.Bool(state.BoolVar, initialTrue: state.IsInitial));
        }

        // Plant INT state variables (for CASE) + BOOL state flags (initial state = TRUE).
        foreach (var plant in model.Plants)
        {
            vars.Add(PlcVarDecl.Int(plant.StateIntVar, 0));
            foreach (var state in plant.States)
                vars.Add(PlcVarDecl.Bool(state.BoolVar, initialTrue: state.IsInitial));
        }

        if (model.DirectBdd is { } bdd)
            DirectBddCodeEmitter.AddTableVariables(bdd, vars);

        return vars;
    }

    internal static string FormatStVarDecl(PlcVarDecl v) => v.Kind switch
    {
        PlcVarTypeKind.Bool when v.InitialValue is not null => $"{v.Name} : BOOL := {v.InitialValue};",
        PlcVarTypeKind.Bool => $"{v.Name} : BOOL;",
        PlcVarTypeKind.Int when v.InitialValue is not null => $"{v.Name} : INT := {v.InitialValue};",
        PlcVarTypeKind.Int => $"{v.Name} : INT;",
        PlcVarTypeKind.DInt when v.InitialValue is not null => $"{v.Name} : DINT := {v.InitialValue};",
        PlcVarTypeKind.DInt => $"{v.Name} : DINT;",
        PlcVarTypeKind.IntArray => $"{v.Name} : ARRAY[0..{v.ArrayUpperBound}] OF INT;",
        PlcVarTypeKind.BoolArray => $"{v.Name} : ARRAY[0..{v.ArrayUpperBound}] OF BOOL;",
        PlcVarTypeKind.Byte => $"{v.Name} : BYTE;",
        PlcVarTypeKind.ByteArray => $"{v.Name} : ARRAY[0..{v.ArrayUpperBound}] OF BYTE;",
        PlcVarTypeKind.Derived => $"{v.Name} : {v.DerivedTypeName};",
        _ => $"{v.Name} : BOOL;"
    };

    private static string GenerateBodyStatements(DesControlModel model) =>
        model.Options.UseLayeredArchitecture
            ? GenerateLayeredBody(model)
            : GenerateCompactBody(model);

    private static string GenerateLayeredBody(DesControlModel model)
    {
        var sb = new StringBuilder();
        var comments = model.Options.IncludeComments;
        var cap = model.Options.EventQueueCapacity;

        // Layer 0: Initialization / Reset
        if (comments)
            sb.AppendLine("(* Layer 0: Initialization / Reset *)");
        sb.AppendLine($"IF {model.StartVar} THEN");
        foreach (var sup in model.Supervisors)
        {
            sb.AppendLine($"    {sup.StateIntVar} := 0;");
            foreach (var s in sup.States)
                sb.AppendLine($"    {s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        foreach (var plant in model.Plants)
        {
            sb.AppendLine($"    {plant.StateIntVar} := 0;");
            foreach (var s in plant.States)
                sb.AppendLine($"    {s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        sb.AppendLine($"    {model.TransitionFiredVar} := FALSE;");
        sb.AppendLine($"    {model.ActiveEventVar} := 0;");
        if (model.Options.EnableEventQueue && model.UncontrollableEvents.Count > 0)
        {
            sb.AppendLine($"    {model.EventHeadVar} := 0;");
            sb.AppendLine($"    {model.EventTailVar} := 0;");
            sb.AppendLine($"    {model.EventCountVar} := 0;");
            sb.AppendLine($"    {model.QueueOverflowVar} := FALSE;");
        }
        foreach (var ev in model.Events)
            sb.AppendLine($"    {ev.EventVar} := FALSE;");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"    {c.SignalVar} := FALSE;");
        sb.AppendLine("ELSE");

        // Layer 1: Input Conditioning & Edge Detection
        if (comments)
            sb.AppendLine("    (* Layer 1: Input Conditioning & Edge Detection *)");
        var edgeMode = model.EffectiveEdgeMode;
        foreach (var u in model.UncontrollableEvents)
        {
            if (edgeMode is EdgeTriggerMode.Rising or EdgeTriggerMode.Falling)
            {
                sb.AppendLine($"    {u.TrigInstance}(CLK := {u.SignalVar});");
                sb.AppendLine($"    {u.EdgeVar} := {u.TrigInstance}.Q;");
            }
            else
            {
                sb.AppendLine($"    {u.EdgeVar} := {u.SignalVar};");
            }
        }
        sb.AppendLine();

        // Reset per-scan transient event pulses
        if (comments)
            sb.AppendLine("    (* Reset per-scan event flags *)");
        sb.AppendLine($"    {model.TransitionFiredVar} := FALSE;");
        sb.AppendLine($"    {model.ActiveEventVar} := 0;");
        foreach (var ev in model.Events)
            sb.AppendLine($"    {ev.EventVar} := FALSE;");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"    {c.SignalVar} := FALSE;");
        sb.AppendLine();

        // Layer 2: Event Queue (FIFO Ring Buffer)
        if (model.UncontrollableEvents.Count > 0)
        {
            if (model.Options.EnableEventQueue)
            {
                if (comments)
                    sb.AppendLine($"    (* Layer 2: Event Queue Enqueue / Dequeue (FIFO capacity = {cap}) *)");
                foreach (var u in model.UncontrollableEvents)
                {
                    sb.AppendLine($"    IF {u.EdgeVar} THEN");
                    sb.AppendLine($"        IF {model.EventCountVar} < {cap} THEN");
                    sb.AppendLine($"            {model.EventQueueVar}[{model.EventTailVar}] := {u.Id}; (* {u.RawName} *)");
                    sb.AppendLine($"            {model.EventTailVar} := ({model.EventTailVar} + 1) MOD {cap};");
                    sb.AppendLine($"            {model.EventCountVar} := {model.EventCountVar} + 1;");
                    sb.AppendLine("        ELSE");
                    sb.AppendLine($"            {model.QueueOverflowVar} := TRUE;");
                    sb.AppendLine("        END_IF;");
                    sb.AppendLine("    END_IF;");
                }
                sb.AppendLine();
                sb.AppendLine($"    IF {model.EventCountVar} > 0 THEN");
                sb.AppendLine($"        {model.ActiveEventVar} := {model.EventQueueVar}[{model.EventHeadVar}];");
                sb.AppendLine($"        {model.EventHeadVar} := ({model.EventHeadVar} + 1) MOD {cap};");
                sb.AppendLine($"        {model.EventCountVar} := {model.EventCountVar} - 1;");
                sb.AppendLine("    END_IF;");
            }
            else
            {
                if (comments)
                    sb.AppendLine("    (* Layer 2: Direct Uncontrollable Event Selection (Queue Disabled) *)");
                var selectable = new List<(DesEventModel Ev, string Condition)>();
                foreach (var u in model.UncontrollableEvents)
                {
                    // Synchronous plant eligibility: every plant having u in its alphabet must enable u.
                    var plantExpr = BuildPlantEligibilityExpression(model, u);
                    if (plantExpr == "FALSE")
                        continue;

                    var cond = plantExpr == "TRUE" ? u.EdgeVar! : $"{u.EdgeVar} AND {plantExpr}";
                    selectable.Add((u, cond));
                }

                for (var i = 0; i < selectable.Count; i++)
                {
                    var (u, cond) = selectable[i];
                    var kw = i == 0 ? "IF" : "ELSIF";
                    sb.AppendLine($"    {kw} {cond} THEN");
                    sb.AppendLine($"        {model.ActiveEventVar} := {u.Id}; (* {u.RawName} *)");
                }
                if (selectable.Count > 0)
                    sb.AppendLine("    END_IF;");
            }
            sb.AppendLine();
        }

        // Layer 3: Modular Supervisor Disablement
        if (comments)
            sb.AppendLine("    (* Layer 3: Modular Supervisor Disablement *)");
        AppendDisablementAssignments(sb, model, "    ");
        sb.AppendLine();

        // Layer 4: Event Arbitration (Uncontrollable First, Then Deterministic Controllable Priority)
        if (comments)
            sb.AppendLine("    (* Layer 4: Event Arbitration — Uncontrollable First, Then Deterministic Controllable Priority *)");
        if (model.UncontrollableEvents.Count > 0)
        {
            sb.AppendLine($"    IF {model.ActiveEventVar} <> 0 THEN");
            sb.AppendLine($"        CASE {model.ActiveEventVar} OF");
            foreach (var u in model.UncontrollableEvents)
            {
                // Re-check plant eligibility at dispatch: a queued event may have been enqueued while
                // eligible and be dequeued after the participating plants moved.
                var plantExpr = BuildPlantEligibilityExpression(model, u);
                sb.AppendLine($"            {u.Id}: (* {u.RawName} *)");
                if (plantExpr == "TRUE")
                {
                    sb.AppendLine($"                {u.EventVar} := TRUE;");
                    sb.AppendLine($"                {model.TransitionFiredVar} := TRUE;");
                }
                else if (plantExpr != "FALSE")
                {
                    sb.AppendLine($"                IF {plantExpr} THEN");
                    sb.AppendLine($"                    {u.EventVar} := TRUE;");
                    sb.AppendLine($"                    {model.TransitionFiredVar} := TRUE;");
                    sb.AppendLine($"                END_IF;");
                }
                else
                {
                    var note = comments ? $" (* {u.RawName} is never enabled by all participating plants *)" : string.Empty;
                    sb.AppendLine($"                ;{note}");
                }
            }
            sb.AppendLine("        END_CASE;");
            sb.AppendLine("    END_IF;");
            sb.AppendLine();
        }

        if (model.ControllableEvents.Count > 0)
        {
            if (model.Options.EnableAntiAvalanche)
            {
                sb.AppendLine($"    IF NOT {model.TransitionFiredVar} THEN");
                AppendControllablePriorityChain(sb, model, "        ");
                sb.AppendLine("    END_IF;");
            }
            else
            {
                AppendControllablePriorityChain(sb, model, "    ");
            }
            sb.AppendLine();
        }

        // Layer 5a: Supervisor CASE State Machines
        if (model.Supervisors.Count > 0)
        {
            if (comments)
                sb.AppendLine("    (* Layer 5a: Supervisor CASE State Machines *)");
            foreach (var sup in model.Supervisors)
            {
                AppendAutomatonCase(sb, sup, "    ", comments);
            }
            sb.AppendLine();

            if (model.DirectBdd is null)
            {
                if (comments)
                    sb.AppendLine("    (* Refresh modular disablement for post-transition supervisor state *)");
                AppendDisablementAssignments(sb, model, "    ");
            }
            sb.AppendLine();
        }

        // Layer 5b: Plant CASE State Machines (Anti-Avalanche Guaranteed)
        if (model.Plants.Count > 0)
        {
            if (comments)
                sb.AppendLine("    (* Layer 5b: Plant CASE State Machines *)");
            foreach (var plant in model.Plants)
            {
                AppendAutomatonCase(sb, plant, "    ", comments);
            }
            sb.AppendLine();
        }

        // Direct BDD: the disablement predicates depend on the component states after this scan's transition,
        // so refresh them once every tracked automaton (specifications in 5a and plants in 5b) has moved.
        if (model.DirectBdd is not null)
        {
            if (comments)
                sb.AppendLine("    (* Refresh direct BDD disablement for the post-transition component states *)");
            AppendDisablementAssignments(sb, model, "    ");
            sb.AppendLine();
        }

        // Layer 6: Output Actuation
        if (comments)
            sb.AppendLine("    (* Layer 6: Output Actuation *)");
        foreach (var c in model.ControllableEvents)
        {
            sb.AppendLine($"    {c.SignalVar} := {c.EventVar};");
        }

        sb.AppendLine("END_IF;");
        return sb.ToString();
    }

    private static string GenerateCompactBody(DesControlModel model)
    {
        var sb = new StringBuilder();
        var comments = model.Options.IncludeComments;

        if (comments) sb.AppendLine("(* Initialization *)");
        sb.AppendLine($"IF {model.StartVar} THEN");
        foreach (var sup in model.Supervisors)
        {
            sb.AppendLine($"    {sup.StateIntVar} := 0;");
            foreach (var s in sup.States)
                sb.AppendLine($"    {s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        foreach (var plant in model.Plants)
        {
            sb.AppendLine($"    {plant.StateIntVar} := 0;");
            foreach (var s in plant.States)
                sb.AppendLine($"    {s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        sb.AppendLine("END_IF;");
        sb.AppendLine();

        // Edge detection if enabled.
        var edgeMode = model.EffectiveEdgeMode;
        if (model.UncontrollableEvents.Count > 0)
        {
            if (comments) sb.AppendLine("(* Input Edge Detection *)");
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
            sb.AppendLine();
        }

        if (comments) sb.AppendLine("(* Supervisor transitions *)");
        foreach (var sup in model.Supervisors)
            AppendAutomatonCase(sb, sup, string.Empty, comments);
        sb.AppendLine();

        if (comments) sb.AppendLine("(* Non-retentive event outputs *)");
        foreach (var ev in model.Events)
            sb.AppendLine($"{ev.EventVar} := FALSE;");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"{c.SignalVar} := FALSE;");
        sb.AppendLine();

        if (comments) sb.AppendLine("(* Modular event disablement *)");
        AppendDisablementAssignments(sb, model, string.Empty);
        sb.AppendLine();

        // Decide which events fire BEFORE any plant changes state, so that the eligibility of shared
        // events is evaluated on the state snapshot at the beginning of the plant-transition phase.
        if (comments) sb.AppendLine("(* Plant event decisions (evaluated on the current state snapshot) *)");
        foreach (var plant in model.Plants)
        {
            var transitions = plant.StateChangeTransitions;
            if (transitions.Count == 0) continue;

            for (var j = 0; j < transitions.Count; j++)
            {
                var tr = transitions[j];
                var req = tr.Trigger.IsControllable
                    ? $"NOT {tr.Trigger.DisableVar}"
                    : tr.Trigger.EdgeVar!;
                // Shared events (controllable or uncontrollable) require every participating plant to enable them.
                var otherPlantsExpr = BuildOtherPlantsEligibilityExpression(model, plant, tr.Trigger);
                if (otherPlantsExpr == "FALSE")
                    req = "FALSE";
                else if (otherPlantsExpr != "TRUE")
                    req = $"{req} AND {otherPlantsExpr}";
                var kw = (j == 0 || !model.Options.EnableAntiAvalanche) ? "IF" : "ELSIF";
                if (j > 0 && !model.Options.EnableAntiAvalanche)
                    sb.AppendLine("END_IF;");
                sb.AppendLine($"{kw} {tr.Origin.BoolVar} AND {req} THEN");
                if (tr.Trigger.IsControllable)
                    sb.AppendLine($"    {tr.Trigger.SignalVar} := TRUE;");
                sb.AppendLine($"    {tr.Trigger.EventVar} := TRUE;");
            }
            sb.AppendLine("END_IF;");
        }
        sb.AppendLine();

        if (comments) sb.AppendLine("(* Plant transitions *)");
        foreach (var plant in model.Plants)
        {
            var transitions = plant.StateChangeTransitions;
            if (transitions.Count == 0) continue;

            for (var j = 0; j < transitions.Count; j++)
            {
                var tr = transitions[j];
                var kw = (j == 0 || !model.Options.EnableAntiAvalanche) ? "IF" : "ELSIF";
                if (j > 0 && !model.Options.EnableAntiAvalanche)
                    sb.AppendLine("END_IF;");
                sb.AppendLine($"{kw} {tr.Origin.BoolVar} AND {tr.Trigger.EventVar} THEN");
                sb.AppendLine($"    {plant.StateIntVar} := {tr.Destination.Index};");
                sb.AppendLine($"    {tr.Destination.BoolVar} := TRUE;");
                sb.AppendLine($"    {tr.Origin.BoolVar} := FALSE;");
            }
            sb.AppendLine("END_IF;");
        }

        return sb.ToString();
    }

    internal static void AppendDisablementAssignments(StringBuilder sb, DesControlModel model, string indent,
        bool? comments = null, bool includeTableInit = true)
    {
        if (model.DirectBdd is not null)
        {
            sb.Append(DirectBddCodeEmitter.BuildStEvaluation(model, indent, comments ?? model.Options.IncludeComments, includeTableInit));
            return;
        }

        foreach (var c in model.ControllableEvents)
        {
            var disabling = model.DisablementStates[c];
            var expr = disabling.Count == 0
                ? "FALSE"
                : string.Join(" OR ", disabling.Select(s => s.BoolVar));
            sb.AppendLine($"{indent}{c.DisableVar} := {expr};");
        }
    }

    private static void AppendControllablePriorityChain(StringBuilder sb, DesControlModel model, string indent)
    {
        var eligibleEntries = new List<(DesEventModel Ev, string Condition)>();
        foreach (var c in model.ControllableEvents)
        {
            var plantExpr = BuildPlantEligibilityExpression(model, c);
            if (plantExpr == "FALSE")
                continue;

            var cond = plantExpr == "TRUE"
                ? $"NOT {c.DisableVar}"
                : $"(NOT {c.DisableVar}) AND {plantExpr}";
            eligibleEntries.Add((c, cond));
        }

        if (eligibleEntries.Count == 0)
            return;

        if (model.Options.EnableAntiAvalanche)
        {
            for (var i = 0; i < eligibleEntries.Count; i++)
            {
                var (c, cond) = eligibleEntries[i];
                var kw = i == 0 ? "IF" : "ELSIF";
                sb.AppendLine($"{indent}{kw} {cond} THEN");
                sb.AppendLine($"{indent}    {model.ActiveEventVar} := {c.Id};");
                sb.AppendLine($"{indent}    {c.EventVar} := TRUE;");
                sb.AppendLine($"{indent}    {model.TransitionFiredVar} := TRUE;");
            }
            sb.AppendLine($"{indent}END_IF;");
        }
        else
        {
            foreach (var (c, cond) in eligibleEntries)
            {
                sb.AppendLine($"{indent}IF {cond} THEN");
                sb.AppendLine($"{indent}    {model.ActiveEventVar} := {c.Id};");
                sb.AppendLine($"{indent}    {c.EventVar} := TRUE;");
                sb.AppendLine($"{indent}END_IF;");
            }
        }
    }

    /// <summary>
    /// Eligibility conjunction over all plants that contain <paramref name="ev"/> in their alphabet,
    /// excluding <paramref name="currentPlant"/> (whose enabling state is already tested by the caller's
    /// origin-state contact). Returns "TRUE" when no other plant participates and "FALSE" when another
    /// participating plant can never enable the event.
    /// </summary>
    internal static string BuildOtherPlantsEligibilityExpression(DesControlModel model, DesAutomatonModel currentPlant, DesEventModel ev)
    {
        var parts = new List<string>();
        foreach (var req in model.PlantEligibilities[ev])
        {
            if (ReferenceEquals(req.Plant, currentPlant))
                continue;
            if (req.EnablingStates.Count == 0)
                return "FALSE";
            parts.Add(req.EnablingStates.Count == 1
                ? req.EnablingStates[0].BoolVar
                : "(" + string.Join(" OR ", req.EnablingStates.Select(s => s.BoolVar)) + ")");
        }

        return parts.Count switch
        {
            0 => "TRUE",
            1 => parts[0],
            _ => "(" + string.Join(" AND ", parts) + ")"
        };
    }

    internal static string BuildPlantEligibilityExpression(DesControlModel model, DesEventModel ev)
    {
        var reqs = model.PlantEligibilities[ev];
        if (reqs.Count == 0)
            return "TRUE";

        var parts = new List<string>(reqs.Count);
        foreach (var req in reqs)
        {
            if (req.EnablingStates.Count == 0)
                return "FALSE";

            if (req.EnablingStates.Count == 1)
                parts.Add(req.EnablingStates[0].BoolVar);
            else
                parts.Add("(" + string.Join(" OR ", req.EnablingStates.Select(s => s.BoolVar)) + ")");
        }

        return parts.Count == 1 ? parts[0] : "(" + string.Join(" AND ", parts) + ")";
    }

    internal static void AppendAutomatonCase(StringBuilder sb, DesAutomatonModel automaton, string indent, bool comments)
    {
        var byOrigin = automaton.StateChangeTransitions
            .GroupBy(t => t.Origin)
            .OrderBy(g => g.Key.Index)
            .ToArray();

        if (byOrigin.Length == 0)
            return;

        if (comments)
            sb.AppendLine($"{indent}(* {(automaton.IsSupervisor ? "Supervisor" : "Plant")}: {automaton.RawName} *)");

        sb.AppendLine($"{indent}CASE {automaton.StateIntVar} OF");
        foreach (var originGroup in byOrigin)
        {
            var origin = originGroup.Key;
            var commentSuffix = comments ? $" (* {origin.RawName} *)" : string.Empty;
            sb.AppendLine($"{indent}    {origin.Index}:{commentSuffix}");

            var byDest = originGroup
                .GroupBy(t => t.Destination)
                .OrderBy(g => g.Key.Index)
                .ToArray();

            for (var i = 0; i < byDest.Length; i++)
            {
                var destGroup = byDest[i];
                var dest = destGroup.Key;
                var trigExpr = string.Join(" OR ", destGroup.Select(t => t.Trigger.EventVar).Distinct());
                var kw = i == 0 ? "IF" : "ELSIF";
                sb.AppendLine($"{indent}        {kw} {trigExpr} THEN");
                sb.AppendLine($"{indent}            {automaton.StateIntVar} := {dest.Index};");
                sb.AppendLine($"{indent}            {origin.BoolVar} := FALSE;");
                sb.AppendLine($"{indent}            {dest.BoolVar} := TRUE;");
            }
            sb.AppendLine($"{indent}        END_IF;");
        }
        sb.AppendLine($"{indent}END_CASE;");
    }
}
