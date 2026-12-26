using System.Globalization;
using System.Text;

namespace UltraDES2PLC.Tests;

/// <summary>
/// Minimal, faithful IEC 61131-3 Structured Text parser & scan-cycle simulator
/// used to verify behavioral correctness of generated ST programs across PLC scans.
/// </summary>
internal sealed class StructuredTextSimulator
{
    private readonly Dictionary<string, bool> _bools = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _ints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int[]> _intArrays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool[]> _boolArrays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EdgeDetectorState> _edgeDetectors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Stmt> _statements;

    private StructuredTextSimulator(
        Dictionary<string, bool> bools,
        Dictionary<string, int> ints,
        Dictionary<string, int[]> intArrays,
        Dictionary<string, bool[]> boolArrays,
        Dictionary<string, EdgeDetectorState> edgeDetectors,
        List<Stmt> statements)
    {
        _bools = bools;
        _ints = ints;
        _intArrays = intArrays;
        _boolArrays = boolArrays;
        _edgeDetectors = edgeDetectors;
        _statements = statements;
    }

    public static StructuredTextSimulator Parse(string stSource)
    {
        var tokens = Tokenize(stSource);
        var parser = new Parser(tokens);
        return parser.ParseProgram();
    }

    public void ExecuteScan()
    {
        foreach (var stmt in _statements)
            ExecuteStmt(stmt);
    }

    public bool GetBool(string name) =>
        _bools.TryGetValue(name, out var val) ? val : throw new KeyNotFoundException($"BOOL variable '{name}' not declared.");

    public void SetBool(string name, bool value)
    {
        if (!_bools.ContainsKey(name))
            throw new KeyNotFoundException($"BOOL variable '{name}' not declared.");
        _bools[name] = value;
    }

    public int GetInt(string name) =>
        _ints.TryGetValue(name, out var val) ? val : throw new KeyNotFoundException($"INT variable '{name}' not declared.");

    public void SetInt(string name, int value)
    {
        if (!_ints.ContainsKey(name))
            throw new KeyNotFoundException($"Integer variable '{name}' not declared.");
        _ints[name] = value;
    }

    public bool HasVar(string name) =>
        _bools.ContainsKey(name) || _ints.ContainsKey(name) || _intArrays.ContainsKey(name) ||
        _boolArrays.ContainsKey(name) || _edgeDetectors.ContainsKey(name);

    private void ExecuteStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case AssignStmt assign:
                var val = Eval(assign.Value);
                if (assign.Index is not null)
                {
                    var idx = AsInt(Eval(assign.Index));
                    if (_boolArrays.TryGetValue(assign.Target, out var barr))
                        barr[idx] = AsBool(val);
                    else
                        _intArrays[assign.Target][idx] = AsInt(val);
                }
                else if (_bools.ContainsKey(assign.Target))
                {
                    _bools[assign.Target] = AsBool(val);
                }
                else if (_ints.ContainsKey(assign.Target))
                {
                    _ints[assign.Target] = AsInt(val);
                }
                else
                {
                    throw new InvalidOperationException($"Unknown assignment target '{assign.Target}'.");
                }
                break;

            case WhileStmt whileStmt:
                var guard = 0;
                while (AsBool(Eval(whileStmt.Condition)))
                {
                    if (++guard > 1_000_000)
                        throw new InvalidOperationException("WHILE loop did not terminate.");
                    foreach (var s in whileStmt.Body) ExecuteStmt(s);
                }
                break;

            case FbCallStmt fbCall:
                if (!_edgeDetectors.TryGetValue(fbCall.Instance, out var det))
                    throw new InvalidOperationException($"Unknown FB instance '{fbCall.Instance}'.");
                var clk = AsBool(Eval(fbCall.ClkExpr));
                det.Update(clk);
                break;

            case IfStmt ifStmt:
                foreach (var (cond, body) in ifStmt.Branches)
                {
                    if (AsBool(Eval(cond)))
                    {
                        foreach (var s in body) ExecuteStmt(s);
                        return;
                    }
                }
                if (ifStmt.ElseBody is not null)
                {
                    foreach (var s in ifStmt.ElseBody) ExecuteStmt(s);
                }
                break;

            case CaseStmt caseStmt:
                var selector = AsInt(Eval(caseStmt.Selector));
                foreach (var (label, body) in caseStmt.Arms)
                {
                    if (label == selector)
                    {
                        foreach (var s in body) ExecuteStmt(s);
                        return;
                    }
                }
                break;

            default:
                throw new NotSupportedException($"Unsupported statement: {stmt.GetType().Name}");
        }
    }

    private object Eval(Expr expr) => expr switch
    {
        BoolLit b => b.Value,
        IntLit n => n.Value,
        VarRef v => _bools.TryGetValue(v.Name, out var bv) ? bv
                  : _ints.TryGetValue(v.Name, out var iv) ? iv
                  : throw new KeyNotFoundException($"Variable '{v.Name}' not declared."),
        MemberRef m => m.Member.Equals("Q", StringComparison.OrdinalIgnoreCase) && _edgeDetectors.TryGetValue(m.Instance, out var det)
                  ? det.Q
                  : throw new InvalidOperationException($"Unknown member '{m.Instance}.{m.Member}'."),
        ArrayAccess a => _boolArrays.TryGetValue(a.ArrayName, out var ba)
                  ? ba[AsInt(Eval(a.Index))]
                  : _intArrays[a.ArrayName][AsInt(Eval(a.Index))],
        NotExpr n => !AsBool(Eval(n.Operand)),
        BinaryExpr bin => EvalBinary(bin),
        _ => throw new NotSupportedException($"Unsupported expression: {expr.GetType().Name}")
    };

    private object EvalBinary(BinaryExpr bin)
    {
        return bin.Op switch
        {
            "OR" => AsBool(Eval(bin.Left)) || AsBool(Eval(bin.Right)),
            "AND" => AsBool(Eval(bin.Left)) && AsBool(Eval(bin.Right)),
            "=" => AsInt(Eval(bin.Left)) == AsInt(Eval(bin.Right)),
            "<>" => AsInt(Eval(bin.Left)) != AsInt(Eval(bin.Right)),
            "<" => AsInt(Eval(bin.Left)) < AsInt(Eval(bin.Right)),
            ">" => AsInt(Eval(bin.Left)) > AsInt(Eval(bin.Right)),
            "<=" => AsInt(Eval(bin.Left)) <= AsInt(Eval(bin.Right)),
            ">=" => AsInt(Eval(bin.Left)) >= AsInt(Eval(bin.Right)),
            "+" => AsInt(Eval(bin.Left)) + AsInt(Eval(bin.Right)),
            "-" => AsInt(Eval(bin.Left)) - AsInt(Eval(bin.Right)),
            "MOD" => AsInt(Eval(bin.Left)) % AsInt(Eval(bin.Right)),
            _ => throw new NotSupportedException($"Unsupported binary op '{bin.Op}'.")
        };
    }

    private static bool AsBool(object v) => v is bool b ? b : throw new InvalidOperationException($"Expected BOOL, got {v}.");
    private static int AsInt(object v) => v is int i ? i : throw new InvalidOperationException($"Expected INT, got {v}.");

    private sealed class EdgeDetectorState(bool isFalling)
    {
        private bool _prev;
        public bool Q { get; private set; }

        public void Update(bool clk)
        {
            Q = isFalling ? (!clk && _prev) : (clk && !_prev);
            _prev = clk;
        }
    }

    // --- Tokenizer ---

    private enum TokKind { Ident, Number, Symbol, Eof }
    private readonly record struct Token(TokKind Kind, string Text);

    private static List<Token> Tokenize(string src)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < src.Length)
        {
            var ch = src[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            // Skip (* ... *) comments
            if (ch == '(' && i + 1 < src.Length && src[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < src.Length && !(src[i] == '*' && src[i + 1] == ')'))
                    i++;
                i += 2;
                continue;
            }

            // Multi-char symbols
            if (i + 1 < src.Length)
            {
                var two = src.Substring(i, 2);
                if (two is ":=" or "<>" or "<=" or ">=" or "..")
                {
                    tokens.Add(new Token(TokKind.Symbol, two));
                    i += 2;
                    continue;
                }
            }

            // Single-char symbols
            if (":;(),.[ ]=<>+-".Contains(ch) && ch != ' ')
            {
                tokens.Add(new Token(TokKind.Symbol, ch.ToString()));
                i++;
                continue;
            }

            if (char.IsDigit(ch))
            {
                var start = i;
                while (i < src.Length && char.IsDigit(src[i])) i++;
                tokens.Add(new Token(TokKind.Number, src[start..i]));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                tokens.Add(new Token(TokKind.Ident, src[start..i]));
                continue;
            }

            throw new FormatException($"Unexpected character '{ch}' at offset {i} in ST source.");
        }

        tokens.Add(new Token(TokKind.Eof, string.Empty));
        return tokens;
    }

    // --- AST ---

    private abstract record Stmt;
    private sealed record AssignStmt(string Target, Expr? Index, Expr Value) : Stmt;
    private sealed record FbCallStmt(string Instance, Expr ClkExpr) : Stmt;
    private sealed record WhileStmt(Expr Condition, List<Stmt> Body) : Stmt;
    private sealed record IfStmt(List<(Expr Cond, List<Stmt> Body)> Branches, List<Stmt>? ElseBody) : Stmt;
    private sealed record CaseStmt(Expr Selector, List<(int Label, List<Stmt> Body)> Arms) : Stmt;

    private abstract record Expr;
    private sealed record BoolLit(bool Value) : Expr;
    private sealed record IntLit(int Value) : Expr;
    private sealed record VarRef(string Name) : Expr;
    private sealed record MemberRef(string Instance, string Member) : Expr;
    private sealed record ArrayAccess(string ArrayName, Expr Index) : Expr;
    private sealed record NotExpr(Expr Operand) : Expr;
    private sealed record BinaryExpr(string Op, Expr Left, Expr Right) : Expr;

    // --- Recursive-Descent Parser ---

    private sealed class Parser(List<Token> tokens)
    {
        private int _pos;

        private Token Peek(int offset = 0) => _pos + offset < tokens.Count ? tokens[_pos + offset] : tokens[^1];
        private Token Next() => tokens[_pos++];
        private bool MatchKeyword(string kw)
        {
            if (Peek().Kind == TokKind.Ident && Peek().Text.Equals(kw, StringComparison.OrdinalIgnoreCase))
            {
                _pos++;
                return true;
            }
            return false;
        }
        private void ExpectKeyword(string kw)
        {
            if (!MatchKeyword(kw))
                throw new FormatException($"Expected keyword '{kw}', found '{Peek().Text}'.");
        }
        private bool MatchSym(string sym)
        {
            if (Peek().Kind == TokKind.Symbol && Peek().Text == sym)
            {
                _pos++;
                return true;
            }
            return false;
        }
        private void ExpectSym(string sym)
        {
            if (!MatchSym(sym))
                throw new FormatException($"Expected '{sym}', found '{Peek().Text}'.");
        }

        public StructuredTextSimulator ParseProgram()
        {
            var block = MatchKeyword("FUNCTION_BLOCK");
            if (!block) ExpectKeyword("PROGRAM");
            _ = Next(); // first POU name; a following wrapper is not part of the scan

            var bools = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var ints = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var intArrays = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            var boolArrays = new Dictionary<string, bool[]>(StringComparer.OrdinalIgnoreCase);
            var edgeDetectors = new Dictionary<string, EdgeDetectorState>(StringComparer.OrdinalIgnoreCase);

            while (MatchKeyword("VAR") || MatchKeyword("VAR_INPUT") || MatchKeyword("VAR_OUTPUT"))
            {
                while (!MatchKeyword("END_VAR")) ParseDeclaration();
            }

            var end = block ? "END_FUNCTION_BLOCK" : "END_PROGRAM";
            var statements = ParseStmtList([end]);
            ExpectKeyword(end);
            return new StructuredTextSimulator(bools, ints, intArrays, boolArrays, edgeDetectors, statements);

            void ParseDeclaration()
            {
                var name = Next().Text;
                ExpectSym(":");
                if (MatchKeyword("BOOL"))
                {
                    var init = false;
                    if (MatchSym(":="))
                        init = Next().Text.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
                    bools[name] = init;
                }
                else if (MatchKeyword("INT") || MatchKeyword("DINT") || MatchKeyword("BYTE") || MatchKeyword("UINT") || MatchKeyword("UDINT"))
                {
                    var init = 0;
                    if (MatchSym(":="))
                        init = int.Parse(Next().Text, CultureInfo.InvariantCulture);
                    ints[name] = init;
                }
                else if (MatchKeyword("ARRAY"))
                {
                    ExpectSym("[");
                    var lo = int.Parse(Next().Text, CultureInfo.InvariantCulture);
                    ExpectSym("..");
                    var hi = int.Parse(Next().Text, CultureInfo.InvariantCulture);
                    ExpectSym("]");
                    ExpectKeyword("OF");
                    if (lo != 0) throw new NotSupportedException("Only 0-based arrays supported.");
                    if (MatchKeyword("BOOL"))
                        boolArrays[name] = new bool[hi + 1];
                    else
                    {
                        if (!MatchKeyword("INT")) ExpectKeyword("BYTE");
                        intArrays[name] = new int[hi + 1];
                    }
                }
                else if (MatchKeyword("R_TRIG"))
                {
                    edgeDetectors[name] = new EdgeDetectorState(isFalling: false);
                }
                else if (MatchKeyword("F_TRIG"))
                {
                    edgeDetectors[name] = new EdgeDetectorState(isFalling: true);
                }
                else
                {
                    throw new FormatException($"Unsupported variable type '{Peek().Text}'.");
                }
                ExpectSym(";");
            }
        }

        private List<Stmt> ParseStmtList(string[] stopKeywords)
        {
            var list = new List<Stmt>();
            while (Peek().Kind != TokKind.Eof)
            {
                if (Peek().Kind == TokKind.Ident &&
                    stopKeywords.Any(k => Peek().Text.Equals(k, StringComparison.OrdinalIgnoreCase)))
                    break;

                // Stop if we hit a CASE label like "1:"
                if (Peek().Kind == TokKind.Number && Peek(1).Kind == TokKind.Symbol && Peek(1).Text == ":")
                    break;

                list.Add(ParseStmt());
            }
            return list;
        }

        private Stmt ParseStmt()
        {
            if (MatchKeyword("IF"))
            {
                var branches = new List<(Expr, List<Stmt>)>();
                var cond = ParseExpr();
                ExpectKeyword("THEN");
                var body = ParseStmtList(["ELSIF", "ELSE", "END_IF"]);
                branches.Add((cond, body));

                while (MatchKeyword("ELSIF"))
                {
                    var c = ParseExpr();
                    ExpectKeyword("THEN");
                    var b = ParseStmtList(["ELSIF", "ELSE", "END_IF"]);
                    branches.Add((c, b));
                }

                List<Stmt>? elseBody = null;
                if (MatchKeyword("ELSE"))
                {
                    elseBody = ParseStmtList(["END_IF"]);
                }

                ExpectKeyword("END_IF");
                ExpectSym(";");
                return new IfStmt(branches, elseBody);
            }

            if (MatchKeyword("WHILE"))
            {
                var cond = ParseExpr();
                ExpectKeyword("DO");
                var body = ParseStmtList(["END_WHILE"]);
                ExpectKeyword("END_WHILE");
                ExpectSym(";");
                return new WhileStmt(cond, body);
            }

            if (MatchKeyword("CASE"))
            {
                var selector = ParseExpr();
                ExpectKeyword("OF");
                var arms = new List<(int, List<Stmt>)>();
                while (!MatchKeyword("END_CASE"))
                {
                    var label = int.Parse(Next().Text, CultureInfo.InvariantCulture);
                    ExpectSym(":");
                    var body = ParseStmtList(["END_CASE"]);
                    arms.Add((label, body));
                }
                ExpectSym(";");
                return new CaseStmt(selector, arms);
            }

            // Assignment or FB call
            var ident = Next().Text;
            if (MatchSym("("))
            {
                // fb(CLK := expr);
                var paramName = Next().Text;
                if (!paramName.Equals("CLK", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException($"Expected CLK parameter in FB call, got '{paramName}'.");
                ExpectSym(":=");
                var clkExpr = ParseExpr();
                ExpectSym(")");
                ExpectSym(";");
                return new FbCallStmt(ident, clkExpr);
            }

            Expr? indexExpr = null;
            if (MatchSym("["))
            {
                indexExpr = ParseExpr();
                ExpectSym("]");
            }

            ExpectSym(":=");
            var valueExpr = ParseExpr();
            ExpectSym(";");
            return new AssignStmt(ident, indexExpr, valueExpr);
        }

        private Expr ParseExpr() => ParseOr();

        private Expr ParseOr()
        {
            var left = ParseAnd();
            while (MatchKeyword("OR"))
                left = new BinaryExpr("OR", left, ParseAnd());
            return left;
        }

        private Expr ParseAnd()
        {
            var left = ParseNot();
            while (MatchKeyword("AND"))
                left = new BinaryExpr("AND", left, ParseNot());
            return left;
        }

        private Expr ParseNot()
        {
            if (MatchKeyword("NOT"))
                return new NotExpr(ParseNot());
            return ParseComparison();
        }

        private Expr ParseComparison()
        {
            var left = ParseAddSub();
            if (Peek().Kind == TokKind.Symbol && Peek().Text is "=" or "<>" or "<" or ">" or "<=" or ">=")
            {
                var op = Next().Text;
                var right = ParseAddSub();
                return new BinaryExpr(op, left, right);
            }
            return left;
        }

        private Expr ParseAddSub()
        {
            var left = ParseMod();
            while (Peek().Kind == TokKind.Symbol && Peek().Text is "+" or "-")
            {
                var op = Next().Text;
                left = new BinaryExpr(op, left, ParseMod());
            }
            return left;
        }

        private Expr ParseMod()
        {
            var left = ParsePrimary();
            while (MatchKeyword("MOD"))
                left = new BinaryExpr("MOD", left, ParsePrimary());
            return left;
        }

        private Expr ParsePrimary()
        {
            if (MatchSym("("))
            {
                var inner = ParseExpr();
                ExpectSym(")");
                return inner;
            }

            var tok = Next();
            if (tok.Kind == TokKind.Number)
                return new IntLit(int.Parse(tok.Text, CultureInfo.InvariantCulture));

            if (tok.Kind == TokKind.Ident)
            {
                if (tok.Text.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                    return new BoolLit(true);
                if (tok.Text.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
                    return new BoolLit(false);

                if (MatchSym("["))
                {
                    var idx = ParseExpr();
                    ExpectSym("]");
                    return new ArrayAccess(tok.Text, idx);
                }

                if (MatchSym("."))
                {
                    var member = Next().Text;
                    return new MemberRef(tok.Text, member);
                }

                return new VarRef(tok.Text);
            }

            throw new FormatException($"Unexpected token '{tok.Text}' in expression.");
        }
    }
}

