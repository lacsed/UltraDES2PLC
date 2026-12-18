using Xunit;

namespace UltraDES2PLC.Tests;

public class BehavioralSimulationTests
{
    [Fact]
    public void AntiAvalanche_FiresAtMostOneTransitionPerScanCycle_AlongEnabledChain()
    {
        var fixture = TestModels.CreateAvalancheChainModel();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { EnableAntiAvalanche = true });

        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Initial state: q0 (index 0)
        Assert.Equal(0, sim.GetInt("ChainPlant_state"));
        Assert.True(sim.GetBool("ChainPlant_q0"));
        Assert.False(sim.GetBool("ChainPlant_q1"));

        // Scan 1: Only c1 fires -> moves q0 -> q1 (must NOT avalanche to q2 or q3!)
        sim.ExecuteScan();
        Assert.True(sim.GetBool("c1"));
        Assert.True(sim.GetBool("p_c1"));
        Assert.False(sim.GetBool("c2"));
        Assert.False(sim.GetBool("c3"));
        Assert.Equal(1, sim.GetInt("ChainPlant_state"));
        Assert.True(sim.GetBool("ChainPlant_q1"));
        Assert.False(sim.GetBool("ChainPlant_q0"));

        // Scan 2: Only c2 fires -> moves q1 -> q2 (must NOT avalanche to q3!)
        sim.ExecuteScan();
        Assert.False(sim.GetBool("c1"));
        Assert.True(sim.GetBool("c2"));
        Assert.True(sim.GetBool("p_c2"));
        Assert.False(sim.GetBool("c3"));
        Assert.Equal(2, sim.GetInt("ChainPlant_state"));
        Assert.True(sim.GetBool("ChainPlant_q2"));

        // Scan 3: Only c3 fires -> moves q2 -> q3
        sim.ExecuteScan();
        Assert.False(sim.GetBool("c1"));
        Assert.False(sim.GetBool("c2"));
        Assert.True(sim.GetBool("c3"));
        Assert.True(sim.GetBool("p_c3"));
        Assert.Equal(3, sim.GetInt("ChainPlant_state"));
        Assert.True(sim.GetBool("ChainPlant_q3"));

        // Scan 4: Terminal state q3 -> no further transitions
        sim.ExecuteScan();
        Assert.False(sim.GetBool("c1"));
        Assert.False(sim.GetBool("c2"));
        Assert.False(sim.GetBool("c3"));
        Assert.Equal(3, sim.GetInt("ChainPlant_state"));
    }

    [Fact]
    public void EventQueue_SimultaneousUncontrollableRisingEdges_ProcessesFirstInScanN_AndSecondInScanNPlus1()
    {
        var fixture = TestModels.CreateSimultaneousUncontrollableModel();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions
            {
                EnableEdgeDetection = true,
                UncontrollableEdgeMode = EdgeTriggerMode.Rising,
                EnableEventQueue = true,
                EnableAntiAvalanche = true
            });

        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Scan 0: idle baseline (sensors LOW)
        sim.SetBool("p_u1", false);
        sim.SetBool("p_u2", false);
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("SensorA_state"));
        Assert.Equal(0, sim.GetInt("SensorB_state"));
        Assert.Equal(0, sim.GetInt("ev_count"));
        Assert.True(sim.GetBool("d_ack")); // ack disabled until both u1 & u2 occur

        // Scan 1 (Scan N): BOTH p_u1 and p_u2 rise simultaneously in the same scan cycle!
        sim.SetBool("p_u1", true);
        sim.SetBool("p_u2", true);
        sim.ExecuteScan();

        // First event (u1) must be processed in Scan N; second (u2) stays queued (ev_count == 1)
        Assert.True(sim.GetBool("u1"));
        Assert.False(sim.GetBool("u2"));
        Assert.False(sim.GetBool("ack"));
        Assert.Equal(1, sim.GetInt("SensorA_state")); // SensorA transitioned p0 -> p1
        Assert.Equal(0, sim.GetInt("SensorB_state")); // SensorB waiting for dequeued u2
        Assert.Equal(1, sim.GetInt("ev_count"));
        Assert.False(sim.GetBool("ev_queue_overflow"));

        // Scan 2 (Scan N+1): sensors remain HIGH (no new rising edges!)
        // Queued u2 must be dequeued and processed now — neither event lost!
        sim.ExecuteScan();
        Assert.False(sim.GetBool("u1"));
        Assert.True(sim.GetBool("u2"));
        Assert.False(sim.GetBool("ack"));
        Assert.Equal(1, sim.GetInt("SensorA_state"));
        Assert.Equal(1, sim.GetInt("SensorB_state")); // SensorB transitioned q0 -> q1
        Assert.Equal(0, sim.GetInt("ev_count"));
        Assert.False(sim.GetBool("d_ack")); // JoinSup reached s11 -> ack now enabled!

        // Scan 3 (Scan N+2): queue empty, both plants ready & JoinSup allows ack -> ack fires!
        sim.ExecuteScan();
        Assert.True(sim.GetBool("ack"));
        Assert.True(sim.GetBool("p_ack"));
        Assert.Equal(0, sim.GetInt("SensorA_state"));
        Assert.Equal(0, sim.GetInt("SensorB_state"));
    }

    [Fact]
    public void EventQueue_FallingEdgeMode_SimultaneousFallingEdges_BothPreservedAcrossScans()
    {
        var fixture = TestModels.CreateSimultaneousUncontrollableModel();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions
            {
                EnableEdgeDetection = true,
                UncontrollableEdgeMode = EdgeTriggerMode.Falling,
                EnableEventQueue = true,
                EnableAntiAvalanche = true
            });

        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Scan 1: Prime both sensors HIGH (no falling edge yet)
        sim.SetBool("p_u1", true);
        sim.SetBool("p_u2", true);
        sim.ExecuteScan();
        Assert.Equal(0, sim.GetInt("SensorA_state"));
        Assert.Equal(0, sim.GetInt("SensorB_state"));

        // Scan 2: Both drop HIGH -> LOW simultaneously
        sim.SetBool("p_u1", false);
        sim.SetBool("p_u2", false);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("u1"));
        Assert.False(sim.GetBool("u2"));
        Assert.Equal(1, sim.GetInt("SensorA_state"));
        Assert.Equal(0, sim.GetInt("SensorB_state"));
        Assert.Equal(1, sim.GetInt("ev_count"));

        // Scan 3: Second falling event dequeued
        sim.ExecuteScan();
        Assert.True(sim.GetBool("u2"));
        Assert.Equal(1, sim.GetInt("SensorB_state"));
        Assert.Equal(0, sim.GetInt("ev_count"));
    }

    [Theory]
    [InlineData("c1", "c2", "ChoicePlant_q1")]
    [InlineData("c2", "c1", "ChoicePlant_q2")]
    public void DeterministicControllablePriority_AlwaysFiresFirstListedEvent(
        string firstPriority,
        string secondPriority,
        string expectedDestBoolVar)
    {
        var fixture = TestModels.CreatePriorityChoiceModel();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions
            {
                EnableAntiAvalanche = true,
                ControllableEventPriority = [firstPriority, secondPriority]
            });

        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());
        sim.ExecuteScan();

        Assert.True(sim.GetBool(firstPriority), $"Expected '{firstPriority}' to fire first.");
        Assert.True(sim.GetBool($"p_{firstPriority}"));
        Assert.False(sim.GetBool(secondPriority), $"Expected '{secondPriority}' NOT to fire in same scan.");
        Assert.False(sim.GetBool($"p_{secondPriority}"));
        Assert.True(sim.GetBool(expectedDestBoolVar));
    }

    [Fact]
    public void ModularSupervisorDisablement_BlocksWhileAnySupervisorDisables_FiresOnceAllAllow()
    {
        var fixture = TestModels.CreateModularDisablementModel();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events);

        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Scan 1: Neither SupA nor SupB allows 'go' -> d_go must be TRUE, 'go' blocked
        sim.ExecuteScan();
        Assert.True(sim.GetBool("d_go"));
        Assert.False(sim.GetBool("go"));
        Assert.False(sim.GetBool("p_go"));
        Assert.True(sim.GetBool("GatePlant_idle"));

        // Scan 2: Rising edge on p_rA -> SupA transitions wait -> ready (SupA now ALLOWS 'go'),
        // but SupB is still in wait (SupB still DISABLES 'go') -> d_go must STILL be TRUE!
        sim.SetBool("p_rA", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("rA"));
        Assert.True(sim.GetBool("s00_ready")); // SupA allows 'go'
        Assert.True(sim.GetBool("s01_wait"));  // SupB still blocks 'go'
        Assert.True(sim.GetBool("d_go"));      // Modular OR disablement still TRUE!
        Assert.False(sim.GetBool("go"));

        // Scan 3: No new inputs; verify 'go' STILL does not fire while SupB disables it
        sim.ExecuteScan();
        Assert.True(sim.GetBool("d_go"));
        Assert.False(sim.GetBool("go"));
        Assert.False(sim.GetBool("p_go"));
        Assert.True(sim.GetBool("GatePlant_idle"));

        // Scan 4: Rising edge on p_rB -> SupB transitions wait -> ready; post-transition d_go becomes FALSE
        sim.SetBool("p_rB", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("rB"));
        Assert.True(sim.GetBool("s00_ready"));
        Assert.True(sim.GetBool("s01_ready"));
        Assert.False(sim.GetBool("d_go")); // Both modular supervisors now allow 'go'!
        Assert.False(sim.GetBool("go"));   // Anti-avalanche: rB fired in this scan, so 'go' waits for next scan

        // Scan 5: Both supervisors allow 'go' and plant is idle -> 'go' fires!
        sim.ExecuteScan();
        Assert.False(sim.GetBool("d_go"));
        Assert.True(sim.GetBool("go"));
        Assert.True(sim.GetBool("p_go"));
        Assert.True(sim.GetBool("GatePlant_done"));
        Assert.False(sim.GetBool("GatePlant_idle"));
    }

    [Fact]
    public void SmallFactoryClosedLoop_EnforcesBufferCapacityAndSupportsStartReset()
    {
        var fixture = TestModels.CreateSmallFactoryModular();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events);
        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Scan 1: Buffer empty -> a2 disabled, a1 fires -> M1 becomes working
        sim.ExecuteScan();
        Assert.True(sim.GetBool("d_a2"));
        Assert.False(sim.GetBool("d_a1"));
        Assert.True(sim.GetBool("a1"));
        Assert.True(sim.GetBool("p_a1"));
        Assert.False(sim.GetBool("a2"));
        Assert.True(sim.GetBool("M1_working"));
        Assert.True(sim.GetBool("M2_idle"));

        // Scan 2: M1 finishes part (b1 rising edge) -> Buffer becomes full!
        // Supervisor disables a1 (buffer full) and enables a2.
        sim.SetBool("p_b1", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("b1"));
        Assert.True(sim.GetBool("M1_idle"));
        Assert.True(sim.GetBool("d_a1"));  // Buffer full -> M1 must NOT start another part!
        Assert.False(sim.GetBool("d_a2")); // Buffer full -> M2 is allowed to take part!

        // Scan 3: a2 fires -> M2 starts working, buffer becomes empty again!
        sim.ExecuteScan();
        Assert.True(sim.GetBool("a2"));
        Assert.True(sim.GetBool("p_a2"));
        Assert.False(sim.GetBool("a1"));
        Assert.True(sim.GetBool("M2_working"));
        Assert.False(sim.GetBool("d_a1")); // Buffer empty -> a1 allowed again!

        // Scan 4: Assert START -> resets all states & outputs cleanly
        sim.SetBool("START", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("M1_idle"));
        Assert.True(sim.GetBool("M2_idle"));
        Assert.False(sim.GetBool("M1_working"));
        Assert.False(sim.GetBool("M2_working"));
        Assert.False(sim.GetBool("a1"));
        Assert.False(sim.GetBool("a2"));
    }

    [Fact]
    public void SdimConveyor_GeneratedSt_ParsesAndExecutesScanCyclesCleanly()
    {
        var fixture = TestModels.CreateSdimConveyorModel();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events);
        var sim = StructuredTextSimulator.Parse(plc.ToStructuredText());

        // Scan 1: Main conveyor turns on (ep)
        sim.ExecuteScan();
        Assert.True(sim.GetBool("ep"));
        Assert.True(sim.GetBool("p_ep"));
        Assert.True(sim.GetBool("EP_s2"));

        // Scan 2: Pallet sensor rises (sp_r) -> EP moves s2->s3 and EC moves s1->s2
        sim.SetBool("p_sp_r", true);
        sim.ExecuteScan();
        Assert.True(sim.GetBool("sp_r"));
        Assert.True(sim.GetBool("EP_s3"));
        Assert.True(sim.GetBool("EC_s2"));
    }
}
