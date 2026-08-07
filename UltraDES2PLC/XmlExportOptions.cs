namespace UltraDES2PLC;

/// <summary>Controls the metadata written to a PLCopen XML document.</summary>
public sealed class XmlExportOptions
{
    public string CompanyName { get; set; } = "LACSED";
    public string? CompanyUrl { get; set; }
    public string ProductName { get; set; } = "UltraDES2PLC";
    public string ProductVersion { get; set; } = "2.0";
    public string? ContentDescription { get; set; }

    /// <summary>Export timestamp; UTC is recommended. Defaults to the current UTC time.</summary>
    public DateTime? Timestamp { get; set; }
}
