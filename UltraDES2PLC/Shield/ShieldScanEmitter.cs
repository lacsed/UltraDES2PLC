using System.Text;
using UltraDES2PLC.Generators;
using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>Emit one scan: sample inputs, decide one DES ID, then commit it to every automaton.</summary>
internal sealed class ShieldScanEmitter(DesControlModel model, ShieldGenerationOptions options,
    ShieldEventInfo[] events, DesAutomatonModel[] automata, string[] observations, ShieldDrainAnalysis? drain = null)
{
    private readonly StringBuilder _st = new();

    internal string Build(EdgeTriggerMode edgeMode, bool queue)
    {
        Comment("Sample sensors even during reset so held inputs do not create new edges");
        foreach (var u in model.UncontrollableEvents)
        {
            if (edgeMode == EdgeTriggerMode.Level)
                _st.AppendLine($"{u.EdgeVar} := {u.SignalVar};");
            else
            {
                _st.AppendLine($"{u.TrigInstance}(CLK := {u.SignalVar});");
                _st.AppendLine($"{u.EdgeVar} := {u.TrigInstance}.Q;");
            }
        }

        _st.AppendLine("active_ev := 0;");
        _st.AppendLine("fired_unc := FALSE;");
        _st.AppendLine("proposal_blocked := FALSE;");
        _st.AppendLine("proposal_deferred := FALSE;");
        _st.AppendLine("fallback_used := FALSE;");
        _st.AppendLine("invalid_proposal := FALSE;");
        _st.AppendLine("multiple_proposals := FALSE;");
        _st.AppendLine("queue_overflow := FALSE;");
        _st.AppendLine("IF RESET THEN");
        _st.AppendLine("    intervention_count := 0;");
        if (RoundRobin)
            _st.AppendLine("    fb_cursor := 1;");
        if (Aging)
        {
            _st.AppendLine("    fb_clock := 0;");
            foreach (var e in FallbackOrder())
                _st.AppendLine($"    {e.LastReleasedVariable} := 0;");
        }
        if (drain is not null)
        {
            _st.AppendLine("    dr_prazo := 0;");
            _st.AppendLine("    dr_mode := FALSE;");
        }
        if (queue)
        {
            _st.AppendLine("    ev_head := 0;");
            _st.AppendLine("    ev_tail := 0;");
            _st.AppendLine("    ev_count := 0;");
        }
        foreach (var a in automata)
        {
            _st.AppendLine($"    {a.StateIntVar} := {a.InitialState.Index};");
            foreach (var s in a.States)
                _st.AppendLine($"    {s.BoolVar} := {(s.IsInitial ? "TRUE" : "FALSE")};");
        }
        if (model.UncontrollableEvents.Count > 0)
        {
            _st.AppendLine("ELSE");
            DispatchSensors(queue);
        }
        _st.AppendLine("END_IF;");

        Comment("Initial mask on reset; otherwise the decision uses the beginning-of-scan state");
        Mask("", initializeTables: true);
        _st.AppendLine("IF NOT RESET THEN");
        var priority = FallbackOrder();
        Decode(priority);
        if (drain is not null)
        {
            Comment("Deadline drain: decide the mode on the beginning-of-scan state, before the event");
            MarkedTest("    ");
            _st.AppendLine($"    dr_mode := (dr_prazo >= {options.DrainDeadlineScans}) AND NOT dr_marked;");
        }
        Arbitrate(priority);
        _st.AppendLine("END_IF;");

        // Derive every pulse from the same ID. Zero clears all pulses, including on reset.
        Comment("Commit one event to all components and publish the next policy observation");
        foreach (var e in events)
        {
            _st.AppendLine($"{e.VariableName} := (active_ev = {e.Id});");
            if (e.IsControllable) _st.AppendLine($"{e.OutputVariable} := {e.VariableName};");
        }
        if (automata.Any(a => a.StateChangeTransitions.Count > 0))
        {
            _st.AppendLine("IF active_ev <> 0 THEN");
            foreach (var a in automata)
                StructuredTextGenerator.AppendAutomatonCase(_st, a, "    ", options.IncludeComments);
            Mask("    ", initializeTables: false);
            _st.AppendLine("END_IF;");
        }
        if (Aging)
        {
            var order = FallbackOrder();
            if (order.Length > 0)
            {
                _st.AppendLine($"IF {string.Join(" OR ", order.Select(e => $"active_ev = {e.Id}"))} THEN");
                _st.AppendLine("    fb_clock := fb_clock + 1;");
                for (var i = 0; i < order.Length; i++)
                {
                    _st.AppendLine($"    {(i == 0 ? "IF" : "ELSIF")} active_ev = {order[i].Id} THEN");
                    _st.AppendLine($"        {order[i].LastReleasedVariable} := fb_clock;");
                }
                _st.AppendLine("    END_IF;");
                _st.AppendLine("END_IF;");
            }
        }
        if (RoundRobin)
        {
            // The next fallback search starts after the last controllable event released by the shield.
            var order = FallbackOrder();
            for (var i = 0; i < order.Length; i++)
            {
                _st.AppendLine($"{(i == 0 ? "IF" : "ELSIF")} active_ev = {order[i].Id} THEN");
                _st.AppendLine($"    fb_cursor := {((i + 1) % order.Length) + 1};");
            }
            if (order.Length > 0)
                _st.AppendLine("END_IF;");
        }
        if (drain is not null)
        {
            Comment("Deadline drain: count completed scans outside the marked set, saturated at K");
            _st.AppendLine("IF NOT RESET THEN");
            MarkedTest("    ");
            _st.AppendLine("    IF dr_marked THEN");
            _st.AppendLine("        dr_prazo := 0;");
            _st.AppendLine($"    ELSIF dr_prazo < {options.DrainDeadlineScans} THEN");
            _st.AppendLine("        dr_prazo := dr_prazo + 1;");
            _st.AppendLine("    END_IF;");
            _st.AppendLine("END_IF;");
        }
        for (var i = 0; i < automata.Length; i++)
            _st.AppendLine($"{observations[i]} := {automata[i].StateIntVar};");
        return _st.ToString();
    }

    private bool RoundRobin => options.InterventionMode == ShieldInterventionMode.Fallback &&
        options.FallbackSelection == ShieldFallbackSelection.RoundRobin;

    private bool Aging => options.InterventionMode == ShieldInterventionMode.Fallback &&
        options.FallbackSelection == ShieldFallbackSelection.LeastRecentlyReleased;

    private void Comment(string text)
    {
        if (options.IncludeComments) _st.AppendLine($"(* {text} *)");
    }

    private void DispatchSensors(bool queue)
    {
        if (queue)
        {
            var capacity = options.EventQueueCapacity;
            foreach (var u in model.UncontrollableEvents)
            {
                _st.AppendLine($"    IF {u.EdgeVar} THEN");
                _st.AppendLine($"        IF ev_count < {capacity} THEN");
                _st.AppendLine($"            ev_queue[ev_tail] := {u.Id};");
                _st.AppendLine($"            ev_tail := (ev_tail + 1) MOD {capacity};");
                _st.AppendLine("            ev_count := ev_count + 1;");
                _st.AppendLine("        ELSE");
                _st.AppendLine("            queue_overflow := TRUE;");
                _st.AppendLine("        END_IF;");
                _st.AppendLine("    END_IF;");
            }
            _st.AppendLine("    queued_ev := 0;");
            _st.AppendLine("    IF ev_count > 0 THEN");
            _st.AppendLine("        queued_ev := ev_queue[ev_head];");
            _st.AppendLine($"        ev_head := (ev_head + 1) MOD {capacity};");
            _st.AppendLine("        ev_count := ev_count - 1;");
            _st.AppendLine("    END_IF;");
        }

        // A stale FIFO entry is consumed but does not preempt the policy or appear in active_ev.
        for (var i = 0; i < model.UncontrollableEvents.Count; i++)
        {
            var u = model.UncontrollableEvents[i];
            var detected = queue ? $"(queued_ev = {u.Id})" : u.EdgeVar;
            var eligible = StructuredTextGenerator.BuildPlantEligibilityExpression(model, u);
            _st.AppendLine($"    {(i == 0 ? "IF" : "ELSIF")} {detected} AND {eligible} THEN");
            _st.AppendLine($"        active_ev := {u.Id};");
        }
        _st.AppendLine("    END_IF;");
        _st.AppendLine("    fired_unc := (active_ev <> 0);");
    }

    private void Mask(string indent, bool initializeTables)
    {
        StructuredTextGenerator.AppendDisablementAssignments(_st, model, indent, options.IncludeComments, initializeTables);
        foreach (var c in model.ControllableEvents)
        {
            var eligible = StructuredTextGenerator.BuildPlantEligibilityExpression(model, c);
            _st.AppendLine($"{indent}{events[c.Id - 1].EnabledVariable} := (NOT {c.DisableVar}) AND {eligible};");
        }
    }

    private ShieldEventInfo[] FallbackOrder()
    {
        var remaining = events.Where(e => e.IsControllable).ToList();
        var ordered = new List<ShieldEventInfo>();
        foreach (var name in options.FallbackPriority ?? [])
        {
            var index = remaining.FindIndex(e => e.Name == name);
            if (index < 0) continue;
            ordered.Add(remaining[index]);
            remaining.RemoveAt(index);
        }
        return [.. ordered, .. remaining];
    }

    private void Decode(ShieldEventInfo[] priority)
    {
        if (options.ProposalEncoding == ShieldProposalEncoding.Index)
        {
            _st.AppendLine("    requested_action := proposal;");
            _st.AppendLine($"    invalid_proposal := (proposal < 0) OR (proposal > {priority.Length});");
            return;
        }
        _st.AppendLine("    requested_action := 0;");
        foreach (var e in priority)
        {
            _st.AppendLine($"    IF {e.ProposalVariable} THEN");
            _st.AppendLine("        IF requested_action = 0 THEN");
            _st.AppendLine($"            requested_action := {e.ActionIndex};");
            _st.AppendLine("        ELSE");
            _st.AppendLine("            multiple_proposals := TRUE;");
            _st.AppendLine("        END_IF;");
            _st.AppendLine("    END_IF;");
        }
    }

    private bool MonolithicExplicit => drain is { SupervisorFlagsSuffice: true };

    private void MarkedTest(string indent)
    {
        string test;
        if (MonolithicExplicit)
        {
            var sup = model.Supervisors[0];
            var marked = sup.States.Where(st => st.IsMarked).Select(st => st.BoolVar).ToList();
            test = marked.Count == 0 ? "FALSE" : string.Join(" OR ", marked);
        }
        else
        {
            var terms = new List<string>();
            foreach (var c in automata)
            {
                var marked = c.States.Where(st => st.IsMarked).Select(st => st.BoolVar).ToList();
                if (marked.Count == c.States.Count) continue;
                terms.Add(marked.Count == 0 ? "FALSE" : marked.Count == 1 ? marked[0] : "(" + string.Join(" OR ", marked) + ")");
            }
            test = terms.Count == 0 ? "TRUE" : string.Join(" AND ", terms);
        }
        _st.AppendLine($"{indent}dr_marked := {test};");
    }

    private void DrainLookup(string indent)
    {
        if (MonolithicExplicit)
        {
            // One-hot supervisor state flags: independent of the 16-bit width of the INT state index.
            var sup = model.Supervisors[0];
            _st.AppendLine($"{indent}dr_action := 0;");
            var groups = new SortedDictionary<int, List<string>>();
            for (var s = 0; s < drain!.Nodes.Count; s++)
            {
                var a = drain.DrainAction[s];
                if (a == 0) continue;
                if (!groups.TryGetValue(a, out var list)) groups[a] = list = [];
                list.Add(sup.States[drain.Nodes[s].Local[0]].BoolVar);
            }
            foreach (var (a, list) in groups)
            {
                // One term per statement keeps the expression tree shallow for large supervisors.
                _st.AppendLine($"{indent}dr_hit := {list[0]};");
                for (var i = 1; i < list.Count; i++)
                    _st.AppendLine($"{indent}dr_hit := dr_hit OR {list[i]};");
                _st.AppendLine($"{indent}IF dr_hit THEN");
                _st.AppendLine($"{indent}    dr_action := {a};");
                _st.AppendLine($"{indent}END_IF;");
            }
            return;
        }
        if (model.DirectBdd is null)
        {
            // Modular explicit supervisors: conjunction of local state flags of every tracked automaton.
            _st.AppendLine($"{indent}dr_action := 0;");
            for (var s = 0; s < drain!.Nodes.Count; s++)
            {
                var a = drain.DrainAction[s];
                if (a == 0) continue;
                var cond = string.Join(" AND ", automata.Select((c, i) => c.States[drain.Nodes[s].Local[i]].BoolVar));
                _st.AppendLine($"{indent}IF {cond} THEN");
                _st.AppendLine($"{indent}    dr_action := {a};");
                _st.AppendLine($"{indent}END_IF;");
            }
            return;
        }
        var diagram = ShieldDrainDiagram.Build(drain!);
        if (diagram.Root < 0)
        {
            _st.AppendLine($"{indent}dr_action := {-diagram.Root - 1};");
            return;
        }
        var offsets = new int[diagram.Nodes.Count];
        var children = new List<int>();
        for (var i = 0; i < diagram.Nodes.Count; i++)
        {
            offsets[i] = children.Count;
            children.AddRange(diagram.Nodes[i].Children);
        }
        for (var i = 0; i < diagram.Nodes.Count; i++)
        {
            _st.AppendLine($"{indent}dr_comp[{i}] := {diagram.Nodes[i].Component}; dr_off[{i}] := {offsets[i]};");
        }
        for (var i = 0; i < children.Count; i++)
            _st.AppendLine($"{indent}dr_child[{i}] := {(children[i] < 0 ? "0 - " + (-children[i]) : children[i].ToString())};");
        _st.AppendLine($"{indent}dr_node := {diagram.Root};");
        _st.AppendLine($"{indent}WHILE dr_node >= 0 DO");
        _st.AppendLine($"{indent}    CASE dr_comp[dr_node] OF");
        for (var i = 0; i < automata.Length; i++)
        {
            _st.AppendLine($"{indent}        {i}: dr_node := dr_child[dr_off[dr_node] + {automata[i].StateIntVar}];");
        }
        _st.AppendLine($"{indent}    END_CASE;");
        _st.AppendLine($"{indent}END_WHILE;");
        _st.AppendLine($"{indent}dr_action := 0 - dr_node - 1;");
    }

    private void Arbitrate(ShieldEventInfo[] priority)
    {
        _st.AppendLine("    IF fired_unc THEN");
        _st.AppendLine("        proposal_deferred := (requested_action <> 0);");
        if (drain is not null)
        {
            _st.AppendLine("    ELSIF dr_mode THEN");
            Comment("        Drain action replaces the proposal and the fallback; 0 means wait for an uncontrollable event");
            DrainLookup("        ");
            var ctrl = events.Where(e => e.IsControllable).OrderBy(e => e.ActionIndex).ToArray();
            for (var i = 0; i < ctrl.Length; i++)
            {
                _st.AppendLine($"        {(i == 0 ? "IF" : "ELSIF")} (dr_action = {ctrl[i].ActionIndex}) AND {ctrl[i].EnabledVariable} THEN");
                _st.AppendLine($"            active_ev := {ctrl[i].Id};");
            }
            if (ctrl.Length > 0) _st.AppendLine("        END_IF;");
        }
        _st.AppendLine("    ELSIF requested_action <> 0 THEN");
        foreach (var e in priority)
        {
            _st.AppendLine($"        IF (requested_action = {e.ActionIndex}) AND {e.EnabledVariable} THEN");
            _st.AppendLine($"            active_ev := {e.Id};");
            _st.AppendLine("        END_IF;");
        }
        _st.AppendLine("        IF active_ev = 0 THEN");
        _st.AppendLine("            proposal_blocked := TRUE;");
        _st.AppendLine("            intervention_count := intervention_count + 1;");
        if (options.InterventionMode == ShieldInterventionMode.Fallback && priority.Length > 0)
        {
            if (Aging)
            {
                // Enabled action with the oldest last release; ties keep fallback order (strict <).
                _st.AppendLine("            fb_chosen := 0;");
                for (var i = 0; i < priority.Length; i++)
                {
                    var e = priority[i];
                    _st.AppendLine($"            IF {e.EnabledVariable} AND ((fb_chosen = 0) OR ({e.LastReleasedVariable} < fb_best)) THEN");
                    _st.AppendLine($"                fb_chosen := {i + 1};");
                    _st.AppendLine($"                fb_best := {e.LastReleasedVariable};");
                    _st.AppendLine("            END_IF;");
                }
                _st.AppendLine("            CASE fb_chosen OF");
                for (var i = 0; i < priority.Length; i++)
                {
                    _st.AppendLine($"                {i + 1}: active_ev := {priority[i].Id};");
                }
                _st.AppendLine("            END_CASE;");
            }
            else if (RoundRobin)
            {
                // Search enabled actions starting at fb_cursor (position in fallback order), wrapping around.
                var n = priority.Length;
                _st.AppendLine("            fb_chosen := 0;");
                _st.AppendLine("            fb_k := 0;");
                _st.AppendLine($"            WHILE (fb_k < {n}) AND (fb_chosen = 0) DO");
                _st.AppendLine($"                fb_pos := ((fb_cursor - 1 + fb_k) MOD {n}) + 1;");
                _st.AppendLine("                CASE fb_pos OF");
                for (var i = 0; i < n; i++)
                {
                    var e = priority[i];
                    _st.AppendLine($"                    {i + 1}:");
                    _st.AppendLine($"                        IF {e.EnabledVariable} THEN");
                    _st.AppendLine($"                            active_ev := {e.Id};");
                    _st.AppendLine("                            fb_chosen := fb_pos;");
                    _st.AppendLine("                        END_IF;");
                }
                _st.AppendLine("                END_CASE;");
                _st.AppendLine("                fb_k := fb_k + 1;");
                _st.AppendLine("            END_WHILE;");
            }
            else
            {
                for (var i = 0; i < priority.Length; i++)
                {
                    var e = priority[i];
                    _st.AppendLine($"            {(i == 0 ? "IF" : "ELSIF")} {e.EnabledVariable} THEN");
                    _st.AppendLine($"                active_ev := {e.Id};");
                }
                _st.AppendLine("            END_IF;");
            }
            _st.AppendLine("            fallback_used := (active_ev <> 0);");
        }
        _st.AppendLine("        END_IF;");
        _st.AppendLine("    END_IF;");
    }
}
