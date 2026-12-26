namespace UltraDES2PLC;

/// <summary>How the policy proposes a controllable event.</summary>
public enum ShieldProposalEncoding
{
    /// <summary>One INT: zero means idle; positive indices follow the model's controllable order.</summary>
    Index,
    /// <summary>One BOOL per action. Ties are resolved in fallback order.</summary>
    Booleans
}

/// <summary>How to handle a disabled or invalid proposal.</summary>
public enum ShieldInterventionMode
{
    /// <summary>Do not release a command.</summary>
    Block,
    /// <summary>Release the first enabled action in fallback order, if any.</summary>
    Fallback
}

/// <summary>How the fallback action is chosen among the controllable events enabled in the current state.</summary>
public enum ShieldFallbackSelection
{
    /// <summary>
    /// Round-robin: start the search at the controllable event that follows (in fallback order) the last
    /// controllable event released by the shield, whether proposed or used as fallback.
    /// A fixed priority can livelock even under a non-blocking supervisor (e.g., cluster tool n >= 2).
    /// </summary>
    RoundRobin,
    /// <summary>Always the first enabled controllable event in fallback order (fixed priority).</summary>
    FixedPriority,
    /// <summary>
    /// Aging: release the enabled controllable event whose last release by the shield is the oldest
    /// (never released first; ties follow fallback order). Default.
    /// </summary>
    LeastRecentlyReleased
}

/// <summary>Additional progress guarantee requested from the shield.</summary>
public enum ShieldNonblockingMode
{
    /// <summary>Safety shield only. The generated ST is unchanged.</summary>
    None,
    /// <summary>
    /// Deadline drain: after <see cref="ShieldGenerationOptions.DrainDeadlineScans"/> completed scans outside the
    /// marked set, the shield replaces the proposal and the fallback by the drain action of the current state.
    /// </summary>
    DeadlineDrain
}

/// <summary>Configures a single-event-per-scan supervisory function block and its wrapper.</summary>
public sealed class ShieldGenerationOptions
{
    private int _eventQueueCapacity = 16;
    private string? _wrapperProgramName;

    /// <summary>Requested IEC function block name, sanitized during generation.</summary>
    public string FunctionBlockName { get; set; } = "RL_SHIELD";

    /// <summary>Scheduled program name. Defaults to the block name followed by _PRG.</summary>
    public string WrapperProgramName
    {
        get => _wrapperProgramName ?? $"{FunctionBlockName}_PRG";
        set => _wrapperProgramName = value;
    }

    internal string ResolveWrapperName(string sanitizedBlockName) => _wrapperProgramName ?? $"{sanitizedBlockName}_PRG";

    /// <summary>Policy input interface. Defaults to a single action index.</summary>
    public ShieldProposalEncoding ProposalEncoding { get; set; } = ShieldProposalEncoding.Index;

    /// <summary>Response to a rejected proposal. Defaults to fallback.</summary>
    public ShieldInterventionMode InterventionMode { get; set; } = ShieldInterventionMode.Fallback;

    /// <summary>Fallback selection rule. Defaults to <see cref="ShieldFallbackSelection.LeastRecentlyReleased"/>.</summary>
    public ShieldFallbackSelection FallbackSelection { get; set; } = ShieldFallbackSelection.LeastRecentlyReleased;

    /// <summary>Event names in descending preference. Unlisted actions follow the model order,
    /// including <see cref="PlcGenerationOptions.ControllableEventPriority"/>. Does not renumber actions.</summary>
    public IReadOnlyList<string>? FallbackPriority { get; set; }

    /// <summary>Include descriptive comments in the generated ST.</summary>
    public bool IncludeComments { get; set; } = true;

    /// <summary>When false, use raw sensor levels regardless of the selected edge mode.</summary>
    public bool EnableEdgeDetection { get; set; } = true;

    /// <summary>Sensor conditioning, including during reset. Defaults to rising edges.</summary>
    public EdgeTriggerMode UncontrollableEdgeMode { get; set; } = EdgeTriggerMode.Rising;

    /// <summary>Queue sensor occurrences in a FIFO. When false, select the first eligible occurrence.</summary>
    public bool EnableEventQueue { get; set; } = true;

    /// <summary>Progress guarantee. Defaults to <see cref="ShieldNonblockingMode.None"/>.</summary>
    public ShieldNonblockingMode NonblockingMode { get; set; } = ShieldNonblockingMode.None;

    private int _drainDeadlineScans = 50;

    /// <summary>K: completed scans outside the marked set before the drain starts. Default 50.</summary>
    public int DrainDeadlineScans
    {
        get => _drainDeadlineScans;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            if (value > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(value), "K must fit a 16-bit INT.");
            _drainDeadlineScans = value;
        }
    }

    /// <summary>Number of FIFO entries (at least one). Excess occurrences are dropped.</summary>
    public int EventQueueCapacity
    {
        get => _eventQueueCapacity;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _eventQueueCapacity = value;
        }
    }
}
