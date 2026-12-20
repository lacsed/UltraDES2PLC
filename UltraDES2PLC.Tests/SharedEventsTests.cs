using System.Xml.Linq;
using Xunit;

namespace UltraDES2PLC.Tests;

/// <summary>
/// Plants sharing events must follow synchronous parallel composition: a shared event (controllable or
/// uncontrollable) fires only when EVERY plant having it in its alphabet enables it, and then advances all
/// participating plants and supervisors in the same scan.
/// </summary>
public class SharedEventsTests
{
    private static PLCprogram CreateSharedPlc(PlcGenerationOptions? options = null)
    {
        var f = TestModels.CreateSharedEventsPlantsModel();
        return options is null
            ? new PLCprogram(f.Supervisors, f.Plants, f.Events)
            : new PLCprogram(f.Supervisors, f.Plants, f.Events, options);
    }

    private static void Pulse(StructuredTextSimulator sim, string signal)
    {
        sim.SetBool(signal, true);
        sim.ExecuteScan();
        sim.SetBool(signal, false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedControllableAndUncontrollableEvents_FireOnlyWhenAllParticipatingPlantsEnableThem(bool eventQueue)
    {
        var plc = CreateSharedPlc(new PlcGenerationOptions { EnableEventQueue = eventQueue, EnableAntiAvalanche = true });
        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Scan 1: PA (A0) enables shared controllable 'c', PB (B0) does not -> 'c' must NOT fire.
        sim.ExecuteScan();
        Assert.False(sim.GetBool("c"));
        Assert.False(sim.GetBool("p_c"));
        Assert.True(sim.GetBool("PA_A0"));
        Assert.True(sim.GetBool("PB_B0"));
        Assert.True(sim.GetBool("s00_S0"));
        Assert.False(sim.GetBool("s00_Sc"));

        // Pulse 'rdy' (PB only): PB B0 -> B1, supervisor S0 -> S1. Now both plants enable 'c'.
        Pulse(sim, "p_rdy");
        Assert.True(sim.GetBool("rdy"));
        Assert.True(sim.GetBool("PB_B1"));
        Assert.True(sim.GetBool("s00_S1"));
        Assert.False(sim.GetBool("c")); // anti-avalanche: 'c' waits for the next scan

        // Next scan: shared 'c' fires and advances PA, PB and the supervisor synchronously.
        sim.ExecuteScan();
        Assert.True(sim.GetBool("c"));
        Assert.True(sim.GetBool("p_c"));
        Assert.True(sim.GetBool("PA_A1"));
        Assert.True(sim.GetBool("PB_B2"));
        Assert.True(sim.GetBool("s00_S2"));

        // Pulse shared 'u' while PA (A1) enables it but PB (B2) does not -> must NOT fire anywhere.
        Pulse(sim, "p_u");
        Assert.False(sim.GetBool("u"));
        Assert.True(sim.GetBool("PA_A1"));
        Assert.False(sim.GetBool("PA_A2"));
        Assert.True(sim.GetBool("PB_B2"));
        Assert.True(sim.GetBool("s00_S2"));
        Assert.False(sim.GetBool("s00_Sx"));

        // Idle scan: nothing pending.
        sim.ExecuteScan();
        Assert.False(sim.GetBool("u"));
        Assert.True(sim.GetBool("PB_B2"));

        // Pulse 'prep': PB B2 -> B3 and supervisor S2 -> S3; now both plants enable 'u'.
        Pulse(sim, "p_prep");
        Assert.True(sim.GetBool("prep"));
        Assert.True(sim.GetBool("PB_B3"));
        Assert.True(sim.GetBool("s00_S3"));

        // Pulse shared 'u' with both plants enabling it -> fires and advances PA, PB and supervisor together.
        Pulse(sim, "p_u");
        Assert.True(sim.GetBool("u"));
        Assert.True(sim.GetBool("PA_A2"));
        Assert.True(sim.GetBool("PB_B4"));
        Assert.True(sim.GetBool("s00_S4"));
        Assert.False(sim.GetBool("s00_Sx"));
    }

    [Fact]
    public void CompactStructuredText_SharedEvents_FireSynchronouslyOnlyWhenAllParticipatingPlantsEnableThem()
    {
        var plc = CreateSharedPlc(new PlcGenerationOptions { UseLayeredArchitecture = false });
        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // PA enables shared 'c', PB (B0) does not.
        sim.ExecuteScan();
        Assert.False(sim.GetBool("c"));
        Assert.True(sim.GetBool("PA_A0"));
        Assert.True(sim.GetBool("PB_B0"));

        Pulse(sim, "p_rdy"); // PB B0 -> B1
        Assert.True(sim.GetBool("PB_B1"));

        // Shared 'c' fires and both plants move in the same scan (PB must still see PA in A0).
        sim.ExecuteScan();
        Assert.True(sim.GetBool("c"));
        Assert.True(sim.GetBool("PA_A1"));
        Assert.True(sim.GetBool("PB_B2"));

        // Shared 'u' with only PA enabling it: blocked.
        Pulse(sim, "p_u");
        Assert.False(sim.GetBool("u"));
        Assert.True(sim.GetBool("PA_A1"));
        Assert.True(sim.GetBool("PB_B2"));

        Pulse(sim, "p_prep"); // PB B2 -> B3
        Assert.True(sim.GetBool("PB_B3"));

        // Shared 'u' with both plants enabling it: fires and both plants move together.
        Pulse(sim, "p_u");
        Assert.True(sim.GetBool("u"));
        Assert.True(sim.GetBool("PA_A2"));
        Assert.True(sim.GetBool("PB_B4"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactLadder_SharedEvents_AreDecidedOnPreTransitionSnapshotViaLatch(bool codesys)
    {
        var plc = CreateSharedPlc(new PlcGenerationOptions { UseLayeredArchitecture = false });
        var doc = XDocument.Parse(codesys ? plc.ToCodesysXml() : plc.ToPlcOpenXml());
        var coils = doc.Descendants().Where(e => e.Name.LocalName == "coil")
            .Select(e => (Var: e.Elements().First(x => x.Name.LocalName == "variable").Value.Trim(), Storage: (string?)e.Attribute("storage")))
            .ToList();
        Assert.Contains(("sh_u", "set"), coils);
        Assert.Contains(("sh_c", "set"), coils);
        Assert.Contains(("sh_u", "reset"), coils);
        var contacts = doc.Descendants().Where(e => e.Name.LocalName == "contact")
            .Select(e => e.Elements().First(x => x.Name.LocalName == "variable").Value.Trim()).ToList();
        Assert.Contains("PB_B3", contacts);
        Assert.Contains("PA_A1", contacts);
    }

    [Fact]
    public void SharedUncontrollableEvent_QueuedWhileIneligible_IsNotFiredLaterByAccident()
    {
        var plc = CreateSharedPlc(new PlcGenerationOptions { EnableEventQueue = true });
        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        sim.ExecuteScan();
        Pulse(sim, "p_rdy");
        sim.ExecuteScan(); // c fires
        Assert.True(sim.GetBool("PB_B2"));

        // u pulse while PB is in B2 (does not enable u): dropped, queue must not keep a stale firing.
        Pulse(sim, "p_u");
        Assert.False(sim.GetBool("u"));
        Pulse(sim, "p_prep"); // PB_B2 -> PB_B3
        Assert.True(sim.GetBool("prep"));
        Assert.True(sim.GetBool("PB_B3"));
        sim.ExecuteScan();
        Assert.False(sim.GetBool("u"));
        Assert.True(sim.GetBool("PA_A1"));
        Assert.True(sim.GetBool("PB_B3"));
    }

    [Fact]
    public void SupervisorOnlyUncontrollableEvent_HasNoPlantGuard_AndSinglePlantUncontrollableIsGatedByItsPlant()
    {
        var f = TestModels.CreateSupervisorOnlyUncontrollableModel();
        var st = new PLCprogram(f.Supervisors, f.Plants, f.Events).ToStructuredText();
        var sim = StructuredTextSimulator.Parse(st);

        // 'uz' pulse while PZ is in z0 (uz only enabled in z1): plant eligibility blocks it, so the
        // supervisor (which has a 'uz' transition in t0) must not advance because of 'uz'.
        Pulse(sim, "p_uz");
        Assert.False(sim.GetBool("uz"));
        Assert.True(sim.GetBool("s00_t0"));
        Assert.False(sim.GetBool("s00_t1"));

        // Supervisor-only 'us' fires without any plant guard and moves the supervisor.
        Pulse(sim, "p_us");
        Assert.True(sim.GetBool("us"));
        Assert.True(sim.GetBool("s00_t1"));
    }

    [Fact]
    public void SinglePlantUncontrollableEvent_OutOfStatePulse_DoesNotAdvanceSupervisorWithoutPlant()
    {
        var f = TestModels.CreateSupervisorOnlyUncontrollableModel();
        var sim = StructuredTextSimulator.Parse(new PLCprogram(f.Supervisors, f.Plants, f.Events).ToStructuredText());

        sim.ExecuteScan(); // w fires: PZ z0 -> z1 (supervisor allows w)
        Assert.True(sim.GetBool("PZ_z1"));

        Pulse(sim, "p_uz"); // now PZ enables uz
        Assert.True(sim.GetBool("uz"));
        Assert.True(sim.GetBool("PZ_z0"));
        Assert.True(sim.GetBool("s00_t1"));
    }

    // ------------------------------------------------------------------------------------------
    // Generation & structural validation across all 7 formats.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void SharedEventsModel_StructuredText_ContainsPlantEligibilityGuardsForSharedEvents()
    {
        var st = CreateSharedPlc().ToStructuredText();
        Assert.Contains("IF (PA_A1 AND PB_B3) THEN", st);           // dispatch guard for shared u
        Assert.Contains("(NOT d_c) AND (PA_A0 AND PB_B1)", st);    // guard for shared c
        StructuredTextSimulator.Parse(st);

        var stNoQueue = CreateSharedPlc(new PlcGenerationOptions { EnableEventQueue = false }).ToStructuredText();
        Assert.Contains("IF u_edge AND (PA_A1 AND PB_B3) THEN", stNoQueue);
        Assert.Contains("IF (PA_A1 AND PB_B3) THEN", stNoQueue);
        var sim = StructuredTextSimulator.Parse(stNoQueue);
        sim.ExecuteScan();
        Assert.False(sim.GetBool("c"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedEventsModel_LadderDiagram_GuardsSharedUncontrollableEventWithPlantStates(bool codesys)
    {
        var plc = CreateSharedPlc();
        var xml = codesys ? plc.ToCodesysXml() : plc.ToPlcOpenXml();
        var doc = XDocument.Parse(xml);
        var rung = FindLdRung(doc, "Dispatch uncontrollable event u");
        Assert.Contains("PA_A1", rung);
        Assert.Contains("PB_B3", rung);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedEventsModel_Sfc_GuardsSharedUncontrollableEventWithPlantStates(bool codesys)
    {
        var plc = CreateSharedPlc();
        var xml = codesys ? plc.ToSfcCodesysXml() : plc.ToSfcPlcOpenXml();
        var doc = XDocument.Parse(xml);
        var actions = doc.Descendants().Where(e => e.Name.LocalName == "inline").Select(e => e.Value);
        Assert.Contains(actions, a => a.Contains("IF (PA_A1 AND PB_B3) THEN u := TRUE;", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedEventsModel_Fbd_GuardsSharedUncontrollableEventWithPlantStates(bool codesys)
    {
        var plc = CreateSharedPlc();
        var xml = codesys ? plc.ToFbdCodesysXml() : plc.ToFbdPlcOpenXml();
        var doc = XDocument.Parse(xml);

        // The outVariable 'u' must be fed by an AND block that also receives PA_A1 and PB_B3.
        var outU = doc.Descendants().Single(e =>
            e.Name.LocalName == "outVariable" && (string?)e.Elements().FirstOrDefault(x => x.Name.LocalName == "expression") == "u");
        var andId = (string?)outU.Descendants().First(e => e.Name.LocalName == "connection").Attribute("refLocalId");
        var andBlock = doc.Descendants().Single(e => e.Name.LocalName == "block" && (string?)e.Attribute("localId") == andId);
        var inputIds = andBlock.Descendants().Where(e => e.Name.LocalName == "connection")
            .Select(e => (string?)e.Attribute("refLocalId")).ToHashSet();
        var inputs = doc.Descendants().Where(e => e.Name.LocalName == "inVariable" && inputIds.Contains((string?)e.Attribute("localId")))
            .Select(e => e.Value.Trim()).ToList();
        Assert.Contains("PA_A1", inputs);
        Assert.Contains("PB_B3", inputs);
    }

    [Fact]
    public void SharedEventsModel_InstructionList_GuardsSharedUncontrollableEventWithPlantStates()
    {
        var il = CreateSharedPlc().ToInstructionList();
        var start = il.LastIndexOf("LD      lat_u", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = il.IndexOf("JMPCN", start, StringComparison.Ordinal);
        var block = il[start..end];
        Assert.Contains("AND     PA_A1", block);
        Assert.Contains("AND     PB_B3", block);
    }

    [Fact]
    public void SharedEventsModel_Iec61499_ArbiterGuardsSharedUncontrollableEventWithPlantEligibility()
    {
        var pkg = CreateSharedPlc().ToIec61499();
        var arbiter = XDocument.Parse(pkg.FunctionBlocks["EventArbiter"]);

        var conditions = arbiter.Descendants().Where(e => e.Name.LocalName == "ECTransition")
            .Select(e => (string?)e.Attribute("Condition")).ToList();
        Assert.Contains("IN_u[en_PA_u AND en_PB_u]", conditions);
        Assert.Contains("IN_rdy[en_PB_rdy]", conditions);

        var arbiterInputs = arbiter.Descendants().Where(e => e.Name.LocalName == "InputVars")
            .SelectMany(e => e.Elements()).Select(v => (string?)v.Attribute("Name")).ToList();
        Assert.Contains("en_PA_u", arbiterInputs);
        Assert.Contains("en_PB_u", arbiterInputs);

        foreach (var plant in new[] { "PA", "PB" })
        {
            var fb = pkg.FunctionBlocks.Single(kv => kv.Value.Contains($"DES Plant Automaton: {plant}\"", StringComparison.Ordinal)).Value;
            var plantDoc = XDocument.Parse(fb);
            Assert.Contains(plantDoc.Descendants().Where(e => e.Name.LocalName == "VarDeclaration"),
                v => (string?)v.Attribute("Name") == "en_u");
        }

        var sys = XDocument.Parse(pkg.SystemXml);
        var data = sys.Descendants().Where(e => e.Name.LocalName == "Connection")
            .Select(e => ((string?)e.Attribute("Source"), (string?)e.Attribute("Destination"))).ToList();
        Assert.Contains(("PA.en_u", "Arbiter.en_PA_u"), data);
        Assert.Contains(("PB.en_u", "Arbiter.en_PB_u"), data);
    }

    [Fact]
    public void SharedEventsModel_Cif_DeclaresSharedEventsInBothPlantAlphabets_ForNativeSynchronousComposition()
    {
        var cif = CreateSharedPlc().ToCif();
        var paAlphabet = AlphabetOf(cif, "plant automaton PA:");
        var pbAlphabet = AlphabetOf(cif, "plant automaton PB:");
        Assert.Contains("u", paAlphabet);
        Assert.Contains("c", paAlphabet);
        Assert.Contains("u", pbAlphabet);
        Assert.Contains("c", pbAlphabet);
    }

    [Fact]
    public void SharedEventsModel_AllSevenFormats_GenerateWellFormedOutputs()
    {
        var plc = CreateSharedPlc();
        Assert.NotEmpty(plc.ToStructuredText());
        XDocument.Parse(plc.ToPlcOpenXml());
        XDocument.Parse(plc.ToCodesysXml());
        XDocument.Parse(plc.ToSfcPlcOpenXml());
        XDocument.Parse(plc.ToSfcCodesysXml());
        XDocument.Parse(plc.ToFbdPlcOpenXml());
        XDocument.Parse(plc.ToFbdCodesysXml());
        Assert.NotEmpty(plc.ToInstructionList());
        var pkg = plc.ToIec61499();
        XDocument.Parse(pkg.SystemXml);
        foreach (var fb in pkg.FunctionBlocks.Values)
            XDocument.Parse(fb);
        Assert.NotEmpty(plc.ToCif());

        var compact = CreateSharedPlc(new PlcGenerationOptions { UseLayeredArchitecture = false });
        Assert.NotEmpty(compact.ToStructuredText());
        XDocument.Parse(compact.ToPlcOpenXml());
        XDocument.Parse(compact.ToSfcPlcOpenXml());
    }

    private static List<string> FindLdRung(XDocument doc, string commentFragment)
    {
        var body = doc.Descendants().First(e => e.Name.LocalName == "LD");
        var nodes = body.Elements().ToList();
        var startIdx = nodes.FindIndex(n => n.Name.LocalName == "comment" && n.Value.Contains(commentFragment, StringComparison.Ordinal));
        Assert.True(startIdx >= 0, $"LD network '{commentFragment}' not found.");
        var vars = new List<string>();
        for (var i = startIdx + 1; i < nodes.Count && nodes[i].Name.LocalName != "comment"; i++)
        {
            var v = nodes[i].Elements().FirstOrDefault(e => e.Name.LocalName == "variable");
            if (v is not null)
                vars.Add(v.Value.Trim());
        }
        return vars;
    }

    private static List<string> AlphabetOf(string cif, string header)
    {
        var start = cif.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var alphaIdx = cif.IndexOf("alphabet ", start, StringComparison.Ordinal);
        var end = cif.IndexOf(';', alphaIdx);
        return cif[(alphaIdx + "alphabet ".Length)..end].Split(',').Select(s => s.Trim()).ToList();
    }
}
