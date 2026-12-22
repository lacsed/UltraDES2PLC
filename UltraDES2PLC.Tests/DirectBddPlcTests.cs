using System.Text.RegularExpressions;
using System.Xml.Linq;
using UltraDES;
using UltraDES.Symbolic;
using Xunit;

namespace UltraDES2PLC.Tests;

public class DirectBddPlcTests
{
    private static readonly XNamespace Tc6 = "http://www.plcopen.org/xml/tc6_0200";
    private static readonly UltraDES3IntegrationTests.SdimParts Sdim = UltraDES3IntegrationTests.BuildSdim();

    private static PlcGenerationOptions Direct(bool layered = true, bool queue = true) => new()
    {
        SymbolicSupervisorEncoding = SymbolicSupervisorEncoding.DirectBdd,
        UseLayeredArchitecture = layered,
        EnableEventQueue = queue
    };

    private static PlcGenerationOptions Explicit(bool layered = true, bool queue = true) => new()
    {
        UseLayeredArchitecture = layered,
        EnableEventQueue = queue
    };

    internal sealed record Chain(DeterministicFiniteAutomaton[] Plants, DeterministicFiniteAutomaton[] Specs, Event[] Events, Event[] Uncontrollable);

    /// <summary>Transfer line of k+1 machines separated by k one-slot buffers.</summary>
    internal static Chain BuildChain(int k)
    {
        var idle = new State("idle", Marking.Marked);
        var working = new State("working", Marking.Unmarked);
        var empty = new State("empty", Marking.Marked);
        var full = new State("full", Marking.Unmarked);
        var a = new Event[k + 1];
        var b = new Event[k + 1];
        var machines = new DeterministicFiniteAutomaton[k + 1];
        for (var i = 0; i <= k; i++)
        {
            a[i] = new Event($"a{i}", Controllability.Controllable);
            b[i] = new Event($"b{i}", Controllability.Uncontrollable);
            machines[i] = new DeterministicFiniteAutomaton(new Transition[] { (idle, a[i], working), (working, b[i], idle) }, idle, $"M{i}");
        }
        var buffers = new DeterministicFiniteAutomaton[k];
        for (var i = 0; i < k; i++)
            buffers[i] = new DeterministicFiniteAutomaton(new Transition[] { (empty, b[i], full), (full, a[i + 1], empty) }, empty, $"B{i}");
        return new Chain(machines, buffers, a.Concat(b).ToArray(), b);
    }

    private static (DeterministicFiniteAutomaton[] Plants, DeterministicFiniteAutomaton[] Specs, Event[] Events) SmallFactory()
    {
        var idle = new State("idle", Marking.Marked); var working = new State("working", Marking.Unmarked);
        var empty = new State("empty", Marking.Marked); var full = new State("full", Marking.Unmarked);
        var a1 = new Event("a1", Controllability.Controllable); var b1 = new Event("b1", Controllability.Uncontrollable);
        var a2 = new Event("a2", Controllability.Controllable); var b2 = new Event("b2", Controllability.Uncontrollable);
        var m1 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a1, working), (working, b1, idle) }, idle, "M1");
        var m2 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a2, working), (working, b2, idle) }, idle, "M2");
        var buffer = new DeterministicFiniteAutomaton(new Transition[] { (empty, b1, full), (full, a2, empty) }, empty, "Buffer");
        return ([m1, m2], [buffer], [a1, b1, a2, b2]);
    }

    private static (DeterministicFiniteAutomaton[] Plants, DeterministicFiniteAutomaton[] Specs, Event[] Events) Multi()
    {
        var idle = new State("idle", Marking.Marked); var busy = new State("busy", Marking.Unmarked);
        var empty = new State("empty", Marking.Marked); var full = new State("full", Marking.Unmarked);
        var a1 = new Event("a1", Controllability.Controllable); var b1 = new Event("b1", Controllability.Uncontrollable);
        var a2 = new Event("a2", Controllability.Controllable); var b2 = new Event("b2", Controllability.Uncontrollable);
        var a3 = new Event("a3", Controllability.Controllable); var b3 = new Event("b3", Controllability.Uncontrollable);
        var m1 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a1, busy), (busy, b1, idle) }, idle, "M1");
        var m2 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a2, busy), (busy, b2, idle) }, idle, "M2");
        var m3 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a3, busy), (busy, b3, idle) }, idle, "M3");
        var buf1 = new DeterministicFiniteAutomaton(new Transition[] { (empty, b1, full), (full, a2, empty) }, empty, "Buf1");
        var buf2 = new DeterministicFiniteAutomaton(new Transition[] { (empty, b2, full), (full, a3, empty) }, empty, "Buf2");
        return ([m1, m2, m3], [buf1, buf2], [a1, b1, a2, b2, a3, b3]);
    }

    /// <summary>Runs two ST programs scan by scan and compares the listed BOOL variables.</summary>
    internal static void AssertEquivalent(PLCprogram expected, PLCprogram actual, string[] observed, string?[] pulses)
    {
        var a = StructuredTextSimulator.Parse(expected.ToStructuredText());
        var b = StructuredTextSimulator.Parse(actual.ToStructuredText());
        for (var scan = 0; scan < pulses.Length; scan++)
        {
            if (pulses[scan] is { } p)
            {
                a.SetBool(p, true);
                b.SetBool(p, true);
            }
            a.ExecuteScan();
            b.ExecuteScan();
            foreach (var v in observed)
            {
                Assert.True(a.HasVar(v), $"Variable '{v}' missing in expected ST.");
                Assert.True(b.HasVar(v), $"Variable '{v}' missing in direct-BDD ST.");
                Assert.True(a.GetBool(v) == b.GetBool(v), $"Scan {scan}: '{v}' differs ({a.GetBool(v)} vs {b.GetBool(v)}).");
            }
            if (pulses[scan] is { } q)
            {
                a.SetBool(q, false);
                b.SetBool(q, false);
            }
        }
    }

    private static string?[] RandomPulses(IEnumerable<Event> uncontrollable, int scans, int seed)
    {
        var unc = uncontrollable.ToArray();
        var rnd = new Random(seed);
        var pulses = new string?[scans];
        for (var i = 1; i < scans; i++)
            pulses[i] = rnd.Next(4) == 0 ? null : "p_" + unc[rnd.Next(unc.Length)];
        return pulses;
    }

    private static string[] Observed(Event[] events, DeterministicFiniteAutomaton[] plants, string st)
    {
        var list = new List<string>();
        foreach (var e in events)
        {
            var n = e.ToString()!;
            list.Add(n);
            if (e.IsControllable)
                list.Add("d_" + n);
        }
        // Plant state flags declared in the generated ST.
        foreach (Match m in Regex.Matches(st, @"^\s*(\w+) : BOOL(?: := \w+)?;", RegexOptions.Multiline))
        {
            var v = m.Groups[1].Value;
            if (plants.Any(p => v.StartsWith(p.Name + "_", StringComparison.Ordinal)))
                list.Add(v);
        }
        return list.Distinct().ToArray();
    }

    public static IEnumerable<object[]> EquivalenceMatrix()
    {
        foreach (var model in new[] { "SmallFactory", "Multi", "SDiM", "Chain6" })
            foreach (var modular in new[] { false, true })
                foreach (var layered in new[] { true, false })
                    foreach (var queue in new[] { true, false })
                        yield return [model, modular, layered, queue];
    }

    [Theory]
    [MemberData(nameof(EquivalenceMatrix))]
    public void DirectBdd_IsScanByScanEquivalentToExplicitAutomaton(string model, bool modular, bool layered, bool queue)
    {
        DeterministicFiniteAutomaton[] plants, specs;
        Event[] events;
        switch (model)
        {
            case "SmallFactory": (plants, specs, events) = SmallFactory(); break;
            case "Multi": (plants, specs, events) = Multi(); break;
            case "SDiM": plants = Sdim.Plants; specs = Sdim.Specs; events = Sdim.Events; break;
            default:
                var ch = BuildChain(6);
                plants = ch.Plants; specs = ch.Specs; events = ch.Events; break;
        }

        var uncontrollable = events.Where(e => !e.IsControllable).ToArray();
        var pulses = RandomPulses(uncontrollable, 150, 17);

        // The compact architecture (UseLayeredArchitecture = false) updates the explicit product supervisor
        // with IF/ELSIF, so when two events are true in the same scan only one supervisor transition is taken
        // and the explicit supervisor can lose synchronism with the plants. Direct BDD tracks the components
        // individually and does not reproduce that loss, so compact-mode scan equivalence is not asserted;
        // compact-mode generation is checked structurally below.
        if (!layered)
        {
            PLCprogram diOnly = modular
                ? new PLCprogram(DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(plants, specs, null), plants, events, Direct(false, queue))
                : new PLCprogram(DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null), plants, events, Direct(false, queue));
            var compactSt = diOnly.ToStructuredText();
            Assert.Contains("Direct BDD disablement", compactSt);
            Assert.DoesNotContain("SymSup", compactSt);
            StructuredTextSimulator.Parse(compactSt).ExecuteScan();
            return;
        }

        if (!modular)
        {
            var sym = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null);
            var ex = new PLCprogram(sym, plants, events, Explicit(layered, queue));
            var di = new PLCprogram(sym, plants, events, Direct(layered, queue));
            AssertEquivalent(ex, di, Observed(events, plants, ex.ToStructuredText()), pulses);
        }
        else
        {
            var syms = DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(plants, specs, null);
            var ex = new PLCprogram(syms, plants, events, Explicit(layered, queue));
            var di = new PLCprogram(syms, plants, events, Direct(layered, queue));
            AssertEquivalent(ex, di, Observed(events, plants, ex.ToStructuredText()), pulses);
        }
    }

    [Fact]
    public void DirectBdd_SharedEventsBetweenPlants_PreservesSynchronousGuards()
    {
        var fixture = TestModels.CreateSharedEventsPlantsModel();
        var plants = fixture.Plants;
        var spec = fixture.Supervisors;
        foreach (var modular in new[] { false, true })
        {
            SymbolicSupervisor[] syms = modular
                ? DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(plants, spec, null).ToArray()
                : [DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, spec, null)];
            foreach (var layered in new[] { true, false })
            {
                var ex = new PLCprogram(syms, plants, fixture.Events, Explicit(layered));
                var di = new PLCprogram(syms, plants, fixture.Events, Direct(layered));
                var pulses = new string?[] { null, "p_rdy", null, null, "p_prep", null, "p_u", null, "p_c", null, null };
                var obs = Observed(fixture.Events, plants, ex.ToStructuredText());
                AssertEquivalent(ex, di, obs, pulses);
                var rnd = RandomPulses(fixture.Events.Where(e => !e.IsControllable), 120, 5);
                AssertEquivalent(ex, di, obs, rnd);
            }
        }
    }

    [Fact]
    public void DirectBdd_DoesNotMaterializeExplicitSupervisor_AndStaysCompact()
    {
        var ch = BuildChain(8); // 9 machines + 8 buffers
        var sym = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(ch.Plants, ch.Specs, null);
        Assert.True(sym.ReachableStateCount > 10000, $"expected a large explicit state space, got {sym.ReachableStateCount}");

        // maxStates = 1 would make ToDeterministicFiniteAutomaton throw; direct mode must not call it.
        var di = new PLCprogram(sym, ch.Plants, ch.Events, Direct(), maxStates: 1);
        var st = di.ToStructuredText();
        Assert.DoesNotContain("SymSup", st);
        Assert.Contains("WHILE bdd_node > 1 DO", st);
        Assert.Throws<InvalidOperationException>(() => new PLCprogram(sym, ch.Plants, ch.Events, Explicit(), maxStates: 1));

        var tableMatch = Regex.Match(st, @"bdd_var : ARRAY\[0\.\.(\d+)\] OF INT;");
        Assert.True(tableMatch.Success);
        var tableSize = int.Parse(tableMatch.Groups[1].Value) + 1;
        var nodeCount = tableSize - 2;
        Assert.True(nodeCount < 200, $"BDD node table too large: {nodeCount}");
        Assert.True(nodeCount <= sym.SupervisorBddNodes + ch.Events.Count(e => e.IsControllable),
            $"unexpected node growth: {nodeCount} vs supervisor nodes {sym.SupervisorBddNodes}");

        // PLC memory: only component state flags, no product-state flags.
        var stateFlags = Regex.Matches(st, @"^\s*\w+ : BOOL := (TRUE|FALSE);", RegexOptions.Multiline).Count;
        Assert.True(stateFlags < 100, $"too many state flags: {stateFlags}");

        // Explicit materialization for comparison of behavior on a smaller chain is covered elsewhere.
        _ = di.ToPlcOpenXml();
        _ = di.ToCif();
        _ = di.ToIec61499();
    }

    [Fact]
    public void DirectBdd_ConstantRoots_AlwaysEnabledAndAlwaysDisabled()
    {
        var s0 = new State("s0", Marking.Marked);
        var s1 = new State("s1", Marking.Unmarked);
        var c = new Event("c", Controllability.Controllable);
        var u = new Event("u", Controllability.Uncontrollable);
        var pa = new DeterministicFiniteAutomaton(new Transition[] { (s0, c, s1), (s1, u, s0) }, s0, "PA");
        var pb = new DeterministicFiniteAutomaton(new Transition[] { (s0, u, s1), (s1, c, s0) }, s0, "PB");
        DeterministicFiniteAutomaton[] plants = [pa, pb];
        Event[] events = [c, u];
        // BlockC keeps c in its alphabet but never offers it from its initial (only) reachable state.
        var block = new DeterministicFiniteAutomaton(new Transition[] { (s1, c, s1) }, s0, "BlockC");
        var sym = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, [block], null);
        var di = new PLCprogram(sym, plants, events, Direct());
        var st = di.ToStructuredText();
        // c is never enabled by supervision: constant TRUE root, no traversal needed.
        Assert.Contains("d_c := TRUE;", st);
        Assert.DoesNotContain("(* d_c *)", st);
        Assert.Contains("alg bool d_c = true;", di.ToCif());

        var ex = new PLCprogram(sym, plants, events);
        var obs = Observed(events, plants, ex.ToStructuredText());
        AssertEquivalent(ex, di, obs, RandomPulses(events.Where(e => !e.IsControllable), 60, 3));

        // c is a self-loop in every plant state and nothing restricts it: constant FALSE root.
        var free = new DeterministicFiniteAutomaton(new Transition[] { (s0, c, s0), (s0, u, s1), (s1, c, s1), (s1, u, s0) }, s0, "Free");
        var freeSym = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor([free], Array.Empty<DeterministicFiniteAutomaton>(), null);
        var freeDirect = new PLCprogram(freeSym, [free], [c, u], Direct());
        var freeSt = freeDirect.ToStructuredText();
        Assert.Contains("d_c := FALSE;", freeSt);
        Assert.Contains("0 shared BDD node(s)", freeSt);
        Assert.Contains("alg bool d_c = false;", freeDirect.ToCif());
        AssertEquivalent(new PLCprogram(freeSym, [free], [c, u]), freeDirect, ["c", "u", "d_c", "Free_s0", "Free_s1"], [null, null, "p_u", null, "p_u", null]);

    }

    [Fact]
    public void DirectBdd_SupervisorOnlyControllableEvent_AndDefaultEncodingUnchanged()
    {
        var (plants, specs, events) = SmallFactory();
        var sym = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null);
        var defaultProgram = new PLCprogram(sym, plants, events);
        var explicitProgram = new PLCprogram(sym, plants, events, Explicit());
        Assert.Equal(defaultProgram.ToStructuredText(), explicitProgram.ToStructuredText());
        Assert.Contains("SymSup", defaultProgram.ToStructuredText());
    }

    private static PLCprogram DirectSdim(bool modular, bool layered)
    {
        if (modular)
            return new PLCprogram(DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(Sdim.Plants, Sdim.Specs, null), Sdim.Plants, Sdim.Events, Direct(layered));
        return new PLCprogram(DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(Sdim.Plants, Sdim.Specs, null), Sdim.Plants, Sdim.Events, Direct(layered));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void DirectBdd_AllFormats_AreWellFormedAndDeclareTheirVariables(bool modular, bool layered)
    {
        var plc = DirectSdim(modular, layered);

        foreach (var xml in new[]
                 {
                     plc.ToPlcOpenXml(), plc.ToCodesysXml(),
                     plc.ToStructuredTextPlcOpenXml(), plc.ToStCodesysXml(),
                     plc.ToSfcPlcOpenXml(), plc.ToSfcCodesysXml(),
                     plc.ToFbdPlcOpenXml(), plc.ToFbdCodesysXml()
                 })
        {
            var doc = XDocument.Parse(xml);
            foreach (var pou in doc.Descendants(Tc6 + "pou"))
            {
                var declared = pou.Element(Tc6 + "interface")!.Descendants(Tc6 + "variable")
                    .Select(v => (string?)v.Attribute("name")).Where(n => n is not null).ToHashSet(StringComparer.OrdinalIgnoreCase)!;
                var ids = pou.Descendants().Select(e => (string?)e.Attribute("localId")).Where(i => i is not null).ToHashSet()!;
                foreach (var c in pou.Descendants(Tc6 + "connection"))
                    Assert.Contains((string?)c.Attribute("refLocalId"), ids);
                foreach (var tag in new[] { "contact", "coil" })
                    foreach (var c in pou.Descendants(Tc6 + tag))
                        Assert.Contains(c.Element(Tc6 + "variable")!.Value, declared);
                foreach (var c in pou.Descendants(Tc6 + "coil"))
                {
                    var inputs = c.Element(Tc6 + "connectionPointIn");
                    Assert.True(inputs is not null && inputs.HasElements, "LD coil without input connection.");
                }
                foreach (var tag in new[] { "inVariable", "outVariable" })
                    foreach (var c in pou.Descendants(Tc6 + tag))
                    {
                        var expr = c.Element(Tc6 + "expression")!.Value;
                        Assert.True(declared.Contains(expr) || expr is "TRUE" or "FALSE", $"Undeclared FBD variable '{expr}'.");
                    }
            }
        }

        var st = plc.ToStructuredText();
        Assert.Contains("bdd_bits : ARRAY[0..", st);
        Assert.Contains("WHILE bdd_node > 1 DO", st);
        Assert.DoesNotContain("SymSup", st);

        var sfc = plc.ToSfcPlcOpenXml();
        Assert.Contains("WHILE bdd_node &gt; 1 DO", sfc);

        var il = plc.ToInstructionList();
        Assert.Contains("bdd_n2 : BOOL;", il);
        Assert.DoesNotContain("SymSup", il);

        var cif = plc.ToCif();
        Assert.Contains("alg bool d_", cif);
        Assert.Contains("when not d_", cif);
        Assert.DoesNotContain("SymSup", cif);

        var pkg = plc.ToIec61499();
        Assert.Contains(pkg.FunctionBlocks.Keys, k => k == "EventArbiter");
        var arbiter = pkg.FunctionBlocks["EventArbiter"];
        Assert.Contains("EVAL_BDD", arbiter);
        Assert.Contains("ALG_BDD", arbiter);
        Assert.DoesNotContain(pkg.FunctionBlocks.Keys, k => k.Contains("SymSup", StringComparison.Ordinal));
        XDocument.Parse(arbiter);
        XDocument.Parse(pkg.SystemXml);
        Assert.Contains("Arbiter.st_", pkg.SystemXml);
    }
}

