# UltraDES2PLC

Library to convert UltraDES supervisors and plants into an IEC 61131-3 ladder diagram.

## XML export

Two export profiles are available:

```csharp
var plc = new PLCprogram(supervisors, plants, events)
{
    ProjectName = "MachineControl",
    PouName = "DES_PRG"
};

// Portable PLCopen XML TC6 2.01 (without vendor-specific addData).
plc.ToPlcOpenXmlFile("MachineControl.plcopen.xml");

// PLCopenXML using only elements supported by the CODESYS importer.
plc.ToCodesysXmlFile("MachineControl.codesys.xml");

// IEC 61131-3 Structured Text, which can be imported or pasted into a POU.
plc.ToStructuredTextFile("MachineControl.st");
```

`ToXMLFile` remains available as a backwards-compatible alias for the portable
PLCopen export. Pass `XmlExportOptions` to customize product metadata and the
export timestamp.

The CODESYS output deliberately contains no partial proprietary `addData`
extensions, which caused CODESYS to reject the file. It is an interchange XML
file intended for **Project > Import PLCopenXML**, not the proprietary binary
`.project` format. As an alternative, `ToStructuredText()` returns the source as
a string and `ToStructuredTextFile()` writes a UTF-8 (without BOM) `.st` file.
