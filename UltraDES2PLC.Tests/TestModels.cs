using UltraDES;

namespace UltraDES2PLC.Tests;

internal sealed record DesFixture(
    DeterministicFiniteAutomaton[] Supervisors,
    DeterministicFiniteAutomaton[] Plants,
    Event[] Events);

internal static class TestModels
{
    /// <summary>
    /// Classic Wonham Small Factory: M1, M2, and a 1-slot buffer specification,
    /// synthesized via MonolithicSupervisor.
    /// </summary>
    public static DesFixture CreateSmallFactoryMonolithic()
    {
        var (plants, specs, events) = BuildSmallFactoryParts();
        var sup = DeterministicFiniteAutomaton.MonolithicSupervisor(plants, specs, true);
        return new DesFixture([sup], plants, events);
    }

    /// <summary>
    /// Classic Wonham Small Factory synthesized via LocalModularReducedSupervisor.
    /// </summary>
    public static DesFixture CreateSmallFactoryModular()
    {
        var (plants, specs, events) = BuildSmallFactoryParts();
        var sups = DeterministicFiniteAutomaton.LocalModularReducedSupervisor(plants, specs).ToArray();
        return new DesFixture(sups, plants, events);
    }

    private static (DeterministicFiniteAutomaton[] Plants, DeterministicFiniteAutomaton[] Specs, Event[] Events) BuildSmallFactoryParts()
    {
        var idle = new State("idle", Marking.Marked);
        var working = new State("working", Marking.Unmarked);

        var empty = new State("empty", Marking.Marked);
        var full = new State("full", Marking.Unmarked);

        var a1 = new Event("a1", Controllability.Controllable);
        var b1 = new Event("b1", Controllability.Uncontrollable);
        var a2 = new Event("a2", Controllability.Controllable);
        var b2 = new Event("b2", Controllability.Uncontrollable);

        var m1 = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (idle, a1, working),
                (working, b1, idle)
            },
            idle,
            "M1");

        var m2 = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (idle, a2, working),
                (working, b2, idle)
            },
            idle,
            "M2");

        var buffer = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (empty, b1, full),
                (full, a2, empty)
            },
            empty,
            "Buffer");

        return ([m1, m2], [buffer], [a1, b1, a2, b2]);
    }

    /// <summary>
    /// Multi-supervisor modular system (3 machines, 2 buffer specifications -> 2 modular reduced supervisors)
    /// with multiple controllable and uncontrollable events.
    /// </summary>
    public static DesFixture CreateMultiSupervisorModular()
    {
        var idle = new State("idle", Marking.Marked);
        var busy = new State("busy", Marking.Unmarked);
        var empty = new State("empty", Marking.Marked);
        var full = new State("full", Marking.Unmarked);

        var a1 = new Event("a1", Controllability.Controllable);
        var b1 = new Event("b1", Controllability.Uncontrollable);
        var a2 = new Event("a2", Controllability.Controllable);
        var b2 = new Event("b2", Controllability.Uncontrollable);
        var a3 = new Event("a3", Controllability.Controllable);
        var b3 = new Event("b3", Controllability.Uncontrollable);

        var m1 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a1, busy), (busy, b1, idle) }, idle, "M1");
        var m2 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a2, busy), (busy, b2, idle) }, idle, "M2");
        var m3 = new DeterministicFiniteAutomaton(new Transition[] { (idle, a3, busy), (busy, b3, idle) }, idle, "M3");

        var buf1 = new DeterministicFiniteAutomaton(new Transition[] { (empty, b1, full), (full, a2, empty) }, empty, "Buf1");
        var buf2 = new DeterministicFiniteAutomaton(new Transition[] { (empty, b2, full), (full, a3, empty) }, empty, "Buf2");

        var plants = new[] { m1, m2, m3 };
        var specs = new[] { buf1, buf2 };
        var sups = DeterministicFiniteAutomaton.LocalModularReducedSupervisor(plants, specs).ToArray();

        return new DesFixture(sups, plants, [a1, b1, a2, b2, a3, b3]);
    }

    /// <summary>
    /// Linear controllable chain q0 --c1--> q1 --c2--> q2 --c3--> q3 for testing anti-avalanche.
    /// </summary>
    public static DesFixture CreateAvalancheChainModel()
    {
        var q0 = new State("q0", Marking.Marked);
        var q1 = new State("q1", Marking.Unmarked);
        var q2 = new State("q2", Marking.Unmarked);
        var q3 = new State("q3", Marking.Marked);

        var c1 = new Event("c1", Controllability.Controllable);
        var c2 = new Event("c2", Controllability.Controllable);
        var c3 = new Event("c3", Controllability.Controllable);

        var plant = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (q0, c1, q1),
                (q1, c2, q2),
                (q2, c3, q3)
            },
            q0,
            "ChainPlant");

        var s0 = new State("s0", Marking.Marked);
        var sup = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (s0, c1, s0),
                (s0, c2, s0),
                (s0, c3, s0)
            },
            s0,
            "AllowAll");

        return new DesFixture([sup], [plant], [c1, c2, c3]);
    }

    /// <summary>
    /// Two independent plants triggered by uncontrollable events u1 and u2,
    /// plus a supervisor tracking both, to test FIFO event queueing on simultaneous rising edges.
    /// </summary>
    public static DesFixture CreateSimultaneousUncontrollableModel()
    {
        var p0 = new State("p0", Marking.Marked);
        var p1 = new State("p1", Marking.Marked);
        var q0 = new State("q0", Marking.Marked);
        var q1 = new State("q1", Marking.Marked);

        var u1 = new Event("u1", Controllability.Uncontrollable);
        var u2 = new Event("u2", Controllability.Uncontrollable);
        var ack = new Event("ack", Controllability.Controllable);

        var plant1 = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (p0, u1, p1),
                (p1, ack, p0)
            },
            p0,
            "SensorA");

        var plant2 = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (q0, u2, q1),
                (q1, ack, q0)
            },
            q0,
            "SensorB");

        // Supervisor allows ack only after both u1 and u2 occurred (in either order).
        var s00 = new State("s00", Marking.Marked);
        var s10 = new State("s10", Marking.Unmarked);
        var s01 = new State("s01", Marking.Unmarked);
        var s11 = new State("s11", Marking.Unmarked);

        var sup = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (s00, u1, s10),
                (s00, u2, s01),
                (s10, u2, s11),
                (s01, u1, s11),
                (s11, ack, s00)
            },
            s00,
            "JoinSup");

        return new DesFixture([sup], [plant1, plant2], [u1, u2, ack]);
    }

    /// <summary>
    /// Plant with two controllable events c1 and c2 simultaneously enabled at initial state q0.
    /// </summary>
    public static DesFixture CreatePriorityChoiceModel()
    {
        var q0 = new State("q0", Marking.Marked);
        var q1 = new State("q1", Marking.Marked);
        var q2 = new State("q2", Marking.Marked);

        var c1 = new Event("c1", Controllability.Controllable);
        var c2 = new Event("c2", Controllability.Controllable);

        var plant = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (q0, c1, q1),
                (q0, c2, q2)
            },
            q0,
            "ChoicePlant");

        var s0 = new State("s0", Marking.Marked);
        var sup = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (s0, c1, s0),
                (s0, c2, s0)
            },
            s0,
            "AllowChoice");

        return new DesFixture([sup], [plant], [c1, c2]);
    }

    /// <summary>
    /// Two modular supervisors SupA and SupB sharing controllable event 'go'.
    /// SupA starts blocking 'go' until uncontrollable 'rA' occurs.
    /// SupB starts blocking 'go' until uncontrollable 'rB' occurs.
    /// 'go' must remain disabled (d_go = TRUE) while EITHER supervisor blocks it,
    /// and fire only once BOTH supervisors allow it.
    /// </summary>
    public static DesFixture CreateModularDisablementModel()
    {
        var idle = new State("idle", Marking.Marked);
        var done = new State("done", Marking.Marked);
        var wait = new State("wait", Marking.Unmarked);
        var ready = new State("ready", Marking.Marked);

        var rA = new Event("rA", Controllability.Uncontrollable);
        var rB = new Event("rB", Controllability.Uncontrollable);
        var go = new Event("go", Controllability.Controllable);

        var plant = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (idle, rA, idle),
                (idle, rB, idle),
                (idle, go, done)
            },
            idle,
            "GatePlant");

        var supA = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (wait, rA, ready),
                (ready, go, ready)
            },
            wait,
            "SupA");

        var supB = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (wait, rB, ready),
                (ready, go, ready)
            },
            wait,
            "SupB");

        return new DesFixture([supA, supB], [plant], [rA, rB, go]);
    }

    /// <summary>
    /// Model containing CIF and IEC 61131-3 reserved keywords as names and an unmarked sink state
    /// to verify identifier sanitization and escaping.
    /// </summary>
    public static DesFixture CreateKeywordAndSinkModel()
    {
        var initial = new State("initial", Marking.Marked);
        var end = new State("end", Marking.Unmarked); // unmarked sink state with no outgoing edges

        var evPlant = new Event("plant", Controllability.Controllable);
        var evAnd = new Event("AND", Controllability.Uncontrollable);

        var plant = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (initial, evAnd, initial),
                (initial, evPlant, end)
            },
            initial,
            "location");

        var s0 = new State("marked", Marking.Marked);
        var sup = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (s0, evAnd, s0),
                (s0, evPlant, s0)
            },
            s0,
            "supervisor");

        return new DesFixture([sup], [plant], [evPlant, evAnd]);
    }

    /// <summary>
    /// Full-scale SDiM conveyor system from Example/Program.cs (4 plants, 3 modular reduced supervisors, 17 events).
    /// </summary>
    public static DesFixture CreateSdimConveyorModel()
    {
        var s1 = new State("s1", Marking.Marked);
        var s2 = new State("s2", Marking.Unmarked);
        var s3 = new State("s3", Marking.Unmarked);
        var s4 = new State("s4", Marking.Unmarked);
        var s5 = new State("s5", Marking.Unmarked);
        var s6 = new State("s6", Marking.Unmarked);
        var s7 = new State("s7", Marking.Unmarked);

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

        var EP = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, ep, s2), (s2, sp_r, s3), (s3, cg, s4), (s3, cp, s4), (s4, sp_f, s1)
        }, s1, "EP");

        var EE = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, see_f, s2), (s2, see_r, s3), (s3, ee, s4), (s4, sse_r, s1)
        }, s1, "EE");

        var ED = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, sed_f, s2), (s2, sed_r, s3), (s3, ed, s4), (s4, ssd_r, s1)
        }, s1, "ED");

        var EC = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, sp_r, s2), (s2, sp_f, s3), (s3, cf, s4), (s4, spos, s5),
            (s5, cd, s6), (s6, sed_r, s1), (s5, ce, s7), (s7, see_r, s1)
        }, s1, "EC");

        var E2 = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, cg, s2), (s2, cd, s1), (s1, cp, s3), (s3, ce, s1)
        }, s1, "E2");

        var E3 = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, see_r, s2), (s2, ee, s1)
        }, s1, "E3");

        var E4 = new DeterministicFiniteAutomaton(new Transition[]
        {
            (s1, sed_r, s2), (s2, ed, s1)
        }, s1, "E4");

        var plants = new[] { EC, ED, EP, EE };
        var specs = new[] { E2, E3, E4 };
        var sups = DeterministicFiniteAutomaton.LocalModularReducedSupervisor(plants, specs).ToArray();
        var events = new[] { ep, cg, cp, sp_r, sp_f, see_f, see_r, sse_r, sed_r, sed_f, ssd_r, ee, ed, cf, ce, cd, spos };

        return new DesFixture(sups, plants, events);
    }

    /// <summary>
    /// Two plants PA and PB sharing BOTH the controllable event 'c' and the uncontrollable event 'u',
    /// plus a supervisor that tracks the joint evolution.
    /// <code>
    /// PA: A0 -(c)-> A1 -(u)-> A2
    /// PB: B0 -(rdy)-> B1 -(c)-> B2 -(prep)-> B3 -(u)-> B4
    /// Sup: S0 -(rdy)-> S1 -(c)-> S2 -(prep)-> S3 -(u)-> S4,  S0 -(c)-> Sc (trap),  S2 -(u)-> Sx (trap)
    /// </code>
    /// 'rdy' (uncontrollable, PB only) moves PB to B1 where it enables 'c'.
    /// 'prep' (uncontrollable, PB only, pulsed by the tests) moves PB from B2 to B3 where it enables 'u'.
    /// Initially PA enables 'c' but PB (in B0) does not; after 'c', PA (in A1) enables 'u' but PB (in B2) does not.
    /// The supervisor traps Sc/Sx make an unsynchronized firing of 'c' or 'u' observable.
    /// </summary>
    public static DesFixture CreateSharedEventsPlantsModel()
    {
        var A0 = new State("A0", Marking.Marked);
        var A1 = new State("A1", Marking.Unmarked);
        var A2 = new State("A2", Marking.Marked);

        var B0 = new State("B0", Marking.Marked);
        var B1 = new State("B1", Marking.Unmarked);
        var B2 = new State("B2", Marking.Unmarked);
        var B3 = new State("B3", Marking.Unmarked);
        var B4 = new State("B4", Marking.Marked);

        var rdy = new Event("rdy", Controllability.Uncontrollable);
        var c = new Event("c", Controllability.Controllable);
        var prep = new Event("prep", Controllability.Uncontrollable);
        var u = new Event("u", Controllability.Uncontrollable);

        var pa = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (A0, c, A1),
                (A1, u, A2)
            },
            A0,
            "PA");

        var pb = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (B0, rdy, B1),
                (B1, c, B2),
                (B2, prep, B3),
                (B3, u, B4)
            },
            B0,
            "PB");

        var S0 = new State("S0", Marking.Marked);
        var S1 = new State("S1", Marking.Unmarked);
        var S2 = new State("S2", Marking.Unmarked);
        var S3 = new State("S3", Marking.Unmarked);
        var S4 = new State("S4", Marking.Marked);
        var Sc = new State("Sc", Marking.Unmarked);
        var Sx = new State("Sx", Marking.Unmarked);

        var sup = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (S0, rdy, S1),
                (S0, c, Sc),
                (S1, c, S2),
                (S2, u, Sx),
                (S2, prep, S3),
                (S3, u, S4)
            },
            S0,
            "SharedSup");

        return new DesFixture([sup], [pa, pb], [rdy, c, prep, u]);
    }

    /// <summary>
    /// Supervisor-only uncontrollable event 'us' (no plant has it in its alphabet, so there is no plant
    /// eligibility guard) together with plant PZ whose uncontrollable 'uz' is enabled only in z1.
    /// </summary>
    public static DesFixture CreateSupervisorOnlyUncontrollableModel()
    {
        var z0 = new State("z0", Marking.Marked);
        var z1 = new State("z1", Marking.Unmarked);

        var us = new Event("us", Controllability.Uncontrollable);
        var w = new Event("w", Controllability.Controllable);
        var uz = new Event("uz", Controllability.Uncontrollable);

        var pz = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (z0, w, z1),
                (z1, uz, z0)
            },
            z0,
            "PZ");

        var t0 = new State("t0", Marking.Marked);
        var t1 = new State("t1", Marking.Unmarked);
        var sup = new DeterministicFiniteAutomaton(
            new Transition[]
            {
                (t0, us, t1),
                (t0, w, t0),
                (t0, uz, t1),
                (t1, us, t1),
                (t1, w, t1)
            },
            t0,
            "EdgeSup");

        return new DesFixture([sup], [pz], [us, w, uz]);
    }
}
