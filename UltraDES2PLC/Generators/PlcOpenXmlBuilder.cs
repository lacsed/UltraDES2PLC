using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace UltraDES2PLC.Generators;

internal enum XmlProfile
{
    PortableTc6,
    CodesysV35Sp21
}

internal sealed class PlcVarDecl
{
    public required string Name { get; init; }
    public required PlcVarTypeKind Kind { get; init; }
    public string? DerivedTypeName { get; init; }
    public int ArrayUpperBound { get; init; }
    public string? InitialValue { get; init; }

    public static PlcVarDecl Bool(string name, bool initialTrue = false) => new()
    {
        Name = name,
        Kind = PlcVarTypeKind.Bool,
        InitialValue = initialTrue ? "TRUE" : null
    };

    public static PlcVarDecl Int(string name, int? initialValue = null) => new()
    {
        Name = name,
        Kind = PlcVarTypeKind.Int,
        InitialValue = initialValue?.ToString(CultureInfo.InvariantCulture)
    };

    public static PlcVarDecl DInt(string name) => new() { Name = name, Kind = PlcVarTypeKind.DInt };

    public static PlcVarDecl IntArray(string name, int capacity) => new()
    {
        Name = name,
        Kind = PlcVarTypeKind.IntArray,
        ArrayUpperBound = Math.Max(0, capacity - 1)
    };

    public static PlcVarDecl BoolArray(string name, int capacity) => new()
    {
        Name = name,
        Kind = PlcVarTypeKind.BoolArray,
        ArrayUpperBound = Math.Max(0, capacity - 1)
    };

    public static PlcVarDecl Byte(string name) => new() { Name = name, Kind = PlcVarTypeKind.Byte };

    public static PlcVarDecl ByteArray(string name, int length) => new()
    {
        Name = name,
        Kind = PlcVarTypeKind.ByteArray,
        ArrayUpperBound = Math.Max(0, length - 1)
    };

    public static PlcVarDecl Derived(string name, string typeName) => new()
    {
        Name = name,
        Kind = PlcVarTypeKind.Derived,
        DerivedTypeName = typeName
    };
}

internal enum PlcVarTypeKind
{
    Bool,
    Int,
    DInt,
    IntArray,
    BoolArray,
    Byte,
    ByteArray,
    Derived
}

internal sealed record PlcFunctionBlock(string Name, IReadOnlyList<PlcVarDecl> Inputs,
    IReadOnlyList<PlcVarDecl> Outputs, IReadOnlyList<PlcVarDecl> Locals, XElement Body);

/// <summary>
/// Builds strictly conforming Portable PLCopen XML TC6 2.01 and CODESYS V3.5 SP21 Patch 5 XML documents.
/// </summary>
internal static class PlcOpenXmlBuilder
{
    public static readonly XNamespace Tc6 = "http://www.plcopen.org/xml/tc6_0200";
    public static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";

    public static XDocument BuildProject(
        XmlProfile profile,
        string projectName,
        string pouName,
        IEnumerable<PlcVarDecl> localVars,
        XElement bodyLanguageElement,
        XmlExportOptions? options,
        PlcFunctionBlock? block = null)
    {
        var timestamp = (options?.Timestamp ?? DateTime.UtcNow).ToUniversalTime();
        var timestampStr = timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);

        return profile == XmlProfile.CodesysV35Sp21
            ? BuildCodesysProject(projectName, pouName, localVars, bodyLanguageElement, options, timestampStr, block)
            : BuildPortableProject(projectName, pouName, localVars, bodyLanguageElement, options, timestampStr, block);
    }

    private static XDocument BuildPortableProject(
        string projectName,
        string pouName,
        IEnumerable<PlcVarDecl> localVars,
        XElement bodyLanguageElement,
        XmlExportOptions? options,
        string timestampStr,
        PlcFunctionBlock? block)
    {
        var opt = options ?? new XmlExportOptions();

        var fileHeader = new XElement(Tc6 + "fileHeader",
            new XAttribute("companyName", opt.CompanyName ?? string.Empty),
            new XAttribute("productName", opt.ProductName ?? "UltraDES2PLC"),
            new XAttribute("productVersion", opt.ProductVersion ?? "2.0"),
            new XAttribute("creationDateTime", timestampStr));

        if (!string.IsNullOrWhiteSpace(opt.CompanyUrl))
            fileHeader.Add(new XAttribute("companyURL", opt.CompanyUrl));
        if (!string.IsNullOrWhiteSpace(opt.ContentDescription))
            fileHeader.Add(new XAttribute("contentDescription", opt.ContentDescription));

        var contentHeader = new XElement(Tc6 + "contentHeader",
            new XAttribute("name", projectName),
            new XAttribute("modificationDateTime", timestampStr),
            BuildCoordinateInfo());

        var pou = BuildPouElement(pouName, localVars, bodyLanguageElement, pouGuid: null);

        var project = new XElement(Tc6 + "project",
            fileHeader,
            contentHeader,
            new XElement(Tc6 + "types",
                new XElement(Tc6 + "dataTypes"),
                new XElement(Tc6 + "pous", block is null ? null : BuildFunctionBlock(block, null), pou)),
            new XElement(Tc6 + "instances",
                new XElement(Tc6 + "configurations")));

        return new XDocument(new XDeclaration("1.0", "utf-8", null), project);
    }

    private static XDocument BuildCodesysProject(
        string projectName,
        string pouName,
        IEnumerable<PlcVarDecl> localVars,
        XElement bodyLanguageElement,
        XmlExportOptions? options,
        string timestampStr,
        PlcFunctionBlock? block)
    {
        var appGuid = Guid.NewGuid().ToString("D");
        var libGuid = Guid.NewGuid().ToString("D");
        var pouGuid = Guid.NewGuid().ToString("D");
        var blockGuid = block is null ? null : Guid.NewGuid().ToString("D");
        var taskGuid = Guid.NewGuid().ToString("D");

        var companyName = options is null ? string.Empty : (options.CompanyName ?? string.Empty);
        var productName = options is null || string.IsNullOrWhiteSpace(options.ProductName) || options.ProductName == "UltraDES2PLC"
            ? "CODESYS"
            : options.ProductName;
        var productVersion = options is null || string.IsNullOrWhiteSpace(options.ProductVersion) || options.ProductVersion == "2.0"
            ? "CODESYS V3.5 SP21 Patch 5"
            : options.ProductVersion;

        var fileHeader = new XElement(Tc6 + "fileHeader",
            new XAttribute("companyName", companyName),
            new XAttribute("productName", productName),
            new XAttribute("productVersion", productVersion),
            new XAttribute("creationDateTime", timestampStr));

        if (!string.IsNullOrWhiteSpace(options?.CompanyUrl))
            fileHeader.Add(new XAttribute("companyURL", options.CompanyUrl));
        if (!string.IsNullOrWhiteSpace(options?.ContentDescription))
            fileHeader.Add(new XAttribute("contentDescription", options.ContentDescription));

        var contentHeader = new XElement(Tc6 + "contentHeader",
            new XAttribute("name", projectName),
            new XAttribute("modificationDateTime", timestampStr),
            BuildCoordinateInfo(),
            new XElement(Tc6 + "addData",
                new XElement(Tc6 + "data",
                    new XAttribute("name", "http://www.3s-software.com/plcopenxml/projectinformation"),
                    new XAttribute("handleUnknown", "implementation"),
                    new XElement(Tc6 + "ProjectInformation"))));

        var pou = BuildPouElement(pouName, localVars, bodyLanguageElement, pouGuid);

        var mainTask = new XElement(Tc6 + "task",
            new XAttribute("name", "MainTask"),
            new XAttribute("interval", "PT0.02S"),
            new XAttribute("priority", "1"),
            new XElement(Tc6 + "pouInstance",
                new XAttribute("name", pouName),
                new XAttribute("typeName", string.Empty),
                new XElement(Tc6 + "documentation",
                    new XElement(Xhtml + "xhtml"))),
            new XElement(Tc6 + "addData",
                new XElement(Tc6 + "data",
                    new XAttribute("name", "http://www.3s-software.com/plcopenxml/tasksettings"),
                    new XAttribute("handleUnknown", "implementation"),
                    new XElement(Tc6 + "TaskSettings",
                        new XAttribute("KindOfTask", "Cyclic"),
                        new XAttribute("Interval", "t#20ms"),
                        new XAttribute("IntervalUnit", "ms"),
                        new XAttribute("WithinSPSTimeSlicing", "true"),
                        new XElement(Tc6 + "Watchdog",
                            new XAttribute("Enabled", "false"),
                            new XAttribute("TimeUnit", "ms"),
                            new XAttribute("Sensitivity", "1")))),
                BuildObjectIdData(taskGuid)));

        var librariesData = new XElement(Tc6 + "data",
            new XAttribute("name", "http://www.3s-software.com/plcopenxml/libraries"),
            new XAttribute("handleUnknown", "implementation"),
            new XElement(Tc6 + "Libraries",
                new XElement(Tc6 + "Library",
                    new XAttribute("Name", "#IoStandard"),
                    new XAttribute("Namespace", "IoStandard"),
                    new XAttribute("HideWhenReferencedAsDependency", "false"),
                    new XAttribute("PublishSymbolsInContainer", "false"),
                    new XAttribute("SystemLibrary", "true"),
                    new XAttribute("LinkAllContent", "true"),
                    new XAttribute("DefaultResolution", "IoStandard, 3.5.17.0 (System)")),
                new XElement(Tc6 + "Library",
                    new XAttribute("Name", "#3SLicense"),
                    new XAttribute("Namespace", "_3S_LICENSE"),
                    new XAttribute("HideWhenReferencedAsDependency", "false"),
                    new XAttribute("PublishSymbolsInContainer", "false"),
                    new XAttribute("SystemLibrary", "true"),
                    new XAttribute("LinkAllContent", "false"),
                    new XAttribute("DefaultResolution", "3SLicense, 0.0.0.0 (CODESYS)"),
                    new XAttribute("ResolverGuid", "97c3b452-d9fa-4ac2-9d0c-3d420aa6d95b")),
                new XElement(Tc6 + "Library",
                    new XAttribute("Name", "#CAA Device Diagnosis"),
                    new XAttribute("Namespace", "DED"),
                    new XAttribute("HideWhenReferencedAsDependency", "false"),
                    new XAttribute("PublishSymbolsInContainer", "false"),
                    new XAttribute("SystemLibrary", "true"),
                    new XAttribute("LinkAllContent", "false"),
                    new XAttribute("DefaultResolution", "CAA Device Diagnosis, 3.5.21.0 (CAA Technical Workgroup)")),
                new XElement(Tc6 + "Library",
                    new XAttribute("Name", "#Standard"),
                    new XAttribute("Namespace", "Standard"),
                    new XAttribute("HideWhenReferencedAsDependency", "false"),
                    new XAttribute("PublishSymbolsInContainer", "false"),
                    new XAttribute("SystemLibrary", "false"),
                    new XAttribute("LinkAllContent", "false"),
                    new XAttribute("DefaultResolution", "Standard, * (System)")),
                new XElement(Tc6 + "Library",
                    new XAttribute("Name", "#BreakpointLogging"),
                    new XAttribute("Namespace", "BPLog"),
                    new XAttribute("HideWhenReferencedAsDependency", "false"),
                    new XAttribute("PublishSymbolsInContainer", "false"),
                    new XAttribute("SystemLibrary", "true"),
                    new XAttribute("LinkAllContent", "false"),
                    new XAttribute("DefaultResolution", "Breakpoint Logging Functions, * (3S - Smart Software Solutions GmbH)")),
                new XElement(Tc6 + "PlaceholderRedirections",
                    new XElement(Tc6 + "PlaceholderRedirection",
                        new XAttribute("Placeholder", "Standard"),
                        new XAttribute("Redirection", "Standard, 3.5.18.0 (System)"))),
                new XElement(Tc6 + "addData",
                    BuildObjectIdData(libGuid))));

        static XElement PouData(XElement element) => new(Tc6 + "data",
            new XAttribute("name", "http://www.3s-software.com/plcopenxml/pou"),
            new XAttribute("handleUnknown", "implementation"), element);

        var applicationData = new XElement(Tc6 + "data",
            new XAttribute("name", "http://www.3s-software.com/plcopenxml/application"),
            new XAttribute("handleUnknown", "implementation"),
            new XElement(Tc6 + "resource",
                new XAttribute("name", "Application"),
                mainTask,
                new XElement(Tc6 + "addData",
                    block is null ? null : PouData(BuildFunctionBlock(block, blockGuid)),
                    PouData(pou),
                    librariesData,
                    BuildObjectIdData(appGuid))));

        var projectStructureData = new XElement(Tc6 + "data",
            new XAttribute("name", "http://www.3s-software.com/plcopenxml/projectstructure"),
            new XAttribute("handleUnknown", "discard"),
            new XElement(Tc6 + "ProjectStructure",
                new XElement(Tc6 + "Object",
                    new XAttribute("Name", "Application"),
                    new XAttribute("ObjectId", appGuid),
                    new XElement(Tc6 + "Object",
                        new XAttribute("Name", "Library Manager"),
                        new XAttribute("ObjectId", libGuid)),
                    block is null ? null : new XElement(Tc6 + "Object",
                        new XAttribute("Name", block.Name),
                        new XAttribute("ObjectId", blockGuid!)),
                    new XElement(Tc6 + "Object",
                        new XAttribute("Name", pouName),
                        new XAttribute("ObjectId", pouGuid)),
                    new XElement(Tc6 + "Object",
                        new XAttribute("Name", "MainTask"),
                        new XAttribute("ObjectId", taskGuid)))));

        var project = new XElement(Tc6 + "project",
            fileHeader,
            contentHeader,
            new XElement(Tc6 + "types",
                new XElement(Tc6 + "dataTypes"),
                new XElement(Tc6 + "pous")),
            new XElement(Tc6 + "instances",
                new XElement(Tc6 + "configurations")),
            new XElement(Tc6 + "addData",
                applicationData,
                projectStructureData));

        return new XDocument(new XDeclaration("1.0", "utf-8", null), project);
    }

    private static XElement BuildCoordinateInfo() =>
        new(Tc6 + "coordinateInfo",
            new XElement(Tc6 + "fbd", new XElement(Tc6 + "scaling", new XAttribute("x", "1"), new XAttribute("y", "1"))),
            new XElement(Tc6 + "ld", new XElement(Tc6 + "scaling", new XAttribute("x", "1"), new XAttribute("y", "1"))),
            new XElement(Tc6 + "sfc", new XElement(Tc6 + "scaling", new XAttribute("x", "1"), new XAttribute("y", "1"))));

    private static XElement BuildVariables(string section, IEnumerable<PlcVarDecl> variables)
    {
        var result = new XElement(Tc6 + section);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in variables)
        {
            if (!seen.Add(v.Name))
                continue;

            var typeElement = v.Kind switch
            {
                PlcVarTypeKind.Bool => new XElement(Tc6 + "type", new XElement(Tc6 + "BOOL")),
                PlcVarTypeKind.Int => new XElement(Tc6 + "type", new XElement(Tc6 + "INT")),
                PlcVarTypeKind.DInt => new XElement(Tc6 + "type", new XElement(Tc6 + "DINT")),
                PlcVarTypeKind.IntArray => new XElement(Tc6 + "type",
                    new XElement(Tc6 + "array",
                        new XElement(Tc6 + "dimension",
                            new XAttribute("lower", "0"),
                            new XAttribute("upper", v.ArrayUpperBound.ToString(CultureInfo.InvariantCulture))),
                        new XElement(Tc6 + "baseType", new XElement(Tc6 + "INT")))),
                PlcVarTypeKind.Byte => new XElement(Tc6 + "type", new XElement(Tc6 + "BYTE")),
                PlcVarTypeKind.ByteArray => new XElement(Tc6 + "type",
                    new XElement(Tc6 + "array",
                        new XElement(Tc6 + "dimension",
                            new XAttribute("lower", "0"),
                            new XAttribute("upper", v.ArrayUpperBound.ToString(CultureInfo.InvariantCulture))),
                        new XElement(Tc6 + "baseType", new XElement(Tc6 + "BYTE")))),
                PlcVarTypeKind.BoolArray => new XElement(Tc6 + "type",
                    new XElement(Tc6 + "array",
                        new XElement(Tc6 + "dimension",
                            new XAttribute("lower", "0"),
                            new XAttribute("upper", v.ArrayUpperBound.ToString(CultureInfo.InvariantCulture))),
                        new XElement(Tc6 + "baseType", new XElement(Tc6 + "BOOL")))),
                PlcVarTypeKind.Derived => new XElement(Tc6 + "type",
                    new XElement(Tc6 + "derived", new XAttribute("name", v.DerivedTypeName!))),
                _ => new XElement(Tc6 + "type", new XElement(Tc6 + "BOOL"))
            };

            var varElement = new XElement(Tc6 + "variable",
                new XAttribute("name", v.Name),
                typeElement);

            if (!string.IsNullOrEmpty(v.InitialValue))
            {
                varElement.Add(new XElement(Tc6 + "initialValue",
                    new XElement(Tc6 + "simpleValue", new XAttribute("value", v.InitialValue))));
            }

            result.Add(varElement);
        }
        return result;
    }

    private static XElement BuildFunctionBlock(PlcFunctionBlock block, string? guid) =>
        BuildPouElement(block.Name, block.Locals, block.Body, guid, block);

    private static XElement BuildPouElement(
        string pouName,
        IEnumerable<PlcVarDecl> localVars,
        XElement bodyLanguageElement,
        string? pouGuid,
        PlcFunctionBlock? block = null)
    {
        var pou = new XElement(Tc6 + "pou",
            new XAttribute("name", pouName),
            new XAttribute("pouType", block is null ? "program" : "functionBlock"),
            new XElement(Tc6 + "interface",
                block is null ? null : BuildVariables("inputVars", block.Inputs),
                block is null ? null : BuildVariables("outputVars", block.Outputs),
                BuildVariables("localVars", localVars)),
            new XElement(Tc6 + "body", bodyLanguageElement));

        if (pouGuid is not null)
        {
            pou.Add(new XElement(Tc6 + "addData", BuildObjectIdData(pouGuid)));
        }

        return pou;
    }

    private static XElement BuildObjectIdData(string guid) =>
        new(Tc6 + "data",
            new XAttribute("name", "http://www.3s-software.com/plcopenxml/objectid"),
            new XAttribute("handleUnknown", "discard"),
            new XElement(Tc6 + "ObjectId", guid));

    public static string SerializeToUtf8String(XDocument doc)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            OmitXmlDeclaration = false
        };
        using (var writer = XmlWriter.Create(ms, settings))
        {
            doc.Save(writer);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
