using UltraDES;

namespace UltraDES2PLC.ShieldHarness;

/// <summary>
/// Independent reference semantics (no generated code involved): tracks the current state of every supervisor
/// and every plant, decides enablement with the SCT rules used by the PLC translation, and applies events.
/// Controllable e is enabled iff every supervisor having e in its alphabet has an outgoing e-transition and
/// every plant having e in its alphabet has an outgoing e-transition (AND gating).
/// Uncontrollable u is plant-eligible iff every plant having u has an outgoing u-transition.
/// </summary>
internal sealed class ReferenceSemantics
{
    private sealed class Automaton
    {
        public required string Name;
        public required Dictionary<AbstractState, Dictionary<AbstractEvent, AbstractState>> Delta;
        public required HashSet<AbstractEvent> Alphabet;
        public required AbstractState Initial;
        public AbstractState Current = null!;
    }

    private readonly List<Automaton> _supervisors = [];
    private readonly List<Automaton> _plants = [];
    private readonly Dictionary<string, AbstractEvent> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<AbstractEvent, string> _names = [];

    public ReferenceSemantics(IEnumerable<DeterministicFiniteAutomaton> supervisors, IEnumerable<DeterministicFiniteAutomaton> plants,
        IEnumerable<Event> events)
    {
        foreach (var e in events)
        {
            _byName[Name(e)] = e;
            _names[e] = Name(e);
        }
        foreach (var s in supervisors) _supervisors.Add(Build(s));
        foreach (var p in plants) _plants.Add(Build(p));
        Reset();
    }

    public static string Name(AbstractEvent e) => e is Event ev && !string.IsNullOrEmpty(ev.Alias) ? ev.Alias : e.ToString() ?? "";

    private Automaton Build(DeterministicFiniteAutomaton a)
    {
        var delta = new Dictionary<AbstractState, Dictionary<AbstractEvent, AbstractState>>();
        var alphabet = new HashSet<AbstractEvent>();
        foreach (var t in a.Transitions)
        {
            if (!delta.TryGetValue(t.Origin, out var m))
                delta[t.Origin] = m = new Dictionary<AbstractEvent, AbstractState>();
            m[t.Trigger] = t.Destination;
            alphabet.Add(t.Trigger);
            if (!_names.ContainsKey(t.Trigger))
            {
                _names[t.Trigger] = Name(t.Trigger);
                _byName[Name(t.Trigger)] = t.Trigger;
            }
        }
        return new Automaton { Name = a.Name, Delta = delta, Alphabet = alphabet, Initial = a.InitialState };
    }

    public void Reset()
    {
        foreach (var a in _supervisors.Concat(_plants)) a.Current = a.Initial;
    }

    private static bool HasOut(Automaton a, AbstractEvent e) =>
        a.Delta.TryGetValue(a.Current, out var m) && m.ContainsKey(e);

    private bool PlantsEnable(AbstractEvent e) =>
        _plants.Where(p => p.Alphabet.Contains(e)).All(p => HasOut(p, e));

    public bool IsControllableEnabled(string name)
    {
        var e = _byName[name];
        var supOk = _supervisors.Where(s => s.Alphabet.Contains(e)).All(s => HasOut(s, e));
        return supOk && PlantsEnable(e);
    }

    public bool IsUncontrollableEligible(string name) => PlantsEnable(_byName[name]);

    /// <summary>True if the event has an outgoing transition in the current state of every automaton that contains it.</summary>
    public bool IsDefinedEverywhere(string name)
    {
        var e = _byName[name];
        return _supervisors.Concat(_plants).Where(a => a.Alphabet.Contains(e)).All(a => HasOut(a, e));
    }

    public void Apply(string name)
    {
        var e = _byName[name];
        foreach (var a in _supervisors.Concat(_plants))
        {
            if (a.Alphabet.Contains(e))
            {
                if (!HasOut(a, e))
                    throw new InvalidOperationException($"Event {name} is not defined in automaton {a.Name}.");
                a.Current = a.Delta[a.Current][e];
            }
        }
    }

    /// <summary>Current state label of a tracked automaton (supervisor or plant) by name.</summary>
    public string? CurrentLabel(string automatonName)
    {
        var a = _supervisors.Concat(_plants).FirstOrDefault(x => x.Name == automatonName);
        return a?.Current.ToString();
    }

    public IEnumerable<string> TrackedNames => _supervisors.Concat(_plants).Select(a => a.Name);
}
