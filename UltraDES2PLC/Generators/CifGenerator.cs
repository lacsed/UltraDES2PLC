using System.Text;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates valid Eclipse ESCET / CIF 3.x specifications from UltraDES plants, supervisors, and events.
/// </summary>
internal static class CifGenerator
{
    public static string Generate(DesControlModel model)
    {
        var sb = new StringBuilder();
        var comments = model.Options.IncludeComments;

        if (comments)
        {
            sb.AppendLine("// UltraDES2PLC — Eclipse ESCET / CIF 3.x Specification");
            sb.AppendLine($"// Project: {model.ProjectName} | POU: {model.PouName}");
            sb.AppendLine();
        }

        // Assign unique, keyword-escaped CIF identifiers for all events.
        var usedGlobal = new HashSet<string>(StringComparer.Ordinal);
        var eventCifNames = new Dictionary<int, string>(model.Events.Count);
        foreach (var ev in model.Events)
        {
            var cifId = ReserveCifName(ev.RawName, $"ev_{ev.Id}", usedGlobal);
            eventCifNames[ev.Id] = cifId;
        }

        if (model.ControllableEvents.Count > 0)
        {
            var names = string.Join(", ", model.ControllableEvents.Select(e => eventCifNames[e.Id]));
            sb.AppendLine($"controllable {names};");
        }

        if (model.UncontrollableEvents.Count > 0)
        {
            var names = string.Join(", ", model.UncontrollableEvents.Select(e => eventCifNames[e.Id]));
            sb.AppendLine($"uncontrollable {names};");
        }

        if (model.Events.Count > 0)
            sb.AppendLine();

        var directGuards = new Dictionary<int, string>();
        if (model.DirectBdd is not null)
        {
            foreach (var c in model.ControllableEvents)
                directGuards[c.Id] = $"not {c.DisableVar}";
        }
        var pendingDag = new StringBuilder();
        var cifAutoNames = new Dictionary<DesAutomatonModel, string>();
        var cifLocNames = new Dictionary<DesAutomatonModel, Dictionary<int, string>>();

        // Plant automata.
        foreach (var plant in model.Plants)
        {
            var autoName = ReserveCifName(plant.RawName, $"Plant_{plant.Index:00}", usedGlobal);
            cifAutoNames[plant] = autoName;
            cifLocNames[plant] = AppendAutomaton(sb, "plant", autoName, plant, eventCifNames, comments, directGuards);
            sb.AppendLine();
        }

        // Supervisor automata.
        foreach (var sup in model.Supervisors)
        {
            var autoName = ReserveCifName(sup.RawName, $"Sup_{sup.Index:00}", usedGlobal);
            cifAutoNames[sup] = autoName;
            cifLocNames[sup] = AppendAutomaton(sb, "supervisor", autoName, sup, eventCifNames, comments, directGuards);
            sb.AppendLine();
        }

        if (model.DirectBdd is { } bdd)
        {
            _ = pendingDag;
            if (comments)
                sb.AppendLine($"// Direct BDD disablement: {bdd.Nodes.Count} shared BDD node(s), {bdd.Bits.Count} component state bit(s)");
            string Loc(DesStateModel st, DesAutomatonModel comp) => $"{cifAutoNames[comp]}.{cifLocNames[comp][st.Index]}";
            foreach (var a in DirectBddCodeEmitter.BuildDag(model))
            {
                switch (a.Kind)
                {
                    case DagKind.Bit:
                    {
                        var bit = bdd.Bits.First(x => x.VarName == a.Target);
                        var expr = bit.StatesWithBitSet.Count == 0
                            ? "false"
                            : string.Join(" or ", bit.StatesWithBitSet.Select(st => Loc(st, bit.Component)));
                        sb.AppendLine($"alg bool {a.Target} = {expr};");
                        break;
                    }
                    case DagKind.Node:
                    {
                        var high = a.High ?? (a.HighConst ? "true" : "false");
                        var low = a.Low ?? (a.LowConst ? "true" : "false");
                        sb.AppendLine($"alg bool {a.Target} = ({a.Bit} and {high}) or (not {a.Bit} and {low});");
                        break;
                    }
                }
            }
            foreach (var c in model.ControllableEvents)
            {
                var root = bdd.RootOf(c);
                var expr = root >= 2 ? DirectBddCodeEmitter.NodeVarName(root) : root == 1 ? "true" : "false";
                sb.AppendLine($"alg bool {c.DisableVar} = {expr};");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static Dictionary<int, string> AppendAutomaton(
        StringBuilder sb,
        string kind,
        string automatonName,
        DesAutomatonModel auto,
        Dictionary<int, string> eventCifNames,
        bool comments,
        Dictionary<int, string> directGuards)
    {
        if (comments)
            sb.AppendLine($"// {kind} {auto.RawName} ({auto.States.Count} states, {auto.AllTransitions.Count} transitions)");

        sb.AppendLine($"{kind} automaton {automatonName}:");

        if (auto.Alphabet.Count > 0)
        {
            var alphabetStr = string.Join(", ", auto.Alphabet.Select(e => eventCifNames[e.Id]));
            sb.AppendLine($"  alphabet {alphabetStr};");
        }

        var usedLocs = new HashSet<string>(StringComparer.Ordinal);
        var locNames = new Dictionary<int, string>(auto.States.Count);
        foreach (var state in auto.States)
        {
            locNames[state.Index] = ReserveCifName(state.RawName, $"q{state.Index}", usedLocs);
        }

        var transitionsByOrigin = auto.AllTransitions
            .GroupBy(t => t.Origin.Index)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var state in auto.States)
        {
            var hasOutgoing = transitionsByOrigin.TryGetValue(state.Index, out var outgoing) && outgoing.Count > 0;
            var hasBody = state.IsInitial || state.IsMarked || hasOutgoing;

            if (!hasBody)
            {
                sb.AppendLine($"  location {locNames[state.Index]};");
                continue;
            }

            sb.AppendLine($"  location {locNames[state.Index]}:");
            if (state.IsInitial)
                sb.AppendLine("    initial;");
            if (state.IsMarked)
                sb.AppendLine("    marked;");

            if (hasOutgoing && outgoing is not null)
            {
                foreach (var tr in outgoing)
                {
                    var evName = eventCifNames[tr.Trigger.Id];
                    var guard = directGuards.TryGetValue(tr.Trigger.Id, out var g) ? $" when {g}" : string.Empty;
                    if (tr.IsSelfLoop)
                        sb.AppendLine($"    edge {evName}{guard};");
                    else
                        sb.AppendLine($"    edge {evName}{guard} goto {locNames[tr.Destination.Index]};");
                }
            }
        }

        sb.AppendLine("end");
        return locNames;
    }

    private static string ReserveCifName(string raw, string fallback, HashSet<string> used)
    {
        var baseName = IdentifierSanitizer.SanitizeCif(raw, fallback);
        var stem = baseName.StartsWith('$') ? baseName[1..] : baseName;
        var candidate = baseName;
        var suffix = 1;
        while (!used.Add(candidate))
        {
            candidate = $"{stem}_{suffix++}";
        }
        return candidate;
    }
}
