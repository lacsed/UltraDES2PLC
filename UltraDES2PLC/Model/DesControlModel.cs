using UltraDES;

namespace UltraDES2PLC.Model;

/// <summary>
/// Normalized, deterministic Supervisory Control Theory (SCT) control model extracted from
/// UltraDES supervisors, plants, events, and <see cref="PlcGenerationOptions"/>.
/// Shared by all 7 target code generators (LD, ST, SFC, FBD, IL, IEC 61499, CIF).
/// </summary>
internal sealed class DesControlModel
{
    public DesControlModel(
        DeterministicFiniteAutomaton[] supervisors,
        DeterministicFiniteAutomaton[] plants,
        Event[] events,
        PlcGenerationOptions options,
        string pouName,
        string projectName,
        DirectBddInput? directBdd = null,
        IdentifierSanitizer? sanitizer = null)
    {
        ArgumentNullException.ThrowIfNull(supervisors);
        ArgumentNullException.ThrowIfNull(plants);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(options);

        PlantsSource = plants;
        Options = options;
        PouName = IdentifierSanitizer.SanitizeIecBase(pouName, "DES_PRG");
        ProjectName = string.IsNullOrWhiteSpace(projectName) ? "ultrades.project" : projectName;

        sanitizer ??= new IdentifierSanitizer();

        // Reserve core system variable names first so user names never collide with them.
        StartVar = sanitizer.Reserve("START", "sys");
        InitDoneVar = sanitizer.Reserve("init_done", "sys");
        TransitionFiredVar = sanitizer.Reserve("transition_fired", "sys");
        ActiveEventVar = sanitizer.Reserve("active_ev", "sys");
        EventQueueVar = sanitizer.Reserve("ev_queue", "sys");
        EventHeadVar = sanitizer.Reserve("ev_head", "sys");
        EventTailVar = sanitizer.Reserve("ev_tail", "sys");
        EventCountVar = sanitizer.Reserve("ev_count", "sys");
        QueueOverflowVar = sanitizer.Reserve("ev_queue_overflow", "sys");
        AnyUncontrollableVar = sanitizer.Reserve("any_unc_fired", "sys");

        // 1. Collect all unique events in deterministic order (constructor events array first, then any extra from automata).
        var orderedRawEvents = CollectEvents(supervisors, plants, events);
        var orderedEvents = ApplyControllablePriority(orderedRawEvents, options.ControllableEventPriority);

        var eventModels = new List<DesEventModel>(orderedEvents.Count);
        var eventLookup = new Dictionary<AbstractEvent, DesEventModel>();

        var nextId = 1;
        foreach (var rawEv in orderedEvents)
        {
            var rawName = GetEventRawName(rawEv);
            var baseSanitized = IdentifierSanitizer.SanitizeIecBase(rawName, "ev");
            var eventVar = sanitizer.Reserve(baseSanitized, "ev");
            var signalVar = sanitizer.Reserve($"p_{baseSanitized}", "p");

            string? edgeVar = null;
            string? trigInstance = null;
            string? latchedVar = null;
            string? disableVar = null;
            string? requestVar = null;

            if (rawEv.IsControllable)
            {
                disableVar = sanitizer.Reserve($"d_{baseSanitized}", "d");
                requestVar = sanitizer.Reserve($"req_{baseSanitized}", "req");
            }
            else
            {
                edgeVar = sanitizer.Reserve($"{baseSanitized}_edge", "edge");
                trigInstance = sanitizer.Reserve($"trig_{baseSanitized}", "trig");
                latchedVar = sanitizer.Reserve($"lat_{baseSanitized}", "lat");
            }

            var model = new DesEventModel(
                id: nextId++,
                sourceEvent: rawEv,
                rawName: rawName,
                isControllable: rawEv.IsControllable,
                eventVar: eventVar,
                signalVar: signalVar,
                edgeVar: edgeVar,
                trigInstance: trigInstance,
                latchedVar: latchedVar,
                disableVar: disableVar,
                requestVar: requestVar);

            eventModels.Add(model);
            eventLookup[rawEv] = model;
        }

        Events = eventModels;
        UncontrollableEvents = eventModels.Where(e => !e.IsControllable).ToArray();
        ControllableEvents = eventModels.Where(e => e.IsControllable).ToArray();

        DirectBddInput = directBdd;

        // 2. Build Supervisor models.
        var supModels = new List<DesAutomatonModel>(supervisors.Length);
        for (var k = 0; k < supervisors.Length; k++)
        {
            var sup = supervisors[k];
            var prefix = $"s{k:00}";
            var rawName = string.IsNullOrWhiteSpace(sup.Name) ? $"Sup{k:00}" : sup.Name;
            supModels.Add(BuildAutomatonModel(
                automaton: sup,
                index: k,
                isSupervisor: true,
                rawName: rawName,
                statePrefix: prefix,
                sanitizer: sanitizer,
                eventLookup: eventLookup));
        }
        Supervisors = supModels;

        // 3. Build Plant models.
        var plantModels = new List<DesAutomatonModel>(plants.Length);
        var usedPlantPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Arbiter" };
        foreach (var sup in supModels)
            usedPlantPrefixes.Add(sup.CodeName);
        for (var k = 0; k < plants.Length; k++)
        {
            var plant = plants[k];
            var rawName = string.IsNullOrWhiteSpace(plant.Name) ? $"P{k:00}" : plant.Name;
            var plantPrefix = IdentifierSanitizer.SanitizeIecBase(rawName, $"P{k:00}");
            if (!usedPlantPrefixes.Add(plantPrefix))
            {
                var suffix = k;
                while (!usedPlantPrefixes.Add($"{plantPrefix}_{suffix:00}"))
                    suffix++;
                plantPrefix = $"{plantPrefix}_{suffix:00}";
            }

            plantModels.Add(BuildAutomatonModel(
                automaton: plant,
                index: k,
                isSupervisor: false,
                rawName: rawName,
                statePrefix: plantPrefix,
                sanitizer: sanitizer,
                eventLookup: eventLookup));
        }
        Plants = plantModels;

        // 4. Compute Modular Supervisor Disablement:
        // For each controllable event e and each supervisor k containing e in sup[k].Events:
        // e is disabled in state s iff sup[k] has NO outgoing transition from s labeled e (including self-loops).
        var disablementMap = new Dictionary<DesEventModel, IReadOnlyList<DesStateModel>>();
        foreach (var ev in ControllableEvents)
        {
            var disablingStates = new List<DesStateModel>();
            foreach (var sup in Supervisors)
            {
                if (!sup.AlphabetSet.Contains(ev))
                    continue;

                foreach (var state in sup.States)
                {
                    if (!sup.HasOutgoingEvent(state, ev))
                        disablingStates.Add(state);
                }
            }
            disablementMap[ev] = disablingStates;
        }
        DisablementStates = disablementMap;

        // 5. Compute Plant Eligibility for each event (which plants contain e, and in which states e is enabled).
        //    Applied to controllable events (jointly with modular supervisor disablement) and, since the
        //    shared-uncontrollable-event fix, also to uncontrollable events: an uncontrollable event may only
        //    be dispatched when EVERY plant that has it in its alphabet is in a state with an outgoing
        //    transition labeled by it (AND across participating plants, OR across each plant's enabling
        //    states), exactly as in the synchronous parallel composition G1 || G2 || ... . This holds for a
        //    single participating plant as well (an out-of-state sensor pulse must not advance supervisors
        //    without the plant). With zero participating plants (e.g., supervisor-only events) there is no guard.
        var eligibilityMap = new Dictionary<DesEventModel, IReadOnlyList<PlantEventEligibility>>();
        foreach (var ev in Events)
        {
            var reqs = new List<PlantEventEligibility>();
            foreach (var plant in Plants)
            {
                if (!plant.AlphabetSet.Contains(ev))
                    continue;

                var enablingStates = plant.States
                    .Where(s => plant.HasOutgoingEvent(s, ev))
                    .ToArray();

                reqs.Add(new PlantEventEligibility(plant, enablingStates));
            }
            eligibilityMap[ev] = reqs;
        }
        PlantEligibilities = eligibilityMap;

        // 6. Direct BDD encoding of symbolic supervisors (optional).
        if (directBdd is not null)
        {
            DirectBdd = DirectBddCompiler.Compile(
                directBdd.Supervisors,
                PlantsSource,
                directBdd.ExtraComponents,
                plantModels,
                supModels,
                ControllableEvents,
                _ => null);
        }
    }

    private DeterministicFiniteAutomaton[] PlantsSource = [];

    internal DirectBddInput? DirectBddInput { get; }
    internal DirectBddModel? DirectBdd { get; private set; }

    public PlcGenerationOptions Options { get; }
    public string PouName { get; }
    public string ProjectName { get; }

    public string StartVar { get; }
    public string InitDoneVar { get; }
    public string TransitionFiredVar { get; }
    public string ActiveEventVar { get; }
    public string EventQueueVar { get; }
    public string EventHeadVar { get; }
    public string EventTailVar { get; }
    public string EventCountVar { get; }
    public string QueueOverflowVar { get; }
    public string AnyUncontrollableVar { get; }

    public IReadOnlyList<DesEventModel> Events { get; }
    public IReadOnlyList<DesEventModel> UncontrollableEvents { get; }
    public IReadOnlyList<DesEventModel> ControllableEvents { get; }
    public IReadOnlyList<DesAutomatonModel> Supervisors { get; }
    public IReadOnlyList<DesAutomatonModel> Plants { get; }
    public IReadOnlyDictionary<DesEventModel, IReadOnlyList<DesStateModel>> DisablementStates { get; }
    public IReadOnlyDictionary<DesEventModel, IReadOnlyList<PlantEventEligibility>> PlantEligibilities { get; }

    public EdgeTriggerMode EffectiveEdgeMode =>
        Options.EnableEdgeDetection ? Options.UncontrollableEdgeMode : EdgeTriggerMode.Level;

    private static List<AbstractEvent> CollectEvents(
        DeterministicFiniteAutomaton[] supervisors,
        DeterministicFiniteAutomaton[] plants,
        Event[] events)
    {
        var seen = new HashSet<AbstractEvent>();
        var list = new List<AbstractEvent>();

        foreach (var ev in events)
        {
            if (ev is not null && seen.Add(ev))
                list.Add(ev);
        }

        var extra = new List<AbstractEvent>();
        foreach (var sup in supervisors)
        {
            foreach (var ev in sup.Events)
            {
                if (seen.Add(ev))
                    extra.Add(ev);
            }
        }
        foreach (var plant in plants)
        {
            foreach (var ev in plant.Events)
            {
                if (seen.Add(ev))
                    extra.Add(ev);
            }
        }

        extra.Sort((a, b) => string.CompareOrdinal(GetEventRawName(a), GetEventRawName(b)));
        list.AddRange(extra);
        return list;
    }

    private static List<AbstractEvent> ApplyControllablePriority(
        List<AbstractEvent> rawEvents,
        IReadOnlyList<string>? priority)
    {
        var uncontrollable = rawEvents.Where(e => !e.IsControllable).ToList();
        var controllable = rawEvents.Where(e => e.IsControllable).ToList();

        if (priority is { Count: > 0 })
        {
            var prioritized = new List<AbstractEvent>(controllable.Count);
            var remaining = new List<AbstractEvent>(controllable);

            foreach (var key in priority)
            {
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                var idx = remaining.FindIndex(ev =>
                    string.Equals(GetEventRawName(ev), key, StringComparison.Ordinal) ||
                    string.Equals(ev.ToString(), key, StringComparison.Ordinal) ||
                    string.Equals(IdentifierSanitizer.SanitizeIecBase(GetEventRawName(ev), "ev"),
                        IdentifierSanitizer.SanitizeIecBase(key, "ev"),
                        StringComparison.OrdinalIgnoreCase));

                if (idx >= 0)
                {
                    prioritized.Add(remaining[idx]);
                    remaining.RemoveAt(idx);
                }
            }

            prioritized.AddRange(remaining);
            controllable = prioritized;
        }

        var result = new List<AbstractEvent>(uncontrollable.Count + controllable.Count);
        result.AddRange(uncontrollable);
        result.AddRange(controllable);
        return result;
    }

    private static DesAutomatonModel BuildAutomatonModel(
        DeterministicFiniteAutomaton automaton,
        int index,
        bool isSupervisor,
        string rawName,
        string statePrefix,
        IdentifierSanitizer sanitizer,
        Dictionary<AbstractEvent, DesEventModel> eventLookup)
    {
        var markedSet = automaton.MarkedStates.ToHashSet();
        var allRawStates = automaton.States.ToList();
        if (!allRawStates.Contains(automaton.InitialState))
            allRawStates.Insert(0, automaton.InitialState);

        // Deterministic ordering: InitialState is always index 0, rest ordered ordinally by ToString().
        var orderedRawStates = new List<AbstractState>(allRawStates.Count) { automaton.InitialState };
        orderedRawStates.AddRange(
            allRawStates
                .Where(s => !Equals(s, automaton.InitialState))
                .OrderBy(s => s.ToString(), StringComparer.Ordinal));

        var stateModels = new List<DesStateModel>(orderedRawStates.Count);
        var stateLookup = new Dictionary<AbstractState, DesStateModel>();

        for (var sIdx = 0; sIdx < orderedRawStates.Count; sIdx++)
        {
            var rawState = orderedRawStates[sIdx];
            var rawStateName = rawState.ToString() ?? $"q{sIdx}";
            var sanitizedStatePart = IdentifierSanitizer.SanitizeIecBase(rawStateName, $"q{sIdx}");
            var stateVar = sanitizer.Reserve($"{statePrefix}_{sanitizedStatePart}", statePrefix);
            var srInstance = sanitizer.Reserve($"sr_{statePrefix}_{sanitizedStatePart}", "sr");
            var isInitial = sIdx == 0;
            var isMarked = rawState.IsMarked || markedSet.Contains(rawState);

            var sm = new DesStateModel(
                index: sIdx,
                sourceState: rawState,
                rawName: rawStateName,
                boolVar: stateVar,
                srInstance: srInstance,
                isInitial: isInitial,
                isMarked: isMarked);

            stateModels.Add(sm);
            stateLookup[rawState] = sm;
        }

        var stateIntVar = sanitizer.Reserve($"{statePrefix}_state", statePrefix);
        var nextStateIntVar = sanitizer.Reserve($"{statePrefix}_next", statePrefix);

        var alphabet = automaton.Events
            .Where(eventLookup.ContainsKey)
            .Select(e => eventLookup[e])
            .Distinct()
            .OrderBy(e => e.Id)
            .ToArray();

        var transitions = automaton.Transitions
            .Where(t => stateLookup.ContainsKey(t.Origin) &&
                        stateLookup.ContainsKey(t.Destination) &&
                        eventLookup.ContainsKey(t.Trigger))
            .Select(t => new DesTransitionModel(
                origin: stateLookup[t.Origin],
                trigger: eventLookup[t.Trigger],
                destination: stateLookup[t.Destination]))
            .OrderBy(t => t.Origin.Index)
            .ThenBy(t => t.Trigger.IsControllable ? 1 : 0)
            .ThenBy(t => t.Trigger.Id)
            .ThenBy(t => t.Destination.Index)
            .ToArray();

        var safeName = sanitizer.Reserve(
            isSupervisor ? $"Sup{index:00}_{IdentifierSanitizer.SanitizeIecBase(rawName, "S")}" : $"Plant_{statePrefix}",
            isSupervisor ? $"Sup{index:00}" : $"Plant{index:00}");

        return new DesAutomatonModel(
            index: index,
            isSupervisor: isSupervisor,
            rawName: rawName,
            codeName: statePrefix,
            fbTypeName: safeName,
            stateIntVar: stateIntVar,
            nextStateIntVar: nextStateIntVar,
            states: stateModels,
            alphabet: alphabet,
            allTransitions: transitions);
    }

    internal static string GetEventRawName(AbstractEvent ev) =>
        ev is Event e && !string.IsNullOrEmpty(e.Alias) ? e.Alias : ev.ToString() ?? "ev";
}

internal sealed class DesEventModel
{
    public DesEventModel(
        int id,
        AbstractEvent sourceEvent,
        string rawName,
        bool isControllable,
        string eventVar,
        string signalVar,
        string? edgeVar,
        string? trigInstance,
        string? latchedVar,
        string? disableVar,
        string? requestVar)
    {
        Id = id;
        SourceEvent = sourceEvent;
        RawName = rawName;
        IsControllable = isControllable;
        EventVar = eventVar;
        SignalVar = signalVar;
        EdgeVar = edgeVar;
        TrigInstance = trigInstance;
        LatchedVar = latchedVar;
        DisableVar = disableVar;
        RequestVar = requestVar;
    }

    public int Id { get; }
    public AbstractEvent SourceEvent { get; }
    public string RawName { get; }
    public bool IsControllable { get; }

    /// <summary>Per-scan event occurrence pulse boolean (e.g., <c>ep</c>, <c>sp_r</c>).</summary>
    public string EventVar { get; }

    /// <summary>Physical I/O signal: raw sensor input for uncontrollable, actuator output for controllable (<c>p_&lt;ev&gt;</c>).</summary>
    public string SignalVar { get; }

    /// <summary>Conditioned edge pulse for uncontrollable events (<c>&lt;ev&gt;_edge</c>).</summary>
    public string? EdgeVar { get; }

    /// <summary>R_TRIG / F_TRIG instance name for uncontrollable events.</summary>
    public string? TrigInstance { get; }

    /// <summary>Latched event flag for LD/FBD/IL event queueing.</summary>
    public string? LatchedVar { get; }

    /// <summary>Modular supervisor disablement flag for controllable events (<c>d_&lt;ev&gt;</c>).</summary>
    public string? DisableVar { get; }

    /// <summary>Internal eligibility/request helper flag for controllable events (<c>req_&lt;ev&gt;</c>).</summary>
    public string? RequestVar { get; }
}

internal sealed class DesStateModel
{
    public DesStateModel(
        int index,
        AbstractState sourceState,
        string rawName,
        string boolVar,
        string srInstance,
        bool isInitial,
        bool isMarked)
    {
        Index = index;
        SourceState = sourceState;
        RawName = rawName;
        BoolVar = boolVar;
        SrInstance = srInstance;
        IsInitial = isInitial;
        IsMarked = isMarked;
    }

    public int Index { get; }
    public AbstractState SourceState { get; }
    public string RawName { get; }
    public string BoolVar { get; }
    public string SrInstance { get; }
    public bool IsInitial { get; }
    public bool IsMarked { get; }
}

internal sealed class DesTransitionModel
{
    public DesTransitionModel(DesStateModel origin, DesEventModel trigger, DesStateModel destination)
    {
        Origin = origin;
        Trigger = trigger;
        Destination = destination;
    }

    public DesStateModel Origin { get; }
    public DesEventModel Trigger { get; }
    public DesStateModel Destination { get; }
    public bool IsSelfLoop => Origin.Index == Destination.Index;
}

internal sealed class DesAutomatonModel
{
    private readonly Dictionary<int, HashSet<DesEventModel>> _outgoingEventsByState;

    public DesAutomatonModel(
        int index,
        bool isSupervisor,
        string rawName,
        string codeName,
        string fbTypeName,
        string stateIntVar,
        string nextStateIntVar,
        IReadOnlyList<DesStateModel> states,
        IReadOnlyList<DesEventModel> alphabet,
        IReadOnlyList<DesTransitionModel> allTransitions)
    {
        Index = index;
        IsSupervisor = isSupervisor;
        RawName = rawName;
        CodeName = codeName;
        FbTypeName = fbTypeName;
        StateIntVar = stateIntVar;
        NextStateIntVar = nextStateIntVar;
        States = states;
        Alphabet = alphabet;
        AlphabetSet = new HashSet<DesEventModel>(alphabet);
        AllTransitions = allTransitions;
        StateChangeTransitions = allTransitions.Where(t => !t.IsSelfLoop).ToArray();

        _outgoingEventsByState = new Dictionary<int, HashSet<DesEventModel>>();
        foreach (var s in states)
            _outgoingEventsByState[s.Index] = new HashSet<DesEventModel>();
        foreach (var t in allTransitions)
            _outgoingEventsByState[t.Origin.Index].Add(t.Trigger);
    }

    public int Index { get; }
    public bool IsSupervisor { get; }
    public string RawName { get; }
    public string CodeName { get; }
    public string FbTypeName { get; }
    public string StateIntVar { get; }
    public string NextStateIntVar { get; }
    public IReadOnlyList<DesStateModel> States { get; }
    public DesStateModel InitialState => States[0];
    public IReadOnlyList<DesEventModel> Alphabet { get; }
    public HashSet<DesEventModel> AlphabetSet { get; }
    public IReadOnlyList<DesTransitionModel> AllTransitions { get; }
    public IReadOnlyList<DesTransitionModel> StateChangeTransitions { get; }

    public bool HasOutgoingEvent(DesStateModel state, DesEventModel ev) =>
        _outgoingEventsByState.TryGetValue(state.Index, out var set) && set.Contains(ev);
}

internal sealed class PlantEventEligibility
{
    public PlantEventEligibility(DesAutomatonModel plant, IReadOnlyList<DesStateModel> enablingStates)
    {
        Plant = plant;
        EnablingStates = enablingStates;
    }

    public DesAutomatonModel Plant { get; }
    public IReadOnlyList<DesStateModel> EnablingStates { get; }
}

/// <summary>Symbolic supervisors to compile directly into BDD node tables, plus the non-plant component automata tracked by the PLC.</summary>
internal sealed class DirectBddInput
{
    public DirectBddInput(IReadOnlyList<UltraDES.Symbolic.SymbolicSupervisor> supervisors, IReadOnlyList<DeterministicFiniteAutomaton> extraComponents)
    {
        Supervisors = supervisors;
        ExtraComponents = extraComponents;
    }

    public IReadOnlyList<UltraDES.Symbolic.SymbolicSupervisor> Supervisors { get; }
    public IReadOnlyList<DeterministicFiniteAutomaton> ExtraComponents { get; }
}
