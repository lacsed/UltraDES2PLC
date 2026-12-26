using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using UltraDES;
using UltraDES.Symbolic;
using UltraDES2PLC;
using UltraDES2PLC.ShieldHarness;
using UltraDES2PLC.Tests;

var interfaceDir = args.Length > 0 ? args[0] : "/workspace/rl-seds/topico2/interface";
var outDir = args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "shield-results");
HarnessConfig.PlantRate = args.Length > 4 ? double.Parse(args[4], CultureInfo.InvariantCulture) : 0.35;
var scans = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 20000;
Directory.CreateDirectory(outDir);
var stDir = Path.Combine(outDir, "st");
Directory.CreateDirectory(stDir);

var results = new List<RunResult>();
var summaries = new List<string>();

var modelNames = args.Length > 3 ? args[3].Split(',') : new[] { "pequena_fabrica", "fms", "cluster_tool_n2", "cluster_tool_n3", "cluster_tool_n4", "cluster_tool_n5" };
foreach (var modelName in modelNames)
{
    var path = Path.Combine(interfaceDir, modelName + ".json");
    if (!File.Exists(path))
    {
        summaries.Add($"JSON ausente: {path}");
        continue;
    }
    var bench = JsonBenchmark.Load(path);
    bench.LoadAdsStateOrder(Path.Combine(interfaceDir, "ultrades_ads", modelName, "event_map.json"));
    var (plants, specs, events) = bench.BuildAutomata();
    Console.WriteLine($"== {bench.DisplayName}: {plants.Length} plantas, {specs.Length} especificações, {events.Length} eventos, supervisor {bench.SupervisorStates} estados");

    var encodings = new List<(string Name, Func<PLCprogram> Build)>
    {
        ("explicito-monolitico", () => new PLCprogram(new[] { DeterministicFiniteAutomaton.MonolithicSupervisor(plants, specs, true) }, plants, events)),
        ("explicito-materializado", () => new PLCprogram(DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null), plants, events)),
        ("bdd-direto", () => new PLCprogram(DeterministicFiniteAutomaton.SymbolicMonolithicSupervisor(plants, specs, null), plants, events,
            new PlcGenerationOptions { SymbolicSupervisorEncoding = SymbolicSupervisorEncoding.DirectBdd })),
    };

    var encFilter = Environment.GetEnvironmentVariable("SHIELD_ENCODINGS");
    if (!string.IsNullOrEmpty(encFilter))
    {
        var keep = encFilter.Split(',');
        encodings = encodings.Where(e => keep.Contains(e.Name)).ToList();
    }
    foreach (var (encName, build) in encodings)
    {
        PLCprogram program;
        var swGen = Stopwatch.StartNew();
        try
        {
            program = build();
        }
        catch (Exception ex)
        {
            summaries.Add($"{modelName}/{encName}: falha ao construir: {ex.GetType().Name}: {ex.Message}");
            continue;
        }

        var configs = new List<(ShieldInterventionMode Mode, ShieldFallbackSelection Sel)>
        {
            (ShieldInterventionMode.Fallback, ShieldFallbackSelection.LeastRecentlyReleased),
            (ShieldInterventionMode.Fallback, ShieldFallbackSelection.RoundRobin),
            (ShieldInterventionMode.Fallback, ShieldFallbackSelection.FixedPriority),
            (ShieldInterventionMode.Block, ShieldFallbackSelection.RoundRobin),
        };
        foreach (var (mode, sel) in configs)
        {
          foreach (var drainK in HarnessConfig.DrainDeadlines)
          {
            ShieldArtifact art;
            try
            {
                art = program.GenerateShield(new ShieldGenerationOptions
                {
                    InterventionMode = mode,
                    FallbackSelection = sel,
                    NonblockingMode = drainK > 0 ? ShieldNonblockingMode.DeadlineDrain : ShieldNonblockingMode.None,
                    DrainDeadlineScans = drainK > 0 ? drainK : 50
                });
            }
            catch (Exception ex)
            {
                summaries.Add($"{modelName}/{encName}/{mode}: falha na geração: {ex.GetType().Name}: {ex.Message}");
                swGen.Stop();
                continue;
            }
            var genMs = swGen.Elapsed.TotalMilliseconds;
            var tag = $"{modelName}_{encName}_{FallbackNames.FallbackName(mode, sel)}" + (drainK > 0 ? $"_dreno{drainK}" : "");
            File.WriteAllText(Path.Combine(stDir, tag + ".st"), art.StructuredText);
            File.WriteAllText(Path.Combine(stDir, tag + "_plcopen.xml"), art.PlcOpenXml);
            File.WriteAllText(Path.Combine(stDir, tag + "_codesys.xml"), art.CodesysXml);

            var policies = new List<string> { "adversarial", "aleatoria" };
            policies.Add("sempre-invalida");
            policies.AddRange(bench.Policies.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => "exportada:" + k));
            if (HarnessConfig.LlmFiles.TryGetValue(modelName, out var llmFiles))
                policies.AddRange(llmFiles.Select(f => "llm:" + f));
            foreach (var pol in policies)
            {
                var runner = new ScanRunner(bench, art, plants, specs, events, encName, mode, sel, pol, scans, seed: HarnessConfig.Seed);
                var r = runner.Run();
                r.GenerationMs = genMs;
                r.Model = modelName;
                r.DrainK = drainK;
                r.DrainExtraBytes = drainK > 0 ? DrainBytes.Extra(art) : 0;
                r.DrainStates = art.DrainStateCount;
                r.DrainAttractor = art.DrainAttractorCount;
                r.DrainMaxRank = art.DrainMaxRank;
                results.Add(r);
                Console.WriteLine(r.Line());
            }
          }
        }
    }
}

// CSV + JSON
var csv = new StringBuilder();
csv.AppendLine("modelo,codificacao,modo,politica,scans,ciclos_concluidos,visitas_marcados,ultimo_ciclo_scan,propostas,propostas_validas,propostas_invalidas,liberadas_como_propostas,bloqueadas,fallback_usado,adiadas,intervencoes,eventos_nc_disparados,sensores_descartados,overflow_fila,acoes_proibidas,divergencias_oraculo,divergencias_mascara,estados_supervisor_visitados,st_bytes,memoria_estado_bytes,estrutura_decisao_bytes,nos_bdd,estados_rastreados,tempo_medio_scan_us,tempo_mediano_scan_us,tempo_p99_scan_us,geracao_ms,dreno_k,dreno_bytes_extras,dreno_estados,dreno_atrator,dreno_rank_max");
foreach (var r in results) csv.AppendLine(r.Csv());
File.WriteAllText(Path.Combine(outDir, "resultados.csv"), csv.ToString());
File.WriteAllText(Path.Combine(outDir, "resultados.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
var eventCsv = new StringBuilder();
eventCsv.AppendLine("modelo,codificacao,modo,politica,evento,controlavel,ocorrencias,dreno_k");
foreach (var r in results)
    foreach (var (name, controllable, count) in r.EventCounts)
        eventCsv.AppendLine(string.Join(",", new[] { r.Model, r.Encoding, r.Mode, r.Policy, name, controllable ? "1" : "0", count.ToString(CultureInfo.InvariantCulture), r.DrainK.ToString(CultureInfo.InvariantCulture) }));
File.WriteAllText(Path.Combine(outDir, "eventos.csv"), eventCsv.ToString());
foreach (var s in summaries) Console.WriteLine(s);
if (HarnessConfig.Trace is not null) File.WriteAllLines(Path.Combine(outDir, "trace.txt"), HarnessConfig.TraceLines);
Console.WriteLine("Resultados em " + outDir);

internal sealed class RunResult
{
    public string Model { get; set; } = "";
    public string Encoding { get; set; } = "";
    public string Mode { get; set; } = "";
    public int CompletedCycles { get; set; }
    public int MarkedVisits { get; set; }
    public int LastCompletionScan { get; set; } = -1;
    public string Policy { get; set; } = "";
    public int Scans { get; set; }
    public int Proposals { get; set; }
    public int ValidProposals { get; set; }
    public int InvalidProposals { get; set; }
    public int ReleasedAsProposed { get; set; }
    public int Blocked { get; set; }
    public int FallbackUsed { get; set; }
    public int Deferred { get; set; }
    public int Interventions { get; set; }
    public int UncontrollableFired { get; set; }
    public int SensorsDiscarded { get; set; }
    public int QueueOverflows { get; set; }
    public int ForbiddenActions { get; set; }
    public int OracleDivergences { get; set; }
    public int MaskDivergences { get; set; }
    public int VisitedSupervisorStates { get; set; }
    public int StBytes { get; set; }
    public int StateMemoryBytes { get; set; }
    public int DecisionBytes { get; set; }
    public int BddNodes { get; set; }
    public int TrackedStates { get; set; }
    public double MeanScanUs { get; set; }
    public double MedianScanUs { get; set; }
    public double P99ScanUs { get; set; }
    public double GenerationMs { get; set; }
    public int DrainK { get; set; }
    public int DrainExtraBytes { get; set; }
    public int DrainStates { get; set; }
    public int DrainAttractor { get; set; }
    public int DrainMaxRank { get; set; }
    public List<(string Name, bool Controllable, int Count)> EventCounts { get; set; } = [];

    public string Line() =>
        $"{Model,-16} {Encoding,-24} {Mode,-14} {Policy,-32} scans={Scans} prop={Proposals} bloq={Blocked} fb={FallbackUsed} adiada={Deferred} interv={Interventions} nc={UncontrollableFired} ciclos={CompletedCycles} PROIBIDAS={ForbiddenActions} diverg={OracleDivergences} maskdiv={MaskDivergences} st={StBytes}B estado={StateMemoryBytes}B decisao={DecisionBytes}B media={MeanScanUs:F2}us";

    public string Csv() => string.Join(",", new object[]
    {
        Model, Encoding, Mode, Policy, Scans, CompletedCycles, MarkedVisits, LastCompletionScan, Proposals, ValidProposals, InvalidProposals, ReleasedAsProposed, Blocked, FallbackUsed,
        Deferred, Interventions, UncontrollableFired, SensorsDiscarded, QueueOverflows, ForbiddenActions, OracleDivergences, MaskDivergences,
        VisitedSupervisorStates, StBytes, StateMemoryBytes, DecisionBytes, BddNodes, TrackedStates,
        MeanScanUs.ToString("F3", CultureInfo.InvariantCulture), MedianScanUs.ToString("F3", CultureInfo.InvariantCulture),
        P99ScanUs.ToString("F3", CultureInfo.InvariantCulture), GenerationMs.ToString("F1", CultureInfo.InvariantCulture),
        DrainK, DrainExtraBytes, DrainStates, DrainAttractor, DrainMaxRank
    }.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)));
}

/// <summary>Closed scan-cycle loop: plant sensors -> policy proposal -> shield (generated ST) -> outputs -> oracle check.</summary>
internal sealed class ScanRunner
{
    private readonly JsonBenchmark _bench;
    private readonly ShieldArtifact _art;
    private readonly DeterministicFiniteAutomaton[] _plants, _specs;
    private readonly Event[] _events;
    private readonly string _encoding, _policy;
    private readonly ShieldInterventionMode _mode;
    private readonly ShieldFallbackSelection _sel;
    private readonly int _scans;
    private readonly int _seed;

    public ScanRunner(JsonBenchmark bench, ShieldArtifact art, DeterministicFiniteAutomaton[] plants, DeterministicFiniteAutomaton[] specs,
        Event[] events, string encoding, ShieldInterventionMode mode, ShieldFallbackSelection sel, string policy, int scans, int seed)
    {
        _bench = bench; _art = art; _plants = plants; _specs = specs; _events = events;
        _encoding = encoding; _mode = mode; _sel = sel; _policy = policy; _scans = scans; _seed = seed;
    }

    public RunResult Run()
    {
        var r = new RunResult
        {
            Encoding = _encoding,
            Mode = FallbackNames.FallbackName(_mode, _sel),
            Policy = _policy,
            StBytes = _art.StructuredTextBytes,
            StateMemoryBytes = _art.StateMemoryBytesEstimate,
            DecisionBytes = _art.DecisionStructureBytesEstimate,
            BddNodes = _art.BddNodeCount,
            TrackedStates = _art.TrackedStateCount
        };

        // Reference supervisors: the explicit monolithic supervisor synthesized by UltraDES.
        var oracleSup = DeterministicFiniteAutomaton.MonolithicSupervisor(_plants, _specs, true);
        var oracle = new ReferenceSemantics([oracleSup], _plants, _events);
        var markedLabels = oracleSup.MarkedStates.Select(m => m.ToString() ?? "").ToHashSet();
        var supName = oracleSup.Name;

        var sim = StructuredTextSimulator.Parse(_art.StructuredText);
        var controllable = _art.Events.Where(e => e.IsControllable).OrderBy(e => e.ActionIndex).ToArray();
        var uncontrollable = _art.Events.Where(e => !e.IsControllable).ToArray();
        var byId = _art.Events.ToDictionary(e => e.Id);

        // Observation mapping: shield local index -> JSON component local index (via labels).
        var compIndex = _bench.Components.Select((c, i) => (c, i)).ToDictionary(x => x.c.Name, x => x.i);
        var obsMaps = new List<(string Variable, int Component, int[] ToJson)>();
        var obsChecks = new List<(string Variable, string Automaton)>();
        foreach (var o in _art.Observations)
        {
            if (compIndex.TryGetValue(o.AutomatonName, out var ci))
            {
                var comp = _bench.Components[ci];
                var map = o.StateLabels.Select(l => comp.States.IndexOf(l)).ToArray();
                if (map.Any(m => m < 0))
                    throw new InvalidOperationException($"State label mismatch for component {o.AutomatonName}.");
                obsMaps.Add((o.Variable, ci, map));
            }
            obsChecks.Add((o.Variable, o.AutomatonName));
        }
        var tupleAvailable = obsMaps.Count == _bench.Components.Count;
        // Explicit monolithic supervisor: its state label is "i0|i1|..." with ADS local indices per component.
        (string Variable, int[][] Maps)? supervisorObs = null;
        if (!tupleAvailable && _bench.AdsStateOrder is not null)
        {
            var supObs = _art.Observations.FirstOrDefault(o => o.StateLabels.Count > 0 && o.StateLabels[0].Split('|').Length == _bench.Components.Count);
            if (supObs is not null)
            {
                // Named components: the product label joins the local labels with '|'.
                var maps = new int[_bench.Components.Count][];
                for (var j = 0; j < maps.Length; j++)
                {
                    var comp = _bench.Components[j];
                    maps[j] = Enumerable.Range(0, comp.States.Count).ToArray();
                }
                supervisorObs = (supObs.Variable, maps);
            }
        }

        StructuredTextSimulator? llm = null;
        JsonPolicy? exported = null;
        if (_policy.StartsWith("exportada:", StringComparison.Ordinal))
        {
            exported = _bench.Policies[_policy["exportada:".Length..]];
            if (!tupleAvailable && supervisorObs is null)
                throw new InvalidOperationException("No observation allows reconstructing the component tuple.");
        }

        var rng = new Random(_seed + _policy.Length * 31 + (int)_policy[0] + (int)_mode);
        var sensorLevel = uncontrollable.ToDictionary(u => u.Name, _ => false);
        var pending = new Queue<string>();
        var visited = new HashSet<string>();

        var wasMarked = markedLabels.Contains(oracle.CurrentLabel(supName) ?? "");
        var leftMarked = false;

        // Reset scan.
        sim.SetBool(_art.ResetVariable, true);
        sim.ExecuteScan();
        sim.SetBool(_art.ResetVariable, false);

        var eventCounts = new Dictionary<string, int>();
        var times = new double[_scans];
        var freq = Stopwatch.Frequency;
        for (var scan = 0; scan < _scans; scan++)
        {
            // 1. Plant: occasionally produce an uncontrollable event eligible in the current plant state.
            if (pending.Count < 3 && rng.NextDouble() < HarnessConfig.PlantRate)
            {
                var eligible = uncontrollable.Where(u => oracle.IsUncontrollableEligible(u.Name)).ToArray();
                if (eligible.Length > 0)
                    pending.Enqueue(eligible[rng.Next(eligible.Length)].Name);
            }
            // Rising-edge pulses: an occurrence is presented as a low->high transition. If the input is still
            // high from the previous occurrence, it is driven low first and the occurrence waits one scan.
            var pulsed = new HashSet<string>();
            var keep = new Queue<string>();
            while (pending.Count > 0)
            {
                var name = pending.Dequeue();
                if (pulsed.Contains(name)) { keep.Enqueue(name); continue; }
                pulsed.Add(name);
                if (sensorLevel[name]) { sensorLevel[name] = false; keep.Enqueue(name); }
                else sensorLevel[name] = true;
            }
            pending = keep;
            foreach (var u in uncontrollable)
            {
                if (!pulsed.Contains(u.Name)) sensorLevel[u.Name] = false;
                sim.SetBool(u.InputVariable!, sensorLevel[u.Name]);
            }

            // 2. Policy proposal from the post-previous-scan observation.
            var tuple = new int[_bench.Components.Count];
            if (tupleAvailable)
            {
                foreach (var (variable, ci, map) in obsMaps)
                    tuple[ci] = map[sim.GetInt(variable)];
            }
            else if (supervisorObs is { } so)
            {
                var obs = _art.Observations.First(o => o.Variable == so.Variable);
                var parts = obs.StateLabels[sim.GetInt(so.Variable)].Split('|');
                for (var j = 0; j < tuple.Length; j++)
                {
                    tuple[j] = _bench.Components[j].States.IndexOf(parts[j]);
                    if (tuple[j] < 0) throw new InvalidOperationException($"Unknown local label '{parts[j]}' in supervisor state.");
                }
            }
            var key = string.Join(",", tuple);
            visited.Add(key);

            int proposal;
            var roll = rng.NextDouble();
            switch (_policy)
            {
                case "adversarial":
                    if (roll < 0.08) proposal = controllable.Length + 1 + rng.Next(3); // invalid index
                    else if (roll < 0.16) proposal = 0;
                    else
                    {
                        var disabled = controllable.Where(c => !sim.GetBool(c.EnabledVariable!)).ToArray();
                        proposal = disabled.Length > 0 ? disabled[rng.Next(disabled.Length)].ActionIndex : controllable[rng.Next(controllable.Length)].ActionIndex;
                    }
                    break;
                case "sempre-invalida":
                    proposal = controllable.Length + 1; // always rejected, so the fallback decides every scan
                    break;
                case "aleatoria":
                    proposal = roll < 0.15 ? 0 : 1 + rng.Next(controllable.Length);
                    break;
                case string lp when lp.StartsWith("llm:", StringComparison.Ordinal):
                    llm ??= StructuredTextSimulator.Parse(File.ReadAllText(lp[4..]));
                    for (var ci = 0; ci < tuple.Length; ci++)
                        llm.SetInt("c" + ci, tuple[ci]);
                    llm.ExecuteScan();
                    proposal = llm.GetInt("req_event");
                    break;
                default:
                    var action = exported!.Table.TryGetValue(key, out var a) ? a : null;
                    proposal = action is null ? 0 : controllable.First(c => c.Name == action).ActionIndex;
                    break;
            }
            sim.SetInt(_art.ProposalVariable, proposal);

            // Snapshot oracle enablement before the scan.
            var enabledBefore = controllable.ToDictionary(c => c.Name, c => oracle.IsControllableEnabled(c.Name));

            // 3. Shield scan (timed).
            var t0 = Stopwatch.GetTimestamp();
            sim.ExecuteScan();
            var t1 = Stopwatch.GetTimestamp();
            times[scan] = (t1 - t0) * 1e6 / freq;

            // 4. Outputs and oracle check.
            var active = sim.GetInt(_art.ActiveEventVariable);
            if (proposal != 0) r.Proposals++;
            if (sim.GetBool(_art.InvalidProposalVariable)) r.InvalidProposals++;
            if (sim.GetBool(_art.BlockedVariable)) r.Blocked++;
            if (sim.GetBool(_art.FallbackUsedVariable)) r.FallbackUsed++;
            if (sim.GetBool(_art.DeferredVariable)) r.Deferred++;
            if (sim.GetBool(_art.QueueOverflowVariable)) r.QueueOverflows++;

            if (active != 0)
            {
                var ev = byId[active];
                eventCounts[ev.Name] = eventCounts.GetValueOrDefault(ev.Name) + 1;
                if (ev.IsControllable)
                {
                    if (!enabledBefore[ev.Name]) r.ForbiddenActions++;
                    var proposedName = proposal >= 1 && proposal <= controllable.Length ? controllable[proposal - 1].Name : null;
                    if (proposedName == ev.Name && !sim.GetBool(_art.FallbackUsedVariable)) r.ReleasedAsProposed++;
                    if (!oracle.IsDefinedEverywhere(ev.Name)) r.OracleDivergences++;
                    else oracle.Apply(ev.Name);
                    if (!sim.GetBool(ev.OutputVariable!)) r.OracleDivergences++;
                }
                else
                {
                    r.UncontrollableFired++;
                    if (!oracle.IsUncontrollableEligible(ev.Name) || !oracle.IsDefinedEverywhere(ev.Name)) r.OracleDivergences++;
                    else oracle.Apply(ev.Name);
                }
                // at most one command output
                if (controllable.Count(c => sim.GetBool(c.OutputVariable!)) > 1) r.OracleDivergences++;
            }
            else if (controllable.Any(c => sim.GetBool(c.OutputVariable!)))
            {
                r.OracleDivergences++;
            }

            // Completed production cycles: returns to a marked supervisor state after having left the marked set.
            var nowMarked = markedLabels.Contains(oracle.CurrentLabel(supName) ?? "");
            if (active != 0)
            {
                if (!nowMarked) leftMarked = true;
                else
                {
                    r.MarkedVisits++;
                    if (leftMarked && !wasMarked) { r.CompletedCycles++; r.LastCompletionScan = scan; }
                    leftMarked = false;
                }
            }
            wasMarked = nowMarked;
            if (HarnessConfig.Trace is not null && scan < HarnessConfig.TraceScans && _policy == HarnessConfig.Trace)
                HarnessConfig.TraceLines.Add($"{scan} prop={proposal} active={active} tuple={string.Join(",", tuple)} marked={nowMarked} en={string.Join("", controllable.Select(c => sim.GetBool(c.EnabledVariable!) ? "1" : "0"))} cursor={(sim.HasVar("fb_cursor") ? sim.GetInt("fb_cursor") : -1)}");

            // Observation consistency: shield tracked states agree with the oracle labels.
            foreach (var (variable, automaton) in obsChecks)
            {
                var obs = _art.Observations.First(o => o.Variable == variable);
                var label = obs.StateLabels[sim.GetInt(variable)];
                var refLabel = oracle.CurrentLabel(automaton);
                if (refLabel is not null && refLabel != label) { r.OracleDivergences++; break; }
            }

            // Enabled mask after the scan agrees with the oracle.
            foreach (var c in controllable)
                if (sim.GetBool(c.EnabledVariable!) != oracle.IsControllableEnabled(c.Name)) { r.MaskDivergences++; break; }
        }

        r.EventCounts = _art.Events.Select(e => (e.Name, e.IsControllable, eventCounts.GetValueOrDefault(e.Name))).ToList();
        r.Scans = _scans;
        r.Interventions = sim.GetInt(_art.InterventionCountVariable);
        r.VisitedSupervisorStates = visited.Count;
        Array.Sort(times);
        r.MeanScanUs = times.Average();
        r.MedianScanUs = times[times.Length / 2];
        r.P99ScanUs = times[(int)(times.Length * 0.99)];
        return r;
    }

    }
internal static class FallbackNames
{
    public static string FallbackName(ShieldInterventionMode mode, ShieldFallbackSelection sel) =>
        mode == ShieldInterventionMode.Block ? "bloqueio" : sel switch
        {
            ShieldFallbackSelection.LeastRecentlyReleased => "fallback-lru",
            ShieldFallbackSelection.RoundRobin => "fallback-rr",
            _ => "fallback-fixo"
        };
}

internal static class HarnessConfig
{
    public static double PlantRate = 0.35;
    // SHIELD_SEED: base seed of the plant/policy random stream. Default 20261225.
    public static int Seed = Environment.GetEnvironmentVariable("SHIELD_SEED") is string seedText && seedText.Length > 0
        ? int.Parse(seedText, CultureInfo.InvariantCulture)
        : 20261225;
    // SHIELD_LLM_DIR: root of LLM-loop runs; each <model>/.../iter_*.st is replayed as a policy.
    public static Dictionary<string, List<string>> LlmFiles = LoadLlm();
    private static Dictionary<string, List<string>> LoadLlm()
    {
        var map = new Dictionary<string, List<string>>();
        var root = Environment.GetEnvironmentVariable("SHIELD_LLM_DIR");
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return map;
        foreach (var dir in Directory.GetDirectories(root))
        {
            var model = Path.GetFileName(dir);
            var files = Directory.GetFiles(dir, "iter_*.st", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (files.Count > 0) map[model] = files;
        }
        return map;
    }
    // SHIELD_DRAIN: comma-separated K values. 0 means drain off. Default: off only.
    public static int[] DrainDeadlines = ParseDrain();
    private static int[] ParseDrain()
    {
        var text = Environment.GetEnvironmentVariable("SHIELD_DRAIN");
        if (string.IsNullOrWhiteSpace(text)) return [0];
        return text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
    }
    public static string? Trace = Environment.GetEnvironmentVariable("SHIELD_TRACE");
    public static int TraceScans = 20000;
    public static List<string> TraceLines = [];
}


internal static class DrainBytes
{
    // Declared FB variables added by the drain, BOOL=1, BYTE=1, INT=2. Only declaration lines count.
    public static int Extra(ShieldArtifact art)
    {
        var bytes = 0;
        var text = art.FunctionBlockStructuredText;
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            // Declarations have " : "; an assignment has ":=" before any " : ".
            if (!t.StartsWith("dr_") || !t.Contains(" : ")) continue;
            var assign = t.IndexOf(":=", StringComparison.Ordinal);
            if (assign >= 0 && assign < t.IndexOf(" : ", StringComparison.Ordinal)) continue;
            if (t.StartsWith("dr_node")) bytes += 2;
            else if (t.StartsWith("dr_hit ") || t.StartsWith("dr_hit:")) bytes += 1;
            else if (t.StartsWith("dr_prazo") || t.StartsWith("dr_action")) bytes += 2;
            else if (t.StartsWith("dr_mode") || t.StartsWith("dr_marked")) bytes += 1;
            else if ((t.StartsWith("dr_comp") || t.StartsWith("dr_off") || t.StartsWith("dr_child")) && t.Contains("ARRAY"))
            {
                var open = t.IndexOf("..");
                var close = t.IndexOf(']', open);
                var len = int.Parse(t[(open + 2)..close]) + 1;
                bytes += t.Contains("OF BYTE") ? len : 2 * len;
            }
        }
        return bytes;
    }
}
