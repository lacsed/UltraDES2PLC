using System.Text;
using System.Xml.Linq;
using UltraDES;
using Xunit;

namespace UltraDES2PLC.Tests;

public class ShieldTests
{
    private static PLCprogram Program(DesFixture model, PlcGenerationOptions? options = null) =>
        new(model.Supervisors, model.Plants, model.Events, options);

    private static StructuredTextSimulator Simulate(DesFixture model, ShieldGenerationOptions? options = null) =>
        StructuredTextSimulator.Parse(Program(model).ToShieldStructuredText(options));

    [Theory]
    [InlineData(ShieldProposalEncoding.Index)]
    [InlineData(ShieldProposalEncoding.Booleans)]
    public void InterfaceAndMetadataMatchTheGeneratedBlock(ShieldProposalEncoding encoding)
    {
        var plc = Program(TestModels.CreateSmallFactoryMonolithic());
        var options = new ShieldGenerationOptions { ProposalEncoding = encoding };
        var shield = plc.GenerateShield(options);
        var fb = shield.FunctionBlockStructuredText;
        Assert.StartsWith("FUNCTION_BLOCK RL_SHIELD", fb);
        Assert.Contains("VAR_INPUT", fb);
        Assert.Contains("RESET : BOOL;", fb);
        Assert.Contains("VAR_OUTPUT", fb);
        Assert.Contains("intervention_count : DINT;", fb);
        Assert.DoesNotContain("PROGRAM RL_SHIELD_PRG", fb);
        Assert.Contains("PROGRAM RL_SHIELD_PRG", shield.StructuredText);
        Assert.Equal(plc.ToShieldStructuredText(options), shield.StructuredText);
        Assert.Equal(Encoding.UTF8.GetByteCount(shield.StructuredText), shield.StructuredTextBytes);
        Assert.Equal(encoding, shield.ProposalEncoding);
        Assert.Equal(ShieldInterventionMode.Fallback, shield.InterventionMode);
        Assert.False(shield.UsesDirectBdd);
        Assert.Equal(0, shield.BddNodeCount);
        Assert.Equal(shield.TrackedStateCount + 2 * (3 + 16 + 3), shield.StateMemoryBytesEstimate);
        Assert.True(shield.DecisionStructureBytesEstimate > 0);
        Assert.Equal(new[] { "obs_s00_state", "obs_M1_state", "obs_M2_state" }, shield.ObservationVariables);

        var sim = StructuredTextSimulator.Parse(shield.StructuredText);
        Assert.Equal(encoding == ShieldProposalEncoding.Index, sim.HasVar(shield.ProposalVariable));
        Assert.Equal(new[] { 1, 2, 3, 4 }, shield.Events.Select(e => e.Id));
        Assert.Equal(new[] { 0, 0, 1, 2 }, shield.Events.Select(e => e.ActionIndex));
        foreach (var e in shield.Events)
        {
            Assert.True(sim.HasVar(e.VariableName));
            Assert.Equal(e.IsControllable ? null : $"p_{e.Name}", e.InputVariable);
            Assert.Equal(e.IsControllable ? $"p_{e.Name}" : null, e.OutputVariable);
            Assert.Equal(e.IsControllable ? $"enabled_{e.Name}" : null, e.EnabledVariable);
            var booleanInput = e.IsControllable && encoding == ShieldProposalEncoding.Booleans;
            Assert.Equal(booleanInput ? $"prop_{e.Name}" : null, e.ProposalVariable);
            Assert.Equal(booleanInput, sim.HasVar($"prop_{e.Name}"));
        }
        foreach (var port in new[] { shield.ResetVariable, shield.ActiveEventVariable, shield.BlockedVariable,
                     shield.DeferredVariable, shield.FallbackUsedVariable, shield.InvalidProposalVariable,
                     shield.InterventionCountVariable, shield.MultipleProposalsVariable, shield.QueueOverflowVariable,
                     shield.UncontrollableFiredVariable })
            Assert.True(sim.HasVar(port), port);
    }

    [Theory]
    [InlineData(false, ShieldInterventionMode.Block)]
    [InlineData(true, ShieldInterventionMode.Block)]
    [InlineData(false, ShieldInterventionMode.Fallback)]
    [InlineData(true, ShieldInterventionMode.Fallback)]
    public void SmallFactoryRejectsForbiddenStartsAndPassesEnabledProposals(bool modular, ShieldInterventionMode mode)
    {
        var fixture = modular ? TestModels.CreateSmallFactoryModular() : TestModels.CreateSmallFactoryMonolithic();
        var sim = Simulate(fixture, new() { InterventionMode = mode });
        var fallback = mode == ShieldInterventionMode.Fallback;
        sim.ExecuteScan();
        Assert.True(sim.GetBool("enabled_a1"));
        Assert.False(sim.GetBool("enabled_a2"));
        Assert.Equal(0, sim.GetInt("active_ev"));

        // An adversary keeps trying to consume an empty buffer.
        sim.SetInt("proposal", 2);
        for (var scan = 1; scan <= 5; scan++)
        {
            sim.ExecuteScan();
            Assert.True(sim.GetBool("proposal_blocked"));
            Assert.False(sim.GetBool("p_a2"));
            Assert.Equal(fallback && scan == 1, sim.GetBool("p_a1"));
            Assert.Equal(fallback && scan == 1, sim.GetBool("fallback_used"));
            Assert.Equal(scan, sim.GetInt("intervention_count"));
        }
        if (!fallback)
        {
            sim.SetInt("proposal", 1);
            sim.ExecuteScan();
            Assert.True(sim.GetBool("p_a1"));
            Assert.False(sim.GetBool("proposal_blocked"));
        }
        Assert.Equal(1, sim.GetInt("obs_M1_state"));
        Assert.False(sim.GetBool("enabled_a1"));

        sim.SetInt("proposal", 2);
        sim.SetBool("p_b1", true);
        sim.ExecuteScan();
        Assert.Equal(1, sim.GetInt("active_ev"));
        Assert.True(sim.GetBool("fired_unc"));
        Assert.True(sim.GetBool("proposal_deferred"));
        Assert.False(sim.GetBool("proposal_blocked"));
        Assert.Equal(5, sim.GetInt("intervention_count"));
        Assert.False(sim.GetBool("p_a2"));
        Assert.True(sim.GetBool("enabled_a2"));
        Assert.False(sim.GetBool("enabled_a1")); // idle but the buffer is full
        Assert.Equal(0, sim.GetInt("obs_M1_state"));

        sim.ExecuteScan();
        Assert.Equal(4, sim.GetInt("active_ev"));
        Assert.True(sim.GetBool("p_a2"));
        Assert.False(sim.GetBool("proposal_deferred"));
        Assert.False(sim.GetBool("fallback_used"));
        Assert.True(sim.GetBool("enabled_a1"));
        Assert.False(sim.GetBool("enabled_a2"));
    }

    [Fact]
    public void OnlyOneTransitionPerScanEvenWhenLegacyAntiAvalancheIsOff()
    {
        var plc = Program(TestModels.CreateAvalancheChainModel(), new() { EnableAntiAvalanche = false });
        var sim = StructuredTextSimulator.Parse(plc.ToShieldStructuredText());
        sim.SetInt("proposal", -1);
        for (var scan = 1; scan <= 3; scan++)
        {
            sim.ExecuteScan();
            Assert.Equal(scan, sim.GetInt("obs_ChainPlant_state"));
            Assert.Equal(scan, sim.GetInt("active_ev"));
            Assert.True(sim.GetBool("invalid_proposal"));
            Assert.True(sim.GetBool("fallback_used"));
            for (var i = 1; i <= 3; i++)
            {
                Assert.Equal(i == scan, sim.GetBool($"p_c{i}"));
                Assert.Equal(i == scan + 1, sim.GetBool($"enabled_c{i}"));
            }
        }
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("active_ev"));
        Assert.True(sim.GetBool("proposal_blocked"));
        Assert.False(sim.GetBool("fallback_used"));
        Assert.Equal(4, sim.GetInt("intervention_count"));
    }

    [Fact]
    public void BooleanTiesFollowFallbackPriorityWithoutChangingActionIndices()
    {
        var plc = Program(TestModels.CreatePriorityChoiceModel(), new() { ControllableEventPriority = ["c2"] });
        var index = plc.GenerateShield();
        Assert.Equal("c2", index.Events.Single(e => e.ActionIndex == 1).Name);
        var sim = StructuredTextSimulator.Parse(index.StructuredText);
        sim.SetInt("proposal", 3);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("invalid_proposal"));
        Assert.True(sim.GetBool("fallback_used"));
        Assert.True(sim.GetBool("p_c2"));

        var booleans = plc.GenerateShield(new() { ProposalEncoding = ShieldProposalEncoding.Booleans, FallbackPriority = ["c1"] });
        Assert.Equal("c2", booleans.Events.Single(e => e.ActionIndex == 1).Name);
        sim = StructuredTextSimulator.Parse(booleans.FunctionBlockStructuredText);
        sim.SetBool("prop_c1", true);
        sim.SetBool("prop_c2", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("multiple_proposals"));
        Assert.False(sim.GetBool("invalid_proposal"));
        Assert.False(sim.GetBool("proposal_blocked"));
        Assert.False(sim.GetBool("p_c2"));
        Assert.True(sim.GetBool("p_c1"));
        sim.SetBool("prop_c1", false);
        sim.SetBool("prop_c2", false);
        sim.ExecuteScan();
        Assert.False(sim.GetBool("multiple_proposals"));
        Assert.Equal(0, sim.GetInt("active_ev"));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void SimultaneousEdgesAreQueuedInOrderOrReportOverflow(int capacity, bool overflow)
    {
        var sim = Simulate(TestModels.CreateSimultaneousUncontrollableModel(), new() { EventQueueCapacity = capacity });
        sim.SetBool("p_u1", true);
        sim.SetBool("p_u2", true);
        sim.ExecuteScan();
        Assert.Equal(1, sim.GetInt("active_ev"));
        Assert.Equal(overflow, sim.GetBool("queue_overflow"));
        Assert.False(sim.GetBool("enabled_ack"));
        sim.ExecuteScan();
        Assert.Equal(overflow ? 0 : 2, sim.GetInt("active_ev"));
        Assert.False(sim.GetBool("queue_overflow"));
        Assert.Equal(!overflow, sim.GetBool("enabled_ack"));
    }

    [Fact]
    public void ResetClearsPendingEventsAndTracksEdgesWhileHeld()
    {
        var sim = Simulate(TestModels.CreateSimultaneousUncontrollableModel());
        sim.SetInt("proposal", 9);
        sim.ExecuteScan();
        Assert.Equal(1, sim.GetInt("intervention_count"));
        sim.SetBool("p_u1", true);
        sim.SetBool("p_u2", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("proposal_deferred"));
        Assert.Equal(1, sim.GetInt("obs_SensorA_state"));
        sim.SetBool("RESET", true);
        sim.SetBool("p_u1", false);
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("ev_count"));
        Assert.Equal(0, sim.GetInt("intervention_count"));
        Assert.Equal(0, sim.GetInt("obs_SensorA_state"));
        Assert.False(sim.GetBool("enabled_ack"));
        Assert.False(sim.GetBool("invalid_proposal"));
        Assert.False(sim.GetBool("proposal_deferred"));
        sim.SetBool("p_u1", true);
        sim.ExecuteScan();
        sim.SetBool("RESET", false);
        sim.SetInt("proposal", 0);
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("active_ev"));
        Assert.False(sim.GetBool("fired_unc"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedEventsRequireEveryParticipatingPlant(bool queue)
    {
        var sim = Simulate(TestModels.CreateSharedEventsPlantsModel(), new() { EnableEventQueue = queue });
        sim.SetInt("proposal", 1);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("proposal_blocked"));
        Assert.False(sim.GetBool("enabled_c"));
        Assert.Equal(0, sim.GetInt("obs_PA_state"));
        sim.SetBool("p_rdy", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("enabled_c"));
        Assert.True(sim.GetBool("proposal_deferred"));
        sim.ExecuteScan();
        Assert.True(sim.GetBool("p_c"));
        Assert.Equal(1, sim.GetInt("obs_PA_state"));
        Assert.Equal(2, sim.GetInt("obs_PB_state"));

        sim.SetInt("proposal", 0);
        sim.SetBool("p_u", true);
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("active_ev"));
        Assert.Equal(1, sim.GetInt("obs_PA_state"));
        Assert.Equal(2, sim.GetInt("obs_s00_state"));
        sim.SetBool("p_u", false);
        sim.SetBool("p_prep", true);
        sim.ExecuteScan();
        sim.SetBool("p_u", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("fired_unc"));
        Assert.Equal(2, sim.GetInt("obs_PA_state"));
        Assert.Equal(4, sim.GetInt("obs_PB_state"));
        Assert.Equal(4, sim.GetInt("obs_s00_state"));
    }

    [Fact]
    public void StaleFifoEntryIsDiscardedWithoutPreemptingTheProposal()
    {
        var ready = new State("ready", Marking.Marked);
        var busy = new State("busy", Marking.Unmarked);
        var a = new Event("a", Controllability.Uncontrollable);
        var b = new Event("b", Controllability.Uncontrollable);
        var finish = new Event("finish", Controllability.Controllable);
        var plant = new DeterministicFiniteAutomaton(new Transition[]
            { (ready, a, busy), (ready, b, busy), (busy, finish, ready) }, ready, "Machine");
        var sim = Simulate(new([], [plant], [a, b, finish]));
        sim.SetBool("p_a", true);
        sim.SetBool("p_b", true);
        sim.ExecuteScan();
        Assert.Equal(1, sim.GetInt("active_ev"));
        Assert.Equal(1, sim.GetInt("ev_count"));
        sim.SetInt("proposal", 1);
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("ev_count"));
        Assert.False(sim.GetBool("fired_unc"));
        Assert.False(sim.GetBool("proposal_deferred"));
        Assert.True(sim.GetBool("p_finish"));
        Assert.Equal(3, sim.GetInt("active_ev"));
    }

    [Theory]
    [InlineData(EdgeTriggerMode.Falling, true)]
    [InlineData(EdgeTriggerMode.Level, true)]
    [InlineData(EdgeTriggerMode.Rising, false)]
    public void WithoutQueueSelectsFirstEligibleOccurrence(EdgeTriggerMode mode, bool detect)
    {
        var sim = Simulate(TestModels.CreateSimultaneousUncontrollableModel(), new()
        {
            EnableEventQueue = false, EnableEdgeDetection = detect, UncontrollableEdgeMode = mode
        });
        Assert.False(sim.HasVar("ev_queue"));
        var falling = mode == EdgeTriggerMode.Falling;
        sim.SetBool("p_u1", true);
        sim.SetBool("p_u2", true);
        if (falling)
        {
            sim.ExecuteScan();
            Assert.Equal(0, sim.GetInt("active_ev"));
            sim.SetBool("p_u1", false);
            sim.SetBool("p_u2", false);
        }
        sim.ExecuteScan();
        Assert.Equal(1, sim.GetInt("active_ev"));
        sim.ExecuteScan();
        Assert.Equal(falling ? 0 : 2, sim.GetInt("active_ev"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectBddMatchesExplicitScanByScan(bool modular)
    {
        var chain = DirectBddPlcTests.BuildChain(2);
        var supervisors = modular
            ? DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(chain.Plants, chain.Specs, null).ToArray()
            : [DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(chain.Plants, chain.Specs, null)];
        var expected = new PLCprogram(supervisors, chain.Plants, chain.Events).GenerateShield();
        var direct = new PLCprogram(supervisors, chain.Plants, chain.Events, new PlcGenerationOptions
        {
            SymbolicSupervisorEncoding = SymbolicSupervisorEncoding.DirectBdd
        }, maxStates: 1).GenerateShield(new() { IncludeComments = false });
        Assert.True(direct.UsesDirectBdd);
        Assert.True(direct.BddNodeCount > 0);
        Assert.True(direct.DecisionStructureBytesEstimate > 6 * (direct.BddNodeCount + 2));
        Assert.Contains("WHILE bdd_node", direct.StructuredText);
        Assert.DoesNotContain("(*", direct.StructuredText);
        var a = StructuredTextSimulator.Parse(expected.StructuredText);
        var b = StructuredTextSimulator.Parse(direct.StructuredText);
        var random = new Random(127);
        var actions = direct.Events.Where(e => e.IsControllable).ToArray();
        var inputs = direct.Events.Where(e => !e.IsControllable).ToArray();
        var flags = new[] { direct.BlockedVariable, direct.DeferredVariable, direct.UncontrollableFiredVariable,
            direct.InvalidProposalVariable, direct.FallbackUsedVariable, direct.QueueOverflowVariable }
            .Concat(actions.SelectMany(e => new[] { e.EnabledVariable!, e.OutputVariable! })).ToArray();
        var released = new HashSet<int>();
        for (var scan = 0; scan < 300; scan++)
        {
            var proposal = random.Next(-1, actions.Length + 2);
            a.SetInt("proposal", proposal);
            b.SetInt("proposal", proposal);
            a.SetBool("RESET", scan % 97 == 0);
            b.SetBool("RESET", scan % 97 == 0);
            foreach (var sensor in inputs)
            {
                var level = random.Next(3) == 0;
                a.SetBool(sensor.InputVariable!, level);
                b.SetBool(sensor.InputVariable!, level);
            }
            a.ExecuteScan();
            b.ExecuteScan();
            foreach (var flag in flags)
                Assert.True(a.GetBool(flag) == b.GetBool(flag), $"{flag} differs at scan {scan}");
            Assert.Equal(a.GetInt("active_ev"), b.GetInt("active_ev"));
            Assert.Equal(a.GetInt("intervention_count"), b.GetInt("intervention_count"));
            foreach (var plant in chain.Plants)
                Assert.Equal(a.GetInt($"obs_{plant.Name}_state"), b.GetInt($"obs_{plant.Name}_state"));
            released.Add(b.GetInt("active_ev"));
        }
        Assert.All(actions, action => Assert.Contains(action.Id, released));
    }

    [Fact]
    public void OptionsValidateCapacityAndSanitizeNames()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShieldGenerationOptions { EventQueueCapacity = 0 });
        var plc = Program(TestModels.CreatePriorityChoiceModel());
        var shield = plc.GenerateShield(new() { FunctionBlockName = "my bad-shield!", IncludeComments = false });
        Assert.Equal("my_bad_shield", shield.FunctionBlockName);
        Assert.Equal("my_bad_shield_PRG", shield.WrapperProgramName);
        Assert.DoesNotContain("(*", shield.StructuredText);
        Assert.Equal(4, shield.TrackedStateCount); // one supervisor state and three plant states
        Assert.Equal(8, shield.StateMemoryBytesEstimate); // four BOOLs and two INTs; no sensors or queue
        var keyword = plc.GenerateShield(new() { FunctionBlockName = "PROGRAM" });
        Assert.NotEqual("PROGRAM", keyword.FunctionBlockName);
        Assert.Equal($"{keyword.FunctionBlockName}_PRG", keyword.WrapperProgramName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void XmlExportsBothPousWithMatchingInterfacesAndTask(bool codesys)
    {
        XNamespace ns = "http://www.plcopen.org/xml/tc6_0200";
        var plc = Program(TestModels.CreateSmallFactoryModular());
        var options = new ShieldGenerationOptions { FunctionBlockName = "Guard", WrapperProgramName = "RunGuard" };
        var xml = new XmlExportOptions { CompanyName = "Shield test" };
        var doc = XDocument.Parse(codesys ? plc.ToShieldCodesysXml(options, xml) : plc.ToShieldPlcOpenXml(options, xml));
        Assert.Equal("Shield test", (string?)doc.Root!.Element(ns + "fileHeader")!.Attribute("companyName"));
        var pous = doc.Descendants(ns + "pou").ToArray();
        Assert.Equal(2, pous.Length);
        var fb = pous.Single(p => (string?)p.Attribute("pouType") == "functionBlock");
        var wrapper = pous.Single(p => (string?)p.Attribute("pouType") == "program");
        Assert.Equal("Guard", (string?)fb.Attribute("name"));
        Assert.Equal("RunGuard", (string?)wrapper.Attribute("name"));
        var iface = fb.Element(ns + "interface")!;
        Assert.Contains(iface.Element(ns + "inputVars")!.Elements(), v => (string?)v.Attribute("name") == "proposal");
        Assert.Single(iface.Element(ns + "outputVars")!.Descendants(ns + "DINT"));
        Assert.Single(iface.Element(ns + "localVars")!.Descendants(ns + "array"));
        var instance = Assert.Single(wrapper.Descendants(ns + "derived"));
        Assert.Equal("Guard", (string?)instance.Attribute("name"));
        var call = wrapper.Descendants(ns + "ST").Single().Value;
        Assert.Contains("shield_instance(", call);
        Assert.Contains("p_a1 := shield_instance.p_a1;", call);
        Assert.Contains("proposal := proposal", call);
        if (codesys)
        {
            var task = Assert.Single(doc.Descendants(ns + "task"));
            Assert.Equal("MainTask", (string?)task.Attribute("name"));
            Assert.Equal("RunGuard", (string?)task.Element(ns + "pouInstance")!.Attribute("name"));
            foreach (var pou in pous)
            {
                var id = pou.Descendants(ns + "ObjectId").Single().Value;
                Assert.Contains(doc.Descendants(ns + "Object"), obj => (string?)obj.Attribute("ObjectId") == id &&
                    (string?)obj.Attribute("Name") == (string?)pou.Attribute("name"));
            }
        }
        else
        {
            Assert.Equal(2, doc.Root.Element(ns + "types")!.Element(ns + "pous")!.Elements().Count());
            Assert.Empty(doc.Descendants(ns + "addData"));
        }
    }
}
