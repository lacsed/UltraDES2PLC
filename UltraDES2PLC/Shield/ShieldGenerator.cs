using System.Text;
using System.Xml.Linq;
using UltraDES2PLC.Generators;
using UltraDES2PLC.Model;

namespace UltraDES2PLC;

/// <summary>Build both ST and XML from the same declarations and statement bodies.</summary>
internal sealed class ShieldGenerator
{
    private readonly DesControlModel _model;
    private readonly ShieldGenerationOptions _options;
    private readonly ShieldEventInfo[] _events;
    private readonly string[] _observations;
    private readonly List<PlcVarDecl> _inputs = [PlcVarDecl.Bool("RESET")];
    private readonly List<PlcVarDecl> _outputs = [];
    private readonly List<PlcVarDecl> _locals = [];
    private readonly List<PlcVarDecl> _wrapperLocals;
    private readonly string _body;
    private readonly string _wrapperBody;
    private readonly IdentifierSanitizer _names;

    internal ShieldDrainAnalysis? Drain { get; }
    internal string FunctionBlockName { get; }
    internal string WrapperProgramName { get; }

    internal ShieldGenerator(PLCprogram program, ShieldGenerationOptions options)
    {
        _options = options;
        if (!Enum.IsDefined(options.ProposalEncoding)) throw new ArgumentOutOfRangeException(nameof(options.ProposalEncoding));
        if (!Enum.IsDefined(options.FallbackSelection)) throw new ArgumentOutOfRangeException(nameof(options.FallbackSelection));
        if (!Enum.IsDefined(options.InterventionMode)) throw new ArgumentOutOfRangeException(nameof(options.InterventionMode));
        if (!Enum.IsDefined(options.UncontrollableEdgeMode)) throw new ArgumentOutOfRangeException(nameof(options.UncontrollableEdgeMode));
        if (!Enum.IsDefined(options.NonblockingMode)) throw new ArgumentOutOfRangeException(nameof(options.NonblockingMode));

        // Reserve the fixed interface before allocating event aliases and automaton state names.
        var names = new IdentifierSanitizer();
        foreach (var name in new[] { "RESET", "proposal", "requested_action", "fb_cursor", "fb_pos", "fb_k", "fb_chosen", "fb_clock", "fb_best", "intervention_count", "queued_ev",
                     "fired_unc", "proposal_blocked", "proposal_deferred", "fallback_used", "invalid_proposal",
                     "multiple_proposals", "queue_overflow", "dr_prazo", "dr_mode", "dr_marked", "dr_action", "dr_node", "dr_comp", "dr_off", "dr_child", "dr_hit",
                     DirectBddCodeEmitter.VarTable, DirectBddCodeEmitter.LowTable,
                     DirectBddCodeEmitter.HighTable, DirectBddCodeEmitter.BitsArray, DirectBddCodeEmitter.NodeVar })
            names.Reserve(name);

        _names = names;
        _model = program.BuildModel(names);
        var automata = _model.Supervisors.Concat(_model.Plants).ToArray();
        var booleans = options.ProposalEncoding == ShieldProposalEncoding.Booleans;
        var actionIndex = 0;
        _events = _model.Events.Select(e => new ShieldEventInfo(e, e.IsControllable ? ++actionIndex : 0, booleans, names)).ToArray();
        _observations = automata.Select(a => names.Reserve($"obs_{a.CodeName}_state")).ToArray();
        FunctionBlockName = names.Reserve(options.FunctionBlockName, "RL_SHIELD");
        WrapperProgramName = names.Reserve(options.ResolveWrapperName(FunctionBlockName), $"{FunctionBlockName}_PRG");
        var instance = names.Reserve("shield_instance");

        var edgeMode = options.EnableEdgeDetection ? options.UncontrollableEdgeMode : EdgeTriggerMode.Level;
        var queue = options.EnableEventQueue && _model.UncontrollableEvents.Count > 0;
        if (options.NonblockingMode == ShieldNonblockingMode.DeadlineDrain)
        {
            Drain = ShieldDrainAnalysis.Compute(_model);
            if (Drain.UncoveredStates > 0 || Drain.RankViolations > 0)
                throw new InvalidOperationException(
                    $"Deadline drain requires the attractor to the marked set to cover every reachable closed-loop state and every drain event to decrease the rank. " +
                    $"States: {Drain.Nodes.Count}, outside the attractor: {Drain.UncoveredStates}, rank violations: {Drain.RankViolations}. No drain shield was generated.");
        }
        DeclareVariables(automata, edgeMode, queue);
        _wrapperLocals = [PlcVarDecl.Derived(instance, FunctionBlockName), .. _inputs, .. _outputs];
        _wrapperBody = BuildWrapperBody(instance);
        _body = new ShieldScanEmitter(_model, options, _events, automata, _observations, Drain).Build(edgeMode, queue);
    }

    private void DeclareVariables(DesAutomatonModel[] automata, EdgeTriggerMode edgeMode, bool queue)
    {
        foreach (var u in _model.UncontrollableEvents)
        {
            _inputs.Add(PlcVarDecl.Bool(u.SignalVar));
            _locals.Add(PlcVarDecl.Bool(u.EdgeVar!));
            if (edgeMode != EdgeTriggerMode.Level)
                _locals.Add(PlcVarDecl.Derived(u.TrigInstance!, edgeMode == EdgeTriggerMode.Rising ? "R_TRIG" : "F_TRIG"));
        }
        if (_options.ProposalEncoding == ShieldProposalEncoding.Index)
            _inputs.Add(PlcVarDecl.Int("proposal"));
        foreach (var e in _events)
        {
            _locals.Add(PlcVarDecl.Bool(e.VariableName));
            if (e.ProposalVariable is not null) _inputs.Add(PlcVarDecl.Bool(e.ProposalVariable));
            if (e.IsControllable) _outputs.Add(PlcVarDecl.Bool(e.OutputVariable!));
        }
        _outputs.Add(PlcVarDecl.Int(_model.ActiveEventVar));
        _outputs.Add(PlcVarDecl.Bool("fired_unc"));
        foreach (var c in _model.ControllableEvents)
        {
            _outputs.Add(PlcVarDecl.Bool(_events[c.Id - 1].EnabledVariable!));
            _locals.Add(PlcVarDecl.Bool(c.DisableVar!));
        }
        foreach (var observation in _observations) _outputs.Add(PlcVarDecl.Int(observation));
        _outputs.AddRange([PlcVarDecl.Bool("proposal_blocked"), PlcVarDecl.Bool("proposal_deferred"),
            PlcVarDecl.Bool("fallback_used"), PlcVarDecl.Bool("invalid_proposal"), PlcVarDecl.Bool("multiple_proposals"),
            PlcVarDecl.DInt("intervention_count"), PlcVarDecl.Bool("queue_overflow")]);

        _locals.Add(PlcVarDecl.Int("requested_action"));
        if (Drain is { } drainDecl)
        {
            _locals.Add(PlcVarDecl.Int("dr_prazo", 0));
            _outputs.Add(PlcVarDecl.Bool("dr_mode"));
            _locals.Add(PlcVarDecl.Bool("dr_marked", true));
            _locals.Add(PlcVarDecl.Int("dr_action"));
            if (drainDecl.SupervisorFlagsSuffice)
                _locals.Add(PlcVarDecl.Bool("dr_hit"));
            if (_model.DirectBdd is not null)
            {
                var diagram = ShieldDrainDiagram.Build(drainDecl);
                if (diagram.Root >= 0)
                {
                    _locals.Add(PlcVarDecl.Int("dr_node"));
                    _locals.Add(PlcVarDecl.IntArray("dr_comp", diagram.Nodes.Count));
                    _locals.Add(PlcVarDecl.IntArray("dr_off", diagram.Nodes.Count));
                    _locals.Add(PlcVarDecl.IntArray("dr_child", Math.Max(1, diagram.EdgeCount)));
                }
            }
        }
        if (_options.InterventionMode == ShieldInterventionMode.Fallback && _options.FallbackSelection == ShieldFallbackSelection.RoundRobin)
            _locals.AddRange([PlcVarDecl.Int("fb_cursor", 1), PlcVarDecl.Int("fb_pos"), PlcVarDecl.Int("fb_k"), PlcVarDecl.Int("fb_chosen")]);
        if (_options.InterventionMode == ShieldInterventionMode.Fallback && _options.FallbackSelection == ShieldFallbackSelection.LeastRecentlyReleased)
        {
            _names.Reserve("fb_clock");
            _names.Reserve("fb_best");
            _locals.Add(PlcVarDecl.DInt("fb_clock"));
            _locals.Add(PlcVarDecl.Int("fb_chosen"));
            _locals.Add(PlcVarDecl.DInt("fb_best"));
            foreach (var e in _events.Where(e => e.IsControllable))
            {
                e.LastReleasedVariable = _names.Reserve($"fb_last_{e.VariableName}");
                _locals.Add(new PlcVarDecl { Name = e.LastReleasedVariable, Kind = PlcVarTypeKind.DInt, InitialValue = "0" });
            }
        }
        if (queue)
        {
            _locals.Add(PlcVarDecl.IntArray(_model.EventQueueVar, _options.EventQueueCapacity));
            _locals.Add(PlcVarDecl.Int(_model.EventHeadVar, 0));
            _locals.Add(PlcVarDecl.Int(_model.EventTailVar, 0));
            _locals.Add(PlcVarDecl.Int(_model.EventCountVar, 0));
            _locals.Add(PlcVarDecl.Int("queued_ev"));
        }
        foreach (var a in automata)
        {
            _locals.Add(PlcVarDecl.Int(a.StateIntVar, a.InitialState.Index));
            foreach (var state in a.States) _locals.Add(PlcVarDecl.Bool(state.BoolVar, state.IsInitial));
        }
        if (_model.DirectBdd is { } bdd) DirectBddCodeEmitter.AddTableVariables(bdd, _locals);
    }

    private string BuildWrapperBody(string instance)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{instance}(");
        sb.AppendLine(string.Join("," + Environment.NewLine, _inputs.Select(v => $"    {v.Name} := {v.Name}")));
        sb.AppendLine(");");
        foreach (var output in _outputs) sb.AppendLine($"{output.Name} := {instance}.{output.Name};");
        return sb.ToString();
    }

    private static void AppendDeclarations(StringBuilder sb, string section, List<PlcVarDecl> vars)
    {
        sb.AppendLine(section);
        foreach (var v in vars) sb.AppendLine($"    {StructuredTextGenerator.FormatStVarDecl(v)}");
        sb.AppendLine("END_VAR");
    }

    internal string FunctionBlockStructuredText
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"FUNCTION_BLOCK {FunctionBlockName}");
            AppendDeclarations(sb, "VAR_INPUT", _inputs);
            AppendDeclarations(sb, "VAR_OUTPUT", _outputs);
            AppendDeclarations(sb, "VAR", _locals);
            return sb.AppendLine().Append(_body).AppendLine("END_FUNCTION_BLOCK").ToString();
        }
    }

    internal string StructuredText
    {
        get
        {
            var sb = new StringBuilder(FunctionBlockStructuredText);
            sb.AppendLine().AppendLine($"PROGRAM {WrapperProgramName}");
            AppendDeclarations(sb, "VAR", _wrapperLocals);
            return sb.AppendLine().Append(_wrapperBody).AppendLine("END_PROGRAM").ToString();
        }
    }

    internal string GenerateXml(XmlProfile profile, XmlExportOptions? options)
    {
        static XElement St(string body) => new(PlcOpenXmlBuilder.Tc6 + "ST", new XElement(PlcOpenXmlBuilder.Xhtml + "xhtml", body));
        var block = new PlcFunctionBlock(FunctionBlockName, _inputs, _outputs, _locals, St(_body));
        var doc = PlcOpenXmlBuilder.BuildProject(profile, _model.ProjectName, WrapperProgramName,
            _wrapperLocals, St(_wrapperBody), options, block);
        return PlcOpenXmlBuilder.SerializeToUtf8String(doc);
    }

    internal ShieldArtifact Generate() => new(this, _model, _options, _events, _observations);
}
