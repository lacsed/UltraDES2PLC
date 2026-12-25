using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>Mapping between an UltraDES event, the policy's action space and IEC variables.</summary>
public sealed class ShieldEventInfo
{
    internal ShieldEventInfo(DesEventModel ev, int actionIndex, bool booleans, IdentifierSanitizer names)
    {
        Id = ev.Id;
        Name = ev.RawName;
        VariableName = ev.EventVar;
        ActionIndex = actionIndex;
        if (ev.IsControllable)
        {
            OutputVariable = ev.SignalVar;
            EnabledVariable = names.Reserve($"enabled_{VariableName}");
            if (booleans) ProposalVariable = names.Reserve($"prop_{VariableName}");
        }
        else InputVariable = ev.SignalVar;
    }

    /// <summary>One-based DES ID reported in active_ev, not a policy action index.</summary>
    public int Id { get; }
    /// <summary>Original UltraDES name or alias.</summary>
    public string Name { get; }
    /// <summary>Sanitized local BOOL indicating that this event fired.</summary>
    public string VariableName { get; }
    /// <summary>True for actions; false for sensor events.</summary>
    public bool IsControllable => ActionIndex != 0;
    /// <summary>One-based controllable index; zero for uncontrollable events.</summary>
    public int ActionIndex { get; }
    /// <summary>Sensor input, or null for actions.</summary>
    public string? InputVariable { get; }
    /// <summary>One-scan command output, or null for sensors.</summary>
    public string? OutputVariable { get; }
    /// <summary>Post-scan enabled mask output, or null for sensors.</summary>
    public string? EnabledVariable { get; }
    /// <summary>Boolean proposal input, or null for sensors and index encoding.</summary>
    public string? ProposalVariable { get; }
    internal string? LastReleasedVariable { get; set; }
}
