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
    private static readonly SdimParts Sdim = BuildSdim();

    private sealed record SdimParts(
        DeterministicFiniteAutomaton[] Plants,
        DeterministicFiniteAutomaton[] Specs,
        Event[] Events);

    private static SdimParts BuildSdim()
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

    private static void AssertAllFormatsWellFormed(PLCprogram plc)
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
