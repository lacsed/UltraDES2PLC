using System.Xml;
using System.Xml.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using UltraDES;

namespace UltraDES2PLC;

public class PLCprogram
{
    private readonly XmlDocument doc = new();
    private readonly List<object> ladder = new();
    private readonly HashSet<string> variables = new();
    private readonly DeterministicFiniteAutomaton[] supervisors;
    private readonly DeterministicFiniteAutomaton[] plants;
    private readonly Event[] events;

    public PLCprogram(DeterministicFiniteAutomaton[] sups, DeterministicFiniteAutomaton[] plants, Event[] events)
    {
        ArgumentNullException.ThrowIfNull(sups);
        ArgumentNullException.ThrowIfNull(plants);
        ArgumentNullException.ThrowIfNull(events);

        supervisors = sups;
        this.plants = plants;
        this.events = events;

        ulong element = 0;
        var disablement = events.Where(e => e.IsControllable).ToDictionary(e => e, e => new HashSet<string>());

        ladder.Add(LdLeftRail(element++));
        ladder.Add(LdLabel("supervisors", element++));

        for (var i = 0; i < sups.Length; i++)
        {
            var sup = sups[i];

            var trans = sup.Transitions.Where(t => t.Origin != t.Destination)
                .GroupBy(t => (t.Origin, t.Destination))
                .ToDictionary(g => g.Key, g => g.Select(t => t.Trigger).ToArray());

            foreach (var kvp in trans)
            {
                ladder.Add(LdComment(element++));
                ladder.Add(LdVendor(element++));

                var (o, d) = kvp.Key;
                var evs = kvp.Value;

                ladder.Add(LdContact(SupState(o, i), element++, [0]));

                var idState = element - 1;


                foreach (var ev in evs) ladder.Add(LdContact(Identifier(ev.ToString()), element++, [idState]));

                var idContacts = Enumerable.Range((int)idState + 1, (int)(element - idState) - 1)
                    .Select(i => (ulong)i).ToArray();

                ladder.Add(LdCoil(SupState(d, i), storageModifierType.set, element++, idContacts));
                ladder.Add(LdCoil(SupState(o, i), storageModifierType.reset, element++, idContacts));
            }

            var controllableEvents = sup.Events.Where(e => e.IsControllable).ToArray();
            var transState = sup.Transitions.GroupBy(t => t.Origin)
                .ToDictionary(g => g.Key, g => g.Select(t => t.Trigger).Where(e => e.IsControllable).ToArray());
            var supDisablement =
                sup.States.ToDictionary(s => s, s => controllableEvents.Except(transState.GetValueOrDefault(s, [])).ToArray());

            foreach (var state in sup.States)
            foreach (var ev in supDisablement[state])
                disablement[(Event)ev].Add(SupState(state, i));
        }

        ladder.Add(LdLabel("disablement", element++));

        foreach (var kvp in disablement)
        {
            var ev = kvp.Key;
            var states = kvp.Value;

            if (states.Count == 0) continue;
            ladder.Add(LdComment(element++));
            ladder.Add(LdVendor(element++));

            var firstContact = element;
            ladder.AddRange(states.Select(state => LdContact(state, element++, [0])));
            var idContacts = Enumerable.Range((int)firstContact, states.Count).Select(i => (ulong)i).ToArray();
            ladder.Add(LdCoil(Identifier("d_" + ev.Alias), storageModifierType.none, element++, idContacts));
        }

        ladder.Add(LdLabel("plants", element++));

        for (var i = 0; i < plants.Length; i++)
        {
            var plant = plants[i];

            var trans = plant.Transitions.OrderBy(t => t.Origin.ToString())
                .ThenBy(t => t.Trigger.IsControllable ? 1 : 0).Where(t => t.Origin != t.Destination).ToArray();

            foreach (var (o, ev, d) in trans)
            {
                ladder.Add(LdComment(element++));
                ladder.Add(LdVendor(element++));

                ladder.Add(LdContact(PlantState(o, i, plants), element++, [0]));

                var idState = element - 1;


                ladder.Add(ev.IsControllable
                    ? LdContact(Identifier("d_" + ev), element++, [idState], true)
                    : LdContact(Identifier("p_" + ev), element++, [idState]));

                var idContacts = new[] { element - 1 };

                if (ev.IsControllable)
                {
                    ladder.Add(LdCoil(Identifier("p_" + ev), storageModifierType.none, element++, idContacts));
                    ladder.Add(LdCoil(Identifier(ev.ToString()), storageModifierType.none, element++, idContacts));
                }
                else
                {
                    ladder.Add(LdCoil(Identifier(ev.ToString()), storageModifierType.none, element++, idContacts));
                    //ladder.Add(LdCoil(Identifier("p_" + ev), storageModifierType.none, element++, idContacts));
                }

                ladder.Add(LdCoil(PlantState(d, i, plants), storageModifierType.set, element++, idContacts));
                ladder.Add(LdCoil(PlantState(o, i, plants), storageModifierType.reset, element++, idContacts));
                ladder.Add(LdJump("supervisors", element++,
                    idContacts)); //originally supervisors, but changed to procedures
            }
        }

        ladder.Add(LdLabel("procedures", element++));

        ladder.Add(LdComment(element++));
        ladder.Add(LdVendor(element++));
        ladder.Add(LdContact("START", element++, [0]));
        var idStart = new[] { element - 1 };

        for (var i = 0; i < sups.Length; i++)
            ladder.Add(LdCoil(SupState(sups[i].InitialState, i), storageModifierType.set, element++, idStart));

        for (var i = 0; i < plants.Length; i++)
            ladder.Add(LdCoil(PlantState(plants[i].InitialState, i, plants), storageModifierType.set, element++, idStart));

    }

    public string ProjectName { get; set; } = "ultrades.project";
    public string PouName { get; set; } = "DES_PRG";

    private string SupState(AbstractState s, int k) => Identifier($"s{k:00}_{s}");
    private string PlantState(AbstractState s, int k, DeterministicFiniteAutomaton[] p) => Identifier($"{p[k]}_{s}");

    private static string Identifier(string value)
    {
        var identifier = Regex.Replace(value.Normalize(), @"[^\p{L}\p{Nd}_]", "_");
        if (identifier.Length == 0) return "unnamed";
        return char.IsLetter(identifier[0]) || identifier[0] == '_' ? identifier : "_" + identifier;
    }

    /// <summary>Backwards-compatible alias for the portable PLCopen XML export.</summary>
    public void ToXMLFile(string path) => ToPlcOpenXmlFile(path);

    /// <summary>Writes portable PLCopen XML TC6 2.01 without vendor extensions.</summary>
    public void ToPlcOpenXmlFile(string path, XmlExportOptions? options = null) =>
        CreateXmlProject(path, options ?? new XmlExportOptions());

    /// <summary>Writes standards-only PLCopenXML accepted by the CODESYS 3.x importer.</summary>
    public void ToCodesysXmlFile(string path, XmlExportOptions? options = null) =>
        CreateXmlProject(path, options ?? new XmlExportOptions());

    /// <summary>Returns an IEC 61131-3 Structured Text program accepted by CODESYS.</summary>
    public string ToStructuredText()
    {
        var output = new StringBuilder();
        var pouName = Identifier(PouName);
        output.AppendLine($"PROGRAM {pouName}");
        output.AppendLine("VAR");
        foreach (var variable in variables.OrderBy(n => n, StringComparer.Ordinal))
            output.AppendLine($"    {variable} : BOOL;");
        output.AppendLine("END_VAR");
        output.AppendLine();
        output.AppendLine("(* Initialization *)");
        output.AppendLine("IF START THEN");
        for (var i = 0; i < supervisors.Length; i++)
            output.AppendLine($"    {SupState(supervisors[i].InitialState, i)} := TRUE;");
        for (var i = 0; i < plants.Length; i++)
            output.AppendLine($"    {PlantState(plants[i].InitialState, i, plants)} := TRUE;");
        output.AppendLine("END_IF;");

        output.AppendLine();
        output.AppendLine("(* Supervisor transitions *)");
        for (var i = 0; i < supervisors.Length; i++)
        {
            var transitions = supervisors[i].Transitions.Where(t => t.Origin != t.Destination)
                .GroupBy(t => (t.Origin, t.Destination)).ToArray();
            for (var j = 0; j < transitions.Length; j++)
            {
                var transition = transitions[j];
                var condition = string.Join(" OR ", transition.Select(t => Identifier(t.Trigger.ToString())));
                var prefix = j == 0 ? "IF" : "ELSIF";
                output.AppendLine($"{prefix} {SupState(transition.Key.Origin, i)} AND ({condition}) THEN");
                output.AppendLine($"    {SupState(transition.Key.Destination, i)} := TRUE;");
                output.AppendLine($"    {SupState(transition.Key.Origin, i)} := FALSE;");
            }
            if (transitions.Length != 0) output.AppendLine("END_IF;");
        }

        output.AppendLine();
        output.AppendLine("(* Non-retentive event outputs *)");
        foreach (var ev in events)
            output.AppendLine($"{Identifier(ev.ToString())} := FALSE;");
        foreach (var ev in events.Where(e => e.IsControllable))
            output.AppendLine($"{Identifier("p_" + ev)} := FALSE;");

        output.AppendLine();
        output.AppendLine("(* Event disablement *)");
        foreach (var ev in events.Where(e => e.IsControllable))
        {
            var disablingStates = new List<string>();
            for (var i = 0; i < supervisors.Length; i++)
            {
                var enabled = supervisors[i].Transitions.GroupBy(t => t.Origin)
                    .ToDictionary(g => g.Key, g => g.Select(t => t.Trigger).ToHashSet());
                disablingStates.AddRange(supervisors[i].States
                    .Where(state => !enabled.GetValueOrDefault(state, []).Contains(ev))
                    .Select(state => SupState(state, i)));
            }
            if (disablingStates.Count != 0)
                output.AppendLine($"{Identifier("d_" + ev.Alias)} := {string.Join(" OR ", disablingStates)};");
        }

        output.AppendLine();
        output.AppendLine("(* Plant transitions; at most one transition per plant and scan *)");
        for (var i = 0; i < plants.Length; i++)
        {
            var transitions = plants[i].Transitions.Where(t => t.Origin != t.Destination).ToArray();
            for (var j = 0; j < transitions.Length; j++)
            {
                var (origin, trigger, destination) = transitions[j];
                var request = trigger.IsControllable
                    ? $"NOT {Identifier("d_" + trigger)}"
                    : Identifier("p_" + trigger);
                output.AppendLine($"{(j == 0 ? "IF" : "ELSIF")} {PlantState(origin, i, plants)} AND {request} THEN");
                if (trigger.IsControllable)
                    output.AppendLine($"    {Identifier("p_" + trigger)} := TRUE;");
                output.AppendLine($"    {Identifier(trigger.ToString())} := TRUE;");
                output.AppendLine($"    {PlantState(destination, i, plants)} := TRUE;");
                output.AppendLine($"    {PlantState(origin, i, plants)} := FALSE;");
            }
            if (transitions.Length != 0) output.AppendLine("END_IF;");
        }
        output.AppendLine("END_PROGRAM");
        return output.ToString();
    }

    /// <summary>Writes an IEC 61131-3 Structured Text source file using UTF-8 without a BOM.</summary>
    public void ToStructuredTextFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllText(path, ToStructuredText(), new UTF8Encoding(false));
    }

    private void CreateXmlProject(string path, XmlExportOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var timestamp = (options.Timestamp ?? DateTime.UtcNow).ToUniversalTime();
        var pj = new project
        {
            fileHeader = new projectFileHeader
            {
                companyName = options.CompanyName,
                companyURL = options.CompanyUrl,
                productName = options.ProductName,
                productVersion = options.ProductVersion,
                creationDateTime = timestamp,
                contentDescription = options.ContentDescription
            },
            contentHeader = new projectContentHeader
            {
                name = ProjectName,
                modificationDateTime = timestamp,
                coordinateInfo = new projectContentHeaderCoordinateInfo
                {
                    fbd = new projectContentHeaderCoordinateInfoFbd
                    {
                        scaling = new projectContentHeaderCoordinateInfoFbdScaling { x = 1, y = 1 }
                    },
                    ld = new projectContentHeaderCoordinateInfoLD
                    {
                        scaling = new projectContentHeaderCoordinateInfoLDScaling { x = 1, y = 1 }
                    },
                    sfc = new projectContentHeaderCoordinateInfoSfc
                    {
                        scaling = new projectContentHeaderCoordinateInfoSfcScaling { x = 1, y = 1 }
                    }
                }
            },
            types = new projectTypes { dataTypes = [] },
            instances = new projectInstances([])
        };

        var pou = new projectTypesPou
        {
            name = Identifier(PouName),
            pouType = pouType.program,
            @interface = new projectTypesPouInterface
            {
                Items =
                [
                    new projectTypesPouInterfaceLocalVars
                    {
                        variable = variables.OrderBy(n => n, StringComparer.Ordinal).Select(n => new varListPlainVariable
                        {
                            name = n,
                            type = new dataType { ItemElementName = ItemChoiceType1.BOOL, Item = false }
                        }).ToArray()
                    }
                ]
            },
            body =
            [
                new body
                {
                    Item = new bodyLD
                    {
                        // CODESYS rejects incomplete proprietary addData payloads.  The
                        // standard PLCopen representation is accepted by its importer.
                        Items = ladder.Where(item => item is not bodyFBDVendorElement).ToArray()
                    },
                    ItemElementName = ItemChoiceType.LD
                }
            ]
        };
        pj.types.pous = [pou];

        var namespaces = new XmlSerializerNamespaces();
        namespaces.Add(string.Empty, "http://www.plcopen.org/xml/tc6_0200");
        namespaces.Add("xhtml", "http://www.w3.org/1999/xhtml");
        namespaces.Add("xsi", "http://www.w3.org/2001/XMLSchema-instance");
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true };
        using var writer = XmlWriter.Create(path, settings);
        new XmlSerializer(typeof(project)).Serialize(writer, pj, namespaces);
    }

    private bodyFBDComment LdComment(ulong id) =>
        new()
        {
            localId = id,
            position = new position { x = 0, y = 0 },
            content = doc.CreateElement("xhtml", "http://www.w3.org/1999/xhtml")
        };

    private bodyLDLeftPowerRail LdLeftRail(ulong id = 0) =>
        new()
        {
            localId = id,
            position = new position { x = 0, y = 0 },
            connectionPointOut = new[] { new bodyLDLeftPowerRailConnectionPointOut { formalParameter = "none" } }
        };

    private bodyFBDVendorElement LdVendor(ulong id)
    {
        var elementType = doc.CreateElement("ElementType");
        elementType.InnerText = "networktitle";
        return new bodyFBDVendorElement
        {
            localId = id,
            position = new position { x = 0, y = 0 },
            alternativeText = doc.CreateElement("xhtml", "http://www.w3.org/1999/xhtml"),
            addData =
            [
                new addDataData
                {
                    name = "http://www.3s-software.com/plcopenxml/fbdelementtype",
                    handleUnknown = addDataDataHandleUnknown.implementation,
                    Any = elementType
                }
            ]
        };
    }

    private bodyLDContact LdContact(string name, ulong id, ulong[] connectTo, bool negated = false)
    {
        variables.Add(name);
        return new bodyLDContact
        {
            localId = id,
            negated = negated,
            storage = storageModifierType.none,
            edge = edgeModifierType.none,
            position = new position { x = 0, y = 0 },
            connectionPointIn = new connectionPointIn
            {
                Items = connectTo.Select(i => (object) new connection { refLocalId = i }).ToArray()
            },
            connectionPointOut = new connectionPointOut(),
            variable = name
        };
    }

    private bodyLDCoil LdCoil(string name, storageModifierType type, ulong id, ulong[] connectTo)
    {
        variables.Add(name);
        return new bodyLDCoil
        {
            localId = id,
            negated = false,
            storage = type,
            position = new position { x = 0, y = 0 },
            connectionPointIn = new connectionPointIn
            {
                Items = connectTo.Select(i => (object)new connection { refLocalId = i }).ToArray()
            },
            connectionPointOut = new connectionPointOut(),
            variable = name
        };
    }

    private bodyFBDLabel LdLabel(string label, ulong id) =>
        new()
        {
            localId = id,
            position = new position { x = 0, y = 0 },
            label = label
        };

    private bodyFBDJump LdJump(string label, ulong id, ulong[] connectTo) =>
        new()
        {
            localId = id,
            position = new position { x = 0, y = 0 },
            label = label,
            connectionPointIn = new connectionPointIn
            {
                Items = connectTo.Select(i => (object) new connection { refLocalId = i }).ToArray()
            }
        };
}
