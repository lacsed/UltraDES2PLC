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

// CODESYS PLCopenXML, with CODESYS project structure/network metadata.
plc.ToCodesysXmlFile("MachineControl.codesys.xml");
```

`ToXMLFile` remains available as a backwards-compatible alias for the portable
PLCopen export. Pass `XmlExportOptions` to customize product metadata and the
export timestamp.

The CODESYS output is an interchange XML file intended for **Project > Import
PLCopenXML**. It is not the proprietary binary `.project` format.
