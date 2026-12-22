using UltraDES.Symbolic;
using System.Xml.Linq;
using UltraDES;
using Xunit;

namespace UltraDES2PLC.Tests;

/// <summary>
/// Integration checks for UltraDES 3.x: supervisors produced by the synthesis methods added in
/// UltraDES 3.0/3.1 (symbolic BDD and compositional modular synthesis) and automata whose states
/// are compound states ("s1|s2|...") must be converted by all 7 generators.
/// </summary>
public class UltraDES3IntegrationTests
{
    internal static readonly SdimParts Sdim = BuildSdim();

    internal sealed record SdimParts(
        DeterministicFiniteAutomaton[] Plants,
        DeterministicFiniteAutomaton[] Specs,
        Event[] Events);

    internal static SdimParts BuildSdim()
    {
        var s = Enumerable.Range(1, 7).Select(i => new State($"s{i}", i == 1 ? Marking.Marked : Marking.Unmarked)).ToArray();
        var (s1, s2, s3, s4, s5, s6, s7) = (s[0], s[1], s[2], s[3], s[4], s[5], s[6]);

        var ep = new Event("ep", Controllability.Controllable);
        var cg = new Event("cg", Controllability.Uncontrollable);
        var cp = new Event("cp", Controllability.Uncontrollable);
        var sp_r = new Event("sp_r", Controllability.Uncontrollable);
        var sp_f = new Event("sp_f", Controllability.Uncontrollable);
        var see_r = new Event("see_r", Controllability.Uncontrollable);
        var see_f = new Event("see_f", Controllability.Uncontrollable);
        var sse_r = new Event("sse_f", Controllability.Uncontrollable);
        var sed_r = new Event("sed_r", Controllability.Uncontrollable);
        var sed_f = new Event("sed_f", Controllability.Uncontrollable);
        var ssd_r = new Event("ssd_f", Controllability.Uncontrollable);
        var ee = new Event("ee", Controllability.Controllable);
        var ed = new Event("ed", Controllability.Controllable);
        var cf = new Event("cf", Controllability.Controllable);
        var ce = new Event("ce", Controllability.Controllable);
        var cd = new Event("cd", Controllability.Controllable);
        var spos = new Event("spos", Controllability.Uncontrollable);

        var EP = new DeterministicFiniteAutomaton(new Transition[] { (s1, ep, s2), (s2, sp_r, s3), (s3, cg, s4), (s3, cp, s4), (s4, sp_f, s1) }, s1, "EP");
        var EE = new DeterministicFiniteAutomaton(new Transition[] { (s1, see_f, s2), (s2, see_r, s3), (s3, ee, s4), (s4, sse_r, s1) }, s1, "EE");
        var ED = new DeterministicFiniteAutomaton(new Transition[] { (s1, sed_f, s2), (s2, sed_r, s3), (s3, ed, s4), (s4, ssd_r, s1) }, s1, "ED");
        var EC = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, sp_r, s2), (s2, sp_f, s3), (s3, cf, s4), (s4, spos, s5),
            (s5, cd, s6), (s6, sed_r, s1), (s5, ce, s7), (s7, see_r, s1)
        }, s1, "EC");
        var E2 = new DeterministicFiniteAutomaton(new Transition[] { (s1, cg, s2), (s2, cd, s1), (s1, cp, s3), (s3, ce, s1) }, s1, "E2");
        var E3 = new DeterministicFiniteAutomaton(new Transition[] { (s1, see_r, s2), (s2, ee, s1) }, s1, "E3");
        var E4 = new DeterministicFiniteAutomaton(new Transition[] { (s1, sed_r, s2), (s2, ed, s1) }, s1, "E4");

        return new SdimParts(
            [EC, ED, EP, EE],
            [E2, E3, E4],
            [ep, cg, cp, sp_r, sp_f, see_f, see_r, sse_r, sed_r, sed_f, ssd_r, ee, ed, cf, ce, cd, spos]);
    }

    private static PLCprogram Program(DeterministicFiniteAutomaton[] sups) =>
        new(sups, Sdim.Plants, Sdim.Events) { ProjectName = "ud3.project", PouName = "UD3_PRG" };

    internal static void AssertAllFormatsWellFormed(PLCprogram plc)
    {
        Assert.NotNull(XDocument.Parse(plc.ToPlcOpenXml()));
        Assert.NotNull(XDocument.Parse(plc.ToCodesysXml()));
        Assert.NotEmpty(plc.ToStructuredText());
        Assert.NotNull(XDocument.Parse(plc.ToStructuredTextPlcOpenXml()));
        Assert.NotNull(XDocument.Parse(plc.ToStCodesysXml()));
        Assert.NotNull(XDocument.Parse(plc.ToSfcPlcOpenXml()));
        Assert.NotNull(XDocument.Parse(plc.ToSfcCodesysXml()));
        Assert.NotNull(XDocument.Parse(plc.ToFbdPlcOpenXml()));
        Assert.NotNull(XDocument.Parse(plc.ToFbdCodesysXml()));
        Assert.NotEmpty(plc.ToInstructionList());
        var fb = plc.ToIec61499();
        Assert.NotEmpty(fb.FunctionBlocks);
        Assert.NotNull(XDocument.Parse(fb.SystemXml));
        var cif = plc.ToCif();
        Assert.Contains("supervisor", cif);
    }

    [Fact]
    public void SymbolicSupervisor_ConvertedToDfa_MatchesMonolithicSupervisor_AndGeneratesAllFormats()
    {
        var mono = DeterministicFiniteAutomaton.MonolithicSupervisor(Sdim.Plants, Sdim.Specs, true);
        var symbolic = DeterministicFiniteAutomaton
            .SymbolicMonolithicSupervisor(Sdim.Plants, Sdim.Specs, null)
            .ToDeterministicFiniteAutomaton(1_000_000);

        Assert.True(DeterministicFiniteAutomaton.Isomorphism(mono, symbolic));
        Assert.Contains(symbolic.States, st => st.ToString()!.Contains('|'));

        // Only the supervisor name in comments may differ (Sup(...) vs SymSup(...)).
        Assert.Equal(mono.ToStructuredTextOf().StripComments(), symbolic.ToStructuredTextOf().StripComments());
        AssertAllFormatsWellFormed(Program([symbolic]));
    }

    [Fact]
    public void CompositionalModularSupervisors_GenerateAllFormats()
    {
        var sups = DeterministicFiniteAutomaton.CompositionalModularSupervisor(Sdim.Plants, Sdim.Specs).ToArray();

        Assert.NotEmpty(sups);
        Assert.True(sups.Aggregate((a, b) => a.ParallelCompositionWith(b)).IsControllable(Sdim.Plants));
        AssertAllFormatsWellFormed(Program(sups));
    }

    [Fact]
    public void CompoundStateNames_AreSanitizedToValidIdentifiers()
    {
        var mono = DeterministicFiniteAutomaton.MonolithicSupervisor(Sdim.Plants, Sdim.Specs, true);
        Assert.Contains(mono.States, st => st.ToString()!.Contains('|'));

        var plc = Program([mono]);
        var st = plc.ToStructuredText().StripComments();
        Assert.DoesNotContain("|", st);
        Assert.Contains("s00_s1_s1_s1", st);

        var ld = XDocument.Parse(plc.ToPlcOpenXml());
        var names = ld.Descendants().Where(e => e.Name.LocalName == "variable")
            .Select(e => (string?)e.Attribute("name"))
            .Where(n => n is not null)
            .ToList();
        Assert.NotEmpty(names);
        Assert.All(names, n => Assert.Matches("^[A-Za-z_][A-Za-z0-9_.]*$", n!));
    }
}

internal static class UltraDES3IntegrationTestExtensions
{
    public static string ToStructuredTextOf(this DeterministicFiniteAutomaton supervisor)
    {
        var f = TestModels.CreateSdimConveyorModel();
        return new PLCprogram([supervisor], f.Plants, f.Events).ToStructuredText();
    }

    /// <summary>Removes IEC 61131-3 block comments, which may legitimately quote raw UltraDES names.</summary>
    public static string StripComments(this string code) =>
        System.Text.RegularExpressions.Regex.Replace(code, @"\(\*[\s\S]*?\*\)", string.Empty);
}

public class DirectSymbolicSupervisorTests
{
    private static readonly UltraDES3IntegrationTests.SdimParts Sdim = UltraDES3IntegrationTests.BuildSdim();

    private static SymbolicSupervisor SymbolicMonolithic() =>
        DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(Sdim.Plants, Sdim.Specs, null);

    private static IReadOnlyList<SymbolicSupervisor> SymbolicModular() =>
        DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(Sdim.Plants, Sdim.Specs, null);

    private static string Normalize(string code) =>
        System.Text.RegularExpressions.Regex.Replace(code.StripComments(), @"\s+", " ").Trim();

    /// <summary>
    /// Runs both programs through the same sequence of scans, pulsing the given uncontrollable sensor
    /// signals, and asserts that every observable BOOL/INT variable has the same value after each scan.
    /// </summary>
    private static void AssertSimulationEquivalent(PLCprogram expected, PLCprogram actual, string[] observed, string?[] pulses)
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
                Assert.True(a.HasVar(v), $"Variable '{v}' not found in generated ST.");
                Assert.True(b.HasVar(v), $"Variable '{v}' not found in generated ST.");
                Assert.True(a.GetBool(v) == b.GetBool(v), $"Scan {scan}: '{v}' differs ({a.GetBool(v)} vs {b.GetBool(v)}).");
            }
            if (pulses[scan] is { } q)
            {
                a.SetBool(q, false);
                b.SetBool(q, false);
            }
        }
    }

    private static readonly string[] SdimObserved =
    [
        "ep", "cf", "ce", "cd", "ee", "ed",
        "d_ep", "d_cf", "d_ce", "d_cd", "d_ee", "d_ed",
        "EP_s1", "EP_s2", "EP_s3", "EP_s4", "EC_s1", "EC_s2", "EC_s3", "EC_s4", "EC_s5", "EC_s6", "EC_s7"
    ];

    private static readonly string?[] SdimPulses =
        [null, "p_sp_r", null, "p_sp_f", null, "p_cg", null, "p_spos", null, "p_sed_r", null, null];

    [Fact]
    public void SingleSymbolicSupervisor_Direct_MatchesExplicitMonolithicSupervisor()
    {
        var mono = DeterministicFiniteAutomaton.MonolithicSupervisor(Sdim.Plants, Sdim.Specs, true);
        var expected = new PLCprogram([mono], Sdim.Plants, Sdim.Events);
        var direct = new PLCprogram(SymbolicMonolithic(), Sdim.Plants, Sdim.Events);

        Assert.Equal(Normalize(expected.ToStructuredText()), Normalize(direct.ToStructuredText()));
        Assert.Contains("SymSup", direct.ToStructuredText());
        AssertSimulationEquivalent(expected, direct, SdimObserved, SdimPulses);
        UltraDES3IntegrationTests.AssertAllFormatsWellFormed(direct);

        // IEnumerable inputs (lists) are accepted as well.
        var fromLists = new PLCprogram(SymbolicMonolithic(), Sdim.Plants.ToList(), Sdim.Events.ToList());
        Assert.Equal(Normalize(direct.ToStructuredText()), Normalize(fromLists.ToStructuredText()));
    }

    [Fact]
    public void SingleSymbolicSupervisor_Direct_WithOptions_MatchesExplicitMonolithicSupervisor()
    {
        var options = new PlcGenerationOptions
        {
            UseLayeredArchitecture = false,
            EnableEventQueue = false,
            EnableEdgeDetection = true,
            ControllableEventPriority = ["cf", "ep"]
        };
        var mono = DeterministicFiniteAutomaton.MonolithicSupervisor(Sdim.Plants, Sdim.Specs, true);
        var expected = new PLCprogram([mono], Sdim.Plants, Sdim.Events, options);
        var direct = new PLCprogram(SymbolicMonolithic(), Sdim.Plants, Sdim.Events, options);

        Assert.Equal(Normalize(expected.ToStructuredText()), Normalize(direct.ToStructuredText()));
        AssertSimulationEquivalent(expected, direct, SdimObserved, SdimPulses);
        UltraDES3IntegrationTests.AssertAllFormatsWellFormed(direct);

        var nullOptions = new PLCprogram(SymbolicMonolithic(), Sdim.Plants, Sdim.Events, (PlcGenerationOptions?)null);
        Assert.Equal(Normalize(new PLCprogram(SymbolicMonolithic(), Sdim.Plants, Sdim.Events).ToStructuredText()), Normalize(nullOptions.ToStructuredText()));
    }

    [Fact]
    public void ModularSymbolicSupervisors_Direct_MatchExplicitlyMaterializedSupervisors()
    {
        var modular = SymbolicModular();
        Assert.True(modular.Count > 1);
        var materialized = modular.Select(s => s.ToDeterministicFiniteAutomaton(1_000_000)).ToArray();

        var expected = new PLCprogram(materialized, Sdim.Plants, Sdim.Events);
        var direct = new PLCprogram(modular, Sdim.Plants, Sdim.Events);

        Assert.Equal(Normalize(expected.ToStructuredText()), Normalize(direct.ToStructuredText()));
        AssertSimulationEquivalent(expected, direct, SdimObserved, SdimPulses);
        UltraDES3IntegrationTests.AssertAllFormatsWellFormed(direct);

        // Distinct UltraDES names (SymSup(...)) are kept for each modular supervisor.
        var names = materialized.Select(m => m.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        var st = direct.ToStructuredText();
        foreach (var n in names)
            Assert.Contains(n, st);

        // The modular symbolic supervisors realize the same closed-loop control as the monolithic one.
        var mono = new PLCprogram([DeterministicFiniteAutomaton.MonolithicSupervisor(Sdim.Plants, Sdim.Specs, true)], Sdim.Plants, Sdim.Events);
        AssertSimulationEquivalent(mono, direct, SdimObserved, SdimPulses);
    }

    [Fact]
    public void ModularSymbolicSupervisors_Direct_WithOptions_GenerateAllFormats()
    {
        var options = new PlcGenerationOptions { UseLayeredArchitecture = true, EnableEventQueue = true, EventQueueCapacity = 8 };
        var modular = SymbolicModular();
        var materialized = modular.Select(s => s.ToDeterministicFiniteAutomaton(1_000_000)).ToArray();

        var expected = new PLCprogram(materialized, Sdim.Plants, Sdim.Events, options);
        var direct = new PLCprogram(modular, Sdim.Plants, Sdim.Events, options);

        Assert.Equal(Normalize(expected.ToStructuredText()), Normalize(direct.ToStructuredText()));
        AssertSimulationEquivalent(expected, direct, SdimObserved, SdimPulses);
        UltraDES3IntegrationTests.AssertAllFormatsWellFormed(direct);
    }

    [Fact]
    public void SymbolicSupervisors_NullArguments_ThrowArgumentNullException()
    {
        var sym = SymbolicMonolithic();
        var mods = SymbolicModular();

        Assert.Equal("supervisor", Assert.Throws<ArgumentNullException>(() => new PLCprogram((SymbolicSupervisor)null!, Sdim.Plants, Sdim.Events)).ParamName);
        Assert.Equal("plants", Assert.Throws<ArgumentNullException>(() => new PLCprogram(sym, null!, Sdim.Events)).ParamName);
        Assert.Equal("events", Assert.Throws<ArgumentNullException>(() => new PLCprogram(sym, Sdim.Plants, null!)).ParamName);
        Assert.Equal("plants", Assert.Throws<ArgumentNullException>(() => new PLCprogram(sym, null!, Sdim.Events, new PlcGenerationOptions())).ParamName);

        Assert.Equal("supervisors", Assert.Throws<ArgumentNullException>(() => new PLCprogram((IEnumerable<SymbolicSupervisor>)null!, Sdim.Plants, Sdim.Events)).ParamName);
        Assert.Equal("plants", Assert.Throws<ArgumentNullException>(() => new PLCprogram(mods, null!, Sdim.Events)).ParamName);
        Assert.Equal("events", Assert.Throws<ArgumentNullException>(() => new PLCprogram(mods, Sdim.Plants, null!, new PlcGenerationOptions())).ParamName);

        var withNull = mods.Concat([null!]).ToList();
        var ex = Assert.Throws<ArgumentException>(() => new PLCprogram(withNull, Sdim.Plants, Sdim.Events));
        Assert.Equal("supervisors", ex.ParamName);
    }

    [Fact]
    public void SymbolicSupervisors_EmptySupervisorOrInvalidMaxStates_AreRejected()
    {
        var s1 = new State("s1", Marking.Marked);
        var s2 = new State("s2", Marking.Unmarked);
        var s3 = new State("s3", Marking.Unmarked);
        var empty = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(
            Sdim.Plants,
            [new DeterministicFiniteAutomaton(new Transition[] { (s1, Sdim.Events[1], s2), (s2, Sdim.Events[2], s3) }, s1, "bad")],
            null);
        Assert.True(empty.IsEmpty);

        var ex = Assert.Throws<ArgumentException>(() => new PLCprogram(empty, Sdim.Plants, Sdim.Events));
        Assert.Equal("supervisor", ex.ParamName);
        Assert.Throws<ArgumentException>(() => new PLCprogram([SymbolicMonolithic(), empty], Sdim.Plants, Sdim.Events));

        Assert.Throws<ArgumentOutOfRangeException>(() => new PLCprogram(SymbolicMonolithic(), Sdim.Plants, Sdim.Events, maxStates: 0));
        Assert.Throws<InvalidOperationException>(() => new PLCprogram(SymbolicMonolithic(), Sdim.Plants, Sdim.Events, maxStates: 10));
    }

    [Fact]
    public void ModularSymbolicSupervisors_RepeatedSupervisor_KeepsDistinctIndexedStateVariables()
    {
        var sym = SymbolicMonolithic();
        var direct = new PLCprogram([sym, sym], Sdim.Plants, Sdim.Events);
        var st = direct.ToStructuredText();

        Assert.Contains("s00_", st);
        Assert.Contains("s01_", st);
        UltraDES3IntegrationTests.AssertAllFormatsWellFormed(direct);
    }
}
