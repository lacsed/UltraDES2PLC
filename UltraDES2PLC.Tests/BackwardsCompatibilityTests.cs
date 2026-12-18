using System.Xml.Linq;
using Xunit;

namespace UltraDES2PLC.Tests;

public class BackwardsCompatibilityTests : IDisposable
{
    private readonly string _tempDir;

    public BackwardsCompatibilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ultrades2plc_compat_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void DefaultConstructor_AndProperties_PreserveBackwardsCompatibility()
    {
        var model = TestModels.CreateSmallFactoryMonolithic();
        var plc = new PLCprogram(model.Supervisors, model.Plants, model.Events);

        Assert.Equal("ultrades.project", plc.ProjectName);
        Assert.Equal("DES_PRG", plc.PouName);
        Assert.NotNull(plc.GenerationOptions);

        plc.ProjectName = "factory.project";
        plc.PouName = "FACTORY_PRG";
        Assert.Equal("factory.project", plc.ProjectName);
        Assert.Equal("FACTORY_PRG", plc.PouName);
    }

    [Fact]
    public void Constructor_NullArguments_ThrowArgumentNullException()
    {
        var model = TestModels.CreateSmallFactoryMonolithic();
        Assert.Throws<ArgumentNullException>(() => new PLCprogram(null!, model.Plants, model.Events));
        Assert.Throws<ArgumentNullException>(() => new PLCprogram(model.Supervisors, null!, model.Events));
        Assert.Throws<ArgumentNullException>(() => new PLCprogram(model.Supervisors, model.Plants, null!));

        var plc = new PLCprogram(model.Supervisors, model.Plants, model.Events);
        Assert.Throws<ArgumentNullException>(() => plc.GenerationOptions = null!);
    }

    [Fact]
    public void LegacyMethods_ToXMLFile_ToPlcOpenXmlFile_ToCodesysXmlFile_ToStructuredText_Work()
    {
        var model = TestModels.CreateSmallFactoryMonolithic();
        var plc = new PLCprogram(model.Supervisors, model.Plants, model.Events)
        {
            ProjectName = "small_factory.project",
            PouName = "SF_PRG"
        };

        var fixedTime = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        var exportOpts = new XmlExportOptions
        {
            CompanyName = "Acme Automation",
            CompanyUrl = "https://example.org",
            ProductName = "CustomTool",
            ProductVersion = "3.1",
            ContentDescription = "Small Factory Export",
            Timestamp = fixedTime
        };

        var legacyXmlPath = Path.Combine(_tempDir, "legacy.xml");
        var plcOpenPath = Path.Combine(_tempDir, "plcopen.xml");
        var codesysPath = Path.Combine(_tempDir, "codesys.xml");
        var stPath = Path.Combine(_tempDir, "sf.st");

        plc.ToXMLFile(legacyXmlPath);
        plc.ToPlcOpenXmlFile(plcOpenPath, exportOpts);
        plc.ToCodesysXmlFile(codesysPath, exportOpts);
        var stInline = plc.ToStructuredText();
        plc.ToStructuredTextFile(stPath);

        Assert.True(File.Exists(legacyXmlPath));
        Assert.True(File.Exists(plcOpenPath));
        Assert.True(File.Exists(codesysPath));
        Assert.True(File.Exists(stPath));

        // Verify UTF-8 without BOM on all legacy file outputs.
        AssertNoUtf8Bom(legacyXmlPath);
        AssertNoUtf8Bom(plcOpenPath);
        AssertNoUtf8Bom(codesysPath);
        AssertNoUtf8Bom(stPath);

        // Verify ST string matches ST file.
        Assert.Equal(stInline, File.ReadAllText(stPath));
        Assert.Contains("PROGRAM SF_PRG", stInline);
        Assert.Contains("END_PROGRAM", stInline);

        // Verify XmlExportOptions metadata in Portable XML.
        var tc6 = (XNamespace)"http://www.plcopen.org/xml/tc6_0200";
        var portableDoc = XDocument.Load(plcOpenPath);
        var fh = portableDoc.Root!.Element(tc6 + "fileHeader")!;
        Assert.Equal("Acme Automation", (string?)fh.Attribute("companyName"));
        Assert.Equal("https://example.org", (string?)fh.Attribute("companyURL"));
        Assert.Equal("CustomTool", (string?)fh.Attribute("productName"));
        Assert.Equal("3.1", (string?)fh.Attribute("productVersion"));
        Assert.Equal("Small Factory Export", (string?)fh.Attribute("contentDescription"));
        Assert.StartsWith("2026-06-15T12:30:00", (string?)fh.Attribute("creationDateTime"));

        var ch = portableDoc.Root!.Element(tc6 + "contentHeader")!;
        Assert.Equal("small_factory.project", (string?)ch.Attribute("name"));

        // Verify ToXMLFile produces a valid Portable PLCopen XML with POU inside <types><pous>.
        var legacyDoc = XDocument.Load(legacyXmlPath);
        var legacyPou = legacyDoc.Root!.Element(tc6 + "types")?.Element(tc6 + "pous")?.Element(tc6 + "pou");
        Assert.NotNull(legacyPou);
        Assert.Equal("SF_PRG", (string?)legacyPou!.Attribute("name"));

        // Verify CODESYS XML has CODESYS application addData.
        var codesysDoc = XDocument.Load(codesysPath);
        var appData = codesysDoc.Root!.Element(tc6 + "addData")?
            .Elements(tc6 + "data")
            .FirstOrDefault(d => (string?)d.Attribute("name") == "http://www.3s-software.com/plcopenxml/application");
        Assert.NotNull(appData);
    }

    [Fact]
    public void AllFileMethods_ThrowOnNullOrWhitespacePath()
    {
        var model = TestModels.CreateSmallFactoryMonolithic();
        var plc = new PLCprogram(model.Supervisors, model.Plants, model.Events);

        string[] badPaths = ["", "   "];
        foreach (var bad in badPaths)
        {
            Assert.Throws<ArgumentException>(() => plc.ToXMLFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToPlcOpenXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToCodesysXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToStructuredTextFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToStructuredTextPlcOpenXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToStCodesysXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToSfcPlcOpenXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToSfcCodesysXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToFbdPlcOpenXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToFbdCodesysXmlFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToInstructionListFile(bad));
            Assert.Throws<ArgumentException>(() => plc.ToIec61499Directory(bad));
            Assert.Throws<ArgumentException>(() => plc.ToCifFile(bad));
        }

        Assert.Throws<ArgumentNullException>(() => plc.ToXMLFile(null!));
        Assert.Throws<ArgumentNullException>(() => plc.ToIec61499Directory(null!));
        Assert.Throws<ArgumentNullException>(() => plc.ToCifFile(null!));
    }

    internal static void AssertNoUtf8Bom(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        Assert.True(bytes.Length > 0, $"File {filePath} should not be empty.");
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        Assert.False(hasBom, $"File {filePath} must be UTF-8 without BOM.");
    }
}
