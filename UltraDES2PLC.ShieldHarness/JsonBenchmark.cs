using System.Text.Json;
using UltraDES;

namespace UltraDES2PLC.ShieldHarness;

/// <summary>
/// Reader for the Tópico 2 interface JSON (schema_version 1.0) exported by the RL side:
/// events (name, controllable), components (plants and specifications), monolithic supervisor,
/// and policies (table and decision tree over the component-state tuple).
/// </summary>
internal sealed class JsonBenchmark
{
    public required string Model { get; init; }
    public required string DisplayName { get; init; }
    public required List<JsonEvent> Events { get; init; }
    public required List<JsonComponent> Components { get; init; }
    public required Dictionary<string, JsonPolicy> Policies { get; init; }
    public required int SupervisorStates { get; init; }
    public required int SupervisorTransitions { get; init; }
    /// <summary>Component state labels in ADS order (index = ADS local state id), from event_map.json.</summary>
    public Dictionary<string, List<string>>? AdsStateOrder { get; private set; }

    public void LoadAdsStateOrder(string eventMapPath)
    {
        if (!File.Exists(eventMapPath)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(eventMapPath));
        var map = new Dictionary<string, List<string>>();
        foreach (var c in doc.RootElement.GetProperty("components").EnumerateArray())
            map[c.GetProperty("name").GetString()!] = c.GetProperty("states").EnumerateArray().Select(x => x.GetString()!).ToList();
        AdsStateOrder = map;
    }

    public static JsonBenchmark Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var version = root.GetProperty("schema_version").GetString();
        if (version != "1.0")
            throw new NotSupportedException($"Unsupported schema_version '{version}' in {path}.");

        var events = new List<JsonEvent>();
        foreach (var e in root.GetProperty("events").EnumerateArray())
            events.Add(new JsonEvent(e.GetProperty("name").GetString()!, e.GetProperty("controllable").GetBoolean()));

        var comps = new List<JsonComponent>();
        foreach (var c in root.GetProperty("components").EnumerateArray())
        {
            var states = c.GetProperty("states").EnumerateArray().Select(s => s.GetString()!).ToList();
            var marked = c.GetProperty("marked").EnumerateArray().Select(s => s.GetString()!).ToHashSet();
            var transitions = c.GetProperty("transitions").EnumerateArray()
                .Select(t => (t[0].GetString()!, t[1].GetString()!, t[2].GetString()!)).ToList();
            comps.Add(new JsonComponent(c.GetProperty("name").GetString()!, c.GetProperty("role").GetString()!,
                states, c.GetProperty("initial").GetString()!, marked, transitions));
        }

        var policies = new Dictionary<string, JsonPolicy>();
        if (root.TryGetProperty("policies", out var pol))
        {
            foreach (var p in pol.EnumerateObject())
            {
                var ctrl = p.Value.GetProperty("controllable_events").EnumerateArray().Select(x => x.GetString()!).ToList();
                var table = new Dictionary<string, string?>();
                foreach (var row in p.Value.GetProperty("table").EnumerateArray())
                {
                    var tuple = string.Join(",", row.GetProperty("tuple").EnumerateArray().Select(x => x.GetInt32()));
                    var action = row.GetProperty("action");
                    string? chosen = action.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => action.GetString(),
                        // "gulosa" lists all enabled controllable events; take the first listed one.
                        JsonValueKind.Array => action.GetArrayLength() == 0 ? null : action[0].GetString(),
                        _ => throw new NotSupportedException("Unexpected action kind.")
                    };
                    table[tuple] = chosen;
                }
                policies[p.Name] = new JsonPolicy(p.Name, ctrl, table);
            }
        }

        var sup = root.GetProperty("supervisor");
        return new JsonBenchmark
        {
            Model = root.GetProperty("model").GetString()!,
            DisplayName = root.TryGetProperty("display_name", out var dn) ? dn.GetString()! : root.GetProperty("model").GetString()!,
            Events = events,
            Components = comps,
            Policies = policies,
            SupervisorStates = sup.GetProperty("n_states").GetInt32(),
            SupervisorTransitions = sup.GetProperty("n_transitions").GetInt32()
        };
    }

    /// <summary>Builds named UltraDES automata (plants, specifications) and the event list.</summary>
    public (DeterministicFiniteAutomaton[] Plants, DeterministicFiniteAutomaton[] Specs, Event[] Events) BuildAutomata()
    {
        var evMap = Events.ToDictionary(e => e.Name,
            e => new Event(e.Name, e.Controllable ? Controllability.Controllable : Controllability.Uncontrollable));
        var plants = new List<DeterministicFiniteAutomaton>();
        var specs = new List<DeterministicFiniteAutomaton>();
        foreach (var c in Components)
        {
            var states = c.States.ToDictionary(s => s, s => new State(s, c.Marked.Contains(s) ? Marking.Marked : Marking.Unmarked));
            var transitions = c.Transitions.Select(t => new Transition(states[t.Item1], evMap[t.Item2], states[t.Item3])).ToArray();
            var automaton = new DeterministicFiniteAutomaton(transitions, states[c.Initial], c.Name);
            (c.Role == "plant" ? plants : specs).Add(automaton);
        }
        return (plants.ToArray(), specs.ToArray(), Events.Select(e => evMap[e.Name]).ToArray());
    }
}

internal sealed record JsonEvent(string Name, bool Controllable);

internal sealed record JsonComponent(string Name, string Role, List<string> States, string Initial, HashSet<string> Marked,
    List<(string, string, string)> Transitions);

/// <summary>Policy table keyed by the comma-joined component tuple (JSON local state indices).</summary>
internal sealed record JsonPolicy(string Name, List<string> ControllableEvents, Dictionary<string, string?> Table);
