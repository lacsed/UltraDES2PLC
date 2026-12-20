using System.Xml.Linq;
using Xunit;

namespace UltraDES2PLC.Tests;

public class AllFormatsGenerationTests : IDisposable
{
    private readonly string _tempDir;

    public AllFormatsGenerationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ultrades2plc_gen_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Theory]
    [InlineData("SmallFactoryMonolithic")]
    [InlineData("SmallFactoryModular")]
    [InlineData("MultiSupervisorModular")]
    [InlineData("SdimConveyor")]
    public void AllSevenFormats_GenerateNonEmptyWellFormedOutputs_AndWriteUtf8WithoutBom(string modelName)
    {
        var fixture = modelName switch
        {
            "SmallFactoryMonolithic" => TestModels.CreateSmallFactoryMonolithic(),
            "SmallFactoryModular" => TestModels.CreateSmallFactoryModular(),
            "MultiSupervisorModular" => TestModels.CreateMultiSupervisorModular(),
            "SdimConveyor" => TestModels.CreateSdimConveyorModel(),
            _ => throw new ArgumentOutOfRangeException(nameof(modelName))
        };

        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events)
        {
            ProjectName = $"{modelName}.project",
            PouName = $"{modelName}_PRG"
        };

        // 1. Ladder Diagram (LD)
        var ldPortable = plc.ToPlcOpenXml();
        var ldCodesys = plc.ToCodesysXml();
        Assert.NotEmpty(ldPortable);
        Assert.NotEmpty(ldCodesys);
        Assert.NotNull(XDocument.Parse(ldPortable));
        Assert.NotNull(XDocument.Parse(ldCodesys));

        var ldPortablePath = Path.Combine(_tempDir, $"{modelName}_ld.plcopen.xml");
        var ldCodesysPath = Path.Combine(_tempDir, $"{modelName}_ld.codesys.xml");
        plc.ToPlcOpenXmlFile(ldPortablePath);
        plc.ToCodesysXmlFile(ldCodesysPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(ldPortablePath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(ldCodesysPath);

        // 2. Structured Text (ST)
        var stText = plc.ToStructuredText();
        var stPortable = plc.ToStructuredTextPlcOpenXml();
        var stCodesys = plc.ToStCodesysXml();
        Assert.Contains($"PROGRAM {plc.PouName}", stText);
        Assert.Contains("END_PROGRAM", stText);
        Assert.NotNull(XDocument.Parse(stPortable));
        Assert.NotNull(XDocument.Parse(stCodesys));

        var stPath = Path.Combine(_tempDir, $"{modelName}.st");
        var stPortablePath = Path.Combine(_tempDir, $"{modelName}_st.plcopen.xml");
        var stCodesysPath = Path.Combine(_tempDir, $"{modelName}_st.codesys.xml");
        plc.ToStructuredTextFile(stPath);
        plc.ToStructuredTextPlcOpenXmlFile(stPortablePath);
        plc.ToStCodesysXmlFile(stCodesysPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(stPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(stPortablePath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(stCodesysPath);

        // 3. Sequential Function Chart (SFC)
        var sfcPortable = plc.ToSfcPlcOpenXml();
        var sfcCodesys = plc.ToSfcCodesysXml();
        Assert.NotNull(XDocument.Parse(sfcPortable));
        Assert.NotNull(XDocument.Parse(sfcCodesys));

        var sfcPortablePath = Path.Combine(_tempDir, $"{modelName}_sfc.plcopen.xml");
        var sfcCodesysPath = Path.Combine(_tempDir, $"{modelName}_sfc.codesys.xml");
        plc.ToSfcPlcOpenXmlFile(sfcPortablePath);
        plc.ToSfcCodesysXmlFile(sfcCodesysPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(sfcPortablePath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(sfcCodesysPath);

        // 4. Function Block Diagram (FBD)
        var fbdPortable = plc.ToFbdPlcOpenXml();
        var fbdCodesys = plc.ToFbdCodesysXml();
        Assert.NotNull(XDocument.Parse(fbdPortable));
        Assert.NotNull(XDocument.Parse(fbdCodesys));

        var fbdPortablePath = Path.Combine(_tempDir, $"{modelName}_fbd.plcopen.xml");
        var fbdCodesysPath = Path.Combine(_tempDir, $"{modelName}_fbd.codesys.xml");
        plc.ToFbdPlcOpenXmlFile(fbdPortablePath);
        plc.ToFbdCodesysXmlFile(fbdCodesysPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(fbdPortablePath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(fbdCodesysPath);

        // 5. Instruction List (IL)
        var il = plc.ToInstructionList();
        Assert.Contains($"PROGRAM {plc.PouName}", il);
        Assert.Contains("END_PROGRAM", il);
        Assert.Contains("LD ", il);
        Assert.Contains("ST ", il);
        Assert.Contains("RET", il);

        var ilPath = Path.Combine(_tempDir, $"{modelName}.il");
        plc.ToInstructionListFile(ilPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(ilPath);
        Assert.Equal(il, File.ReadAllText(ilPath));

        // 6. IEC 61499
        var iecPkg = plc.ToIec61499();
        Assert.NotEmpty(iecPkg.SystemName);
        Assert.NotNull(XDocument.Parse(iecPkg.SystemXml));
        Assert.NotEmpty(iecPkg.FunctionBlocks);
        Assert.Contains("EventArbiter", iecPkg.FunctionBlocks.Keys);
        foreach (var (_, fbXml) in iecPkg.FunctionBlocks)
            Assert.NotNull(XDocument.Parse(fbXml));

        var iecDir = Path.Combine(_tempDir, $"{modelName}_iec61499");
        plc.ToIec61499Directory(iecDir);
        var sysPath = Path.Combine(iecDir, $"{iecPkg.SystemName}.sys");
        Assert.True(File.Exists(sysPath));
        BackwardsCompatibilityTests.AssertNoUtf8Bom(sysPath);
        foreach (var fbName in iecPkg.FunctionBlocks.Keys)
        {
            var fbPath = Path.Combine(iecDir, $"{fbName}.fbt");
            Assert.True(File.Exists(fbPath));
            BackwardsCompatibilityTests.AssertNoUtf8Bom(fbPath);
        }

        // 7. Eclipse ESCET / CIF 3.x
        var cif = plc.ToCif();
        Assert.Contains("controllable", cif);
        Assert.Contains("uncontrollable", cif);
        Assert.Contains("plant automaton", cif);
        Assert.Contains("supervisor automaton", cif);

        var cifPath = Path.Combine(_tempDir, $"{modelName}.cif");
        plc.ToCifFile(cifPath);
        BackwardsCompatibilityTests.AssertNoUtf8Bom(cifPath);
        Assert.Equal(cif, File.ReadAllText(cifPath));
    }

    [Fact]
    public void OptionsToggling_EdgeModes_Queue_AntiAvalanche_Compact_Priority_ReflectedInGeneratedCode()
    {
        var fixture = TestModels.CreateSmallFactoryModular();

        // EdgeTriggerMode: Rising vs Falling vs Level
        var risingOpts = new PlcGenerationOptions { EnableEdgeDetection = true, UncontrollableEdgeMode = EdgeTriggerMode.Rising };
        var fallingOpts = new PlcGenerationOptions { EnableEdgeDetection = true, UncontrollableEdgeMode = EdgeTriggerMode.Falling };
        var levelOpts = new PlcGenerationOptions { EnableEdgeDetection = true, UncontrollableEdgeMode = EdgeTriggerMode.Level };
        var noEdgeOpts = new PlcGenerationOptions { EnableEdgeDetection = false, UncontrollableEdgeMode = EdgeTriggerMode.Rising };

        var stRising = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, risingOpts).ToStructuredText();
        var stFalling = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, fallingOpts).ToStructuredText();
        var stLevel = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, levelOpts).ToStructuredText();
        var stNoEdge = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, noEdgeOpts).ToStructuredText();

        Assert.Contains("R_TRIG", stRising);
        Assert.DoesNotContain("F_TRIG", stRising);

        Assert.Contains("F_TRIG", stFalling);
        Assert.DoesNotContain("R_TRIG", stFalling);

        Assert.DoesNotContain("R_TRIG", stLevel);
        Assert.DoesNotContain("F_TRIG", stLevel);
        Assert.DoesNotContain("R_TRIG", stNoEdge);
        Assert.DoesNotContain("F_TRIG", stNoEdge);

        // Also check IL & FBD edge modes.
        var ilFalling = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, fallingOpts).ToInstructionList();
        Assert.Contains("F_TRIG", ilFalling);

        var fbdFalling = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, fallingOpts).ToFbdPlcOpenXml();
        Assert.Contains("typeName=\"F_TRIG\"", fbdFalling);

        var ldFalling = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, fallingOpts).ToCodesysXml();
        Assert.Contains("edge=\"falling\"", ldFalling);

        var ldLevel = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events, levelOpts).ToCodesysXml();
        Assert.DoesNotContain("edge=\"rising\"", ldLevel);
        Assert.DoesNotContain("edge=\"falling\"", ldLevel);

        // EventQueue on vs off
        var qOn = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { EnableEventQueue = true, EventQueueCapacity = 8 }).ToStructuredText();
        var qOff = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { EnableEventQueue = false }).ToStructuredText();

        Assert.Contains("ARRAY[0..7] OF INT", qOn);
        Assert.Contains("ev_queue", qOn);
        Assert.DoesNotContain("ev_queue", qOff);

        // EventQueueCapacity validation
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlcGenerationOptions { EventQueueCapacity = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlcGenerationOptions { EventQueueCapacity = -5 });

        // AntiAvalanche on vs off
        var aaOn = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { EnableAntiAvalanche = true }).ToStructuredText();
        var aaOff = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { EnableAntiAvalanche = false }).ToStructuredText();

        Assert.Contains("IF NOT transition_fired THEN", aaOn);
        Assert.DoesNotContain("IF NOT transition_fired THEN", aaOff);

        // Layered vs Compact architecture
        var compactPlc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { UseLayeredArchitecture = false, IncludeComments = false });
        var compactSt = compactPlc.ToStructuredText();
        Assert.DoesNotContain("(*", compactSt);
        Assert.NotNull(XDocument.Parse(compactPlc.ToPlcOpenXml()));
        Assert.NotNull(XDocument.Parse(compactPlc.ToCodesysXml()));
        Assert.NotNull(XDocument.Parse(compactPlc.ToSfcPlcOpenXml()));
        Assert.NotNull(XDocument.Parse(compactPlc.ToFbdPlcOpenXml()));
        Assert.NotEmpty(compactPlc.ToInstructionList());

        // ControllableEventPriority explicit ordering
        var prioA2First = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { ControllableEventPriority = ["a2", "a1"] }).ToStructuredText();
        var prioA1First = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events,
            new PlcGenerationOptions { ControllableEventPriority = ["a1", "a2"] }).ToStructuredText();

        var idxA2InA2First = prioA2First.IndexOf("IF (NOT d_a2)", StringComparison.Ordinal);
        var idxA1InA2First = prioA2First.IndexOf("ELSIF (NOT d_a1)", StringComparison.Ordinal);
        Assert.True(idxA2InA2First >= 0 && idxA1InA2First > idxA2InA2First,
            "Expected a2 to precede a1 when ControllableEventPriority = [a2, a1].");

        var idxA1InA1First = prioA1First.IndexOf("IF (NOT d_a1)", StringComparison.Ordinal);
        var idxA2InA1First = prioA1First.IndexOf("ELSIF (NOT d_a2)", StringComparison.Ordinal);
        Assert.True(idxA1InA1First >= 0 && idxA2InA1First > idxA1InA1First,
            "Expected a1 to precede a2 when ControllableEventPriority = [a1, a2].");
    }
}
