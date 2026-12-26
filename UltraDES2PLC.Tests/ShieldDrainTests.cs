using System.Text.Json;
using UltraDES;
using Xunit;

namespace UltraDES2PLC.Tests;

public class ShieldDrainTests
{
    private const string InterfaceDir = "/workspace/rl-seds/topico2/interface";
    private const string QDir = "/workspace/shield-review/qiface";

    private static (DeterministicFiniteAutomaton[] Plants, DeterministicFiniteAutomaton[] Specs, Event[] Events) Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var evMap = new Dictionary<string, Event>();
        foreach (var e in root.GetProperty("events").EnumerateArray())
            evMap[e.GetProperty("name").GetString()!] = new Event(e.GetProperty("name").GetString()!,
                e.GetProperty("controllable").GetBoolean() ? Controllability.Controllable : Controllability.Uncontrollable);
        var plants = new List<DeterministicFiniteAutomaton>();
        var specs = new List<DeterministicFiniteAutomaton>();
        foreach (var c in root.GetProperty("components").EnumerateArray())
        {
            var marked = c.GetProperty("marked").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
            var states = c.GetProperty("states").EnumerateArray().ToDictionary(x => x.GetString()!,
                x => new State(x.GetString()!, marked.Contains(x.GetString()!) ? Marking.Marked : Marking.Unmarked));
            var tr = c.GetProperty("transitions").EnumerateArray()
                .Select(t => new Transition(states[t[0].GetString()!], evMap[t[1].GetString()!], states[t[2].GetString()!])).ToArray();
            var automaton = new DeterministicFiniteAutomaton(tr, states[c.GetProperty("initial").GetString()!], c.GetProperty("name").GetString()!);
            (c.GetProperty("role").GetString() == "plant" ? plants : specs).Add(automaton);
        }
        return (plants.ToArray(), specs.ToArray(), root.GetProperty("events").EnumerateArray().Select(e => evMap[e.GetProperty("name").GetString()!]).ToArray());
    }

    private static PLCprogram Program(string model, bool bdd)
    {
        var (plants, specs, events) = Load(Path.Combine(InterfaceDir, model + ".json"));
        return bdd
            ? new PLCprogram(DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null), plants, events,
                new PlcGenerationOptions { SymbolicSupervisorEncoding = SymbolicSupervisorEncoding.DirectBdd })
            : new PLCprogram([DeterministicFiniteAutomaton.MonolithicSupervisor(plants, specs, true)], plants, events);
    }

    [Theory]
    [InlineData("pequena_fabrica", 12, 6)]
    [InlineData("cluster_tool_n2", 45, 21)]
    [InlineData("cluster_tool_n3", 419, 52)]
    public void ExplicitAndDirectBddAttractorAgree(string model, int states, int maxRank)
    {
        var options = new ShieldGenerationOptions { NonblockingMode = ShieldNonblockingMode.DeadlineDrain, DrainDeadlineScans = 50 };
        var explicitShield = Program(model, false).GenerateShield(options);
        var bddShield = Program(model, true).GenerateShield(options);
        Assert.Equal(states, explicitShield.DrainStateCount);
        Assert.Equal(states, explicitShield.DrainAttractorCount);
        Assert.Equal(maxRank, explicitShield.DrainMaxRank);
        Assert.Equal(explicitShield.DrainStateCount, bddShield.DrainStateCount);
        Assert.Equal(explicitShield.DrainMaxRank, bddShield.DrainMaxRank);
        var left = explicitShield.DrainTable.ToDictionary(t => t.Key);
        var right = bddShield.DrainTable.ToDictionary(t => t.Key);
        Assert.Equal(left.Count, right.Count);
        foreach (var (key, row) in left)
        {
            Assert.True(right.TryGetValue(key, out var other), key);
            Assert.Equal(row.Marked, other.Marked);
            Assert.Equal(row.Distance, other.Distance);
            Assert.Equal(row.DrainAction, other.DrainAction);
            Assert.Equal(row.Rank, other.Rank);
        }
    }

    [Fact]
    public void ModeOffKeepsGeneratedStructuredTextUnchanged()
    {
        var plc = Program("cluster_tool_n2", false);
        var baseline = plc.ToShieldStructuredText();
        var off = plc.ToShieldStructuredText(new ShieldGenerationOptions { NonblockingMode = ShieldNonblockingMode.None, DrainDeadlineScans = 10 });
        Assert.Equal(baseline, off);
        Assert.DoesNotContain("dr_prazo", baseline);
    }

    [Fact]
    public void DeadlineMustBePositive()
    {
        var options = new ShieldGenerationOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => options.DrainDeadlineScans = 0);
    }

    private sealed class RunStats
    {
        public int Forbidden;
        public int Returns;
        public int MaxGap;
        public int Scans;
    }

    private static RunStats Simulate(string model, bool bdd, int k, string policy, int scans, int seed, string? qPolicy = null)
    {
        var art = Program(model, bdd).GenerateShield(new ShieldGenerationOptions
        {
            NonblockingMode = ShieldNonblockingMode.DeadlineDrain,
            DrainDeadlineScans = k
        });
        var sim = StructuredTextSimulator.Parse(art.StructuredText);
        var controllable = art.Events.Where(e => e.IsControllable).OrderBy(e => e.ActionIndex).ToArray();
        var uncontrollable = art.Events.Where(e => !e.IsControllable).ToArray();
        sim.SetBool("RESET", true);
        sim.ExecuteScan();
        sim.SetBool("RESET", false);

        Dictionary<string, string?>? table = null;
        List<string>? qOrder = null;
        if (qPolicy is not null)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(QDir, model + ".json")));
            var pol = doc.RootElement.GetProperty("policies").GetProperty(qPolicy);
            qOrder = pol.GetProperty("controllable_events").EnumerateArray().Select(x => x.GetString()!).ToList();
            table = [];
            foreach (var row in pol.GetProperty("table").EnumerateArray())
            {
                var tuple = string.Join(",", row.GetProperty("tuple").EnumerateArray().Select(x => x.GetInt32()));
                var action = row.GetProperty("action");
                table[tuple] = action.ValueKind == JsonValueKind.Null ? null : action.GetString();
            }
        }

        var rng = new Random(seed);
        var stats = new RunStats { Scans = scans };
        var gap = 0;
        var wasMarked = true;
        var sensor = uncontrollable.ToDictionary(u => u.Name, _ => false);
        for (var scan = 0; scan < scans; scan++)
        {
            foreach (var u in uncontrollable)
            {
                var high = rng.NextDouble() < 0.35;
                if (high && sensor[u.Name]) high = false;
                sensor[u.Name] = high;
                sim.SetBool(u.InputVariable!, high);
            }

            var enabled = controllable.Where(c => sim.GetBool(c.EnabledVariable!)).ToArray();
            int proposal;
            if (policy == "adversarial")
            {
                var disabled = controllable.Where(c => !sim.GetBool(c.EnabledVariable!)).ToArray();
                proposal = disabled.Length > 0 ? disabled[rng.Next(disabled.Length)].ActionIndex : controllable[rng.Next(controllable.Length)].ActionIndex;
            }
            else if (policy == "same")
            {
                proposal = enabled.Length > 0 ? enabled[0].ActionIndex : 1;
            }
            else if (policy == "q")
            {
                proposal = 0;
                var key = TupleKey(art, sim, model);
                if (table!.TryGetValue(key, out var action) && action is not null)
                    proposal = controllable.First(c => c.Name == action).ActionIndex;
            }
            else proposal = 0;

            var enabledBefore = controllable.ToDictionary(c => c.Name, c => sim.GetBool(c.EnabledVariable!));
            sim.SetInt("proposal", proposal);
            sim.ExecuteScan();
            var active = sim.GetInt("active_ev");
            if (active != 0)
            {
                var ev = art.Events.First(e => e.Id == active);
                if (ev.IsControllable && !enabledBefore[ev.Name]) stats.Forbidden++;
            }
            var marked = sim.GetBool("dr_marked");
            if (marked)
            {
                if (!wasMarked) stats.Returns++;
                gap = 0;
            }
            else gap++;
            stats.MaxGap = Math.Max(stats.MaxGap, gap);
            wasMarked = marked;
        }
        return stats;
    }

    private static string TupleKey(ShieldArtifact art, StructuredTextSimulator sim, string model)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(InterfaceDir, model + ".json")));
        var comps = doc.RootElement.GetProperty("components").EnumerateArray().ToList();
        var tuple = new int[comps.Count];
        var filled = new bool[comps.Count];
        foreach (var obs in art.Observations)
        {
            var idx = comps.FindIndex(c => c.GetProperty("name").GetString() == obs.AutomatonName);
            if (idx < 0) continue;
            var labels = comps[idx].GetProperty("states").EnumerateArray().Select(x => x.GetString()!).ToList();
            tuple[idx] = labels.IndexOf(obs.StateLabels[sim.GetInt(obs.Variable)]);
            filled[idx] = true;
        }
        if (filled.All(f => f)) return string.Join(",", tuple);
        var sup = art.Observations.First(o => o.StateLabels[0].Contains('|'));
        var parts = sup.StateLabels[sim.GetInt(sup.Variable)].Split('|');
        // FMS last label may contain commas inside parentheses; split carefully.
        var labels2 = Split(sup.StateLabels[sim.GetInt(sup.Variable)]);
        for (var i = 0; i < comps.Count; i++)
        {
            var labels = comps[i].GetProperty("states").EnumerateArray().Select(x => x.GetString()!).ToList();
            tuple[i] = labels.IndexOf(labels2[i]);
        }
        return string.Join(",", tuple);
    }

    private static List<string> Split(string label)
    {
        var result = new List<string>();
        var depth = 0;
        var current = "";
        foreach (var ch in label)
        {
            if (ch == '(') depth++;
            if (ch == ')') depth--;
            if (ch == '|' && depth == 0) { result.Add(current); current = ""; }
            else current += ch;
        }
        result.Add(current);
        return result;
    }

    [Theory]
    [InlineData("pequena_fabrica", false, 10)]
    [InlineData("pequena_fabrica", true, 50)]
    [InlineData("cluster_tool_n2", false, 10)]
    [InlineData("cluster_tool_n2", true, 200)]
    [InlineData("cluster_tool_n3", false, 50)]
    public void DrainPreservesSafetyAndReturnsToMarked(string model, bool bdd, int k)
    {
        foreach (var policy in new[] { "adversarial", "same" })
        {
            var stats = Simulate(model, bdd, k, policy, 4000, 7);
            Assert.Equal(0, stats.Forbidden);
            Assert.True(stats.Returns > 0, $"{model} {policy} K={k} returns={stats.Returns}");
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(50)]
    [InlineData(200)]
    [InlineData(500)]
    public void VaryingDeadlineStillReturns(int k)
    {
        var stats = Simulate("cluster_tool_n2", true, k, "adversarial", Math.Max(6000, k * 20), 11);
        Assert.Equal(0, stats.Forbidden);
        Assert.True(stats.Returns > 0, $"K={k} returns={stats.Returns}");
    }

    [Theory]
    [InlineData("pequena_fabrica")]
    [InlineData("cluster_tool_n2")]
    [InlineData("cluster_tool_n3")]
    public void ProtectedQReturnsUnderDrain(string model)
    {
        var stats = Simulate(model, false, 50, "q", 8000, 3, "q_escudo_seed0");
        Assert.Equal(0, stats.Forbidden);
        Assert.True(stats.Returns > 0, $"{model} Q returns={stats.Returns}");
    }
}
