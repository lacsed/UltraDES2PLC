# UltraDES2PLC

**UltraDES2PLC** is a .NET library that converts [UltraDES](https://github.com/lacsed/UltraDES) Supervisory Control Theory (SCT) models — modular or monolithic supervisors, plants, and controllable/uncontrollable events — into industrial PLC and discrete-event control artifacts across **7 target formats**.

## Supported Target Formats

| # | Family | Format | Output Artifacts | `PLCprogram` Export Methods |
|---|--------|--------|------------------|-----------------------------|
| 1 | IEC 61131-3 | **LD** (Ladder Diagram) | Portable PLCopen XML TC6 2.01, CODESYS XML | `ToPlcOpenXml[File]`, `ToCodesysXml[File]`, `ToXMLFile` |
| 2 | IEC 61131-3 | **ST** (Structured Text) | Standalone `.st`, Portable PLCopen XML, CODESYS XML | `ToStructuredText[File]`, `ToStructuredTextPlcOpenXml[File]`, `ToStCodesysXml[File]` |
| 3 | IEC 61131-3 | **SFC** (Sequential Function Chart) | Portable PLCopen XML TC6 2.01, CODESYS XML | `ToSfcPlcOpenXml[File]`, `ToSfcCodesysXml[File]` |
| 4 | IEC 61131-3 | **FBD** (Function Block Diagram) | Portable PLCopen XML TC6 2.01, CODESYS XML | `ToFbdPlcOpenXml[File]`, `ToFbdCodesysXml[File]` |
| 5 | IEC 61131-3 | **IL** (Instruction List) | Standalone `.il` | `ToInstructionList[File]` |
| 6 | IEC 61499 | **Function Blocks & System** | Basic Function Blocks (`.fbt` with ECC) + System (`.sys`) | `ToIec61499`, `ToIec61499Directory` |
| 7 | Eclipse ESCET | **CIF 3.x** | Standalone `.cif` specification | `ToCif[File]` |

- **IEC 61131-3 (LD, ST, SFC, FBD, IL)**: Ready for cyclic-scan PLCs, with full support for both graphical XML interchange and plain-text source files (UTF-8 without BOM).
- **IEC 61499 (`.fbt` + `.sys`)**: Distributed event-driven architecture (following Leal et al., UDESC) generating one Basic Function Block (`BasicFB`) with an Execution Control Chart (`ECC`) per supervisor and plant, an `EventArbiter.fbt`, and a top-level `<System>` (`.sys`) wiring all event and data connections.
- **Eclipse ESCET / CIF (`.cif`)**: Formal CIF 3.x specification of all controllable/uncontrollable events, plants, and supervisors, ready for formal verification, simulation, or downstream PLC code generation with Eclipse ESCET.

---

## PLCopen XML TC6 2.01 Export Profiles

All four PLCopen-supported IEC 61131-3 languages (**LD**, **ST**, **SFC**, and **FBD**) can be exported in two distinct XML profiles:

1. **Portable PLCopen XML TC6 2.01** (`ToPlcOpenXml*`, `ToStructuredTextPlcOpenXml*`, `ToSfcPlcOpenXml*`, `ToFbdPlcOpenXml*`):
   - Emits a clean TC6 2.01 document with the program POU placed under `<types><pous>`.
   - Contains **no vendor-specific `addData` extensions**, ensuring maximum portability across standards-compliant tools.
   - `ToXMLFile(path)` remains available as a backwards-compatible alias for `ToPlcOpenXmlFile(path)`.

2. **CODESYS V3.5 SP21 Patch 5 Profile** (`ToCodesysXml*`, `ToStCodesysXml*`, `ToSfcCodesysXml*`, `ToFbdCodesysXml*`):
   - Emits a complete CODESYS PLCopenXML application structure containing:
     - `Application` resource (`http://www.3s-software.com/plcopenxml/application`)
     - Cyclic `MainTask` (`20 ms` interval, priority `1`) referencing the generated POU
     - Program POU (`http://www.3s-software.com/plcopenxml/pou`)
     - `Libraries` manager (`#IoStandard`, `#3SLicense`, `#CAA Device Diagnosis`, `#Standard`, `#BreakpointLogging` with standard placeholder redirection)
     - `ProjectStructure` hierarchy with matching `ObjectId` GUIDs across `Application`, `Library Manager`, the POU, and `MainTask`
   - Intended for direct import via **Project > Import PLCopenXML** in CODESYS V3.5 SP21 Patch 5 (not the proprietary binary `.project` format).

Pass `XmlExportOptions` to either profile to customize `CompanyName`, `CompanyUrl`, `ProductName`, `ProductVersion`, `ContentDescription`, and the export `Timestamp`.

---

## Supervisory Control Theory (SCT) Implementation Techniques

Translating event-driven DES supervisors onto cyclic-scan PLCs introduces classic semantic gaps (causality, simultaneous events, avalanche effect, and nondeterministic choice). UltraDES2PLC addresses these using established techniques from the SCT literature, all configurable via `PlcGenerationOptions`:

### 6-Layer Architecture
Based on Fabian & Hellgren (1998), Queiroz & Cury (2002), and Vieira et al., the default layered architecture (`UseLayeredArchitecture = true`) separates each PLC scan cycle into clear stages:
- **Layer 0 — Initialization / Reset**: Initializes supervisor/plant states, event queue pointers, and outputs on `START`.
- **Layer 1 — Input Conditioning & Edge Detection**: Converts physical sensor signals (`p_<event>`) into single-scan event pulses using `R_TRIG` / `F_TRIG` (in ST, FBD, IL, SFC) or native rising/falling edge contacts (in LD).
- **Layer 2 — Bounded FIFO Event Queue / Latch**: Buffers simultaneous or causal uncontrollable events in a bounded ring buffer (`ev_queue` with `EventQueueCapacity` and overflow flag `ev_queue_overflow`) or event latches so no sensor edge is lost across scan cycles.
- **Layer 3 — Modular Supervisor Disablement**: Computes disablement flags (`d_<event>`) across all modular supervisors; a controllable event is disabled if *any* supervisor whose alphabet contains it disables it in its current state.
- **Layer 4 — Deterministic Event Arbitration**: Processes queued uncontrollable events first, then selects at most one enabled controllable event following a deterministic priority order (`ControllableEventPriority`), mitigating inexactness and nondeterministic choice.
- **Layer 5 — Anti-Avalanche State Transitions**: Updates supervisor and plant state machines while guaranteeing at most one DES transition per scan cycle (`EnableAntiAvalanche = true`), preventing cascading multi-state jumps (the *avalanche effect*).
- **Layer 6 — Output Actuation**: Maps fired controllable events to physical actuator outputs (`p_<event>`).

### `PlcGenerationOptions` Reference

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `UseLayeredArchitecture` | `bool` | `true` | Enables the full 6-layer SCT architecture (`false` generates a compact direct translation). |
| `EnableEdgeDetection` | `bool` | `true` | Enables signal-to-event edge detection for uncontrollable events. |
| `UncontrollableEdgeMode` | `EdgeTriggerMode` | `Rising` | Edge detection mode: `Rising` (`R_TRIG` / P-contact), `Falling` (`F_TRIG` / N-contact), or `Level`. |
| `EnableEventQueue` | `bool` | `true` | Enables the bounded FIFO ring buffer / latching for simultaneous uncontrollable events. |
| `EventQueueCapacity` | `int` | `16` | Capacity of the bounded FIFO event queue (must be `>= 1`). |
| `EnableAntiAvalanche` | `bool` | `true` | Permits at most one DES transition per PLC scan cycle to prevent the avalanche effect. |
| `ControllableEventPriority` | `IReadOnlyList<string>?` | `null` | Explicit deterministic priority order for controllable events (by event name/alias); remaining controllable events follow constructor order, then ordinal name order. |
| `IncludeComments` | `bool` | `true` | Includes explanatory comments and layer headers in generated code and XML documents. |

---

## Usage Examples

### Backwards-Compatible Usage

Existing code using the 3-argument constructor and `ToXMLFile` continues to work unchanged:

```csharp
using UltraDES;
using UltraDES2PLC;

var plc = new PLCprogram(supervisors, plants, events)
{
    ProjectName = "MachineControl",
    PouName = "DES_PRG"
};

// Backwards-compatible alias for Portable PLCopen XML TC6 2.01 (LD)
plc.ToXMLFile("MachineControl.plcopen.xml");

// CODESYS V3.5 SP21 Patch 5 LD XML & standalone Structured Text
plc.ToCodesysXmlFile("MachineControl.codesys.xml");
plc.ToStructuredTextFile("MachineControl.st");
```

### Multi-Format Export with `PlcGenerationOptions`

```csharp
using UltraDES;
using UltraDES2PLC;

var options = new PlcGenerationOptions
{
    UseLayeredArchitecture = true,
    EnableEdgeDetection = true,
    UncontrollableEdgeMode = EdgeTriggerMode.Rising,
    EnableEventQueue = true,
    EventQueueCapacity = 16,
    EnableAntiAvalanche = true,
    ControllableEventPriority = new[] { "ep", "cf", "ce", "cd", "ee", "ed" },
    IncludeComments = true
};

var xmlOptions = new XmlExportOptions
{
    CompanyName = "LACSED",
    ProductName = "UltraDES2PLC",
    ProductVersion = "2.0"
};

var plc = new PLCprogram(supervisors, plants, events, options)
{
    ProjectName = "SDiM.project",
    PouName = "SDiM_PRG"
};

// 1. Portable PLCopen XML TC6 2.01 (LD, ST, SFC, FBD)
plc.ToPlcOpenXmlFile("output/SDiM.ld.plcopen.xml", xmlOptions);
plc.ToStructuredTextPlcOpenXmlFile("output/SDiM.st.plcopen.xml", xmlOptions);
plc.ToSfcPlcOpenXmlFile("output/SDiM.sfc.plcopen.xml", xmlOptions);
plc.ToFbdPlcOpenXmlFile("output/SDiM.fbd.plcopen.xml", xmlOptions);

// 2. CODESYS V3.5 SP21 Patch 5 XML (LD, ST, SFC, FBD)
plc.ToCodesysXmlFile("output/SDiM.ld.codesys.xml");
plc.ToStCodesysXmlFile("output/SDiM.st.codesys.xml");
plc.ToSfcCodesysXmlFile("output/SDiM.sfc.codesys.xml");
plc.ToFbdCodesysXmlFile("output/SDiM.fbd.codesys.xml");

// 3. Raw IEC 61131-3 text formats (ST, IL)
plc.ToStructuredTextFile("output/SDiM.st");
plc.ToInstructionListFile("output/SDiM.il");

// 4. IEC 61499 Basic Function Blocks (*.fbt) + System (*.sys)
plc.ToIec61499Directory("output/iec61499");

// 5. Eclipse ESCET / CIF 3.x specification
plc.ToCifFile("output/SDiM.cif");
```

All export methods also have in-memory string/object counterparts (`ToPlcOpenXml()`, `ToCodesysXml()`, `ToStructuredText()`, `ToInstructionList()`, `ToIec61499()`, `ToCif()`, etc.).

### Symbolic (BDD) Supervisors from UltraDES 3.x

Symbolic supervisors (`UltraDES.Symbolic.SymbolicSupervisor`) can be passed directly to `PLCprogram`. They are materialized internally with `ToDeterministicFiniteAutomaton(maxStates)` (default limit: 1,000,000 reachable states) and keep their UltraDES name (`SymSup(...)`).

```csharp
using UltraDES;
using UltraDES.Symbolic;
using UltraDES2PLC;

// Monolithic symbolic supervisor
SymbolicSupervisor symSup = DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null);
var plcFromSymbolic = new PLCprogram(symSup, plants, events);

// Modular symbolic supervisors (optional PlcGenerationOptions and maxStates)
IReadOnlyList<SymbolicSupervisor> symMods =
    DeterministicFiniteAutomaton.CompositionalModularSymbolicSupervisor(plants, specs, null);
var plcFromModularSymbolic = new PLCprogram(symMods, plants, events, options);

string st = plcFromSymbolic.ToStructuredText(); // all 7 export formats are available
```

#### Direct BDD encoding (compact supervisors)

Set `PlcGenerationOptions.SymbolicSupervisorEncoding = SymbolicSupervisorEncoding.DirectBdd` to compile the BDDs of the symbolic supervisors straight into the PLC, without calling `ToDeterministicFiniteAutomaton`. The PLC then keeps only the small component automata: the plants, plus any specification automaton that is not already a plant. It never stores the product supervisor state.

```csharp
var options = new PlcGenerationOptions { SymbolicSupervisorEncoding = SymbolicSupervisorEncoding.DirectBdd };
var plc = new PLCprogram(symSup, plants, events, options); // maxStates is not used in this mode
```

- The disablement `d_<ev>` of each controllable event is the negation of the UltraDES controllable guard `G_e`. For modular symbolic supervisors the disablements are combined with OR. The nodes of all events share one reduced table.
- **ST, ST XML, SFC**: constant tables `bdd_var`, `bdd_low`, `bdd_high` (node `0` = FALSE, `1` = TRUE), a bit array `bdd_bits`, and a bounded `WHILE bdd_node > 1` traversal for each event.
- **LD, FBD, IL, CIF, IEC 61499 arbiter**: the same table compiled bottom-up into a Boolean DAG with no loops, `bdd_n := (b AND high) OR (NOT b AND low)`. In CIF the specification components become synchronizing automata and the controllable edges get the guard `when not d_<ev>`. In IEC 61499 the arbiter reads the `STATE` outputs of the components and evaluates the DAG in an `EVAL_BDD` state on `SCAN`.
- Each bit is the OR of the component state flags whose binary code has that bit set.
- UltraDES 3.1.2 does not expose the BDD root handles or the variable-to-component mapping publicly. The generator reads those internal members by reflection and walks the nodes through the public `BddManager` API. If a future UltraDES version removes them, generation fails with `NotSupportedException`.
- Known difference: in the compact architecture (`UseLayeredArchitecture = false`), the explicit product supervisor applies only one transition when two events are true in the same scan. Direct BDD follows each component, so it does not reproduce that loss of synchronism. The layered architecture fires at most one event per scan, and there both encodings match scan by scan.

---

## Building, Testing, and Running the Example

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
# Build the library, example, and test suite
dotnet build UltraDES2PLC/UltraDES2PLC.sln

# Run the automated test suite (format validation, XML/CODESYS schema checks,
# IEC 61499 & CIF verification, backwards compatibility, and ST behavioral simulation)
dotnet test UltraDES2PLC/UltraDES2PLC.sln --verbosity normal

# Run the SDiM conveyor system example (exports all 7 formats into ./output/)
dotnet run --project Example/Example.csproj
```

---

## Installation (NuGet)

```bash
dotnet add package UltraDES2PLC
```

The package targets .NET 8 and depends on [UltraDES](https://www.nuget.org/packages/UltraDES). It is licensed under Apache-2.0.

## Releasing a NuGet Version

Publishing is automated by [`.github/workflows/publish-nuget.yml`](.github/workflows/publish-nuget.yml), which runs whenever a tag matching `v*` is pushed:

```bash
git tag v1.0.0
git push origin v1.0.0
```

The workflow restores, builds, and tests the solution, packs `UltraDES2PLC` with the tag version (`v1.0.0` → `1.0.0`; pre-releases such as `v1.1.0-beta.1` are supported), pushes the `.nupkg` and `.snupkg` to NuGet.org, and creates a GitHub Release with the packages attached. It can also be started manually from **Actions > Publish NuGet package > Run workflow** with an optional version.

Like UltraDES, UltraDES2PLC uses NuGet Trusted Publishing (OIDC), so no API key is stored in the repository. The nuget.org Trusted Publishing policy must be bound to `publish-nuget.yml` with no environment specified.
