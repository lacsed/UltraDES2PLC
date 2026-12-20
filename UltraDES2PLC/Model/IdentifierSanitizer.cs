using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UltraDES2PLC.Model;

/// <summary>
/// Produces valid, collision-free IEC 61131-3 and CIF 3.x identifiers from arbitrary UltraDES names.
/// </summary>
internal sealed partial class IdentifierSanitizer
{
    private static readonly HashSet<string> IecKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ACTION", "ADD", "AND", "ANDN", "ARRAY", "AT",
        "BOOL", "BY", "BYTE",
        "CAL", "CALC", "CALCN", "CASE", "CONFIGURATION", "CONSTANT", "CTD", "CTU", "CTUD",
        "DATE", "DATE_AND_TIME", "DINT", "DIV", "DO", "DT", "DWORD",
        "ELSE", "ELSIF", "END_ACTION", "END_CASE", "END_CONFIGURATION", "END_FOR",
        "END_FUNCTION", "END_FUNCTION_BLOCK", "END_IF", "END_PROGRAM", "END_REPEAT",
        "END_RESOURCE", "END_STEP", "END_STRUCT", "END_TRANSITION", "END_TYPE", "END_VAR",
        "END_WHILE", "EN", "ENO", "EQ", "EXIT",
        "F_EDGE", "F_TRIG", "FALSE", "FOR", "FROM", "FUNCTION", "FUNCTION_BLOCK",
        "GE", "GT",
        "IF", "INITIAL_STEP", "INT",
        "JMP", "JMPC", "JMPCN",
        "LD", "LDN", "LE", "LINT", "LREAL", "LT", "LWORD",
        "MOD", "MUL",
        "NE", "NON_RETAIN", "NOT",
        "OF", "ON", "OR", "ORN",
        "PRIORITY", "PROGRAM",
        "R_EDGE", "R_TRIG", "READ_ONLY", "READ_WRITE", "REAL", "REPEAT", "RESOURCE",
        "RET", "RETAIN", "RETC", "RETCN", "RETURN", "RS",
        "SINGLE", "SINT", "SR", "ST", "STEP", "STN", "STRING", "STRUCT", "SUB",
        "TASK", "THEN", "TIME", "TIME_OF_DAY", "TO", "TOD", "TOF", "TON", "TP",
        "TRANSITION", "TRUE", "TYPE",
        "UDINT", "UINT", "ULINT", "UNTIL", "USINT",
        "VAR", "VAR_ACCESS", "VAR_CONFIG", "VAR_EXTERNAL", "VAR_GLOBAL",
        "VAR_IN_OUT", "VAR_INPUT", "VAR_OUTPUT", "VAR_TEMP",
        "WHILE", "WITH", "WORD", "WSTRING",
        "XOR", "XORN"
    };

    private static readonly HashSet<string> CifKeywords = new(StringComparer.Ordinal)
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

    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reserves an exact identifier if available, or generates a unique suffixed variant.
    /// </summary>
    public string Reserve(string raw, string fallbackPrefix = "id")
    {
        var baseId = SanitizeIecBase(raw, fallbackPrefix);
        var candidate = baseId;
        var suffix = 1;
        while (!_used.Add(candidate))
        {
            candidate = $"{baseId}_{suffix++}";
        }
        return candidate;
    }

    /// <summary>
    /// Sanitizes an arbitrary string into a valid IEC 61131-3 identifier without registering uniqueness.
    /// </summary>
    public static string SanitizeIecBase(string? value, string fallbackPrefix = "id")
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallbackPrefix;

        var stripped = RemoveDiacritics(value);
        var replaced = NonAlnumRegex().Replace(stripped, "_");
        replaced = MultiUnderscoreRegex().Replace(replaced, "_");
        replaced = replaced.Trim('_');

        if (replaced.Length == 0)
            replaced = fallbackPrefix;

        if (!char.IsAsciiLetter(replaced[0]))
            replaced = $"_{replaced}";

        if (IecKeywords.Contains(replaced))
            replaced = $"{fallbackPrefix}_{replaced}";

        return replaced;
    }

    /// <summary>
    /// Sanitizes an identifier for CIF 3.x, escaping CIF reserved words with the standard '$' prefix.
    /// </summary>
    public static string SanitizeCif(string? value, string fallback = "unnamed")
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var stripped = RemoveDiacritics(value);
        var replaced = NonAlnumRegex().Replace(stripped, "_");
        replaced = MultiUnderscoreRegex().Replace(replaced, "_");
        replaced = replaced.Trim('_');

        if (replaced.Length == 0)
            replaced = fallback;

        if (!char.IsAsciiLetter(replaced[0]) && replaced[0] != '_')
            replaced = $"_{replaced}";

        return CifKeywords.Contains(replaced) ? $"${replaced}" : replaced;
    }

    private static string RemoveDiacritics(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex("[^A-Za-z0-9_]+")]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex("_+")]
    private static partial Regex MultiUnderscoreRegex();
}
