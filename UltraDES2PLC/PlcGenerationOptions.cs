namespace UltraDES2PLC;

/// <summary>
/// Edge detection mode applied to physical sensor inputs representing uncontrollable DES events.
/// </summary>
public enum EdgeTriggerMode
{
    /// <summary>Detect 0 -> 1 transitions (R_TRIG / rising edge contact).</summary>
    Rising,

    /// <summary>Detect 1 -> 0 transitions (F_TRIG / falling edge contact).</summary>
    Falling,

    /// <summary>Use raw signal level directly without edge detection.</summary>
    Level
}

/// <summary>
/// Encoding used for <c>UltraDES.Symbolic.SymbolicSupervisor</c> instances passed to <see cref="PLCprogram"/>.
/// </summary>
public enum SymbolicSupervisorEncoding
{
    /// <summary>
    /// Materialize each symbolic supervisor as an explicit <c>DeterministicFiniteAutomaton</c>
    /// (<c>ToDeterministicFiniteAutomaton</c>) and track its product state in the PLC (default).
    /// </summary>
    ExplicitAutomaton,

    /// <summary>
    /// Compile the BDD of each symbolic supervisor directly into the PLC: the PLC tracks the small
    /// component automata (plants and specifications) and evaluates shared BDD node tables of the
    /// controllable-event disablement predicates. <c>ToDeterministicFiniteAutomaton</c> is never called.
    /// </summary>
    DirectBdd
}

/// <summary>
/// Configures Supervisory Control Theory (SCT) to PLC code generation behavior across all target formats.
/// </summary>
public class PlcGenerationOptions
{
    private int _eventQueueCapacity = 16;

    /// <summary>
    /// When true, generates the full layered SCT architecture (input conditioning, event queue/latch,
    /// supervisor transitions, modular disablement, deterministic controllable event arbitration,
    /// plant transitions, and output actuation). When false, generates a compact direct translation.
    /// </summary>
    public bool UseLayeredArchitecture { get; set; } = true;

    /// <summary>
    /// Enables signal-to-event edge detection for uncontrollable events (Fabian &amp; Hellgren 1998).
    /// </summary>
    public bool EnableEdgeDetection { get; set; } = true;

    /// <summary>
    /// Edge detection mode for uncontrollable event inputs when <see cref="EnableEdgeDetection"/> is true.
    /// </summary>
    public EdgeTriggerMode UncontrollableEdgeMode { get; set; } = EdgeTriggerMode.Rising;

    /// <summary>
    /// Enables bounded event queueing / latching to avoid losing simultaneous uncontrollable events.
    /// </summary>
    public bool EnableEventQueue { get; set; } = true;

    /// <summary>
    /// Capacity of the bounded event ring buffer (must be at least 1).
    /// </summary>
    public int EventQueueCapacity
    {
        get => _eventQueueCapacity;
        set
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(value), value, "EventQueueCapacity must be at least 1.");
            _eventQueueCapacity = value;
        }
    }

    /// <summary>
    /// Prevents the avalanche effect by permitting at most one DES transition per PLC scan cycle.
    /// </summary>
    public bool EnableAntiAvalanche { get; set; } = true;

    /// <summary>
    /// Optional explicit deterministic priority order for controllable events (by event alias/name).
    /// Remaining controllable events follow constructor <c>events</c> order, then ordinal name order.
    /// </summary>
    public IReadOnlyList<string>? ControllableEventPriority { get; set; }

    /// <summary>
    /// Includes explanatory comments / section headers in generated code and XML documents.
    /// </summary>
    public bool IncludeComments { get; set; } = true;

    /// <summary>
    /// Encoding of symbolic (BDD) supervisors created through the <c>SymbolicSupervisor</c> constructors of
    /// <see cref="PLCprogram"/>. Ignored for programs built from explicit automata. Default: <see cref="SymbolicSupervisorEncoding.ExplicitAutomaton"/>.
    /// </summary>
    public SymbolicSupervisorEncoding SymbolicSupervisorEncoding { get; set; } = SymbolicSupervisorEncoding.ExplicitAutomaton;
}
