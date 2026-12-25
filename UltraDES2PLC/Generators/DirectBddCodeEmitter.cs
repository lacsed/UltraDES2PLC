using System.Text;
using UltraDES2PLC.Model;

namespace UltraDES2PLC.Generators;

/// <summary>
/// Emits the direct-BDD evaluation code shared by the target generators.
/// <list type="bullet">
/// <item>ST (standalone, PLCopen/CODESYS XML, SFC actions, IEC 61499 arbiter): constant node tables
/// (<c>bdd_var</c>, <c>bdd_low</c>, <c>bdd_high</c>) traversed with a bounded <c>WHILE</c> loop.</item>
/// <item>LD / FBD / IL / CIF: bottom-up Boolean DAG, one Boolean <c>bdd_n&lt;k&gt;</c> per node,
/// <c>bdd_n := (b AND high) OR (NOT b AND low)</c>, with no loops.</item>
/// </list>
/// </summary>
internal static class DirectBddCodeEmitter
{
    public const string VarTable = "bdd_var";
    public const string LowTable = "bdd_low";
    public const string HighTable = "bdd_high";
    public const string BitsArray = "bdd_bits";
    public const string NodeVar = "bdd_node";

    public static string NodeVarName(int node) => $"bdd_n{node}";

    /// <summary>Variables needed by the ST node-table evaluation.</summary>
    public static void AddTableVariables(DirectBddModel bdd, List<PlcVarDecl> vars)
    {
        vars.Add(PlcVarDecl.IntArray(VarTable, bdd.TableSize));
        vars.Add(PlcVarDecl.IntArray(LowTable, bdd.TableSize));
        vars.Add(PlcVarDecl.IntArray(HighTable, bdd.TableSize));
        vars.Add(PlcVarDecl.BoolArray(BitsArray, bdd.BitCount));
        vars.Add(PlcVarDecl.Int(NodeVar, 0));
    }

    /// <summary>Variables needed by the bottom-up Boolean DAG evaluation.</summary>
    public static void AddDagVariables(DirectBddModel bdd, List<PlcVarDecl> vars)
    {
        foreach (var bit in bdd.Bits)
            vars.Add(PlcVarDecl.Bool(bit.VarName));
        for (var n = 2; n < bdd.TableSize; n++)
            vars.Add(PlcVarDecl.Bool(NodeVarName(n)));
    }

    private static string BitExprSt(DirectBddBit bit)
    {
        if (bit.StatesWithBitSet.Count == 0)
            return "FALSE";
        if (bit.StatesWithBitSet.Count == 1)
            return bit.StatesWithBitSet[0].BoolVar;
        return "(" + string.Join(" OR ", bit.StatesWithBitSet.Select(s => s.BoolVar)) + ")";
    }

    /// <summary>
    /// ST statements that load the constant tables, encode the component state bits and evaluate
    /// d_&lt;ev&gt; for every controllable event.
    /// </summary>
    public static string BuildStEvaluation(DesControlModel model, string indent, bool comments, bool includeTableInit = true)
    {
        var bdd = model.DirectBdd!;
        var sb = new StringBuilder();
        if (comments)
            sb.AppendLine($"{indent}(* Direct BDD disablement: {bdd.Nodes.Count} shared BDD node(s), {bdd.Bits.Count} component state bit(s) *)");

        if (includeTableInit)
        {
            for (var k = 0; k < bdd.Nodes.Count; k++)
            {
                var n = k + 2;
                var node = bdd.Nodes[k];
                sb.AppendLine($"{indent}{VarTable}[{n}] := {node.Var}; {LowTable}[{n}] := {node.Low}; {HighTable}[{n}] := {node.High};");
            }
        }

        foreach (var bit in bdd.Bits)
            sb.AppendLine($"{indent}{BitsArray}[{bit.Index}] := {BitExprSt(bit)};");

        foreach (var c in model.ControllableEvents)
        {
            var root = bdd.RootOf(c);
            if (root < 2)
            {
                sb.AppendLine($"{indent}{c.DisableVar} := {(root == 1 ? "TRUE" : "FALSE")};");
                continue;
            }
            var note = comments ? $" (* {c.DisableVar} *)" : string.Empty;
            sb.AppendLine($"{indent}{NodeVar} := {root};{note}");
            sb.AppendLine($"{indent}WHILE {NodeVar} > 1 DO");
            sb.AppendLine($"{indent}    IF {BitsArray}[{VarTable}[{NodeVar}]] THEN");
            sb.AppendLine($"{indent}        {NodeVar} := {HighTable}[{NodeVar}];");
            sb.AppendLine($"{indent}    ELSE");
            sb.AppendLine($"{indent}        {NodeVar} := {LowTable}[{NodeVar}];");
            sb.AppendLine($"{indent}    END_IF;");
            sb.AppendLine($"{indent}END_WHILE;");
            sb.AppendLine($"{indent}{c.DisableVar} := ({NodeVar} = 1);");
        }
        return sb.ToString();
    }

    /// <summary>Child reference of a DAG node: null means constant (see <paramref name="constant"/>).</summary>
    private static string? ChildRef(int child, out bool constant)
    {
        constant = child == 1;
        return child < 2 ? null : NodeVarName(child);
    }

    /// <summary>
    /// Structured description of the DAG: bit definitions followed by node definitions in bottom-up order,
    /// followed by the root assignment of each d_&lt;ev&gt;.
    /// </summary>
    public static List<DagAssignment> BuildDag(DesControlModel model)
    {
        var bdd = model.DirectBdd!;
        var list = new List<DagAssignment>();
        foreach (var bit in bdd.Bits)
            list.Add(new DagAssignment(DagKind.Bit, bit.VarName, null, bit.StatesWithBitSet.Select(s => s.BoolVar).ToArray(), null, false, null, false));

        for (var k = 0; k < bdd.Nodes.Count; k++)
        {
            var n = k + 2;
            var node = bdd.Nodes[k];
            var high = ChildRef(node.High, out var highConst);
            var low = ChildRef(node.Low, out var lowConst);
            list.Add(new DagAssignment(DagKind.Node, NodeVarName(n), bdd.Bits[node.Var].VarName, [], high, highConst, low, lowConst));
        }

        foreach (var c in model.ControllableEvents)
        {
            var root = bdd.RootOf(c);
            var src = ChildRef(root, out var rootConst);
            list.Add(new DagAssignment(DagKind.Root, c.DisableVar!, src, [], null, false, null, rootConst));
        }
        return list;
    }
}

internal enum DagKind { Bit, Node, Root }

/// <summary>
/// Bit: <c>Target := OR(OrTerms)</c> (FALSE if empty).
/// Node: <c>Target := (Bit AND High) OR (NOT Bit AND Low)</c>; High/Low null means the constant HighConst/LowConst.
/// Root: <c>Target := Source</c>, or constant <c>LowConst</c> when Source is null.
/// </summary>
internal sealed record DagAssignment(
    DagKind Kind,
    string Target,
    string? Bit,
    string[] OrTerms,
    string? High,
    bool HighConst,
    string? Low,
    bool LowConst)
{
    public string? Source => Bit is null && Kind == DagKind.Root ? High : null;
}
