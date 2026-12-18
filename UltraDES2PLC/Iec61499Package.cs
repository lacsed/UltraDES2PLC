namespace UltraDES2PLC;

/// <summary>
/// Represents an IEC 61499 supervisory control package containing Basic Function Block (<c>.fbt</c>)
/// definitions and the top-level System (<c>.sys</c>) configuration (Leal et al., UDESC).
/// </summary>
public sealed class Iec61499Package
{
    public Iec61499Package(
        string systemName,
        string systemXml,
        IReadOnlyDictionary<string, string> functionBlocks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemName);
        ArgumentNullException.ThrowIfNull(systemXml);
        ArgumentNullException.ThrowIfNull(functionBlocks);

        SystemName = systemName;
        SystemXml = systemXml;
        FunctionBlocks = functionBlocks;
    }

    /// <summary>
    /// Map of Function Block type name (without <c>.fbt</c> extension) to its IEC 61499-2 XML content.
    /// </summary>
    public IReadOnlyDictionary<string, string> FunctionBlocks { get; }

    /// <summary>
    /// Name of the IEC 61499 System (used as the <c>.sys</c> filename stem).
    /// </summary>
    public string SystemName { get; }

    /// <summary>
    /// Complete IEC 61499-2 <c>&lt;System&gt;</c> XML document wiring all Function Blocks.
    /// </summary>
    public string SystemXml { get; }
}
