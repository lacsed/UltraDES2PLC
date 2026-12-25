using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>One tracked automaton whose current state index is published as a shield observation output.</summary>
public sealed class ShieldObservationInfo
{
    internal ShieldObservationInfo(string variable, DesAutomatonModel automaton, bool isPlant)
    {
        Variable = variable;
        AutomatonName = automaton.RawName;
        IsPlant = isPlant;
        // DesControlModel orders local states as: initial state first, then the others by ordinal ToString().
        StateLabels = automaton.States.Select(s => s.RawName).ToArray();
        InitialLabel = automaton.InitialState.RawName;
    }

    /// <summary>INT output of the function block holding the current local state index.</summary>
    public string Variable { get; }
    /// <summary>UltraDES name of the tracked automaton (supervisor, specification/component or plant).</summary>
    public string AutomatonName { get; }
    /// <summary>True when the automaton was passed as a plant.</summary>
    public bool IsPlant { get; }
    /// <summary>State labels indexed by the value of <see cref="Variable"/>.</summary>
    public IReadOnlyList<string> StateLabels { get; }
    /// <summary>Label of the initial state (index 0).</summary>
    public string InitialLabel { get; }
}
