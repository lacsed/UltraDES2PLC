using System.Text;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates IEC 61131-3 Instruction List (IL) implementing the layered SCT architecture
/// (edge detection, event latch, modular disablement, deterministic priority, anti-avalanche,
/// supervisor/plant transitions, and output actuation).
/// </summary>
internal static class InstructionListGenerator
{
    public static string Generate(DesControlModel model)
    {
        var sb = new StringBuilder();
        var comments = model.Options.IncludeComments;
        var trigType = model.EffectiveEdgeMode switch
        {
            EdgeTriggerMode.Rising => "R_TRIG",
            EdgeTriggerMode.Falling => "F_TRIG",
            _ => null
        };

        if (comments)
        {
            sb.AppendLine("(* UltraDES2PLC — IEC 61131-3 Instruction List (IL) *)");
            sb.AppendLine($"(* EdgeMode: {model.EffectiveEdgeMode}, EventQueue: {model.Options.EnableEventQueue}, AntiAvalanche: {model.Options.EnableAntiAvalanche} *)");
        }

        sb.AppendLine($"PROGRAM {model.PouName}");
        sb.AppendLine("VAR");
        sb.AppendLine($"    {model.StartVar} : BOOL;");
        if (model.Options.EnableAntiAvalanche)
            sb.AppendLine($"    {model.TransitionFiredVar} : BOOL;");

        foreach (var u in model.UncontrollableEvents)
        {
            sb.AppendLine($"    {u.SignalVar} : BOOL;");
            sb.AppendLine($"    {u.EventVar} : BOOL;");
            sb.AppendLine($"    {u.EdgeVar} : BOOL;");
            if (trigType is not null && u.TrigInstance is not null)
                sb.AppendLine($"    {u.TrigInstance} : {trigType};");
            if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue && u.LatchedVar is not null)
                sb.AppendLine($"    {u.LatchedVar} : BOOL;");
        }

        foreach (var c in model.ControllableEvents)
        {
            sb.AppendLine($"    {c.EventVar} : BOOL;");
            sb.AppendLine($"    {c.SignalVar} : BOOL;");
            sb.AppendLine($"    {c.DisableVar} : BOOL;");
        }

        foreach (var sup in model.Supervisors)
        {
            foreach (var s in sup.States)
                sb.AppendLine($"    {s.BoolVar} : BOOL := {(s.IsInitial ? "TRUE" : "FALSE")};");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    {sup.CodeName}_moved : BOOL;");
        }

        foreach (var plant in model.Plants)
        {
            foreach (var s in plant.States)
                sb.AppendLine($"    {s.BoolVar} : BOOL := {(s.IsInitial ? "TRUE" : "FALSE")};");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    {plant.CodeName}_moved : BOOL;");
        }

        if (model.DirectBdd is { } bdd)
        {
            foreach (var bit in bdd.Bits)
                sb.AppendLine($"    {bit.VarName} : BOOL;");
            for (var n = 2; n < bdd.TableSize; n++)
                sb.AppendLine($"    {DirectBddCodeEmitter.NodeVarName(n)} : BOOL;");
        }

        sb.AppendLine("END_VAR");
        sb.AppendLine();

        // Layer 0: Initialization / Reset on START
        if (comments) sb.AppendLine("(* Layer 0: Initialization / Reset *)");
        sb.AppendLine($"    LD      {model.StartVar}");
        sb.AppendLine("    JMPCN   L_LAYER1_EDGE");
        sb.AppendLine("    LD      TRUE");
        foreach (var sup in model.Supervisors)
        {
            foreach (var s in sup.States)
                sb.AppendLine($"    {(s.IsInitial ? "S" : "R")}       {s.BoolVar}");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    R       {sup.CodeName}_moved");
        }
        foreach (var plant in model.Plants)
        {
            foreach (var s in plant.States)
                sb.AppendLine($"    {(s.IsInitial ? "S" : "R")}       {s.BoolVar}");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    R       {plant.CodeName}_moved");
        }
        if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue)
        {
            foreach (var u in model.UncontrollableEvents)
                sb.AppendLine($"    R       {u.LatchedVar}");
        }
        if (model.Options.EnableAntiAvalanche)
            sb.AppendLine($"    R       {model.TransitionFiredVar}");
        sb.AppendLine("    LD      FALSE");
        foreach (var ev in model.Events)
            sb.AppendLine($"    ST      {ev.EventVar}");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"    ST      {c.SignalVar}");
        sb.AppendLine("    RET");
        sb.AppendLine();

        // Layer 1: Input Conditioning & Edge Detection
        sb.AppendLine("L_LAYER1_EDGE:");
        if (comments) sb.AppendLine("(* Layer 1: Input Conditioning & Edge Detection *)");
        foreach (var u in model.UncontrollableEvents)
        {
            if (trigType is not null && u.TrigInstance is not null)
            {
                sb.AppendLine($"    CAL     {u.TrigInstance}(CLK := {u.SignalVar})");
                sb.AppendLine($"    LD      {u.TrigInstance}.Q");
                sb.AppendLine($"    ST      {u.EdgeVar}");
            }
            else
            {
                sb.AppendLine($"    LD      {u.SignalVar}");
                sb.AppendLine($"    ST      {u.EdgeVar}");
            }
        }
        sb.AppendLine();

        // Layer 2: Uncontrollable Event Latching
        if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue && model.UncontrollableEvents.Count > 0)
        {
            if (comments) sb.AppendLine("(* Layer 2: Uncontrollable Event Latching *)");
            foreach (var u in model.UncontrollableEvents)
            {
                sb.AppendLine($"    LD      {u.EdgeVar}");
                sb.AppendLine($"    S       {u.LatchedVar}");
            }
            sb.AppendLine();
        }

        // Layer 3: Modular Supervisor Disablement
        if (model.DirectBdd is not null)
        {
            if (comments) sb.AppendLine("(* Layer 3: Direct BDD disablement (bottom-up Boolean DAG of BDD nodes) *)");
            foreach (var a in DirectBddCodeEmitter.BuildDag(model))
            {
                switch (a.Kind)
                {
                    case DagKind.Bit:
                        if (a.OrTerms.Length == 0)
                            sb.AppendLine("    LD      FALSE");
                        else
                        {
                            sb.AppendLine($"    LD      {a.OrTerms[0]}");
                            for (var i = 1; i < a.OrTerms.Length; i++)
                                sb.AppendLine($"    OR      {a.OrTerms[i]}");
                        }
                        break;
                    case DagKind.Node:
                        sb.AppendLine($"    LD      {a.Bit}");
                        sb.AppendLine($"    AND     {a.High ?? (a.HighConst ? "TRUE" : "FALSE")}");
                        sb.AppendLine("    OR(");
                        sb.AppendLine($"    LDN     {a.Bit}");
                        sb.AppendLine($"    AND     {a.Low ?? (a.LowConst ? "TRUE" : "FALSE")}");
                        sb.AppendLine("    )");
                        break;
                    case DagKind.Root:
                        sb.AppendLine($"    LD      {a.Bit ?? (a.LowConst ? "TRUE" : "FALSE")}");
                        break;
                }
                sb.AppendLine($"    ST      {a.Target}");
            }
            sb.AppendLine();
        }
        else if (model.ControllableEvents.Count > 0)
        {
            if (comments) sb.AppendLine("(* Layer 3: Modular Supervisor Disablement *)");
            foreach (var c in model.ControllableEvents)
            {
                var disabling = model.DisablementStates[c];
                if (disabling.Count == 0)
                {
                    sb.AppendLine("    LD      FALSE");
                    sb.AppendLine($"    ST      {c.DisableVar}");
                }
                else
                {
                    sb.AppendLine($"    LD      {disabling[0].BoolVar}");
                    for (var i = 1; i < disabling.Count; i++)
                        sb.AppendLine($"    OR      {disabling[i].BoolVar}");
                    sb.AppendLine($"    ST      {c.DisableVar}");
                }
            }
            sb.AppendLine();
        }

        // Layer 4: Reset per-scan flags & Event Arbitration (Uncontrollable first, then Controllable priority)
        if (comments) sb.AppendLine("(* Layer 4: Event Arbitration — Uncontrollable First, Then Deterministic Controllable Priority *)");
        sb.AppendLine("    LD      FALSE");
        if (model.Options.EnableAntiAvalanche)
            sb.AppendLine($"    ST      {model.TransitionFiredVar}");
        foreach (var ev in model.Events)
            sb.AppendLine($"    ST      {ev.EventVar}");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"    ST      {c.SignalVar}");
        sb.AppendLine();

        var labelCounter = 0;
        foreach (var u in model.UncontrollableEvents)
        {
            // Synchronous composition: every plant having u in its alphabet must be in an enabling state.
            var eligibilities = model.PlantEligibilities[u];
            if (eligibilities.Any(e => e.EnablingStates.Count == 0))
                continue;

            var src = (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue)
                ? u.LatchedVar!
                : u.EdgeVar!;
            var skipLabel = $"L_UNC_SKIP_{labelCounter++}";

            sb.AppendLine($"    LD      {src}");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    ANDN    {model.TransitionFiredVar}");
            AppendPlantEligibilityIl(sb, eligibilities);
            sb.AppendLine($"    JMPCN   {skipLabel}");
            sb.AppendLine("    LD      TRUE");
            sb.AppendLine($"    ST      {u.EventVar}");
            if (model.Options.UseLayeredArchitecture && model.Options.EnableEventQueue)
                sb.AppendLine($"    R       {u.LatchedVar}");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    S       {model.TransitionFiredVar}");
            sb.AppendLine($"{skipLabel}:");
        }

        foreach (var c in model.ControllableEvents)
        {
            var eligibilities = model.PlantEligibilities[c];
            if (eligibilities.Any(e => e.EnablingStates.Count == 0))
                continue;

            var skipLabel = $"L_CTRL_SKIP_{labelCounter++}";
            sb.AppendLine($"    LDN     {c.DisableVar}");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    ANDN    {model.TransitionFiredVar}");

            foreach (var elig in eligibilities)
            {
                if (elig.EnablingStates.Count == 1)
                {
                    sb.AppendLine($"    AND     {elig.EnablingStates[0].BoolVar}");
                }
                else
                {
                    sb.AppendLine($"    AND(    {elig.EnablingStates[0].BoolVar}");
                    for (var i = 1; i < elig.EnablingStates.Count; i++)
                        sb.AppendLine($"    OR      {elig.EnablingStates[i].BoolVar}");
                    sb.AppendLine("    )");
                }
            }

            sb.AppendLine($"    JMPCN   {skipLabel}");
            sb.AppendLine("    LD      TRUE");
            sb.AppendLine($"    ST      {c.EventVar}");
            sb.AppendLine($"    ST      {c.SignalVar}");
            if (model.Options.EnableAntiAvalanche)
                sb.AppendLine($"    S       {model.TransitionFiredVar}");
            sb.AppendLine($"{skipLabel}:");
        }
        sb.AppendLine();

        // Layer 5a: Supervisor State Transitions
        if (model.Supervisors.Count > 0)
        {
            if (comments) sb.AppendLine("(* Layer 5a: Supervisor State Transitions *)");
            foreach (var sup in model.Supervisors)
                AppendAutomatonTransitions(sb, sup, model.Options.EnableAntiAvalanche, ref labelCounter, comments);
            sb.AppendLine();
        }

        // Layer 5b: Plant State Transitions
        if (model.Plants.Count > 0)
        {
            if (comments) sb.AppendLine("(* Layer 5b: Plant State Transitions *)");
            foreach (var plant in model.Plants)
                AppendAutomatonTransitions(sb, plant, model.Options.EnableAntiAvalanche, ref labelCounter, comments);
            sb.AppendLine();
        }

        // Layer 6: Output Actuation Summary & End
        if (comments) sb.AppendLine("(* Layer 6: Output Actuation *)");
        foreach (var c in model.ControllableEvents)
        {
            sb.AppendLine($"    LD      {c.EventVar}");
            sb.AppendLine($"    ST      {c.SignalVar}");
        }
        sb.AppendLine("    JMP     L_END");
        sb.AppendLine("L_END:");
        sb.AppendLine("    RET");
        sb.AppendLine("END_PROGRAM");

        return sb.ToString();
    }

    /// <summary>ANDs the plant-eligibility guard (AND across plants, OR within each plant) onto the IL accumulator.</summary>
    private static void AppendPlantEligibilityIl(StringBuilder sb, IReadOnlyList<PlantEventEligibility> eligibilities)
    {
        foreach (var elig in eligibilities)
        {
            if (elig.EnablingStates.Count == 1)
            {
                sb.AppendLine($"    AND     {elig.EnablingStates[0].BoolVar}");
            }
            else
            {
                sb.AppendLine($"    AND(    {elig.EnablingStates[0].BoolVar}");
                for (var i = 1; i < elig.EnablingStates.Count; i++)
                    sb.AppendLine($"    OR      {elig.EnablingStates[i].BoolVar}");
                sb.AppendLine("    )");
            }
        }
    }

    private static void AppendAutomatonTransitions(
        StringBuilder sb,
        DesAutomatonModel auto,
        bool antiAvalanche,
        ref int labelCounter,
        bool comments)
    {
        var grouped = auto.StateChangeTransitions
            .GroupBy(t => (t.Origin, t.Destination))
            .ToArray();

        if (grouped.Length == 0)
            return;

        if (comments)
            sb.AppendLine($"(* {(auto.IsSupervisor ? "Supervisor" : "Plant")}: {auto.RawName} *)");

        var movedVar = $"{auto.CodeName}_moved";
        if (antiAvalanche)
        {
            sb.AppendLine("    LD      FALSE");
            sb.AppendLine($"    ST      {movedVar}");
        }

        foreach (var group in grouped)
        {
            var (origin, dest) = group.Key;
            var triggers = group.Select(t => t.Trigger).Distinct().ToArray();
            var skipLabel = $"L_{auto.CodeName}_TR_{labelCounter++}";

            sb.AppendLine($"    LD      {origin.BoolVar}");
            if (antiAvalanche)
                sb.AppendLine($"    ANDN    {movedVar}");

            if (triggers.Length == 1)
            {
                sb.AppendLine($"    AND     {triggers[0].EventVar}");
            }
            else
            {
                sb.AppendLine($"    AND(    {triggers[0].EventVar}");
                for (var i = 1; i < triggers.Length; i++)
                    sb.AppendLine($"    OR      {triggers[i].EventVar}");
                sb.AppendLine("    )");
            }

            sb.AppendLine($"    JMPCN   {skipLabel}");
            sb.AppendLine("    LD      TRUE");
            sb.AppendLine($"    R       {origin.BoolVar}");
            sb.AppendLine($"    S       {dest.BoolVar}");
            if (antiAvalanche)
                sb.AppendLine($"    S       {movedVar}");
            sb.AppendLine($"{skipLabel}:");
        }
    }
}
