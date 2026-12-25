using System.Text;
using UltraDES.Symbolic;
using UltraDES;
using UltraDES2PLC.Generators;
using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>
/// Converts UltraDES Supervisory Control Theory (SCT) supervisors, plants, and events
/// into IEC 61131-3 (LD, ST, SFC, FBD, IL), IEC 61499, and Eclipse ESCET / CIF 3.x artifacts.
/// Supports both Portable PLCopen XML TC6 2.01 and CODESYS V3.5 SP21 Patch 5 XML export profiles.
/// </summary>
public class PLCprogram
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private DeterministicFiniteAutomaton[]? _supervisors;
    private readonly SymbolicSupervisor[]? _symbolicSupervisors;
    private readonly int _symbolicMaxStates = DefaultSymbolicMaxStates;
    private readonly DeterministicFiniteAutomaton[] _plants;
    private readonly Event[] _events;
    private PlcGenerationOptions _generationOptions;

    public PLCprogram(
        DeterministicFiniteAutomaton[] sups,
        DeterministicFiniteAutomaton[] plants,
        Event[] events)
        : this(sups, plants, events, null)
    {
    }

    public PLCprogram(
        DeterministicFiniteAutomaton[] sups,
        DeterministicFiniteAutomaton[] plants,
        Event[] events,
        PlcGenerationOptions? generationOptions)
    {
        ArgumentNullException.ThrowIfNull(sups);
        ArgumentNullException.ThrowIfNull(plants);
        ArgumentNullException.ThrowIfNull(events);

        _supervisors = sups;
        _plants = plants;
        _events = events;
        _generationOptions = generationOptions ?? new PlcGenerationOptions();
    }

    // =========================================================================
    // Symbolic (BDD) supervisors from UltraDES 3.x
    // =========================================================================

    /// <summary>
    /// Default upper bound on the number of reachable states materialized from a symbolic supervisor.
    /// Matches the default of <see cref="SymbolicSupervisor.ToDeterministicFiniteAutomaton(int)"/>.
    /// </summary>
    public const int DefaultSymbolicMaxStates = 1_000_000;

    /// <summary>
    /// Creates a PLC program from a single symbolic (BDD) supervisor synthesized with UltraDES 3.x
    /// (<see cref="DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor"/>).
    /// The supervisor is materialized with <see cref="SymbolicSupervisor.ToDeterministicFiniteAutomaton(int)"/>,
    /// which names it <c>SymSup(...)</c>.
    /// </summary>
    /// <param name="supervisor">Symbolic supervisor. Must not be null or empty.</param>
    /// <param name="plants">Plant automata.</param>
    /// <param name="events">Events of the system.</param>
    /// <param name="maxStates">Maximum number of reachable states materialized from the symbolic supervisor.</param>
    public PLCprogram(
        SymbolicSupervisor supervisor,
        IEnumerable<DeterministicFiniteAutomaton> plants,
        IEnumerable<Event> events,
        int maxStates = DefaultSymbolicMaxStates)
        : this(supervisor, plants, events, null, maxStates)
    {
    }

    /// <summary>
    /// Creates a PLC program from a single symbolic (BDD) supervisor synthesized with UltraDES 3.x,
    /// using explicit generation options.
    /// </summary>
    /// <param name="supervisor">Symbolic supervisor. Must not be null or empty.</param>
    /// <param name="plants">Plant automata.</param>
    /// <param name="events">Events of the system.</param>
    /// <param name="generationOptions">Generation options, or <c>null</c> for the defaults.</param>
    /// <param name="maxStates">Maximum number of reachable states materialized from the symbolic supervisor.</param>
    public PLCprogram(
        SymbolicSupervisor supervisor,
        IEnumerable<DeterministicFiniteAutomaton> plants,
        IEnumerable<Event> events,
        PlcGenerationOptions? generationOptions,
        int maxStates = DefaultSymbolicMaxStates)
        : this(
            ValidateSymbolicSupervisors(
                [supervisor ?? throw new ArgumentNullException(nameof(supervisor))],
                nameof(supervisor),
                maxStates),
            ToArrayOrThrow(plants, nameof(plants)),
            ToArrayOrThrow(events, nameof(events)),
            generationOptions,
            maxStates,
            symbolic: true)
    {
    }

    /// <summary>
    /// Creates a PLC program from modular symbolic (BDD) supervisors synthesized with UltraDES 3.x
    /// (<see cref="DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor"/>).
    /// Each supervisor is materialized with <see cref="SymbolicSupervisor.ToDeterministicFiniteAutomaton(int)"/>,
    /// which names it <c>SymSup(...)</c>.
    /// </summary>
    /// <param name="supervisors">Symbolic supervisors. Must not be null or contain null elements.</param>
    /// <param name="plants">Plant automata.</param>
    /// <param name="events">Events of the system.</param>
    /// <param name="maxStates">Maximum number of reachable states materialized from each symbolic supervisor.</param>
    public PLCprogram(
        IEnumerable<SymbolicSupervisor> supervisors,
        IEnumerable<DeterministicFiniteAutomaton> plants,
        IEnumerable<Event> events,
        int maxStates = DefaultSymbolicMaxStates)
        : this(supervisors, plants, events, null, maxStates)
    {
    }

    /// <summary>
    /// Creates a PLC program from modular symbolic (BDD) supervisors synthesized with UltraDES 3.x,
    /// using explicit generation options.
    /// </summary>
    /// <param name="supervisors">Symbolic supervisors. Must not be null or contain null elements.</param>
    /// <param name="plants">Plant automata.</param>
    /// <param name="events">Events of the system.</param>
    /// <param name="generationOptions">Generation options, or <c>null</c> for the defaults.</param>
    /// <param name="maxStates">Maximum number of reachable states materialized from each symbolic supervisor.</param>
    public PLCprogram(
        IEnumerable<SymbolicSupervisor> supervisors,
        IEnumerable<DeterministicFiniteAutomaton> plants,
        IEnumerable<Event> events,
        PlcGenerationOptions? generationOptions,
        int maxStates = DefaultSymbolicMaxStates)
        : this(
            ValidateSymbolicSupervisors(supervisors, nameof(supervisors), maxStates),
            ToArrayOrThrow(plants, nameof(plants)),
            ToArrayOrThrow(events, nameof(events)),
            generationOptions,
            maxStates,
            symbolic: true)
    {
    }

    private PLCprogram(
        SymbolicSupervisor[] symbolicSupervisors,
        DeterministicFiniteAutomaton[] plants,
        Event[] events,
        PlcGenerationOptions? generationOptions,
        int maxStates,
        bool symbolic)
    {
        _ = symbolic;
        _symbolicSupervisors = symbolicSupervisors;
        _symbolicMaxStates = maxStates;
        _plants = plants;
        _events = events;
        _generationOptions = generationOptions ?? new PlcGenerationOptions();
        // Preserve eager validation/materialization unless direct BDD encoding is requested.
        if (_generationOptions.SymbolicSupervisorEncoding != SymbolicSupervisorEncoding.DirectBdd)
            _supervisors = MaterializedSymbolicSupervisors();
    }

    private static T[] ToArrayOrThrow<T>(IEnumerable<T> source, string paramName)
    {
        ArgumentNullException.ThrowIfNull(source, paramName);
        return source as T[] ?? source.ToArray();
    }

    private static SymbolicSupervisor[] ValidateSymbolicSupervisors(
        IEnumerable<SymbolicSupervisor> supervisors,
        string paramName,
        int maxStates)
    {
        ArgumentNullException.ThrowIfNull(supervisors, paramName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStates);

        var symbolic = supervisors as SymbolicSupervisor[] ?? supervisors.ToArray();
        for (var k = 0; k < symbolic.Length; k++)
        {
            var sup = symbolic[k];
            if (sup is null)
                throw new ArgumentException($"The symbolic supervisor at index {k} is null.", paramName);
            if (sup.IsEmpty)
                throw new ArgumentException(
                    $"The symbolic supervisor at index {k} is empty (no allowed initial state), so it cannot be converted to a PLC program.",
                    paramName);

        }
        return symbolic!;
    }

    private DeterministicFiniteAutomaton[] MaterializedSymbolicSupervisors()
    {
        var symbolic = _symbolicSupervisors!;
        var result = new DeterministicFiniteAutomaton[symbolic.Length];
        for (var k = 0; k < symbolic.Length; k++)
            result[k] = symbolic[k].ToDeterministicFiniteAutomaton(_symbolicMaxStates);
        return result;
    }

    public string ProjectName { get; set; } = "ultrades.project";
    public string PouName { get; set; } = "DES_PRG";

    public PlcGenerationOptions GenerationOptions
    {
        get => _generationOptions;
        set => _generationOptions = value ?? throw new ArgumentNullException(nameof(value));
    }

    internal DesControlModel BuildModel(IdentifierSanitizer? names = null)
    {
        if (_symbolicSupervisors is not null &&
            _generationOptions.SymbolicSupervisorEncoding == SymbolicSupervisorEncoding.DirectBdd)
        {
            var extras = DirectBddCompiler.FindExtraComponents(_symbolicSupervisors, _plants);
            return new DesControlModel(
                extras.ToArray(), _plants, _events, _generationOptions, PouName, ProjectName,
                new DirectBddInput(_symbolicSupervisors, extras), names);
        }

        _supervisors ??= _symbolicSupervisors is not null ? MaterializedSymbolicSupervisors() : [];
        return new DesControlModel(_supervisors, _plants, _events, _generationOptions, PouName, ProjectName, sanitizer: names);
    }

    /// <summary>Generates a supervisory shield, its scheduled wrapper, XML projects and policy interface metadata.</summary>
    public ShieldArtifact GenerateShield(ShieldGenerationOptions? options = null) =>
        new ShieldGenerator(this, options ?? new()).Generate();

    /// <summary>Returns the supervisory FUNCTION_BLOCK followed by its wrapper PROGRAM.</summary>
    public string ToShieldStructuredText(ShieldGenerationOptions? options = null) =>
        new ShieldGenerator(this, options ?? new()).StructuredText;

    /// <summary>Returns both shield POUs in a portable PLCopen TC6 2.01 project.</summary>
    public string ToShieldPlcOpenXml(ShieldGenerationOptions? options = null, XmlExportOptions? xmlOptions = null) =>
        new ShieldGenerator(this, options ?? new()).GenerateXml(XmlProfile.PortableTc6, xmlOptions);

    /// <summary>Returns a CODESYS V3.5 project with MainTask calling the shield wrapper.</summary>
    public string ToShieldCodesysXml(ShieldGenerationOptions? options = null, XmlExportOptions? xmlOptions = null) =>
        new ShieldGenerator(this, options ?? new()).GenerateXml(XmlProfile.CodesysV35Sp21, xmlOptions);

    // =========================================================================
    // (1) Ladder Diagram (LD) — Portable PLCopen TC6 2.01 & CODESYS V3.5 SP21
    // =========================================================================

    /// <summary>Backwards-compatible alias for the portable PLCopen XML TC6 2.01 LD export.</summary>
    public void ToXMLFile(string path) => ToPlcOpenXmlFile(path);

    /// <summary>Returns a portable PLCopen XML TC6 2.01 Ladder Diagram document without vendor extensions.</summary>
    public string ToPlcOpenXml(XmlExportOptions? options = null) =>
        LadderDiagramGenerator.Generate(BuildModel(), XmlProfile.PortableTc6, options);

    /// <summary>Writes portable PLCopen XML TC6 2.01 LD without vendor extensions (UTF-8 without BOM).</summary>
    public void ToPlcOpenXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToPlcOpenXml(options));

    /// <summary>Returns a CODESYS V3.5 SP21 Patch 5 PLCopen XML Ladder Diagram document.</summary>
    public string ToCodesysXml(XmlExportOptions? options = null) =>
        LadderDiagramGenerator.Generate(BuildModel(), XmlProfile.CodesysV35Sp21, options);

    /// <summary>Writes a CODESYS V3.5 SP21 Patch 5 PLCopen XML Ladder Diagram file (UTF-8 without BOM).</summary>
    public void ToCodesysXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToCodesysXml(options));

    // =========================================================================
    // (2) Structured Text (ST) — Standalone .st, Portable TC6 2.01 & CODESYS
    // =========================================================================

    /// <summary>Returns an IEC 61131-3 Structured Text program implementing the configured SCT architecture.</summary>
    public string ToStructuredText() =>
        StructuredTextGenerator.GenerateStandalone(BuildModel());

    /// <summary>Writes an IEC 61131-3 Structured Text source file using UTF-8 without BOM.</summary>
    public void ToStructuredTextFile(string path) =>
        WriteUtf8File(path, ToStructuredText());

    /// <summary>Returns a portable PLCopen XML TC6 2.01 Structured Text document without vendor extensions.</summary>
    public string ToStructuredTextPlcOpenXml(XmlExportOptions? options = null) =>
        StructuredTextGenerator.GenerateXml(BuildModel(), XmlProfile.PortableTc6, options);

    /// <summary>Writes a portable PLCopen XML TC6 2.01 Structured Text file (UTF-8 without BOM).</summary>
    public void ToStructuredTextPlcOpenXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToStructuredTextPlcOpenXml(options));

    /// <summary>Returns a CODESYS V3.5 SP21 Patch 5 PLCopen XML Structured Text document.</summary>
    public string ToStCodesysXml(XmlExportOptions? options = null) =>
        StructuredTextGenerator.GenerateXml(BuildModel(), XmlProfile.CodesysV35Sp21, options);

    /// <summary>Writes a CODESYS V3.5 SP21 Patch 5 PLCopen XML Structured Text file (UTF-8 without BOM).</summary>
    public void ToStCodesysXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToStCodesysXml(options));

    // =========================================================================
    // (3) Sequential Function Chart (SFC) — Portable TC6 2.01 & CODESYS
    // =========================================================================

    /// <summary>Returns a portable PLCopen XML TC6 2.01 Sequential Function Chart document without vendor extensions.</summary>
    public string ToSfcPlcOpenXml(XmlExportOptions? options = null) =>
        SfcGenerator.Generate(BuildModel(), XmlProfile.PortableTc6, options);

    /// <summary>Writes a portable PLCopen XML TC6 2.01 SFC file (UTF-8 without BOM).</summary>
    public void ToSfcPlcOpenXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToSfcPlcOpenXml(options));

    /// <summary>Returns a CODESYS V3.5 SP21 Patch 5 PLCopen XML Sequential Function Chart document.</summary>
    public string ToSfcCodesysXml(XmlExportOptions? options = null) =>
        SfcGenerator.Generate(BuildModel(), XmlProfile.CodesysV35Sp21, options);

    /// <summary>Writes a CODESYS V3.5 SP21 Patch 5 PLCopen XML SFC file (UTF-8 without BOM).</summary>
    public void ToSfcCodesysXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToSfcCodesysXml(options));

    // =========================================================================
    // (4) Function Block Diagram (FBD) — Portable TC6 2.01 & CODESYS
    // =========================================================================

    /// <summary>Returns a portable PLCopen XML TC6 2.01 Function Block Diagram document without vendor extensions.</summary>
    public string ToFbdPlcOpenXml(XmlExportOptions? options = null) =>
        FbdGenerator.Generate(BuildModel(), XmlProfile.PortableTc6, options);

    /// <summary>Writes a portable PLCopen XML TC6 2.01 FBD file (UTF-8 without BOM).</summary>
    public void ToFbdPlcOpenXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToFbdPlcOpenXml(options));

    /// <summary>Returns a CODESYS V3.5 SP21 Patch 5 PLCopen XML Function Block Diagram document.</summary>
    public string ToFbdCodesysXml(XmlExportOptions? options = null) =>
        FbdGenerator.Generate(BuildModel(), XmlProfile.CodesysV35Sp21, options);

    /// <summary>Writes a CODESYS V3.5 SP21 Patch 5 PLCopen XML FBD file (UTF-8 without BOM).</summary>
    public void ToFbdCodesysXmlFile(string path, XmlExportOptions? options = null) =>
        WriteUtf8File(path, ToFbdCodesysXml(options));

    // =========================================================================
    // (5) Instruction List (IL)
    // =========================================================================

    /// <summary>Returns an IEC 61131-3 Instruction List (IL) program implementing the configured SCT architecture.</summary>
    public string ToInstructionList() =>
        InstructionListGenerator.Generate(BuildModel());

    /// <summary>Writes an IEC 61131-3 Instruction List (<c>.il</c>) file using UTF-8 without BOM.</summary>
    public void ToInstructionListFile(string path) =>
        WriteUtf8File(path, ToInstructionList());

    // =========================================================================
    // (6) IEC 61499 (UDESC / Leal et al.)
    // =========================================================================

    /// <summary>Returns an IEC 61499-2 package containing BasicFB (<c>.fbt</c>) and System (<c>.sys</c>) XML documents.</summary>
    public Iec61499Package ToIec61499() =>
        Iec61499Generator.Generate(BuildModel());

    /// <summary>Writes all <c>.fbt</c> Function Blocks and the <c>.sys</c> System file into <paramref name="directoryPath"/> (UTF-8 without BOM).</summary>
    public void ToIec61499Directory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        Directory.CreateDirectory(directoryPath);

        var package = ToIec61499();
        foreach (var (fbName, fbXml) in package.FunctionBlocks)
        {
            var fbPath = Path.Combine(directoryPath, $"{fbName}.fbt");
            File.WriteAllText(fbPath, fbXml, Utf8NoBom);
        }

        var sysPath = Path.Combine(directoryPath, $"{package.SystemName}.sys");
        File.WriteAllText(sysPath, package.SystemXml, Utf8NoBom);
    }

    // =========================================================================
    // (7) Eclipse ESCET / CIF 3.x
    // =========================================================================

    /// <summary>Returns a valid Eclipse ESCET / CIF 3.x specification of all plants, supervisors, and events.</summary>
    public string ToCif() =>
        CifGenerator.Generate(BuildModel());

    /// <summary>Writes a CIF 3.x (<c>.cif</c>) file using UTF-8 without BOM.</summary>
    public void ToCifFile(string path) =>
        WriteUtf8File(path, ToCif());

    private static void WriteUtf8File(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllText(path, content, Utf8NoBom);
    }
}
