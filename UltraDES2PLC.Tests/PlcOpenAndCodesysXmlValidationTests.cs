using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace UltraDES2PLC.Tests;

public class PlcOpenAndCodesysXmlValidationTests
{
    private static readonly XNamespace Tc6 = "http://www.plcopen.org/xml/tc6_0200";
    private static readonly HashSet<string> AllowedDerivedTypes = new(StringComparer.Ordinal)
    {
        "R_TRIG", "F_TRIG", "SR", "RS"
    };
    private static readonly HashSet<string> AllowedFbdLiterals = new(StringComparer.OrdinalIgnoreCase)
    {
        "TRUE", "FALSE"
    };

    public static IEnumerable<object[]> XmlFormatProfileMatrix()
    {
        string[] models = ["SmallFactoryMonolithic", "SmallFactoryModular", "MultiSupervisorModular", "SdimConveyor", "KeywordAndSink"];
        string[] formats = ["LD", "ST", "SFC", "FBD"];
        bool[] profiles = [false, true]; // false = Portable TC6, true = CODESYS V3.5 SP21

        foreach (var m in models)
            foreach (var f in formats)
                foreach (var isCodesys in profiles)
                    yield return [m, f, isCodesys];
    }

    [Theory]
    [MemberData(nameof(XmlFormatProfileMatrix))]
    public void StrictStructuralAndGraphValidation_PassesForAllFormatsAndProfiles(
        string modelName,
        string format,
        bool isCodesys)
    {
        var fixture = modelName switch
        {
            "SmallFactoryMonolithic" => TestModels.CreateSmallFactoryMonolithic(),
            "SmallFactoryModular" => TestModels.CreateSmallFactoryModular(),
            "MultiSupervisorModular" => TestModels.CreateMultiSupervisorModular(),
            "SdimConveyor" => TestModels.CreateSdimConveyorModel(),
            "KeywordAndSink" => TestModels.CreateKeywordAndSinkModel(),
            _ => throw new ArgumentOutOfRangeException(nameof(modelName))
        };

        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events)
        {
            ProjectName = $"{modelName}.project",
            PouName = "DES_CTRL_PRG"
        };

        var xml = (format, isCodesys) switch
        {
            ("LD", false) => plc.ToPlcOpenXml(),
            ("LD", true) => plc.ToCodesysXml(),
            ("ST", false) => plc.ToStructuredTextPlcOpenXml(),
            ("ST", true) => plc.ToStCodesysXml(),
            ("SFC", false) => plc.ToSfcPlcOpenXml(),
            ("SFC", true) => plc.ToSfcCodesysXml(),
            ("FBD", false) => plc.ToFbdPlcOpenXml(),
            ("FBD", true) => plc.ToFbdCodesysXml(),
            _ => throw new ArgumentOutOfRangeException()
        };

        var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var root = doc.Root;
        Assert.NotNull(root);
        Assert.Equal(Tc6 + "project", root!.Name);

        // Validate fileHeader & contentHeader exist
        Assert.NotNull(root.Element(Tc6 + "fileHeader"));
        var contentHeader = root.Element(Tc6 + "contentHeader");
        Assert.NotNull(contentHeader);
        Assert.Equal(plc.ProjectName, (string?)contentHeader!.Attribute("name"));

        XElement pou;
        if (!isCodesys)
        {
            pou = ValidatePortableProfile(root, plc.PouName);
        }
        else
        {
            pou = ValidateCodesysV35Sp21Profile(root, plc.PouName);
        }

        // Validate <interface><localVars> and collect declared variable names
        var declaredVars = ValidateLocalVarsAndDataTypes(pou);
        Assert.NotEmpty(declaredVars);

        // Validate POU body language element & strict graph/variable invariants
        var body = pou.Element(Tc6 + "body");
        Assert.NotNull(body);
        var langElement = body!.Element(Tc6 + format);
        Assert.NotNull(langElement);

        ValidateBodyGraphInvariants(langElement!, format, declaredVars, isCodesys);
    }

    [Theory]
    [InlineData(EdgeTriggerMode.Rising, "rising")]
    [InlineData(EdgeTriggerMode.Falling, "falling")]
    [InlineData(EdgeTriggerMode.Level, "none")]
    public void CodesysLd_SpecificInvariants_ObjectVersion_Rails_NetworkTitles_Edges_InitialValues(
        EdgeTriggerMode edgeMode,
        string expectedEdgeAttr)
    {
        var fixture = TestModels.CreateSmallFactoryModular();
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { EnableEdgeDetection = true, UncontrollableEdgeMode = edgeMode })
        {
            PouName = "LD_CHECK_PRG"
        };

        var xml = plc.ToCodesysXml();
        var doc = XDocument.Parse(xml);
        var root = doc.Root!;

        var pou = ValidateCodesysV35Sp21Profile(root, "LD_CHECK_PRG");
        var ld = pou.Element(Tc6 + "body")!.Element(Tc6 + "LD")!;

        // 1. <!--ObjectVersion: LD1--> comment
        var comments = ld.Nodes().OfType<XComment>().Select(c => c.Value.Trim()).ToList();
        Assert.Contains("ObjectVersion: LD1", comments);

        // 2. leftPowerRail localId="0" and rightPowerRail localId="2147483646"
        var leftRail = ld.Element(Tc6 + "leftPowerRail");
        var rightRail = ld.Element(Tc6 + "rightPowerRail");
        Assert.NotNull(leftRail);
        Assert.NotNull(rightRail);
        Assert.Equal("0", (string?)leftRail!.Attribute("localId"));
        Assert.Equal("2147483646", (string?)rightRail!.Attribute("localId"));

        // 3. networktitle vendorElements
        var networkTitles = ld.Elements(Tc6 + "vendorElement")
            .Where(v => v.Descendants("ElementType").Any(e => e.Value == "networktitle"))
            .ToList();
        Assert.NotEmpty(networkTitles);

        // 4. Native edge="rising"/"falling"/"none" on uncontrollable sensor input contacts (p_b1, p_b2)
        var sensorContacts = ld.Elements(Tc6 + "contact")
            .Where(c => c.Element(Tc6 + "variable")?.Value is "p_b1" or "p_b2")
            .ToList();
        Assert.Equal(2, sensorContacts.Count);
        Assert.All(sensorContacts, c => Assert.Equal(expectedEdgeAttr, (string?)c.Attribute("edge")));

        // 5. Initial states have initialValue = TRUE
        var localVars = pou.Element(Tc6 + "interface")!.Element(Tc6 + "localVars")!.Elements(Tc6 + "variable").ToList();
        var initialTrueVars = localVars
            .Where(v => (string?)v.Element(Tc6 + "initialValue")?.Element(Tc6 + "simpleValue")?.Attribute("value") == "TRUE")
            .Select(v => (string?)v.Attribute("name"))
            .ToList();

        // At least 1 initial state per supervisor + 1 initial state per plant (1 sup + 2 plants = 3)
        Assert.True(initialTrueVars.Count >= fixture.Supervisors.Length + fixture.Plants.Length,
            $"Expected initial TRUE values for all supervisor and plant initial states, found: {string.Join(", ", initialTrueVars)}");

        var declaredVars = ValidateLocalVarsAndDataTypes(pou);
        ValidateBodyGraphInvariants(ld, "LD", declaredVars, isCodesys: true);
    }

    [Fact]
    public void CompactArchitectureAndQueueOff_PassStrictGraphValidation_ForAllXmlFormats()
    {
        var fixture = TestModels.CreateMultiSupervisorModular();
        var opts = new PlcGenerationOptions
        {
            UseLayeredArchitecture = false,
            EnableEventQueue = false,
            EnableAntiAvalanche = false,
            EnableEdgeDetection = false
        };
        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, opts);

        var xmls = new (string Format, bool IsCodesys, string Xml)[]
        {
            ("LD", false, plc.ToPlcOpenXml()),
            ("LD", true, plc.ToCodesysXml()),
            ("ST", false, plc.ToStructuredTextPlcOpenXml()),
            ("ST", true, plc.ToStCodesysXml()),
            ("SFC", false, plc.ToSfcPlcOpenXml()),
            ("SFC", true, plc.ToSfcCodesysXml()),
            ("FBD", false, plc.ToFbdPlcOpenXml()),
            ("FBD", true, plc.ToFbdCodesysXml())
        };

        foreach (var (format, isCodesys, xml) in xmls)
        {
            var doc = XDocument.Parse(xml);
            var pou = isCodesys
                ? ValidateCodesysV35Sp21Profile(doc.Root!, plc.PouName)
                : ValidatePortableProfile(doc.Root!, plc.PouName);
            var declaredVars = ValidateLocalVarsAndDataTypes(pou);
            var langEl = pou.Element(Tc6 + "body")!.Element(Tc6 + format)!;
            ValidateBodyGraphInvariants(langEl, format, declaredVars, isCodesys);
        }
    }

    private static XElement ValidatePortableProfile(XElement root, string expectedPouName)
    {
        var typesPous = root.Element(Tc6 + "types")?.Element(Tc6 + "pous");
        Assert.NotNull(typesPous);
        var pou = typesPous!.Element(Tc6 + "pou");
        Assert.NotNull(pou);
        Assert.Equal(expectedPouName, (string?)pou!.Attribute("name"));
        Assert.Equal("program", (string?)pou.Attribute("pouType"));

        // ZERO vendor 3s-software addData or vendorElement anywhere in document
        var vendorData = root.Descendants(Tc6 + "data")
            .Where(d => ((string?)d.Attribute("name") ?? string.Empty).Contains("3s-software", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(vendorData);

        var vendorElements = root.Descendants(Tc6 + "vendorElement").ToList();
        Assert.Empty(vendorElements);

        Assert.Empty(root.Descendants(Tc6 + "addData"));

        return pou;
    }

    private static XElement ValidateCodesysV35Sp21Profile(XElement root, string expectedPouName)
    {
        // <types><pous/> must be empty
        var typesPous = root.Element(Tc6 + "types")?.Element(Tc6 + "pous");
        Assert.NotNull(typesPous);
        Assert.Empty(typesPous!.Elements());

        // <contentHeader><addData><data name="...projectinformation"><ProjectInformation/>
        var projInfo = root.Element(Tc6 + "contentHeader")?
            .Element(Tc6 + "addData")?
            .Elements(Tc6 + "data")
            .FirstOrDefault(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/projectinformation")?
            .Element(Tc6 + "ProjectInformation");
        Assert.NotNull(projInfo);

        // <project><addData>
        var rootAddData = root.Element(Tc6 + "addData");
        Assert.NotNull(rootAddData);

        // 1. application -> resource "Application"
        var appData = rootAddData!.Elements(Tc6 + "data")
            .Single(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/application");
        var resource = appData.Element(Tc6 + "resource");
        Assert.NotNull(resource);
        Assert.Equal("Application", (string?)resource!.Attribute("name"));

        // MainTask
        var task = resource.Element(Tc6 + "task");
        Assert.NotNull(task);
        Assert.Equal("MainTask", (string?)task!.Attribute("name"));
        var pouInst = task.Element(Tc6 + "pouInstance");
        Assert.NotNull(pouInst);
        Assert.Equal(expectedPouName, (string?)pouInst!.Attribute("name"));

        var taskGuid = ExtractObjectId(task.Element(Tc6 + "addData"));
        Assert.True(Guid.TryParse(taskGuid, out _), $"Invalid task ObjectId: {taskGuid}");

        // resource -> addData -> pou, libraries, objectid
        var resAddData = resource.Element(Tc6 + "addData");
        Assert.NotNull(resAddData);

        var pouData = resAddData!.Elements(Tc6 + "data")
            .Single(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/pou");
        var pou = pouData.Element(Tc6 + "pou");
        Assert.NotNull(pou);
        Assert.Equal(expectedPouName, (string?)pou!.Attribute("name"));
        Assert.Equal("program", (string?)pou.Attribute("pouType"));

        var pouGuid = ExtractObjectId(pou.Element(Tc6 + "addData"));
        Assert.True(Guid.TryParse(pouGuid, out _), $"Invalid POU ObjectId: {pouGuid}");

        var libsData = resAddData.Elements(Tc6 + "data")
            .Single(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/libraries");
        var libs = libsData.Element(Tc6 + "Libraries");
        Assert.NotNull(libs);
        var libGuid = ExtractObjectId(libs!.Element(Tc6 + "addData"));
        Assert.True(Guid.TryParse(libGuid, out _), $"Invalid Libraries ObjectId: {libGuid}");

        var appGuid = ExtractObjectId(resAddData);
        Assert.True(Guid.TryParse(appGuid, out _), $"Invalid Application ObjectId: {appGuid}");

        // 4 distinct GUIDs
        var guidSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { appGuid, libGuid, pouGuid, taskGuid };
        Assert.Equal(4, guidSet.Count);

        // 2. projectstructure with 100% matching GUIDs
        var psData = rootAddData.Elements(Tc6 + "data")
            .Single(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/projectstructure");
        var ps = psData.Element(Tc6 + "ProjectStructure");
        Assert.NotNull(ps);

        var appObj = ps!.Element(Tc6 + "Object");
        Assert.NotNull(appObj);
        Assert.Equal("Application", (string?)appObj!.Attribute("Name"));
        Assert.Equal(appGuid, (string?)appObj.Attribute("ObjectId"));

        var childObjs = appObj.Elements(Tc6 + "Object")
            .ToDictionary(e => (string)e.Attribute("Name")!, e => (string)e.Attribute("ObjectId")!);

        Assert.Equal(libGuid, childObjs["Library Manager"]);
        Assert.Equal(pouGuid, childObjs[expectedPouName]);
        Assert.Equal(taskGuid, childObjs["MainTask"]);

        return pou;
    }

    private static string ExtractObjectId(XElement? addData)
    {
        Assert.NotNull(addData);
        var objData = addData!.Elements(Tc6 + "data")
            .Single(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/objectid");
        var objId = objData.Element(Tc6 + "ObjectId")?.Value;
        Assert.False(string.IsNullOrWhiteSpace(objId));
        return objId!;
    }

    private static HashSet<string> ValidateLocalVarsAndDataTypes(XElement pou)
    {
        var localVars = pou.Element(Tc6 + "interface")?.Element(Tc6 + "localVars");
        Assert.NotNull(localVars);

        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in localVars!.Elements(Tc6 + "variable"))
        {
            var name = (string?)v.Attribute("name");
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.True(declared.Add(name!), $"Duplicate variable declaration '{name}' in <localVars>.");

            var typeEl = v.Element(Tc6 + "type");
            Assert.NotNull(typeEl);
            var innerType = typeEl!.Elements().Single();
            var localName = innerType.Name.LocalName;

            Assert.Contains(localName, new[] { "BOOL", "INT", "array", "derived" });

            if (localName == "array")
            {
                var dim = innerType.Element(Tc6 + "dimension");
                Assert.NotNull(dim);
                Assert.True(int.TryParse((string?)dim!.Attribute("lower"), out var lo));
                Assert.True(int.TryParse((string?)dim.Attribute("upper"), out var hi));
                Assert.True(hi >= lo);
                var baseType = innerType.Element(Tc6 + "baseType")?.Elements().Single();
                Assert.NotNull(baseType);
                Assert.Contains(baseType!.Name.LocalName, new[] { "INT", "BOOL" });
            }
            else if (localName == "derived")
            {
                var derivedName = (string?)innerType.Attribute("name");
                Assert.False(string.IsNullOrWhiteSpace(derivedName));
                Assert.Contains(derivedName!, AllowedDerivedTypes);
            }
        }

        return declared;
    }

    private static void ValidateBodyGraphInvariants(
        XElement langElement,
        string format,
        HashSet<string> declaredVars,
        bool isCodesys)
    {
        // 1. ZERO duplicate localId values in POU body
        var localIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in langElement.Descendants())
        {
            var lid = (string?)el.Attribute("localId");
            if (lid is not null)
            {
                Assert.True(ulong.TryParse(lid, out _), $"Non-numeric localId '{lid}' in {format}.");
                Assert.True(localIds.Add(lid), $"Duplicate localId '{lid}' found in {format} body.");
            }
        }

        // 2. EVERY refLocalId in every connectionPointIn/connection resolves to an existing localId
        foreach (var conn in langElement.Descendants(Tc6 + "connection"))
        {
            var refId = (string?)conn.Attribute("refLocalId");
            Assert.False(string.IsNullOrWhiteSpace(refId), $"Empty refLocalId in {format} connection.");
            Assert.Contains(refId!, localIds);
        }

        // 3. Format-specific variable and graph invariants
        if (format == "LD")
        {
            Assert.NotNull(langElement.Element(Tc6 + "leftPowerRail"));
            Assert.NotNull(langElement.Element(Tc6 + "rightPowerRail"));

            foreach (var contact in langElement.Elements(Tc6 + "contact"))
            {
                var varName = contact.Element(Tc6 + "variable")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(varName));
                Assert.True(declaredVars.Contains(varName!),
                    $"LD contact references undeclared variable '{varName}'.");
            }

            foreach (var coil in langElement.Elements(Tc6 + "coil"))
            {
                var varName = coil.Element(Tc6 + "variable")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(varName));
                Assert.True(declaredVars.Contains(varName!),
                    $"LD coil references undeclared variable '{varName}'.");
            }

            if (!isCodesys)
            {
                var rightRailConns = langElement.Element(Tc6 + "rightPowerRail")!
                    .Element(Tc6 + "connectionPointIn")!
                    .Elements(Tc6 + "connection")
                    .ToList();
                Assert.NotEmpty(rightRailConns);
            }
        }
        else if (format == "FBD")
        {
            foreach (var inVar in langElement.Elements(Tc6 + "inVariable"))
            {
                var expr = inVar.Element(Tc6 + "expression")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(expr));
                if (!AllowedFbdLiterals.Contains(expr!))
                {
                    Assert.True(declaredVars.Contains(expr!),
                        $"FBD inVariable references undeclared variable '{expr}'.");
                }
            }

            foreach (var outVar in langElement.Elements(Tc6 + "outVariable"))
            {
                var expr = outVar.Element(Tc6 + "expression")?.Value;
                Assert.False(string.IsNullOrWhiteSpace(expr));
                Assert.True(declaredVars.Contains(expr!),
                    $"FBD outVariable references undeclared variable '{expr}'.");
            }

            foreach (var block in langElement.Elements(Tc6 + "block"))
            {
                var instName = (string?)block.Attribute("instanceName");
                if (!string.IsNullOrEmpty(instName))
                {
                    Assert.True(declaredVars.Contains(instName),
                        $"FBD block references undeclared instanceName '{instName}'.");
                }
            }
        }
        else if (format == "SFC")
        {
            var steps = langElement.Elements(Tc6 + "step").ToList();
            Assert.NotEmpty(steps);
            Assert.Contains(steps, s => (string?)s.Attribute("initialStep") == "true");

            var stepNames = new HashSet<string>(
                steps.Select(s => (string)s.Attribute("name")!),
                StringComparer.Ordinal);

            foreach (var jump in langElement.Elements(Tc6 + "jumpStep"))
            {
                var target = (string?)jump.Attribute("targetName");
                Assert.False(string.IsNullOrWhiteSpace(target));
                Assert.Contains(target!, stepNames);
            }
        }
        else if (format == "ST")
        {
            var xhtml = langElement.Descendants().FirstOrDefault(e => e.Name.LocalName == "xhtml");
            Assert.NotNull(xhtml);
            Assert.False(string.IsNullOrWhiteSpace(xhtml!.Value));
        }
    }
}
