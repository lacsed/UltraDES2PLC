using System.Globalization;
using System.Text;
using System.Xml.Linq;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Generates an IEC 61499-2 distributed supervisory control package following Leal et al. (UDESC):
/// one BasicFB (<c>.fbt</c>) per supervisor, one BasicFB per plant, an <c>EventArbiter.fbt</c> BasicFB,
/// and a top-level <c>&lt;System&gt;</c> (<c>.sys</c>) wiring all EventConnections and DataConnections.
/// </summary>
internal static class Iec61499Generator
{
    public static Iec61499Package Generate(DesControlModel model)
    {
        var blocks = new Dictionary<string, string>(StringComparer.Ordinal);
        var dateStr = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        foreach (var sup in model.Supervisors)
        {
            var doc = BuildSupervisorFb(model, sup, dateStr);
            blocks[sup.FbTypeName] = PlcOpenXmlBuilder.SerializeToUtf8String(doc);
        }

        foreach (var plant in model.Plants)
        {
            var doc = BuildPlantFb(plant, dateStr);
            blocks[plant.FbTypeName] = PlcOpenXmlBuilder.SerializeToUtf8String(doc);
        }

        var arbiterDoc = BuildEventArbiterFb(model, dateStr);
        blocks["EventArbiter"] = PlcOpenXmlBuilder.SerializeToUtf8String(arbiterDoc);

        var systemName = IdentifierSanitizer.SanitizeIecBase(
            Path.GetFileNameWithoutExtension(model.ProjectName),
            "DES_System");
        var systemDoc = BuildSystemXml(model, systemName, dateStr);
        var systemXml = PlcOpenXmlBuilder.SerializeToUtf8String(systemDoc);

        return new Iec61499Package(systemName, systemXml, blocks);
    }

    private static XDocument BuildSupervisorFb(DesControlModel model, DesAutomatonModel sup, string dateStr)
    {
        var supControllable = sup.Alphabet.Where(e => e.IsControllable).ToArray();

        var eventInputs = new XElement("EventInputs",
            new XElement("Event", new XAttribute("Name", "INIT"), new XAttribute("Comment", "Initialize supervisor")));
        foreach (var ev in sup.Alphabet)
        {
            eventInputs.Add(new XElement("Event",
                new XAttribute("Name", $"EV_{ev.EventVar}"),
                new XAttribute("Comment", $"Event {ev.RawName}")));
        }

        var initoEvent = new XElement("Event",
            new XAttribute("Name", "INITO"),
            new XAttribute("Comment", "Initialization confirm"),
            new XElement("With", new XAttribute("Var", "STATE")));
        var cnfEvent = new XElement("Event",
            new XAttribute("Name", "CNF"),
            new XAttribute("Comment", "Supervisor disablement updated"),
            new XElement("With", new XAttribute("Var", "STATE")));

        var outputVars = new XElement("OutputVars",
            new XElement("VarDeclaration",
                new XAttribute("Name", "STATE"),
                new XAttribute("Type", "INT"),
                new XAttribute("InitialValue", "0"),
                new XAttribute("Comment", "Active state index")));

        foreach (var c in supControllable)
        {
            var varName = $"d_{c.EventVar}";
            var initDisabled = !sup.HasOutgoingEvent(sup.InitialState, c);
            initoEvent.Add(new XElement("With", new XAttribute("Var", varName)));
            cnfEvent.Add(new XElement("With", new XAttribute("Var", varName)));
            outputVars.Add(new XElement("VarDeclaration",
                new XAttribute("Name", varName),
                new XAttribute("Type", "BOOL"),
                new XAttribute("InitialValue", initDisabled ? "TRUE" : "FALSE"),
                new XAttribute("Comment", $"Disablement for controllable event {c.RawName}")));
        }

        var ecc = new XElement("ECC");
        ecc.Add(new XElement("ECState",
            new XAttribute("Name", "START"),
            new XAttribute("x", "150"),
            new XAttribute("y", "150"),
            new XElement("ECAction",
                new XAttribute("Algorithm", "ALG_INIT"),
                new XAttribute("Output", "INITO"))));

        foreach (var s in sup.States)
        {
            ecc.Add(new XElement("ECState",
                new XAttribute("Name", EcStateName(s)),
                new XAttribute("x", (400 + (s.Index * 280)).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", (350 + ((s.Index % 2) * 180)).ToString(CultureInfo.InvariantCulture)),
                new XElement("ECAction",
                    new XAttribute("Algorithm", $"ALG_S{s.Index}"),
                    new XAttribute("Output", "CNF"))));
        }

        // Initial transition from START into initial DES state.
        ecc.Add(new XElement("ECTransition",
            new XAttribute("Source", "START"),
            new XAttribute("Destination", EcStateName(sup.InitialState)),
            new XAttribute("Condition", "1"),
            new XAttribute("x", "280"),
            new XAttribute("y", "250")));

        // DES transitions (including self-loops for full ECC fidelity).
        var tIdx = 0;
        foreach (var tr in sup.AllTransitions)
        {
            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", EcStateName(tr.Origin)),
                new XAttribute("Destination", EcStateName(tr.Destination)),
                new XAttribute("Condition", $"EV_{tr.Trigger.EventVar}"),
                new XAttribute("x", (450 + (tIdx * 80)).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", (420 + ((tIdx % 3) * 60)).ToString(CultureInfo.InvariantCulture))));
            tIdx++;
        }

        // INIT reset from every state back to START.
        foreach (var s in sup.States)
        {
            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", EcStateName(s)),
                new XAttribute("Destination", "START"),
                new XAttribute("Condition", "INIT"),
                new XAttribute("x", "250"),
                new XAttribute("y", (260 + (s.Index * 40)).ToString(CultureInfo.InvariantCulture))));
        }

        var basicFb = new XElement("BasicFB", ecc);

        // Algorithms: ALG_INIT + one per DES state setting STATE and modular disablements d_<c>.
        basicFb.Add(BuildAlgorithm("ALG_INIT", BuildSupervisorStateAlgText(sup, sup.InitialState, supControllable)));
        foreach (var s in sup.States)
        {
            basicFb.Add(BuildAlgorithm($"ALG_S{s.Index}", BuildSupervisorStateAlgText(sup, s, supControllable)));
        }

        var fbType = new XElement("FBType",
            new XAttribute("Name", sup.FbTypeName),
            new XAttribute("Comment", $"Modular DES Supervisor: {sup.RawName}"),
            new XElement("Identification", new XAttribute("Standard", "61499-2")),
            new XElement("VersionInfo",
                new XAttribute("Organization", "UltraDES2PLC"),
                new XAttribute("Version", "1.0"),
                new XAttribute("Author", "UltraDES2PLC"),
                new XAttribute("Date", dateStr)),
            new XElement("InterfaceList",
                eventInputs,
                new XElement("EventOutputs", initoEvent, cnfEvent),
                new XElement("InputVars"),
                outputVars),
            basicFb);

        return new XDocument(new XDeclaration("1.0", "utf-8", null), fbType);
    }

    private static string BuildSupervisorStateAlgText(
        DesAutomatonModel sup,
        DesStateModel state,
        DesEventModel[] supControllable)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"STATE := {state.Index};");
        foreach (var c in supControllable)
        {
            var disabled = !sup.HasOutgoingEvent(state, c);
            sb.AppendLine($"d_{c.EventVar} := {(disabled ? "TRUE" : "FALSE")};");
        }
        return sb.ToString().TrimEnd();
    }

    private static XDocument BuildPlantFb(DesAutomatonModel plant, string dateStr)
    {
        // Eligibility outputs for every event in the plant alphabet: en_<c> for controllable events and
        // en_<u> for uncontrollable events (used by the arbiter to enforce synchronous composition).
        var plantAlphabetEvents = plant.Alphabet.ToArray();

        var eventInputs = new XElement("EventInputs",
            new XElement("Event", new XAttribute("Name", "INIT"), new XAttribute("Comment", "Initialize plant model")));
        foreach (var ev in plant.Alphabet)
        {
            eventInputs.Add(new XElement("Event",
                new XAttribute("Name", $"EV_{ev.EventVar}"),
                new XAttribute("Comment", $"Event {ev.RawName}")));
        }

        var initoEvent = new XElement("Event",
            new XAttribute("Name", "INITO"),
            new XAttribute("Comment", "Initialization confirm"),
            new XElement("With", new XAttribute("Var", "STATE")));
        var cnfEvent = new XElement("Event",
            new XAttribute("Name", "CNF"),
            new XAttribute("Comment", "Plant state & eligibility updated"),
            new XElement("With", new XAttribute("Var", "STATE")));

        var outputVars = new XElement("OutputVars",
            new XElement("VarDeclaration",
                new XAttribute("Name", "STATE"),
                new XAttribute("Type", "INT"),
                new XAttribute("InitialValue", "0"),
                new XAttribute("Comment", "Active plant state index")));

        foreach (var c in plantAlphabetEvents)
        {
            var varName = $"en_{c.EventVar}";
            var initEnabled = plant.HasOutgoingEvent(plant.InitialState, c);
            initoEvent.Add(new XElement("With", new XAttribute("Var", varName)));
            cnfEvent.Add(new XElement("With", new XAttribute("Var", varName)));
            outputVars.Add(new XElement("VarDeclaration",
                new XAttribute("Name", varName),
                new XAttribute("Type", "BOOL"),
                new XAttribute("InitialValue", initEnabled ? "TRUE" : "FALSE"),
                new XAttribute("Comment", $"Plant eligibility for {(c.IsControllable ? "controllable" : "uncontrollable")} event {c.RawName}")));
        }

        var ecc = new XElement("ECC");
        ecc.Add(new XElement("ECState",
            new XAttribute("Name", "START"),
            new XAttribute("x", "150"),
            new XAttribute("y", "150"),
            new XElement("ECAction",
                new XAttribute("Algorithm", "ALG_INIT"),
                new XAttribute("Output", "INITO"))));

        foreach (var s in plant.States)
        {
            ecc.Add(new XElement("ECState",
                new XAttribute("Name", EcStateName(s)),
                new XAttribute("x", (400 + (s.Index * 280)).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", (350 + ((s.Index % 2) * 180)).ToString(CultureInfo.InvariantCulture)),
                new XElement("ECAction",
                    new XAttribute("Algorithm", $"ALG_S{s.Index}"),
                    new XAttribute("Output", "CNF"))));
        }

        ecc.Add(new XElement("ECTransition",
            new XAttribute("Source", "START"),
            new XAttribute("Destination", EcStateName(plant.InitialState)),
            new XAttribute("Condition", "1"),
            new XAttribute("x", "280"),
            new XAttribute("y", "250")));

        var tIdx = 0;
        foreach (var tr in plant.AllTransitions)
        {
            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", EcStateName(tr.Origin)),
                new XAttribute("Destination", EcStateName(tr.Destination)),
                new XAttribute("Condition", $"EV_{tr.Trigger.EventVar}"),
                new XAttribute("x", (450 + (tIdx * 80)).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", (420 + ((tIdx % 3) * 60)).ToString(CultureInfo.InvariantCulture))));
            tIdx++;
        }

        foreach (var s in plant.States)
        {
            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", EcStateName(s)),
                new XAttribute("Destination", "START"),
                new XAttribute("Condition", "INIT"),
                new XAttribute("x", "250"),
                new XAttribute("y", (260 + (s.Index * 40)).ToString(CultureInfo.InvariantCulture))));
        }

        var basicFb = new XElement("BasicFB", ecc);
        basicFb.Add(BuildAlgorithm("ALG_INIT", BuildPlantStateAlgText(plant, plant.InitialState, plantAlphabetEvents)));
        foreach (var s in plant.States)
        {
            basicFb.Add(BuildAlgorithm($"ALG_S{s.Index}", BuildPlantStateAlgText(plant, s, plantAlphabetEvents)));
        }

        var fbType = new XElement("FBType",
            new XAttribute("Name", plant.FbTypeName),
            new XAttribute("Comment", $"DES Plant Automaton: {plant.RawName}"),
            new XElement("Identification", new XAttribute("Standard", "61499-2")),
            new XElement("VersionInfo",
                new XAttribute("Organization", "UltraDES2PLC"),
                new XAttribute("Version", "1.0"),
                new XAttribute("Author", "UltraDES2PLC"),
                new XAttribute("Date", dateStr)),
            new XElement("InterfaceList",
                eventInputs,
                new XElement("EventOutputs", initoEvent, cnfEvent),
                new XElement("InputVars"),
                outputVars),
            basicFb);

        return new XDocument(new XDeclaration("1.0", "utf-8", null), fbType);
    }

    private static string BuildPlantStateAlgText(
        DesAutomatonModel plant,
        DesStateModel state,
        DesEventModel[] plantAlphabetEvents)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"STATE := {state.Index};");
        foreach (var c in plantAlphabetEvents)
        {
            var enabled = plant.HasOutgoingEvent(state, c);
            sb.AppendLine($"en_{c.EventVar} := {(enabled ? "TRUE" : "FALSE")};");
        }
        return sb.ToString().TrimEnd();
    }

    private static XDocument BuildEventArbiterFb(DesControlModel model, string dateStr)
    {
        var eventInputs = new XElement("EventInputs",
            new XElement("Event", new XAttribute("Name", "INIT"), new XAttribute("Comment", "Initialize arbiter")));

        var scanEvent = new XElement("Event", new XAttribute("Name", "SCAN"), new XAttribute("Comment", "Evaluate controllable events"));
        var inputVars = new XElement("InputVars");

        foreach (var sup in model.Supervisors)
        {
            foreach (var c in sup.Alphabet.Where(e => e.IsControllable))
            {
                var vName = $"d_{sup.CodeName}_{c.EventVar}";
                scanEvent.Add(new XElement("With", new XAttribute("Var", vName)));
                inputVars.Add(new XElement("VarDeclaration",
                    new XAttribute("Name", vName),
                    new XAttribute("Type", "BOOL"),
                    new XAttribute("InitialValue", "FALSE"),
                    new XAttribute("Comment", $"Disablement of {c.RawName} from {sup.RawName}")));
            }
        }

        foreach (var plant in model.Plants)
        {
            foreach (var c in plant.Alphabet.Where(e => e.IsControllable))
            {
                var vName = $"en_{plant.CodeName}_{c.EventVar}";
                scanEvent.Add(new XElement("With", new XAttribute("Var", vName)));
                inputVars.Add(new XElement("VarDeclaration",
                    new XAttribute("Name", vName),
                    new XAttribute("Type", "BOOL"),
                    new XAttribute("InitialValue", "FALSE"),
                    new XAttribute("Comment", $"Eligibility of {c.RawName} from {plant.RawName}")));
            }
        }

        XElement? internalVars = null;
        if (model.DirectBdd is { } directBdd)
        {
            foreach (var comp in model.Plants.Concat(model.Supervisors))
            {
                var vName = StateInputName(comp);
                scanEvent.Add(new XElement("With", new XAttribute("Var", vName)));
                inputVars.Add(new XElement("VarDeclaration",
                    new XAttribute("Name", vName),
                    new XAttribute("Type", "INT"),
                    new XAttribute("InitialValue", "0"),
                    new XAttribute("Comment", $"Current state index of component automaton {comp.RawName}")));
            }

            internalVars = new XElement("InternalVars");
            foreach (var bit in directBdd.Bits)
                internalVars.Add(new XElement("VarDeclaration", new XAttribute("Name", bit.VarName), new XAttribute("Type", "BOOL")));
            for (var n = 2; n < directBdd.TableSize; n++)
                internalVars.Add(new XElement("VarDeclaration", new XAttribute("Name", DirectBddCodeEmitter.NodeVarName(n)), new XAttribute("Type", "BOOL")));
            foreach (var c in model.ControllableEvents)
                internalVars.Add(new XElement("VarDeclaration", new XAttribute("Name", c.DisableVar!), new XAttribute("Type", "BOOL"), new XAttribute("InitialValue", "FALSE")));
        }

        eventInputs.Add(scanEvent);

        foreach (var u in model.UncontrollableEvents)
        {
            var inEvent = new XElement("Event",
                new XAttribute("Name", $"IN_{u.EventVar}"),
                new XAttribute("Comment", $"Uncontrollable sensor event {u.RawName}"));
            eventInputs.Add(inEvent);

            // Plant eligibility inputs for uncontrollable events (synchronous composition guard).
            foreach (var plant in model.Plants.Where(p => p.AlphabetSet.Contains(u)))
            {
                var vName = $"en_{plant.CodeName}_{u.EventVar}";
                inEvent.Add(new XElement("With", new XAttribute("Var", vName)));
                inputVars.Add(new XElement("VarDeclaration",
                    new XAttribute("Name", vName),
                    new XAttribute("Type", "BOOL"),
                    new XAttribute("InitialValue", "FALSE"),
                    new XAttribute("Comment", $"Eligibility of {u.RawName} from {plant.RawName}")));
            }
        }

        var eventOutputs = new XElement("EventOutputs",
            new XElement("Event",
                new XAttribute("Name", "INITO"),
                new XAttribute("Comment", "Arbiter initialized"),
                new XElement("With", new XAttribute("Var", "ACTIVE_EV"))));

        var outputVars = new XElement("OutputVars",
            new XElement("VarDeclaration",
                new XAttribute("Name", "ACTIVE_EV"),
                new XAttribute("Type", "INT"),
                new XAttribute("InitialValue", "0"),
                new XAttribute("Comment", "Dispatched event ID")));

        foreach (var ev in model.Events)
        {
            var outEv = new XElement("Event",
                new XAttribute("Name", $"OUT_{ev.EventVar}"),
                new XAttribute("Comment", $"Broadcast fired event {ev.RawName}"),
                new XElement("With", new XAttribute("Var", "ACTIVE_EV")));

            if (ev.IsControllable)
            {
                outEv.Add(new XElement("With", new XAttribute("Var", ev.SignalVar)));
                outputVars.Add(new XElement("VarDeclaration",
                    new XAttribute("Name", ev.SignalVar),
                    new XAttribute("Type", "BOOL"),
                    new XAttribute("InitialValue", "FALSE"),
                    new XAttribute("Comment", $"Actuator command for {ev.RawName}")));
            }
            eventOutputs.Add(outEv);
        }

        // ECC: START -> IDLE; uncontrollable IN_u -> FIRE_u -> IDLE; SCAN + deterministic controllable priority -> FIRE_c -> IDLE.
        var ecc = new XElement("ECC");
        ecc.Add(new XElement("ECState",
            new XAttribute("Name", "START"),
            new XAttribute("x", "150"),
            new XAttribute("y", "150"),
            new XElement("ECAction",
                new XAttribute("Algorithm", "ALG_INIT"),
                new XAttribute("Output", "INITO"))));

        ecc.Add(new XElement("ECState",
            new XAttribute("Name", "IDLE"),
            new XAttribute("x", "450"),
            new XAttribute("y", "150")));

        ecc.Add(new XElement("ECTransition",
            new XAttribute("Source", "START"),
            new XAttribute("Destination", "IDLE"),
            new XAttribute("Condition", "1"),
            new XAttribute("x", "300"),
            new XAttribute("y", "150")));

        ecc.Add(new XElement("ECTransition",
            new XAttribute("Source", "IDLE"),
            new XAttribute("Destination", "START"),
            new XAttribute("Condition", "INIT"),
            new XAttribute("x", "300"),
            new XAttribute("y", "110")));

        var algorithms = new List<XElement>
        {
            BuildAlgorithm("ALG_INIT", BuildArbiterInitAlg(model))
        };

        var stateIdx = 0;
        // Uncontrollable event dispatch states (highest priority).
        foreach (var u in model.UncontrollableEvents)
        {
            var stName = $"FIRE_{u.EventVar}";
            var algName = $"ALG_{u.EventVar}";
            var x = 200 + (stateIdx * 240);
            var y = 420;
            stateIdx++;

            ecc.Add(new XElement("ECState",
                new XAttribute("Name", stName),
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", y.ToString(CultureInfo.InvariantCulture)),
                new XElement("ECAction",
                    new XAttribute("Algorithm", algName),
                    new XAttribute("Output", $"OUT_{u.EventVar}"))));

            var uncCondParts = model.Plants
                .Where(p => p.AlphabetSet.Contains(u))
                .Select(p => $"en_{p.CodeName}_{u.EventVar}")
                .ToArray();
            var uncCondition = uncCondParts.Length == 0
                ? $"IN_{u.EventVar}"
                : $"IN_{u.EventVar}[{string.Join(" AND ", uncCondParts)}]";

            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", "IDLE"),
                new XAttribute("Destination", stName),
                new XAttribute("Condition", uncCondition),
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", "300")));

            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", stName),
                new XAttribute("Destination", "IDLE"),
                new XAttribute("Condition", "1"),
                new XAttribute("x", (x + 50).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", "300")));

            algorithms.Add(BuildAlgorithm(algName, BuildArbiterFireAlg(model, u)));
        }

        // Controllable event dispatch states in deterministic priority order.
        foreach (var c in model.ControllableEvents)
        {
            var stName = $"FIRE_{c.EventVar}";
            var algName = $"ALG_{c.EventVar}";
            var x = 200 + (stateIdx * 240);
            var y = 620;
            stateIdx++;

            var condParts = new List<string>();
            if (model.DirectBdd is not null)
            {
                condParts.Add($"NOT {c.DisableVar}");
            }
            else
            foreach (var sup in model.Supervisors.Where(s => s.AlphabetSet.Contains(c)))
                condParts.Add($"NOT d_{sup.CodeName}_{c.EventVar}");
            foreach (var plant in model.Plants.Where(p => p.AlphabetSet.Contains(c)))
                condParts.Add($"en_{plant.CodeName}_{c.EventVar}");

            var guardExpr = condParts.Count == 0
                ? "SCAN"
                : $"SCAN[{string.Join(" AND ", condParts)}]";

            ecc.Add(new XElement("ECState",
                new XAttribute("Name", stName),
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", y.ToString(CultureInfo.InvariantCulture)),
                new XElement("ECAction",
                    new XAttribute("Algorithm", algName),
                    new XAttribute("Output", $"OUT_{c.EventVar}"))));

            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", model.DirectBdd is not null ? "EVAL_BDD" : "IDLE"),
                new XAttribute("Destination", stName),
                new XAttribute("Condition", guardExpr),
                new XAttribute("x", x.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", "500")));

            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", stName),
                new XAttribute("Destination", "IDLE"),
                new XAttribute("Condition", "1"),
                new XAttribute("x", (x + 50).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("y", "500")));

            algorithms.Add(BuildAlgorithm(algName, BuildArbiterFireAlg(model, c)));
        }

        if (model.DirectBdd is not null)
        {
            ecc.Add(new XElement("ECState",
                new XAttribute("Name", "EVAL_BDD"),
                new XAttribute("x", "700"),
                new XAttribute("y", "150"),
                new XElement("ECAction", new XAttribute("Algorithm", "ALG_BDD"))));
            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", "IDLE"),
                new XAttribute("Destination", "EVAL_BDD"),
                new XAttribute("Condition", "SCAN"),
                new XAttribute("x", "580"),
                new XAttribute("y", "150")));
            ecc.Add(new XElement("ECTransition",
                new XAttribute("Source", "EVAL_BDD"),
                new XAttribute("Destination", "IDLE"),
                new XAttribute("Condition", "1"),
                new XAttribute("x", "760"),
                new XAttribute("y", "230")));
            algorithms.Add(BuildAlgorithm("ALG_BDD", BuildArbiterBddAlg(model)));
        }

        var basicFb = new XElement("BasicFB", ecc);
        foreach (var alg in algorithms)
            basicFb.Add(alg);

        var fbType = new XElement("FBType",
            new XAttribute("Name", "EventArbiter"),
            new XAttribute("Comment", "SCT Deterministic Event Arbiter (Leal et al., UDESC)"),
            new XElement("Identification", new XAttribute("Standard", "61499-2")),
            new XElement("VersionInfo",
                new XAttribute("Organization", "UltraDES2PLC"),
                new XAttribute("Version", "1.0"),
                new XAttribute("Author", "UltraDES2PLC"),
                new XAttribute("Date", dateStr)),
            new XElement("InterfaceList",
                eventInputs,
                eventOutputs,
                inputVars,
                outputVars,
                internalVars),
            basicFb);

        return new XDocument(new XDeclaration("1.0", "utf-8", null), fbType);
    }

    private static string StateInputName(DesAutomatonModel comp) => $"st_{comp.CodeName}";

    /// <summary>
    /// Direct BDD evaluation in the IEC 61499 arbiter: bottom-up Boolean DAG over the component state inputs
    /// (no arrays or loops, plain IEC 61131-3 ST assignments).
    /// </summary>
    private static string BuildArbiterBddAlg(DesControlModel model)
    {
        var bdd = model.DirectBdd!;
        var sb = new StringBuilder();
        foreach (var a in DirectBddCodeEmitter.BuildDag(model))
        {
            switch (a.Kind)
            {
                case DagKind.Bit:
                {
                    var bit = bdd.Bits.First(x => x.VarName == a.Target);
                    var expr = bit.StatesWithBitSet.Count == 0
                        ? "FALSE"
                        : string.Join(" OR ", bit.StatesWithBitSet.Select(st => $"{StateInputName(bit.Component)} = {st.Index}"));
                    sb.AppendLine($"{a.Target} := {expr};");
                    break;
                }
                case DagKind.Node:
                {
                    var high = a.High ?? (a.HighConst ? "TRUE" : "FALSE");
                    var low = a.Low ?? (a.LowConst ? "TRUE" : "FALSE");
                    sb.AppendLine($"{a.Target} := ({a.Bit} AND {high}) OR (NOT {a.Bit} AND {low});");
                    break;
                }
                case DagKind.Root:
                    sb.AppendLine($"{a.Target} := {a.Bit ?? (a.LowConst ? "TRUE" : "FALSE")};");
                    break;
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildArbiterInitAlg(DesControlModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ACTIVE_EV := 0;");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"{c.SignalVar} := FALSE;");
        return sb.ToString().TrimEnd();
    }

    private static string BuildArbiterFireAlg(DesControlModel model, DesEventModel fired)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"ACTIVE_EV := {fired.Id};");
        foreach (var c in model.ControllableEvents)
            sb.AppendLine($"{c.SignalVar} := {(c.Id == fired.Id ? "TRUE" : "FALSE")};");
        return sb.ToString().TrimEnd();
    }

    private static XDocument BuildSystemXml(DesControlModel model, string systemName, string dateStr)
    {
        var fbNetwork = new XElement("FBNetwork");
        var eventConns = new XElement("EventConnections");
        var dataConns = new XElement("DataConnections");

        // Place central EventArbiter.
        fbNetwork.Add(new XElement("FB",
            new XAttribute("Name", "Arbiter"),
            new XAttribute("Type", "EventArbiter"),
            new XAttribute("x", "800"),
            new XAttribute("y", "400")));

        // Place supervisor FBs and wire events + modular disablement data.
        for (var i = 0; i < model.Supervisors.Count; i++)
        {
            var sup = model.Supervisors[i];
            fbNetwork.Add(new XElement("FB",
                new XAttribute("Name", sup.CodeName),
                new XAttribute("Type", sup.FbTypeName),
                new XAttribute("x", "150"),
                new XAttribute("y", (150 + (i * 300)).ToString(CultureInfo.InvariantCulture))));

            eventConns.Add(new XElement("Connection",
                new XAttribute("Source", "Arbiter.INITO"),
                new XAttribute("Destination", $"{sup.CodeName}.INIT")));

            foreach (var ev in sup.Alphabet)
            {
                eventConns.Add(new XElement("Connection",
                    new XAttribute("Source", $"Arbiter.OUT_{ev.EventVar}"),
                    new XAttribute("Destination", $"{sup.CodeName}.EV_{ev.EventVar}")));

                if (ev.IsControllable)
                {
                    dataConns.Add(new XElement("Connection",
                        new XAttribute("Source", $"{sup.CodeName}.d_{ev.EventVar}"),
                        new XAttribute("Destination", $"Arbiter.d_{sup.CodeName}_{ev.EventVar}")));
                }
            }
        }

        // Place plant FBs and wire events + eligibility data.
        for (var i = 0; i < model.Plants.Count; i++)
        {
            var plant = model.Plants[i];
            fbNetwork.Add(new XElement("FB",
                new XAttribute("Name", plant.CodeName),
                new XAttribute("Type", plant.FbTypeName),
                new XAttribute("x", "1500"),
                new XAttribute("y", (150 + (i * 300)).ToString(CultureInfo.InvariantCulture))));

            eventConns.Add(new XElement("Connection",
                new XAttribute("Source", "Arbiter.INITO"),
                new XAttribute("Destination", $"{plant.CodeName}.INIT")));

            foreach (var ev in plant.Alphabet)
            {
                eventConns.Add(new XElement("Connection",
                    new XAttribute("Source", $"Arbiter.OUT_{ev.EventVar}"),
                    new XAttribute("Destination", $"{plant.CodeName}.EV_{ev.EventVar}")));

                dataConns.Add(new XElement("Connection",
                    new XAttribute("Source", $"{plant.CodeName}.en_{ev.EventVar}"),
                    new XAttribute("Destination", $"Arbiter.en_{plant.CodeName}_{ev.EventVar}")));
            }
        }

        if (model.DirectBdd is not null)
        {
            foreach (var comp in model.Plants.Concat(model.Supervisors))
            {
                dataConns.Add(new XElement("Connection",
                    new XAttribute("Source", $"{comp.CodeName}.STATE"),
                    new XAttribute("Destination", $"Arbiter.{StateInputName(comp)}")));
            }
        }

        fbNetwork.Add(eventConns);
        fbNetwork.Add(dataConns);

        var system = new XElement("System",
            new XAttribute("Name", systemName),
            new XAttribute("Comment", $"UltraDES2PLC IEC 61499 Supervisory Control System ({model.PouName})"),
            new XElement("Identification", new XAttribute("Standard", "61499-2")),
            new XElement("VersionInfo",
                new XAttribute("Organization", "UltraDES2PLC"),
                new XAttribute("Version", "1.0"),
                new XAttribute("Author", "UltraDES2PLC"),
                new XAttribute("Date", dateStr)),
            new XElement("Application",
                new XAttribute("Name", $"{model.PouName}_App"),
                fbNetwork));

        return new XDocument(new XDeclaration("1.0", "utf-8", null), system);
    }

    private static XElement BuildAlgorithm(string name, string stText) =>
        new("Algorithm",
            new XAttribute("Name", name),
            new XElement("ST", new XAttribute("Text", stText)));

    private static string EcStateName(DesStateModel state) => $"Q{state.Index}_{state.BoolVar}";
}
