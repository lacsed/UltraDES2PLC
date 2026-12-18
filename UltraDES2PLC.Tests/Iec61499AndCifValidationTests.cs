using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace UltraDES2PLC.Tests;

public class Iec61499AndCifValidationTests
{
    private static readonly HashSet<string> CifReservedKeywords = new(StringComparer.Ordinal)
    {
        "alg", "alphabet", "and", "any", "automaton", "bool", "const", "cont", "controllable",
        "def", "der", "disables", "disc", "dist", "div", "do", "edge", "elif", "else", "end",
        "enum", "equation", "event", "false", "file", "fmt", "for", "func", "goto", "group",
        "if", "import", "in", "initial", "input", "int", "invariant", "list", "location",
        "marked", "mod", "monitor", "namespace", "needs", "not", "now", "or", "plant", "post",
        "pre", "print", "printfile", "real", "requirement", "return", "self", "set", "string",
        "sub", "supervisor", "svgcopy", "svgfile", "svgin", "svgmove", "svgout", "switch",
        "tau", "time", "to", "true", "tuple", "type", "uncontrollable", "urgent", "void",
        "when", "while", "dict", "case", "default"
    };

    [Theory]
    [InlineData("SmallFactoryMonolithic")]
    [InlineData("SmallFactoryModular")]
    [InlineData("MultiSupervisorModular")]
    [InlineData("SdimConveyor")]
    [InlineData("KeywordAndSink")]
    public void Iec61499_XmlStructuralValidation_AllFbtsAndSystemConnectionsAreValid(string modelName)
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
            PouName = "DES_61499"
        };

        var pkg = plc.ToIec61499();

        // Expect 1 FB per supervisor + 1 FB per plant + 1 EventArbiter
        Assert.Equal(fixture.Supervisors.Length + fixture.Plants.Length + 1, pkg.FunctionBlocks.Count);
        Assert.Contains("EventArbiter", pkg.FunctionBlocks.Keys);

        // Parse & validate every .fbt and index its ports
        var fbInterfaces = new Dictionary<string, (HashSet<string> EvIn, HashSet<string> EvOut, HashSet<string> DataIn, HashSet<string> DataOut)>(StringComparer.Ordinal);

        foreach (var (fbName, fbXml) in pkg.FunctionBlocks)
        {
            var doc = XDocument.Parse(fbXml);
            var root = doc.Root;
            Assert.NotNull(root);
            Assert.Equal("FBType", root!.Name.LocalName);
            Assert.Equal(fbName, (string?)root.Attribute("Name"));
            Assert.Equal("61499-2", (string?)root.Element("Identification")?.Attribute("Standard"));

            var iface = root.Element("InterfaceList");
            Assert.NotNull(iface);

            var evInEl = iface!.Element("EventInputs")!;
            var evOutEl = iface.Element("EventOutputs")!;
            var inVarsEl = iface.Element("InputVars")!;
            var outVarsEl = iface.Element("OutputVars")!;
            Assert.NotNull(evInEl);
            Assert.NotNull(evOutEl);
            Assert.NotNull(inVarsEl);
            Assert.NotNull(outVarsEl);

            var evIn = evInEl.Elements("Event").Select(e => (string)e.Attribute("Name")!).ToHashSet(StringComparer.Ordinal);
            var evOut = evOutEl.Elements("Event").Select(e => (string)e.Attribute("Name")!).ToHashSet(StringComparer.Ordinal);
            var dataIn = inVarsEl.Elements("VarDeclaration").Select(e => (string)e.Attribute("Name")!).ToHashSet(StringComparer.Ordinal);
            var dataOut = outVarsEl.Elements("VarDeclaration").Select(e => (string)e.Attribute("Name")!).ToHashSet(StringComparer.Ordinal);

            // Validate every <With Var="..."> points to an existing variable in the matching direction
            foreach (var w in evInEl.Descendants("With"))
                Assert.Contains((string)w.Attribute("Var")!, dataIn);
            foreach (var w in evOutEl.Descendants("With"))
                Assert.Contains((string)w.Attribute("Var")!, dataOut);

            fbInterfaces[fbName] = (evIn, evOut, dataIn, dataOut);

            // Validate <BasicFB>, <ECC>, <ECState>, <ECTransition>, <Algorithm><ST>
            var basicFb = root.Element("BasicFB");
            Assert.NotNull(basicFb);

            var ecc = basicFb!.Element("ECC");
            Assert.NotNull(ecc);

            var ecStates = ecc!.Elements("ECState").ToList();
            Assert.NotEmpty(ecStates);
            var ecStateNames = ecStates.Select(s => (string)s.Attribute("Name")!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("START", ecStateNames);

            var algorithms = basicFb.Elements("Algorithm").ToList();
            Assert.NotEmpty(algorithms);
            var algNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var alg in algorithms)
            {
                var algName = (string?)alg.Attribute("Name");
                Assert.False(string.IsNullOrWhiteSpace(algName));
                Assert.True(algNames.Add(algName!));

                var st = alg.Element("ST");
                Assert.NotNull(st);
                Assert.False(string.IsNullOrWhiteSpace((string?)st!.Attribute("Text")));
            }

            // Validate every ECAction references an existing Algorithm and Output event
            foreach (var action in ecc.Descendants("ECAction"))
            {
                var algRef = (string?)action.Attribute("Algorithm");
                if (!string.IsNullOrEmpty(algRef))
                    Assert.Contains(algRef, algNames);

                var outRef = (string?)action.Attribute("Output");
                if (!string.IsNullOrEmpty(outRef))
                    Assert.Contains(outRef, evOut);
            }

            // Validate every ECTransition references existing ECState names
            var transitions = ecc.Elements("ECTransition").ToList();
            Assert.NotEmpty(transitions);
            foreach (var tr in transitions)
            {
                var src = (string?)tr.Attribute("Source");
                var dst = (string?)tr.Attribute("Destination");
                var cond = (string?)tr.Attribute("Condition");
                Assert.Contains(src!, ecStateNames);
                Assert.Contains(dst!, ecStateNames);
                Assert.False(string.IsNullOrWhiteSpace(cond));
            }
        }

        // Parse & validate <System><Application><FBNetwork>
        var sysDoc = XDocument.Parse(pkg.SystemXml);
        var sysRoot = sysDoc.Root;
        Assert.NotNull(sysRoot);
        Assert.Equal("System", sysRoot!.Name.LocalName);
        Assert.Equal(pkg.SystemName, (string?)sysRoot.Attribute("Name"));

        var app = sysRoot.Element("Application");
        Assert.NotNull(app);
        var fbNet = app!.Element("FBNetwork");
        Assert.NotNull(fbNet);

        var fbInstances = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fb in fbNet!.Elements("FB"))
        {
            var instName = (string)fb.Attribute("Name")!;
            var fbType = (string)fb.Attribute("Type")!;
            Assert.True(fbInstances.TryAdd(instName, fbType), $"Duplicate FB instance '{instName}'.");
            Assert.True(fbInterfaces.ContainsKey(fbType), $"FB instance '{instName}' references unknown FBType '{fbType}'.");
        }
        Assert.Equal(pkg.FunctionBlocks.Count, fbInstances.Count);

        var eventConns = fbNet.Element("EventConnections");
        var dataConns = fbNet.Element("DataConnections");
        Assert.NotNull(eventConns);
        Assert.NotNull(dataConns);
        Assert.NotEmpty(eventConns!.Elements("Connection"));
        Assert.NotEmpty(dataConns!.Elements("Connection"));

        // Every EventConnection must point to existing FB instances and valid EventOutputs -> EventInputs
        foreach (var conn in eventConns.Elements("Connection"))
        {
            var (srcFb, srcPort) = SplitEndpoint((string)conn.Attribute("Source")!);
            var (dstFb, dstPort) = SplitEndpoint((string)conn.Attribute("Destination")!);

            Assert.True(fbInstances.TryGetValue(srcFb, out var srcType), $"EventConnection source FB '{srcFb}' does not exist.");
            Assert.True(fbInstances.TryGetValue(dstFb, out var dstType), $"EventConnection destination FB '{dstFb}' does not exist.");
            Assert.Contains(srcPort, fbInterfaces[srcType!].EvOut);
            Assert.Contains(dstPort, fbInterfaces[dstType!].EvIn);
        }

        // Every DataConnection must point to existing FB instances and valid OutputVars -> InputVars
        foreach (var conn in dataConns.Elements("Connection"))
        {
            var (srcFb, srcPort) = SplitEndpoint((string)conn.Attribute("Source")!);
            var (dstFb, dstPort) = SplitEndpoint((string)conn.Attribute("Destination")!);

            Assert.True(fbInstances.TryGetValue(srcFb, out var srcType), $"DataConnection source FB '{srcFb}' does not exist.");
            Assert.True(fbInstances.TryGetValue(dstFb, out var dstType), $"DataConnection destination FB '{dstFb}' does not exist.");
            Assert.Contains(srcPort, fbInterfaces[srcType!].DataOut);
            Assert.Contains(dstPort, fbInterfaces[dstType!].DataIn);
        }
    }

    [Theory]
    [InlineData("SmallFactoryMonolithic")]
    [InlineData("SmallFactoryModular")]
    [InlineData("MultiSupervisorModular")]
    [InlineData("SdimConveyor")]
    [InlineData("KeywordAndSink")]
    public void Cif_SyntaxValidation_DeclarationsAutomataEdgesBalancedEndsAndEscapedKeywords(string modelName)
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

        var plc = new PLCprogram(fixture.Supervisors, fixture.Plants, fixture.Events);
        var cif = plc.ToCif();
        Assert.False(string.IsNullOrWhiteSpace(cif));

        var lines = cif.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal))
            .ToList();

        var declaredEvents = new HashSet<string>(StringComparer.Ordinal);
        var plantCount = 0;
        var supCount = 0;
        var openBlocks = 0;
        var totalEdges = 0;

        string? currentAutomaton = null;
        HashSet<string>? currentLocations = null;
        List<string>? currentGotoTargets = null;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            if (line.StartsWith("controllable ", StringComparison.Ordinal) ||
                line.StartsWith("uncontrollable ", StringComparison.Ordinal))
            {
                Assert.EndsWith(";", line);
                var body = line[(line.IndexOf(' ') + 1)..^1];
                foreach (var ev in body.Split(',', StringSplitOptions.TrimEntries))
                {
                    AssertValidCifIdentifier(ev);
                    Assert.True(declaredEvents.Add(ev), $"Duplicate CIF event '{ev}'.");
                }
            }
            else if (line.StartsWith("plant automaton ", StringComparison.Ordinal) ||
                     line.StartsWith("supervisor automaton ", StringComparison.Ordinal))
            {
                Assert.Equal(0, openBlocks);
                Assert.EndsWith(":", line);
                var tokens = line[..^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(3, tokens.Length);
                AssertValidCifIdentifier(tokens[2]);

                if (tokens[0] == "plant") plantCount++;
                else supCount++;

                openBlocks++;
                currentAutomaton = tokens[2];
                currentLocations = new HashSet<string>(StringComparer.Ordinal);
                currentGotoTargets = [];
            }
            else if (line == "end")
            {
                Assert.True(openBlocks > 0, "Unmatched 'end' in CIF output.");
                openBlocks--;

                // Every goto target in this automaton must resolve to a declared location
                foreach (var target in currentGotoTargets!)
                    Assert.Contains(target, currentLocations!);

                Assert.NotEmpty(currentLocations!);
                currentAutomaton = null;
                currentLocations = null;
                currentGotoTargets = null;
            }
            else if (line.StartsWith("alphabet ", StringComparison.Ordinal))
            {
                Assert.NotNull(currentAutomaton);
                Assert.EndsWith(";", line);
                var body = line["alphabet ".Length..^1];
                foreach (var ev in body.Split(',', StringSplitOptions.TrimEntries))
                    Assert.Contains(ev, declaredEvents);
            }
            else if (line.StartsWith("location ", StringComparison.Ordinal))
            {
                Assert.NotNull(currentAutomaton);
                Assert.True(line.EndsWith(':') || line.EndsWith(';'), $"Invalid location line: {line}");
                var locName = line["location ".Length..^1].Trim();
                AssertValidCifIdentifier(locName);
                Assert.True(currentLocations!.Add(locName), $"Duplicate location '{locName}' in {currentAutomaton}.");

                // If terminated with ':', the next line must NOT be 'end' or another 'location '
                if (line.EndsWith(':'))
                {
                    Assert.True(i + 1 < lines.Count);
                    var next = lines[i + 1];
                    Assert.NotEqual("end", next);
                    Assert.False(next.StartsWith("location ", StringComparison.Ordinal),
                        $"Empty location '{locName}:' should end with ';' in CIF 3.x.");
                }
            }
            else if (line is "initial;" or "marked;")
            {
                Assert.NotNull(currentAutomaton);
            }
            else if (line.StartsWith("edge ", StringComparison.Ordinal))
            {
                Assert.NotNull(currentAutomaton);
                Assert.EndsWith(";", line);
                totalEdges++;

                var mGoto = Regex.Match(line, @"^edge\s+(\$?[A-Za-z_][A-Za-z0-9_]*)\s+goto\s+(\$?[A-Za-z_][A-Za-z0-9_]*);$");
                var mSelf = Regex.Match(line, @"^edge\s+(\$?[A-Za-z_][A-Za-z0-9_]*);$");
                Assert.True(mGoto.Success || mSelf.Success, $"Invalid CIF edge syntax: {line}");

                var evName = mGoto.Success ? mGoto.Groups[1].Value : mSelf.Groups[1].Value;
                Assert.Contains(evName, declaredEvents);

                if (mGoto.Success)
                {
                    var target = mGoto.Groups[2].Value;
                    AssertValidCifIdentifier(target);
                    currentGotoTargets!.Add(target);
                }
            }
            else
            {
                Assert.Fail($"Unexpected CIF line: '{line}'");
            }
        }

        Assert.Equal(0, openBlocks);
        Assert.Equal(fixture.Plants.Length, plantCount);
        Assert.Equal(fixture.Supervisors.Length, supCount);
        Assert.True(totalEdges > 0);
        Assert.Contains("initial;", lines);
        Assert.Contains("marked;", lines);

        if (modelName == "KeywordAndSink")
        {
            // Verify keywords were escaped with '$' and sink state uses ';'
            Assert.Contains("controllable $plant;", lines);
            Assert.Contains("plant automaton $location:", lines);
            Assert.Contains("supervisor automaton $supervisor:", lines);
            Assert.Contains("location $initial:", lines);
            Assert.Contains("location $end;", lines);
            Assert.Contains("location $marked:", lines);
        }
    }

    private static void AssertValidCifIdentifier(string id)
    {
        Assert.Matches(@"^\$?[A-Za-z_][A-Za-z0-9_]*$", id);
        if (!id.StartsWith('$'))
        {
            Assert.False(CifReservedKeywords.Contains(id),
                $"Unescaped CIF reserved keyword '{id}' used as identifier.");
        }
    }

    private static (string Fb, string Port) SplitEndpoint(string endpoint)
    {
        var parts = endpoint.Split('.');
        Assert.Equal(2, parts.Length);
        return (parts[0], parts[1]);
    }
}
