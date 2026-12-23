using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Haa.Core.Formation;

public sealed record FilterExprEvalResult(
    bool IsValid,
    bool Matched,
    string Error,
    IReadOnlySet<string> UsedVariables);

/// <summary>
/// Safe recursive-descent boolean &amp; regex filter expression evaluator for custom support rules.
/// Supports:
/// - Boolean operators &amp;&amp; / &amp; / and, || / | / or, ! / not, parentheses (...)
/// - Numeric comparisons: &gt;=, &gt;, &lt;=, &lt;, ==, != on HP, ATK, LV, SKL, SA, ARLV, SHP, SATK, SLV, SSKL, FRD
/// - String/Regex matching: ~= (regex), !~ (not regex), ==, != on CHAR, AR, AREFF, ELEM
/// Matches Python support_rules.eval_filter_expression semantics 1-to-1.
/// </summary>
public static class SupportFilterExpressionEvaluator
{
    public const int MaxExpressionLength = 4096;
    public const int MaxRecursionDepth = 64;
    public const int MaxRegexPatternLength = 128;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    public const string HelpLegend =
        "支持括号与逻辑 &&(且) / ||(或) / !(非)、数值比较 >= > <= < == !=、正则匹配 ~= / !~。"
        + "字段缩写：CHAR(角色英文名) / AR(AR卡ID) / AREFF(AR效果) / ELEM(属性) / HP / ATK / LV / SKL / SA / ARLV / SHP / SATK / SLV / SSKL / FRD(战友1或0)。"
        + "示例：(ATK >= 8000 && !(HP < 7000)) || LV >= 60，或 CHAR ~= \"masakado|horkeukamui\" && ATK >= 8000。";

    private static readonly Dictionary<string, string> NumericVars = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hp"] = "HP",
        ["atk"] = "ATK",
        ["lv"] = "Level",
        ["level"] = "Level",
        ["skl"] = "Skill",
        ["skill"] = "Skill",
        ["sa"] = "S.A.Lv",
        ["sal"] = "S.A.Lv",
        ["salv"] = "S.A.Lv",
        ["arlv"] = "AR_Lv",
        ["slv"] = "SLevel",
        ["slevel"] = "SLevel",
        ["sskl"] = "SSkill",
        ["sskill"] = "SSkill",
        ["shp"] = "SHP",
        ["satk"] = "SATK",
        ["frd"] = "is_friend",
        ["friend"] = "is_friend",
        ["isfriend"] = "is_friend",
    };

    private static readonly Dictionary<string, string> StringVars = new(StringComparer.OrdinalIgnoreCase)
    {
        ["char"] = "character",
        ["character"] = "character",
        ["ar"] = "ar",
        ["areff"] = "ar_effect",
        ["elem"] = "element",
        ["element"] = "element",
    };

    public static readonly IReadOnlyDictionary<string, object> SampleCandidate = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
    {
        ["character"] = "masakado",
        ["ar"] = "ar_andvari_alberich",
        ["ar_effect"] = "coin",
        ["element"] = "world",
        ["Level"] = 80.0,
        ["Skill"] = 100.0,
        ["S.A.Lv"] = 21.0,
        ["HP"] = 9000.0,
        ["ATK"] = 8000.0,
        ["AR_Lv"] = 50.0,
        ["SLevel"] = 10.0,
        ["SSkill"] = 10.0,
        ["SHP"] = 1000.0,
        ["SATK"] = 1000.0,
        ["is_friend"] = 1.0,
    };

    public static FilterExprEvalResult Evaluate(string? expression, IReadOnlyDictionary<string, object>? candidate = null)
    {
        var expr = (expression ?? "").Trim();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(expr))
            return new FilterExprEvalResult(true, true, "", used);
        if (expr.Length > MaxExpressionLength)
            return new FilterExprEvalResult(false, false, $"过滤表达式长度超过上限（最多 {MaxExpressionLength} 个字符）", used);

        try
        {
            var tokens = Tokenize(expr);
            var parser = new Parser(tokens, candidate ?? SampleCandidate, used);
            var matched = parser.ParseOr();
            parser.EnsureEnd();
            return new FilterExprEvalResult(true, matched, "", used);
        }
        catch (FormatException ex)
        {
            return new FilterExprEvalResult(false, false, ex.Message, used);
        }
    }

    private enum TokKind { Eof, LParen, RParen, And, Or, Not, Op, Ident, Number, String }

    private sealed record Tok(TokKind Kind, string Text);

    private static List<Tok> Tokenize(string s)
    {
        var list = new List<Tok>();
        int i = 0;
        while (i < s.Length)
        {
            var ch = s[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }

            if (ch == '(') { list.Add(new Tok(TokKind.LParen, "(")); i++; continue; }
            if (ch == ')') { list.Add(new Tok(TokKind.RParen, ")")); i++; continue; }

            if (ch == '&')
            {
                if (i + 1 < s.Length && s[i + 1] == '&') i += 2;
                else i++;
                list.Add(new Tok(TokKind.And, "&&"));
                continue;
            }
            if (ch == '|')
            {
                if (i + 1 < s.Length && s[i + 1] == '|') i += 2;
                else i++;
                list.Add(new Tok(TokKind.Or, "||"));
                continue;
            }
            if (ch == '!')
            {
                if (i + 1 < s.Length && s[i + 1] == '=') { list.Add(new Tok(TokKind.Op, "!=")); i += 2; continue; }
                if (i + 1 < s.Length && s[i + 1] == '~') { list.Add(new Tok(TokKind.Op, "!~")); i += 2; continue; }
                list.Add(new Tok(TokKind.Not, "!"));
                i++;
                continue;
            }
            if (ch == '~')
            {
                if (i + 1 < s.Length && s[i + 1] == '=') { list.Add(new Tok(TokKind.Op, "~=")); i += 2; continue; }
                throw new FormatException("正则匹配请使用 '~=' 或 '!~'");
            }
            if (ch is '>' or '<' or '=')
            {
                if (i + 1 < s.Length && s[i + 1] == '=')
                {
                    list.Add(new Tok(TokKind.Op, s.Substring(i, 2)));
                    i += 2;
                }
                else if (ch == '=')
                {
                    list.Add(new Tok(TokKind.Op, "=="));
                    i++;
                }
                else
                {
                    list.Add(new Tok(TokKind.Op, ch.ToString()));
                    i++;
                }
                continue;
            }
            if (ch is '"' or '\'')
            {
                var quote = ch;
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < s.Length)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        sb.Append(s[i + 1]);
                        i += 2;
                        continue;
                    }
                    if (s[i] == quote)
                    {
                        closed = true;
                        i++;
                        break;
                    }
                    sb.Append(s[i]);
                    i++;
                }
                if (!closed) throw new FormatException("字符串缺少闭合引号");
                list.Add(new Tok(TokKind.String, sb.ToString()));
                continue;
            }
            if (char.IsDigit(ch))
            {
                int start = i;
                bool hasDot = false;
                while (i < s.Length && (char.IsDigit(s[i]) || (s[i] == '.' && !hasDot)))
                {
                    if (s[i] == '.') hasDot = true;
                    i++;
                }
                list.Add(new Tok(TokKind.Number, s[start..i]));
                continue;
            }
            if (char.IsLetter(ch))
            {
                int start = i;
                while (i < s.Length && char.IsLetterOrDigit(s[i])) i++;
                if (i < s.Length && s[i] is '.' or '_')
                    throw new FormatException($"变量名禁止包含特殊符号 '{s[i]}'，请使用英文缩写（CHAR / AR / AREFF / ELEM / HP / ATK / LV / SKL / SA / ARLV / FRD）");
                var word = s[start..i];
                var low = word.ToLowerInvariant();
                if (low == "and") list.Add(new Tok(TokKind.And, word));
                else if (low == "or") list.Add(new Tok(TokKind.Or, word));
                else if (low == "not") list.Add(new Tok(TokKind.Not, word));
                else list.Add(new Tok(TokKind.Ident, word));
                continue;
            }

            throw new FormatException($"无法识别的字符: '{ch}'");
        }
        list.Add(new Tok(TokKind.Eof, ""));
        return list;
    }

    private sealed class Parser(List<Tok> tokens, IReadOnlyDictionary<string, object> cand, HashSet<string> used)
    {
        private int _pos;
        private int _depth;

        private Tok Current => tokens[_pos];
        private Tok Next() => tokens[_pos++];

        private void EnterDepth()
        {
            _depth++;
            if (_depth > MaxRecursionDepth)
                throw new FormatException($"过滤表达式嵌套层级超过上限（最多 {MaxRecursionDepth} 层）");
        }

        public void EnsureEnd()
        {
            if (Current.Kind != TokKind.Eof)
                throw new FormatException($"多余符号: '{Current.Text}'");
        }

        public bool ParseOr()
        {
            EnterDepth();
            try
            {
                var left = ParseAnd();
                while (Current.Kind == TokKind.Or)
                {
                    Next();
                    var right = ParseAnd();
                    left = left || right;
                }
                return left;
            }
            finally
            {
                _depth--;
            }
        }

        private bool ParseAnd()
        {
            var left = ParseNot();
            while (Current.Kind == TokKind.And)
            {
                Next();
                var right = ParseNot();
                left = left && right;
            }
            return left;
        }

        private bool ParseNot()
        {
            int negations = 0;
            try
            {
                while (Current.Kind == TokKind.Not)
                {
                    Next();
                    EnterDepth();
                    negations++;
                }
                var value = ParsePrimary();
                return (negations & 1) == 1 ? !value : value;
            }
            finally
            {
                _depth -= negations;
            }
        }

        private bool ParsePrimary()
        {
            if (Current.Kind == TokKind.LParen)
            {
                Next();
                var v = ParseOr();
                if (Current.Kind != TokKind.RParen)
                    throw new FormatException("缺少右括号 ')'");
                Next();
                return v;
            }
            return ParseComparison();
        }

        private bool ParseComparison()
        {
            if (Current.Kind != TokKind.Ident)
                throw new FormatException($"期望字段名，但遇到 '{(string.IsNullOrEmpty(Current.Text) ? "结尾" : Current.Text)}'");

            var ident = Next().Text;

            if (StringVars.TryGetValue(ident, out var strField))
            {
                used.Add(strField);
                if (Current.Kind != TokKind.Op)
                    throw new FormatException($"字段 {ident} 后缺少运算符（可用 ~= / !~ / == / !=）");
                var op = Next().Text;
                if (op is not ("~=" or "!~" or "==" or "!="))
                    throw new FormatException($"文本字段 {ident} 仅支持 ~= / !~ / == / !=，不支持 '{op}'");

                if (Current.Kind is not (TokKind.String or TokKind.Ident))
                    throw new FormatException($"字段 {ident} {op} 后缺少匹配值（建议用引号包裹，如 \"masakado\"）");
                var pattern = Next().Text;

                var actual = cand.TryGetValue(strField, out var rawVal) ? rawVal?.ToString() ?? "" : "";
                if (op is "~=" or "!~")
                {
                    var ok = EvaluateRegexMatch(pattern, actual);
                    return op == "~=" ? ok : !ok;
                }
                var eq = string.Equals(actual, pattern, StringComparison.OrdinalIgnoreCase);
                return op == "==" ? eq : !eq;
            }

            if (NumericVars.TryGetValue(ident, out var numField))
            {
                used.Add(numField);
                var actual = ReadNum(cand, numField);

                // Allow bare FRD as boolean shorthand (FRD == 1)
                if (numField == "is_friend" && Current.Kind != TokKind.Op)
                    return actual >= 0.5;

                if (Current.Kind != TokKind.Op)
                    throw new FormatException($"数值字段 {ident} 后缺少比较符（>= / > / <= / < / == / !=）");
                var op = Next().Text;
                if (op is not (">=" or ">" or "<=" or "<" or "==" or "!="))
                    throw new FormatException($"数值字段 {ident} 不支持运算符 '{op}'");

                if (Current.Kind != TokKind.Number)
                    throw new FormatException($"字段 {ident} {op} 后缺少数字");
                var numStr = Next().Text;
                if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var target))
                    throw new FormatException($"无效数字: '{numStr}'");

                return op switch
                {
                    ">=" => actual >= target,
                    ">" => actual > target,
                    "<=" => actual <= target,
                    "<" => actual < target,
                    "==" => Math.Abs(actual - target) < 1e-9,
                    "!=" => Math.Abs(actual - target) >= 1e-9,
                    _ => false,
                };
            }

            throw new FormatException($"未知字段: {ident}（可用: CHAR, AR, AREFF, ELEM, HP, ATK, LV, SKL, SA, ARLV, SHP, SATK, SLV, SSKL, FRD）");
        }

        private static double ReadNum(IReadOnlyDictionary<string, object> map, string key)
        {
            if (!map.TryGetValue(key, out var raw) || raw is null) return 0;
            return raw switch
            {
                double d => d,
                int i => i,
                float f => f,
                bool b => b ? 1.0 : 0.0,
                _ => double.TryParse(raw.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0.0,
            };
        }
    }

    private sealed class GroupFrame
    {
        public bool ContainsQuantifier;
        public bool ContainsAlternation;
    }

    private static bool EvaluateRegexMatch(string pattern, string actual)
    {
        ValidateRegexPattern(pattern);
        try
        {
            var rx = new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
                RegexTimeout);
            return rx.IsMatch(actual);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException($"正则表达式无效 \"{pattern}\": {ex.Message}");
        }
        catch (NotSupportedException ex)
        {
            throw new FormatException($"正则表达式包含不支持的回溯语法 \"{pattern}\": {ex.Message}");
        }
        catch (RegexMatchTimeoutException)
        {
            throw new FormatException($"正则表达式匹配超时 \"{pattern}\"");
        }
    }

    private static void ValidateRegexPattern(string pattern)
    {
        if (pattern.Length > MaxRegexPatternLength)
            throw new FormatException($"正则表达式过长（最多 {MaxRegexPatternLength} 字符）");

        var groups = new Stack<GroupFrame>();
        GroupFrame? lastClosedGroup = null;
        bool inCharClass = false;
        int i = 0;

        while (i < pattern.Length)
        {
            var ch = pattern[i];
            if (ch == '\\')
            {
                i += (i + 1 < pattern.Length) ? 2 : 1;
                lastClosedGroup = null;
                continue;
            }

            if (inCharClass)
            {
                if (ch == ']')
                {
                    inCharClass = false;
                    lastClosedGroup = null;
                }
                i++;
                continue;
            }

            if (ch == '[')
            {
                inCharClass = true;
                lastClosedGroup = null;
                i++;
                if (i < pattern.Length && pattern[i] == '^') i++;
                if (i < pattern.Length && pattern[i] == ']') i++;
                continue;
            }

            if (ch == '(')
            {
                groups.Push(new GroupFrame());
                lastClosedGroup = null;
                i++;
                // Skip group header like (?: or (?i: without treating '?' as a quantifier
                if (i < pattern.Length && pattern[i] == '?')
                {
                    i++;
                    while (i < pattern.Length && pattern[i] is not (':' or ')'))
                    {
                        if (pattern[i] is '=' or '!' or '<' or '>' or '(')
                            break;
                        i++;
                    }
                    if (i < pattern.Length && pattern[i] == ':')
                        i++;
                }
                continue;
            }

            if (ch == ')')
            {
                if (groups.Count > 0)
                {
                    lastClosedGroup = groups.Pop();
                    if (groups.Count > 0)
                    {
                        var parent = groups.Peek();
                        parent.ContainsQuantifier |= lastClosedGroup.ContainsQuantifier;
                        parent.ContainsAlternation |= lastClosedGroup.ContainsAlternation;
                    }
                }
                else
                {
                    lastClosedGroup = null;
                }
                i++;
                continue;
            }

            if (ch == '|')
            {
                if (groups.Count > 0)
                    groups.Peek().ContainsAlternation = true;
                lastClosedGroup = null;
                i++;
                continue;
            }

            if (TryReadQuantifier(pattern, i, out int nextIndex, out bool isRepeating, out bool isVariable))
            {
                if (isRepeating && lastClosedGroup is not null)
                {
                    if (lastClosedGroup.ContainsQuantifier)
                        throw new FormatException($"正则表达式不支持嵌套量词 \"{pattern}\"");
                    if (lastClosedGroup.ContainsAlternation)
                        throw new FormatException($"正则表达式不支持重复量词内的分支结构 \"{pattern}\"");
                }

                if (isVariable && groups.Count > 0)
                    groups.Peek().ContainsQuantifier = true;

                lastClosedGroup = null;
                i = nextIndex;
                continue;
            }

            lastClosedGroup = null;
            i++;
        }
    }

    private static bool TryReadQuantifier(
        string pattern,
        int index,
        out int nextIndex,
        out bool isRepeating,
        out bool isVariable)
    {
        nextIndex = index;
        isRepeating = false;
        isVariable = false;

        var ch = pattern[index];
        if (ch is '*' or '+' or '?')
        {
            isRepeating = ch is '*' or '+';
            isVariable = true;
            nextIndex = index + 1;
            if (nextIndex < pattern.Length && pattern[nextIndex] == '?')
                nextIndex++;
            return true;
        }

        if (ch == '{')
        {
            int j = index + 1;
            int minStart = j;
            while (j < pattern.Length && char.IsDigit(pattern[j])) j++;
            if (j == minStart || j >= pattern.Length)
                return false;

            if (!int.TryParse(pattern[minStart..j], NumberStyles.None, CultureInfo.InvariantCulture, out int minVal))
                minVal = int.MaxValue;

            int maxVal = minVal;
            if (pattern[j] == ',')
            {
                j++;
                int maxStart = j;
                while (j < pattern.Length && char.IsDigit(pattern[j])) j++;
                if (j == maxStart)
                {
                    maxVal = int.MaxValue;
                }
                else if (!int.TryParse(pattern[maxStart..j], NumberStyles.None, CultureInfo.InvariantCulture, out maxVal))
                {
                    maxVal = int.MaxValue;
                }
            }

            if (j < pattern.Length && pattern[j] == '}')
            {
                nextIndex = j + 1;
                if (nextIndex < pattern.Length && pattern[nextIndex] == '?')
                    nextIndex++;
                isRepeating = maxVal > 1;
                isVariable = isRepeating || minVal != maxVal;
                return true;
            }
        }

        return false;
    }
}
