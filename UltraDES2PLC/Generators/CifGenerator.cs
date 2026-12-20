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

        // Plant automata.
        foreach (var plant in model.Plants)
        {
            var autoName = ReserveCifName(plant.RawName, $"Plant_{plant.Index:00}", usedGlobal);
            AppendAutomaton(sb, "plant", autoName, plant, eventCifNames, comments);
            sb.AppendLine();
        }

        // Supervisor automata.
        foreach (var sup in model.Supervisors)
        {
            var autoName = ReserveCifName(sup.RawName, $"Sup_{sup.Index:00}", usedGlobal);
            AppendAutomaton(sb, "supervisor", autoName, sup, eventCifNames, comments);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void AppendAutomaton(
        StringBuilder sb,
        string kind,
        string automatonName,
        DesAutomatonModel auto,
        Dictionary<int, string> eventCifNames,
        bool comments)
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
                    if (tr.IsSelfLoop)
                        sb.AppendLine($"    edge {evName};");
                    else
                        sb.AppendLine($"    edge {evName} goto {locNames[tr.Destination.Index]};");
                }
            }
        }

        sb.AppendLine("end");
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
