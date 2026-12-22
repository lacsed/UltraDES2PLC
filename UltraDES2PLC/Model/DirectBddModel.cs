using System.Reflection;
using UltraDES;
using UltraDES.Symbolic;

namespace UltraDES2PLC.Model;

/// <summary>
/// One Boolean bit of the binary encoding of a tracked component automaton state.
/// <see cref="StatesWithBitSet"/> lists the BOOL state flags of that component whose symbolic state code
/// has this bit set, so the PLC computes the bit as the OR of those flags.
/// </summary>
internal sealed class DirectBddBit
{
    public DirectBddBit(int index, DesAutomatonModel component, int bitInComponent, IReadOnlyList<DesStateModel> statesWithBitSet)
    {
        Index = index;
        Component = component;
        BitInComponent = bitInComponent;
        StatesWithBitSet = statesWithBitSet;
    }

    public int Index { get; }
    public DesAutomatonModel Component { get; }
    /// <summary>0-based bit position inside the component encoding, 0 = most significant bit.</summary>
    public int BitInComponent { get; }
    public IReadOnlyList<DesStateModel> StatesWithBitSet { get; }
    public string VarName => $"bdd_b{Index}";
}

/// <summary>Non-terminal node of the shared, reduced BDD node table (indices 0 = FALSE, 1 = TRUE are terminals).</summary>
internal readonly record struct DirectBddNode(int Var, int Low, int High);

/// <summary>
/// Compact BDD representation of the controllable-event disablement predicates of one or more
/// <see cref="SymbolicSupervisor"/> instances, expressed over the binary encodings of the tracked
/// component automata (plants plus specification automata that are not plants).
/// </summary>
internal sealed class DirectBddModel
{
    public required IReadOnlyList<DirectBddBit> Bits { get; init; }
    /// <summary>Nodes 2..Count+1 in an order where children precede parents.</summary>
    public required IReadOnlyList<DirectBddNode> Nodes { get; init; }
    /// <summary>Root node index of the disablement predicate d_&lt;ev&gt; of each controllable event.</summary>
    public required IReadOnlyDictionary<DesEventModel, int> Roots { get; init; }
    /// <summary>Specification / auxiliary component automata tracked in addition to the plants.</summary>
    public required IReadOnlyList<DesAutomatonModel> ExtraComponents { get; init; }
    /// <summary>Total number of nodes in the table including the two terminals.</summary>
    public int TableSize => Nodes.Count + 2;
    public int BitCount => Math.Max(1, Bits.Count);

    public int RootOf(DesEventModel ev) => Roots.TryGetValue(ev, out var r) ? r : 0;
}

/// <summary>
/// Extracts BDD disablement predicates from UltraDES 3.x symbolic supervisors.
/// </summary>
/// <remarks>
/// <para>
/// UltraDES 3.1.2 exposes the <see cref="BddManager"/> of a <see cref="SymbolicSupervisor"/> and the node
/// inspection methods (<c>VariableOf</c>, <c>Low</c>, <c>High</c>), but the root handles of the controlled-behavior
/// predicate and of the controllable-event guards, as well as the mapping from BDD variables to component bits,
/// are <c>internal</c>. They are read here through reflection of those internal members (no state is modified).
/// Everything else (component automata, state codes, node traversal) uses public API.
/// </para>
/// <para>
/// Encoding used by UltraDES: component automaton <c>a</c> (in <c>SymbolicSupervisor.Automata</c> order) has its
/// states coded <c>0 .. |Q_a|-1</c> with the initial state = 0 and the remaining states in <c>a.States</c>
/// enumeration order; code bit <c>j</c> (0 = MSB) of <c>a</c> is current-state variable <c>FirstVar[a] + 2*j</c>
/// (odd offsets are next-state variables, never used by the predicates).
/// </para>
/// </remarks>
internal static class DirectBddCompiler
{
    private const BindingFlags InternalInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>
    /// Returns the component automata of the symbolic supervisors that are not among <paramref name="plants"/>
    /// (matched by reference, then by unique name), in first-appearance order.
    /// </summary>
    public static List<DeterministicFiniteAutomaton> FindExtraComponents(
        IReadOnlyList<SymbolicSupervisor> supervisors,
        IReadOnlyList<DeterministicFiniteAutomaton> plants)
    {
        var extras = new List<DeterministicFiniteAutomaton>();
        foreach (var sup in supervisors)
        {
            foreach (var comp in sup.Automata)
            {
                if (FindPlantIndex(comp, plants) >= 0)
                    continue;
                if (extras.Any(e => ReferenceEquals(e, comp)))
                    continue;
                if (extras.Any(e => string.Equals(e.Name, comp.Name, StringComparison.Ordinal)))
                    continue;
                extras.Add(comp);
            }
        }
        return extras;
    }

    private static int FindPlantIndex(DeterministicFiniteAutomaton comp, IReadOnlyList<DeterministicFiniteAutomaton> plants)
    {
        for (var i = 0; i < plants.Count; i++)
            if (ReferenceEquals(plants[i], comp))
                return i;

        var byName = -1;
        for (var i = 0; i < plants.Count; i++)
        {
            if (string.Equals(plants[i].Name, comp.Name, StringComparison.Ordinal))
            {
                if (byName >= 0)
                    return -1; // ambiguous
                byName = i;
            }
        }
        return byName;
    }

    private static int FindExtraIndex(DeterministicFiniteAutomaton comp, IReadOnlyList<DeterministicFiniteAutomaton> extras)
    {
        for (var i = 0; i < extras.Count; i++)
            if (ReferenceEquals(extras[i], comp))
                return i;
        for (var i = 0; i < extras.Count; i++)
            if (string.Equals(extras[i].Name, comp.Name, StringComparison.Ordinal))
                return i;
        return -1;
    }

    /// <summary>Symbolic state codes: initial state = 0, remaining states in <c>States</c> enumeration order.</summary>
    public static Dictionary<AbstractState, int> SymbolicStateCodes(DeterministicFiniteAutomaton automaton)
    {
        var codes = new Dictionary<AbstractState, int>();
        if (automaton.InitialState is null)
            return codes;
        codes[automaton.InitialState] = 0;
        foreach (var s in automaton.States)
            if (!codes.ContainsKey(s))
                codes[s] = codes.Count;
        return codes;
    }

    private static T ReadInternal<T>(SymbolicSupervisor sup, string name)
    {
        var t = typeof(SymbolicSupervisor);
        var value = t.GetProperty(name, InternalInstance)?.GetValue(sup)
                    ?? t.GetField("_" + char.ToLowerInvariant(name[0]) + name[1..], InternalInstance)?.GetValue(sup);
        if (value is T typed)
            return typed;
        throw new NotSupportedException(
            $"Direct BDD encoding requires the internal member '{name}' of UltraDES.Symbolic.SymbolicSupervisor, " +
            "which was not found in the referenced UltraDES version. Use SymbolicSupervisorEncoding.ExplicitAutomaton instead.");
    }

    public static DirectBddModel Compile(
        IReadOnlyList<SymbolicSupervisor> supervisors,
        IReadOnlyList<DeterministicFiniteAutomaton> plants,
        IReadOnlyList<DeterministicFiniteAutomaton> extras,
        IReadOnlyList<DesAutomatonModel> plantModels,
        IReadOnlyList<DesAutomatonModel> extraModels,
        IReadOnlyList<DesEventModel> controllableEvents,
        Func<AbstractEvent, DesEventModel?> eventLookup)
    {
        _ = eventLookup;
        // 1. Bits: plants first, then extra components.
        var bits = new List<DirectBddBit>();
        var componentBitStart = new Dictionary<DesAutomatonModel, (int Start, int Count)>();

        void AddComponentBits(DeterministicFiniteAutomaton automaton, DesAutomatonModel model)
        {
            if (componentBitStart.ContainsKey(model))
                return;
            var codes = SymbolicStateCodes(automaton);
            var n = codes.Count;
            var bitCount = 0;
            while ((1 << bitCount) < n)
                bitCount++;
            var start = bits.Count;
            for (var j = 0; j < bitCount; j++)
            {
                var shift = bitCount - 1 - j;
                var states = model.States
                    .Where(s => codes.TryGetValue(s.SourceState, out var code) && ((code >> shift) & 1) != 0)
                    .ToArray();
                bits.Add(new DirectBddBit(bits.Count, model, j, states));
            }
            componentBitStart[model] = (start, bitCount);
        }

        for (var i = 0; i < plants.Count; i++)
            AddComponentBits(plants[i], plantModels[i]);
        for (var i = 0; i < extras.Count; i++)
            AddComponentBits(extras[i], extraModels[i]);

        DesAutomatonModel ResolveComponent(DeterministicFiniteAutomaton comp)
        {
            var p = FindPlantIndex(comp, plants);
            if (p >= 0)
                return plantModels[p];
            var x = FindExtraIndex(comp, extras);
            if (x >= 0)
                return extraModels[x];
            throw new InvalidOperationException($"Component automaton '{comp.Name}' of a symbolic supervisor could not be mapped to a tracked PLC automaton.");
        }

        // 2. Shared node table.
        var table = new NodeTable();
        var roots = new Dictionary<DesEventModel, int>();
        foreach (var c in controllableEvents)
            roots[c] = 0;

        foreach (var sup in supervisors)
        {
            var manager = sup.Manager;
            var bitCount = ReadInternal<int[]>(sup, "BitCount");
            var firstVar = ReadInternal<int[]>(sup, "FirstVar");
            var guards = ReadInternal<int[]>(sup, "ControllableGuards");

            var varToBit = new Dictionary<int, int>();
            for (var i = 0; i < sup.Automata.Count; i++)
            {
                var model = ResolveComponent(sup.Automata[i]);
                var (start, count) = componentBitStart[model];
                if (count != bitCount[i])
                    throw new InvalidOperationException($"Component automaton '{sup.Automata[i].Name}' has inconsistent state encodings across symbolic supervisors.");
                for (var j = 0; j < count; j++)
                    varToBit[firstVar[i] + 2 * j] = start + j;
            }

            var eventIndex = new Dictionary<AbstractEvent, int>();
            for (var i = 0; i < sup.Events.Count; i++)
                eventIndex[sup.Events[i]] = i;

            foreach (var c in controllableEvents)
            {
                if (!eventIndex.TryGetValue(c.SourceEvent, out var idx))
                    continue;
                // Guard G_e holds iff e is enabled by supervision; disablement is its negation.
                var disabledRoot = table.Import(manager, guards[idx], negated: true, varToBit);
                roots[c] = table.Or(roots[c], disabledRoot);
            }
        }

        var (nodes, remap) = table.Compact(roots.Values);
        var remappedRoots = roots.ToDictionary(kv => kv.Key, kv => remap[kv.Value]);

        return new DirectBddModel
        {
            Bits = bits,
            Nodes = nodes,
            Roots = remappedRoots,
            ExtraComponents = extraModels
        };
    }

    private sealed class NodeTable
    {
        private readonly List<DirectBddNode> _nodes = [new(0, 0, 0), new(0, 1, 1)];
        private readonly Dictionary<(int, int, int), int> _unique = new();
        private readonly Dictionary<(BddManager, int, bool), int> _importMemo = new(ReferenceTupleComparer.Instance);
        private readonly Dictionary<(int, int), int> _orMemo = new();

        public int Mk(int var, int low, int high)
        {
            if (low == high)
                return low;
            if (_unique.TryGetValue((var, low, high), out var existing))
                return existing;
            _nodes.Add(new DirectBddNode(var, low, high));
            var id = _nodes.Count - 1;
            _unique[(var, low, high)] = id;
            return id;
        }

        public int Import(BddManager manager, int node, bool negated, Dictionary<int, int> varToBit)
        {
            if (node < 2)
                return (node == 1) != negated ? 1 : 0;
            if (_importMemo.TryGetValue((manager, node, negated), out var memo))
                return memo;

            var level = manager.VariableOf(node);
            if (!varToBit.TryGetValue(level, out var bit))
                throw new InvalidOperationException($"The BDD of a symbolic supervisor tests variable {level}, which is not a current-state variable of a component automaton.");

            var low = Import(manager, manager.Low(node), negated, varToBit);
            var high = Import(manager, manager.High(node), negated, varToBit);
            var result = Mk(bit, low, high);
            _importMemo[(manager, node, negated)] = result;
            return result;
        }

        public int Or(int a, int b)
        {
            if (a == 1 || b == 1) return 1;
            if (a == 0) return b;
            if (b == 0) return a;
            if (a == b) return a;
            if (a > b) (a, b) = (b, a);
            if (_orMemo.TryGetValue((a, b), out var memo)) return memo;

            var na = _nodes[a];
            var nb = _nodes[b];
            int result;
            if (na.Var == nb.Var)
                result = Mk(na.Var, Or(na.Low, nb.Low), Or(na.High, nb.High));
            else if (na.Var < nb.Var)
                result = Mk(na.Var, Or(na.Low, b), Or(na.High, b));
            else
                result = Mk(nb.Var, Or(a, nb.Low), Or(a, nb.High));
            _orMemo[(a, b)] = result;
            return result;
        }

        /// <summary>Keeps only nodes reachable from the roots and renumbers them so children precede parents.</summary>
        public (List<DirectBddNode> Nodes, Dictionary<int, int> Remap) Compact(IEnumerable<int> roots)
        {
            var remap = new Dictionary<int, int> { [0] = 0, [1] = 1 };
            var ordered = new List<DirectBddNode>();

            void Visit(int n)
            {
                if (remap.ContainsKey(n))
                    return;
                var node = _nodes[n];
                Visit(node.Low);
                Visit(node.High);
                remap[n] = ordered.Count + 2;
                ordered.Add(new DirectBddNode(node.Var, remap[node.Low], remap[node.High]));
            }

            foreach (var r in roots.OrderBy(r => r))
                Visit(r);
            return (ordered, remap);
        }

        private sealed class ReferenceTupleComparer : IEqualityComparer<(BddManager, int, bool)>
        {
            public static readonly ReferenceTupleComparer Instance = new();
            public bool Equals((BddManager, int, bool) x, (BddManager, int, bool) y) =>
                ReferenceEquals(x.Item1, y.Item1) && x.Item2 == y.Item2 && x.Item3 == y.Item3;
            public int GetHashCode((BddManager, int, bool) obj) =>
                HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Item1), obj.Item2, obj.Item3);
        }
    }
}
