using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>Reduced multi-valued decision diagram of the drain action over tracked component states.</summary>
internal sealed class ShieldDrainDiagram
{
    public sealed record Node(int Component, int[] Children);

    public List<Node> Nodes { get; } = [];
    public int Root { get; private set; }
    public int[] Order { get; private set; } = [];
    public int EdgeCount => Nodes.Sum(n => n.Children.Length);

    public static ShieldDrainDiagram Build(ShieldDrainAnalysis analysis)
    {
        var all = Enumerable.Range(0, analysis.Components.Length).ToArray();
        ShieldDrainDiagram? best = null;
        foreach (var order in CandidateOrders(analysis, all))
        {
            var d = BuildOrder(analysis, order);
            if (best is null || d.EdgeCount < best.EdgeCount || (d.EdgeCount == best.EdgeCount && d.Nodes.Count < best.Nodes.Count))
                best = d;
        }
        return best!;
    }

    private static IEnumerable<int[]> CandidateOrders(ShieldDrainAnalysis analysis, int[] all)
    {
        yield return all;
        yield return all.Reverse().ToArray();
        yield return all.OrderBy(i => analysis.Components[i].States.Count).ToArray();
        yield return all.OrderByDescending(i => analysis.Components[i].States.Count).ToArray();
    }

    private static ShieldDrainDiagram BuildOrder(ShieldDrainAnalysis analysis, int[] order)
    {
        var diagram = new ShieldDrainDiagram { Order = order };
        var unique = new Dictionary<string, int>();

        int Build(int level, List<int> states)
        {
            var values = states.Select(s => analysis.DrainAction[s]).Distinct().ToList();
            if (values.Count == 1) return -(values[0] + 1);
            var component = order[level];
            var count = analysis.Components[component].States.Count;
            var children = new int[count];
            var present = new List<int>();
            for (var v = 0; v < count; v++)
            {
                var sub = states.Where(s => analysis.Nodes[s].Local[component] == v).ToList();
                if (sub.Count == 0) children[v] = int.MinValue;
                else
                {
                    children[v] = Build(level + 1, sub);
                    present.Add(children[v]);
                }
            }
            var fill = present.GroupBy(c => c).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
            for (var v = 0; v < count; v++)
                if (children[v] == int.MinValue) children[v] = fill;
            var key = component + ":" + string.Join(",", children);
            if (unique.TryGetValue(key, out var id)) return id;
            id = diagram.Nodes.Count;
            diagram.Nodes.Add(new Node(component, children));
            unique[key] = id;
            return id;
        }

        diagram.Root = Build(0, Enumerable.Range(0, analysis.Nodes.Count).ToList());
        return diagram;
    }
}
