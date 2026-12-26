using System.Text;
using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>Generated shield sources, port mapping and logical size estimates.</summary>
/// <remarks>Estimates use BOOL = 1, INT = 2 and DINT = 4 bytes. They exclude alignment,
/// executable code, I/O (including the DINT diagnostic counter), temporaries and FB runtime overhead.</remarks>
public sealed class ShieldArtifact
{
    internal ShieldArtifact(ShieldGenerator generator, DesControlModel model, ShieldGenerationOptions options,
        ShieldEventInfo[] events, string[] observations)
    {
        FunctionBlockName = generator.FunctionBlockName;
        WrapperProgramName = generator.WrapperProgramName;
        FunctionBlockStructuredText = generator.FunctionBlockStructuredText;
        StructuredText = generator.StructuredText;
        StructuredTextBytes = Encoding.UTF8.GetByteCount(StructuredText);
        PlcOpenXml = generator.GenerateXml(Generators.XmlProfile.PortableTc6, null);
        CodesysXml = generator.GenerateXml(Generators.XmlProfile.CodesysV35Sp21, null);
        Events = Array.AsReadOnly(events);
        ObservationVariables = Array.AsReadOnly(observations);
        if (generator.Drain is { } drain)
        {
            DrainStateCount = drain.Nodes.Count;
            DrainMarkedCount = drain.MarkedCount;
            DrainAttractorCount = drain.Nodes.Count - drain.UncoveredStates;
            DrainMaxRank = drain.MaxRank;
            DrainTable = drain.Nodes.Select((n, i) => (n.Key, n.Marked, drain.Distance[i], drain.DrainAction[i], drain.Rank[i] ?? -1)).ToArray();
        }
        var plantSet = new HashSet<DesAutomatonModel>(model.Plants);
        Observations = Array.AsReadOnly(model.Supervisors.Concat(model.Plants)
            .Select((a, i) => new ShieldObservationInfo(observations[i], a, plantSet.Contains(a))).ToArray());
        ProposalEncoding = options.ProposalEncoding;
        InterventionMode = options.InterventionMode;
        UsesDirectBdd = model.DirectBdd is not null;
        BddNodeCount = model.DirectBdd?.Nodes.Count ?? 0;
        TrackedStateCount = model.Supervisors.Concat(model.Plants).Sum(a => a.States.Count);
        var queueInts = options.EnableEventQueue && model.UncontrollableEvents.Count > 0
            ? options.EventQueueCapacity + 3 : 0;
        StateMemoryBytesEstimate = TrackedStateCount + 2 * (observations.Length + queueInts);
        DecisionStructureBytesEstimate = model.DirectBdd is { } bdd
            ? 3 * 2 * bdd.TableSize + bdd.BitCount
            : model.DisablementStates.Values.Sum(states => states.Count);
    }

    /// <summary>Sanitized IEC function block type name.</summary>
    public string FunctionBlockName { get; }
    /// <summary>Sanitized scheduled wrapper program name.</summary>
    public string WrapperProgramName { get; }
    /// <summary>Standalone function block and wrapper program.</summary>
    public string StructuredText { get; }
    /// <summary>Standalone function block without the wrapper.</summary>
    public string FunctionBlockStructuredText { get; }
    /// <summary>Portable PLCopen TC6 2.01 project.</summary>
    public string PlcOpenXml { get; }
    /// <summary>CODESYS V3.5 project with a cyclic task.</summary>
    public string CodesysXml { get; }
    /// <summary>Event mapping in DES ID order.</summary>
    public IReadOnlyList<ShieldEventInfo> Events { get; }
    /// <summary>Tracked automata behind <see cref="ObservationVariables"/>, with names and state labels per index.</summary>
    public IReadOnlyList<ShieldObservationInfo> Observations { get; }
    /// <summary>Post-scan state index outputs, supervisors or BDD components first, then plants.</summary>
    public IReadOnlyList<string> ObservationVariables { get; }
    /// <summary>Whether disablement uses direct symbolic node tables.</summary>
    public bool UsesDirectBdd { get; }
    /// <summary>Policy input format.</summary>
    public ShieldProposalEncoding ProposalEncoding { get; }
    /// <summary>Handling of disabled or invalid proposals.</summary>
    public ShieldInterventionMode InterventionMode { get; }
    /// <summary>UTF-8 byte count of the block and wrapper without a BOM.</summary>
    public int StructuredTextBytes { get; }
    /// <summary>One state INT per automaton, one BOOL per local state, plus FIFO entries,
    /// head, tail and count (all INTs) when a queue is emitted.</summary>
    public int StateMemoryBytesEstimate { get; }
    /// <summary>Three INT tables including both terminal slots plus the BOOL bits array for direct BDD;
    /// otherwise one byte per disabling state BOOL reference, counted once per event.</summary>
    public int DecisionStructureBytesEstimate { get; }
    /// <summary>Shared nonterminal BDD nodes, or zero for explicit encoding.</summary>
    public int BddNodeCount { get; }
    /// <summary>Sum of local state counts across tracked automata, not the product size.</summary>
    public int TrackedStateCount { get; }

    /// <summary>Reachable closed-loop states found by the drain analysis, or zero when the drain is off.</summary>
    public int DrainStateCount { get; }
    /// <summary>Marked closed-loop states.</summary>
    public int DrainMarkedCount { get; }
    /// <summary>States in the attractor of the marked set.</summary>
    public int DrainAttractorCount { get; }
    /// <summary>Largest attractor rank.</summary>
    public int DrainMaxRank { get; }
    /// <summary>Per reachable state: component key, marked flag, distance, drain action index (0 = wait), attractor rank (-1 if uncovered).</summary>
    public IReadOnlyList<(string Key, bool Marked, int Distance, int DrainAction, int Rank)> DrainTable { get; } = [];

    /// <summary>Reset input.</summary>
    public string ResetVariable => "RESET";
    /// <summary>INT input in index mode. In Boolean mode use the per-event proposal inputs instead.</summary>
    public string ProposalVariable => "proposal";
    /// <summary>Fired DES ID, or zero for an idle scan.</summary>
    public string ActiveEventVariable => "active_ev";
    /// <summary>Rejected proposal flag, including interventions with fallback.</summary>
    public string BlockedVariable => "proposal_blocked";
    /// <summary>Proposal preempted by a sensor event; resubmit on a later scan.</summary>
    public string DeferredVariable => "proposal_deferred";
    /// <summary>Replacement command released this scan.</summary>
    public string FallbackUsedVariable => "fallback_used";
    /// <summary>DINT count of rejected, non-deferred proposals since reset.</summary>
    public string InterventionCountVariable => "intervention_count";
    /// <summary>Index outside zero through the number of actions.</summary>
    public string InvalidProposalVariable => "invalid_proposal";
    /// <summary>More than one Boolean proposal input asserted this scan.</summary>
    public string MultipleProposalsVariable => "multiple_proposals";
    /// <summary>FIFO dropped at least one occurrence this scan.</summary>
    public string QueueOverflowVariable => "queue_overflow";
    /// <summary>An uncontrollable event was dispatched this scan.</summary>
    public string UncontrollableFiredVariable => "fired_unc";
}
