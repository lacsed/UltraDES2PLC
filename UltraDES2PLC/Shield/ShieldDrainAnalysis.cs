using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>Reachable closed-loop graph, distance drain action, attractor and rank, computed offline in C#.</summary>
internal sealed class ShieldDrainAnalysis
{
    internal sealed class Node
    {
        public required int[] Local { get; init; }
        public required string Key { get; init; }
        public bool Marked { get; set; }
        public Dictionary<DesEventModel, int> Next { get; } = [];
    }

    public List<Node> Nodes { get; } = [];
    public DesAutomatonModel[] Components { get; }
    public int[] Distance { get; private set; } = [];
    public int[] DrainAction { get; private set; } = [];
    public int?[] Rank { get; private set; } = [];
    public int[] AttractorAction { get; private set; } = [];
    public int UncoveredStates { get; private set; }
    public int RankViolations { get; private set; }
    public int MaxRank { get; private set; }
    public int MarkedCount { get; private set; }

    private readonly DesControlModel _model;

    private ShieldDrainAnalysis(DesControlModel model)
    {
        _model = model;
        Components = model.Supervisors.Concat(model.Plants).ToArray();
    }

    public static ShieldDrainAnalysis Compute(DesControlModel model)
    {
        var a = new ShieldDrainAnalysis(model);
        a.BuildGraph();
        a.ComputeDistances();
        a.ComputeDrain();
        a.ComputeAttractor();
        a.VerifyRankDescent();
        return a;
    }

    private Dictionary<DesAutomatonModel, Dictionary<(int, DesEventModel), int>> _delta = [];

    private void BuildGraph()
    {
        foreach (var c in Components)
        {
            var map = new Dictionary<(int, DesEventModel), int>();
            foreach (var t in c.AllTransitions) map[(t.Origin.Index, t.Trigger)] = t.Destination.Index;
            _delta[c] = map;
        }
        // BFS identity is the tuple of local state indices. The textual key is only for export and
        // comparison between encodings, and can collide when two components share a name.
        var index = new Dictionary<string, int>();
        var initial = Components.Select(c => c.InitialState.Index).ToArray();
        var start = new Node { Local = initial, Key = KeyOf(initial) };
        index[string.Join(",", initial)] = 0;
        Nodes.Add(start);
        var queue = new Queue<int>();
        queue.Enqueue(0);
        while (queue.Count > 0)
        {
            var s = queue.Dequeue();
            var node = Nodes[s];
            foreach (var e in _model.Events)
            {
                if (!Enabled(node.Local, e)) continue;
                var next = (int[])node.Local.Clone();
                for (var i = 0; i < Components.Length; i++)
                    if (_delta[Components[i]].TryGetValue((node.Local[i], e), out var d)) next[i] = d;
                var id = string.Join(",", next);
                if (!index.TryGetValue(id, out var t))
                {
                    t = Nodes.Count;
                    index[id] = t;
                    Nodes.Add(new Node { Local = next, Key = KeyOf(next) });
                    queue.Enqueue(t);
                }
                node.Next[e] = t;
            }
        }
        SupervisorFlagsSuffice = CheckSupervisorFlags();
        MarkStates();
    }

    /// <summary>
    /// True when there is one explicit supervisor and its local state determines the closed-loop state:
    /// each supervisor state corresponds to exactly one reachable tuple. Only then can the drain lookup
    /// and the marked test use the supervisor flags alone.
    /// </summary>
    public bool SupervisorFlagsSuffice { get; private set; }

    private bool CheckSupervisorFlags()
    {
        if (_model.DirectBdd is not null || _model.Supervisors.Count != 1) return false;
        var seen = new HashSet<int>();
        foreach (var n in Nodes)
            if (!seen.Add(n.Local[0])) return false;
        return seen.Count == Nodes.Count;
    }

    private bool Enabled(int[] local, DesEventModel e)
    {
        var participates = false;
        for (var i = 0; i < Components.Length; i++)
        {
            var c = Components[i];
            if (!c.AlphabetSet.Contains(e)) continue;
            participates = true;
            if (!_delta[c].ContainsKey((local[i], e))) return false;
        }
        if (!participates) return false;
        if (e.IsControllable && _model.DirectBdd is { } bdd && BddDisabled(bdd, local, e)) return false;
        return true;
    }

    private bool BddDisabled(DirectBddModel bdd, int[] local, DesEventModel e)
    {
        var root = bdd.RootOf(e);
        var node = root;
        while (node > 1)
        {
            var n = bdd.Nodes[node - 2];
            var bit = bdd.Bits[n.Var];
            var ci = Array.IndexOf(Components, bit.Component);
            var state = Components[ci].States[local[ci]];
            node = bit.StatesWithBitSet.Contains(state) ? n.High : n.Low;
        }
        return node == 1;
    }

    private string KeyOf(int[] local)
    {
        // Canonical key: component=label pairs sorted by component name, so explicit and direct BDD agree.
        var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < Components.Length; i++)
        {
            var c = Components[i];
            var label = c.States[local[i]].RawName;
            if (c.IsSupervisor && _model.DirectBdd is null && _model.Supervisors.Count == 1 && label.Contains('|'))
            {
                var names = SupervisorComponentNames(c.RawName);
                var labels = SplitLabels(label);
                if (names is not null && names.Length == labels.Count)
                {
                    for (var j = 0; j < names.Length; j++) pairs[names[j]] = labels[j];
                    continue;
                }
            }
            pairs[c.RawName] = label;
        }
        return string.Join(";", pairs.Select(kv => kv.Key + "=" + kv.Value));
    }

    private static string[]? SupervisorComponentNames(string raw)
    {
        var open = raw.IndexOf('(');
        var close = raw.LastIndexOf(')');
        if (open < 0 || close <= open) return null;
        return raw[(open + 1)..close].Split("||", StringSplitOptions.None);
    }

    private static List<string> SplitLabels(string label)
    {
        var result = new List<string>();
        var depth = 0;
        var current = new System.Text.StringBuilder();
        foreach (var ch in label)
        {
            if (ch == '(') depth++;
            if (ch == ')') depth--;
            if (ch == '|' && depth == 0) { result.Add(current.ToString()); current.Clear(); }
            else current.Append(ch);
        }
        result.Add(current.ToString());
        return result;
    }

    private void MarkStates()
    {
        // Explicit monolithic supervisor: its own marking. Otherwise the closed-loop state is marked
        // when every tracked component is in a marked local state.
        // A single supervisor carries the closed-loop marking only when it identifies the closed-loop state.
        // A reduced supervisor can share one state with tuples whose plants differ in marking.
        var mono = _model.DirectBdd is null && _model.Supervisors.Count == 1 && SupervisorFlagsSuffice ? _model.Supervisors[0] : null;
        foreach (var n in Nodes)
        {
            n.Marked = mono is not null
                ? mono.States[n.Local[0]].IsMarked
                : Components.Select((c, i) => c.States[n.Local[i]].IsMarked).All(m => m);
        }
        MarkedCount = Nodes.Count(n => n.Marked);
    }

    private void ComputeDistances()
    {
        var pred = new List<int>[Nodes.Count];
        for (var i = 0; i < pred.Length; i++) pred[i] = [];
        for (var s = 0; s < Nodes.Count; s++)
            foreach (var t in Nodes[s].Next.Values) pred[t].Add(s);
        var d = Enumerable.Repeat(-1, Nodes.Count).ToArray();
        var q = new Queue<int>();
        for (var s = 0; s < Nodes.Count; s++)
            if (Nodes[s].Marked) { d[s] = 0; q.Enqueue(s); }
        while (q.Count > 0)
        {
            var t = q.Dequeue();
            foreach (var s in pred[t])
                if (d[s] < 0) { d[s] = d[t] + 1; q.Enqueue(s); }
        }
        Distance = d;
    }

    private List<DesEventModel> SafeCtrl(int s) => _model.ControllableEvents.Where(e => Nodes[s].Next.ContainsKey(e)).ToList();
    private List<DesEventModel> Unctrl(int s) => _model.UncontrollableEvents.Where(e => Nodes[s].Next.ContainsKey(e)).ToList();

    private int ActionIndexOf(DesEventModel e)
    {
        var i = 0;
        foreach (var c in _model.ControllableEvents) { i++; if (ReferenceEquals(c, e)) return i; }
        return 0;
    }

    private void ComputeDrain()
    {
        var action = new int[Nodes.Count];
        for (var s = 0; s < Nodes.Count; s++)
        {
            if (Nodes[s].Marked) continue;
            var ctrl = SafeCtrl(s);
            var pick = ctrl.FirstOrDefault(e => Distance[Nodes[s].Next[e]] < Distance[s]);
            if (pick is null && !Unctrl(s).Any(e => Distance[Nodes[s].Next[e]] < Distance[s]))
                pick = ctrl.FirstOrDefault(e => Distance[Nodes[s].Next[e]] <= Distance[s]);
            action[s] = pick is null ? 0 : ActionIndexOf(pick);
        }
        DrainAction = action;
    }

    private void ComputeAttractor()
    {
        var n = Nodes.Count;
        var pred = new List<int>[n];
        for (var i = 0; i < n; i++) pred[i] = [];
        var missing = new int[n];
        for (var s = 0; s < n; s++)
        {
            var u = Unctrl(s);
            missing[s] = u.Count;
            foreach (var e in u.Count > 0 ? u : SafeCtrl(s))
                pred[Nodes[s].Next[e]].Add(s);
        }
        var rank = new int?[n];
        var q = new Queue<int>();
        for (var s = 0; s < n; s++)
            if (Nodes[s].Marked) { rank[s] = 0; q.Enqueue(s); }
        while (q.Count > 0)
        {
            var t = q.Dequeue();
            foreach (var s in pred[t])
            {
                if (rank[s] is not null) continue;
                if (missing[s] > 0)
                {
                    missing[s]--;
                    if (missing[s] > 0) continue;
                }
                rank[s] = rank[t] + 1;
                q.Enqueue(s);
            }
        }
        Rank = rank;
        var action = new int[n];
        for (var s = 0; s < n; s++)
        {
            if (rank[s] is not int r || r == 0) continue;
            if (Unctrl(s).Count > 0) continue;
            var pick = SafeCtrl(s).FirstOrDefault(e => rank[Nodes[s].Next[e]] == r - 1);
            action[s] = pick is null ? 0 : ActionIndexOf(pick);
        }
        AttractorAction = action;
        UncoveredStates = rank.Count(r => r is null);
        MaxRank = rank.Where(r => r is not null).Select(r => r!.Value).DefaultIfEmpty(0).Max();
    }

    private void VerifyRankDescent()
    {
        var bad = 0;
        for (var s = 0; s < Nodes.Count; s++)
        {
            if (Nodes[s].Marked || Rank[s] is not int r) continue;
            foreach (var e in Unctrl(s))
                if (!(Rank[Nodes[s].Next[e]] < r)) bad++;
            var a = DrainAction[s];
            if (a > 0)
            {
                var ev = _model.ControllableEvents[a - 1];
                if (!Nodes[s].Next.TryGetValue(ev, out var t) || !(Rank[t] < r)) bad++;
            }
            else if (Unctrl(s).Count == 0) bad++;
        }
        RankViolations = bad;
    }
}
