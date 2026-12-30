using System.Globalization;
using System.Text;
using EComponent.Cel.QueryEngine.Evaluators;

namespace EComponent.Cel.QueryEngine.Ast;

public sealed class CelParseException(string message, int position = -1)
    : Exception(position >= 0 ? $"{message} (at position {position})" : message)
{
    public int Position { get; } = position;
}

internal enum TokenKind
{
    Eof,
    Ident,
    IntLiteral,
    UIntLiteral,
    DoubleLiteral,
    StringLiteral,
    True,
    False,
    Null,
    LParen,
    RParen,
    LBracket,
    RBracket,
    LBrace,
    RBrace,
    Comma,
    Dot,
    Question,
    Colon,
    AndAnd,
    OrOr,
    Bang,
    EqEq,
    NotEq,
    Lt,
    LtEq,
    Gt,
    GtEq,
    In,
    Plus,
    Minus,
    Star,
    Slash,
    Percent
}

internal readonly record struct Token(TokenKind Kind, string Text, object? Value, int Position);

public static class CelParser
{
    private static readonly BoundedLruCache<string, CelExpr> SharedAstCache =
        new(BoundedLruCache<string, CelExpr>.DefaultMaxCapacity, StringComparer.Ordinal);

    /// <summary>
    /// Parses a Google CEL expression using a thread-safe 16-shard LRU AST cache
    /// and enforces the 8 KB maximum expression length guardrail.
    /// </summary>
    public static CelExpr ParseCached(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new CelParseException("CEL expression cannot be empty.");
        }
        if (expression.Length > BoundedLruCache<string, CelExpr>.MaxExpressionLengthBytes)
        {
            throw new ArgumentException(
                $"CEL expression length ({expression.Length} chars) exceeds maximum allowed ({BoundedLruCache<string, CelExpr>.MaxExpressionLengthBytes}).",
                nameof(expression));
        }

        string trimmed = expression.Trim();
        return SharedAstCache.GetOrAdd(trimmed, static expr => ParseCore(expr));
    }

    public static CelExpr Parse(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new CelParseException("CEL expression cannot be empty.");
        }
        if (expression.Length > BoundedLruCache<string, CelExpr>.MaxExpressionLengthBytes)
        {
            throw new ArgumentException(
                $"CEL expression length ({expression.Length} chars) exceeds maximum allowed ({BoundedLruCache<string, CelExpr>.MaxExpressionLengthBytes}).",
                nameof(expression));
        }

        return ParseCore(expression);
    }

    private static CelExpr ParseCore(string expression)
    {
        string normalized = DesugarSelectors(expression);
        var tokens = Tokenize(normalized);
        var parser = new ParserState(tokens);
        var expr = parser.ParseExpression();
        parser.Expect(TokenKind.Eof);
        return expr;
    }

    /// <summary>
    /// Rewrites XML <c>.@Attr</c> / <c>/@Attr</c> attribute selectors into <c>.Attr</c> and contiguous
    /// hyphenated property selectors (<c>.foo-bar</c> -&gt; <c>.foo_bar</c>) outside string literals
    /// without corrupting compact subtraction expressions such as <c>order.total-order.discount</c>.
    /// </summary>
    public static string DesugarSelectors(string expr)
    {
        bool hasHyphen = expr.Contains('-');
        bool hasAt = expr.Contains('@');
        if (!hasHyphen && !hasAt)
        {
            return expr;
        }

        string cur = expr;
        if (hasAt)
        {
            var sb = new StringBuilder(cur.Length);
            char inQuote = '\0';
            int len = cur.Length;
            for (int idx = 0; idx < len; idx++)
            {
                char ch = cur[idx];
                if (inQuote != '\0')
                {
                    sb.Append(ch);
                    if (ch == '\\' && idx + 1 < len)
                    {
                        sb.Append(cur[++idx]);
                        continue;
                    }
                    if (ch == inQuote)
                    {
                        inQuote = '\0';
                    }
                    continue;
                }
                if (ch is '"' or '\'')
                {
                    inQuote = ch;
                    sb.Append(ch);
                    continue;
                }
                if (ch == '/' && idx + 1 < len && cur[idx + 1] == '/')
                {
                    while (idx < len && cur[idx] != '\n')
                    {
                        sb.Append(cur[idx++]);
                    }
                    if (idx < len) sb.Append(cur[idx]);
                    continue;
                }
                if ((ch == '.' || ch == '/') && idx + 2 < len && cur[idx + 1] == '@' && IsIdentStart(cur[idx + 2]))
                {
                    sb.Append('.');
                    idx++; // skip '@'
                    continue;
                }
                if (ch == '@' && idx == 0 && idx + 1 < len && IsIdentStart(cur[idx + 1]))
                {
                    continue;
                }
                sb.Append(ch);
            }
            cur = sb.ToString();
        }

        if (!hasHyphen)
        {
            return cur;
        }

        char[] buf = cur.ToCharArray();
        int n = buf.Length;
        char quote = '\0';
        bool mutated = false;
        int i = 0;

        while (i < n)
        {
            char ch = buf[i];
            if (quote != '\0')
            {
                if (ch == '\\' && i + 1 < n)
                {
                    i += 2;
                    continue;
                }
                if (ch == quote)
                {
                    quote = '\0';
                }
                i++;
                continue;
            }
            if (ch is '"' or '\'')
            {
                quote = ch;
                i++;
                continue;
            }
            if (ch == '/' && i + 1 < n && buf[i + 1] == '/')
            {
                while (i < n && buf[i] != '\n') i++;
                continue;
            }

            if (ch == '.' && i + 1 < n && IsIdentStart(buf[i + 1]))
            {
                string leftRoot = ExtractLeftChainRoot(buf, i);
                int j = i + 1;
                while (j < n && IsIdentChar(buf[j])) j++;

                while (j + 1 < n && buf[j] == '-' && IsIdentStart(buf[j + 1]))
                {
                    int segStart = j + 1;
                    int segEnd = segStart;
                    while (segEnd < n && IsIdentChar(buf[segEnd])) segEnd++;
                    string seg = new string(buf, segStart, segEnd - segStart);

                    // Preserve compact subtraction against a root identifier chain (e.g. `order.total-order.discount`)
                    if (segEnd < n && buf[segEnd] == '.' &&
                        (string.Equals(seg, leftRoot, StringComparison.Ordinal) ||
                         IsWellKnownRootIdent(seg) ||
                         HasStandaloneRootSelector(cur, seg)))
                    {
                        break;
                    }

                    buf[j] = '_';
                    mutated = true;
                    j = segEnd;
                }
                i = j;
                continue;
            }
            i++;
        }

        return mutated ? new string(buf) : cur;
    }

    private static bool IsIdentStart(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
    private static bool IsIdentChar(char c) => IsIdentStart(c) || (c >= '0' && c <= '9');

    private static bool IsWellKnownRootIdent(string seg) =>
        seg is "input" or "response" or "payload" or "doc" or "vars";

    private static string ExtractLeftChainRoot(char[] buf, int dotIdx)
    {
        int pos = dotIdx;
        string root = string.Empty;
        while (pos > 0)
        {
            int end = pos;
            if (buf[end - 1] == ']')
            {
                int depth = 1;
                end -= 2;
                while (end >= 0 && depth > 0)
                {
                    if (buf[end] == ']') depth++;
                    else if (buf[end] == '[') depth--;
                    end--;
                }
                end++;
            }
            int start = end;
            while (start > 0 && IsIdentChar(buf[start - 1])) start--;
            if (start == end) break;
            root = new string(buf, start, end - start);
            if (start > 0 && buf[start - 1] == '.')
            {
                pos = start - 1;
                continue;
            }
            break;
        }
        return root;
    }

    private static bool HasStandaloneRootSelector(string expr, string ident)
    {
        string target = ident + ".";
        int idx = 0;
        while (idx < expr.Length)
        {
            int pos = expr.IndexOf(target, idx, StringComparison.Ordinal);
            if (pos < 0) return false;
            if (pos == 0 || (!IsIdentChar(expr[pos - 1]) && expr[pos - 1] != '.' && expr[pos - 1] != '-'))
            {
                return true;
            }
            idx = pos + target.Length;
        }
        return false;
    }

    private static List<Token> Tokenize(string src)
    {
        ReadOnlySpan<char> span = src.AsSpan();
        var list = new List<Token>(Math.Max(8, span.Length / 4));
        int i = 0;
        int n = span.Length;

        while (i < n)
        {
            char c = span[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Support CEL single-line comments `// ...`
            if (c == '/' && i + 1 < n && span[i + 1] == '/')
            {
                i += 2;
                while (i < n && span[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            int start = i;

            if (c == '&' && i + 1 < n && span[i + 1] == '&')
            {
                list.Add(new Token(TokenKind.AndAnd, "&&", null, start));
                i += 2;
                continue;
            }
            if (c == '|' && i + 1 < n && span[i + 1] == '|')
            {
                list.Add(new Token(TokenKind.OrOr, "||", null, start));
                i += 2;
                continue;
            }
            if (c == '=' && i + 1 < n && span[i + 1] == '=')
            {
                list.Add(new Token(TokenKind.EqEq, "==", null, start));
                i += 2;
                continue;
            }
            if (c == '!' && i + 1 < n && span[i + 1] == '=')
            {
                list.Add(new Token(TokenKind.NotEq, "!=", null, start));
                i += 2;
                continue;
            }
            if (c == '<' && i + 1 < n && span[i + 1] == '=')
            {
                list.Add(new Token(TokenKind.LtEq, "<=", null, start));
                i += 2;
                continue;
            }
            if (c == '>' && i + 1 < n && span[i + 1] == '=')
            {
                list.Add(new Token(TokenKind.GtEq, ">=", null, start));
                i += 2;
                continue;
            }

            // Raw string literals: r"..." / R"..." / r'...' / R'...'
            if ((c == 'r' || c == 'R') && i + 1 < n && (span[i + 1] == '"' || span[i + 1] == '\''))
            {
                i++;
                string rawVal = ReadStringLiteral(span, ref i, isRaw: true, start);
                list.Add(new Token(TokenKind.StringLiteral, rawVal, rawVal, start));
                continue;
            }

            if (c == '"' || c == '\'')
            {
                string strVal = ReadStringLiteral(span, ref i, isRaw: false, start);
                list.Add(new Token(TokenKind.StringLiteral, strVal, strVal, start));
                continue;
            }

            // Leading-dot float literal like `.5`
            if (c == '.' && i + 1 < n && char.IsDigit(span[i + 1]))
            {
                list.Add(ReadNumberToken(span, ref i, start));
                continue;
            }

            switch (c)
            {
                case '(':
                    list.Add(new Token(TokenKind.LParen, "(", null, start));
                    i++;
                    continue;
                case ')':
                    list.Add(new Token(TokenKind.RParen, ")", null, start));
                    i++;
                    continue;
                case '[':
                    list.Add(new Token(TokenKind.LBracket, "[", null, start));
                    i++;
                    continue;
                case ']':
                    list.Add(new Token(TokenKind.RBracket, "]", null, start));
                    i++;
                    continue;
                case '{':
                    list.Add(new Token(TokenKind.LBrace, "{", null, start));
                    i++;
                    continue;
                case '}':
                    list.Add(new Token(TokenKind.RBrace, "}", null, start));
                    i++;
                    continue;
                case ',':
                    list.Add(new Token(TokenKind.Comma, ",", null, start));
                    i++;
                    continue;
                case '.':
                    list.Add(new Token(TokenKind.Dot, ".", null, start));
                    i++;
                    continue;
                case '?':
                    list.Add(new Token(TokenKind.Question, "?", null, start));
                    i++;
                    continue;
                case ':':
                    list.Add(new Token(TokenKind.Colon, ":", null, start));
                    i++;
                    continue;
                case '!':
                    list.Add(new Token(TokenKind.Bang, "!", null, start));
                    i++;
                    continue;
                case '<':
                    list.Add(new Token(TokenKind.Lt, "<", null, start));
                    i++;
                    continue;
                case '>':
                    list.Add(new Token(TokenKind.Gt, ">", null, start));
                    i++;
                    continue;
                case '+':
                    list.Add(new Token(TokenKind.Plus, "+", null, start));
                    i++;
                    continue;
                case '-':
                    list.Add(new Token(TokenKind.Minus, "-", null, start));
                    i++;
                    continue;
                case '*':
                    list.Add(new Token(TokenKind.Star, "*", null, start));
                    i++;
                    continue;
                case '/':
                    list.Add(new Token(TokenKind.Slash, "/", null, start));
                    i++;
                    continue;
                case '%':
                    list.Add(new Token(TokenKind.Percent, "%", null, start));
                    i++;
                    continue;
            }

            if (char.IsDigit(c))
            {
                list.Add(ReadNumberToken(span, ref i, start));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                while (i < n && (char.IsLetterOrDigit(span[i]) || span[i] == '_'))
                {
                    i++;
                }
                ReadOnlySpan<char> identSpan = span.Slice(start, i - start);
                TokenKind kind = identSpan switch
                {
                    "true" => TokenKind.True,
                    "false" => TokenKind.False,
                    "null" => TokenKind.Null,
                    "in" => TokenKind.In,
                    _ => TokenKind.Ident
                };
                string ident = kind switch
                {
                    TokenKind.True => "true",
                    TokenKind.False => "false",
                    TokenKind.Null => "null",
                    TokenKind.In => "in",
                    _ => identSpan.ToString()
                };
                object? val = kind switch
                {
                    TokenKind.True => true,
                    TokenKind.False => false,
                    _ => null
                };
                list.Add(new Token(kind, ident, val, start));
                continue;
            }

            throw new CelParseException($"Unexpected character '{c}'", start);
        }

        list.Add(new Token(TokenKind.Eof, "", null, n));
        return list;
    }

    private static string ReadStringLiteral(ReadOnlySpan<char> span, ref int i, bool isRaw, int start)
    {
        int n = span.Length;
        char quote = span[i];
        bool isTriple = i + 2 < n && span[i + 1] == quote && span[i + 2] == quote;
        i += isTriple ? 3 : 1;

        var sb = new StringBuilder();
        bool closed = false;

        while (i < n)
        {
            if (isTriple)
            {
                if (i + 2 < n && span[i] == quote && span[i + 1] == quote && span[i + 2] == quote)
                {
                    i += 3;
                    closed = true;
                    break;
                }
            }
            else if (span[i] == quote)
            {
                i++;
                closed = true;
                break;
            }

            char ch = span[i++];
            if (!isRaw && ch == '\\')
            {
                if (i >= n)
                {
                    throw new CelParseException("Unterminated escape sequence in string literal", start);
                }
                char esc = span[i++];
                switch (esc)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'v': sb.Append('\v'); break;
                    case 'a': sb.Append('\a'); break;
                    case '\\': sb.Append('\\'); break;
                    case '"': sb.Append('"'); break;
                    case '\'': sb.Append('\''); break;
                    case '`': sb.Append('`'); break;
                    case '?': sb.Append('?'); break;
                    case 'x' or 'X':
                    {
                        if (i + 2 > n || !ushort.TryParse(span.Slice(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort hexByte))
                            throw new CelParseException("Invalid \\xHH hex escape in string literal", start);
                        sb.Append((char)hexByte);
                        i += 2;
                        break;
                    }
                    case 'u':
                    {
                        if (i + 4 > n || !ushort.TryParse(span.Slice(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort codeUnit))
                            throw new CelParseException("Invalid \\uHHHH unicode escape in string literal", start);
                        sb.Append((char)codeUnit);
                        i += 4;
                        break;
                    }
                    default:
                        sb.Append(esc);
                        break;
                }
            }
            else
            {
                sb.Append(ch);
            }
        }

        if (!closed)
        {
            throw new CelParseException("Unterminated string literal", start);
        }
        return sb.ToString();
    }

    private static Token ReadNumberToken(ReadOnlySpan<char> span, ref int i, int start)
    {
        int n = span.Length;

        // Hexadecimal literal: 0x1F / 0X1Fu
        if (span[i] == '0' && i + 1 < n && (span[i + 1] == 'x' || span[i + 1] == 'X'))
        {
            i += 2;
            int hexStart = i;
            while (i < n && Uri.IsHexDigit(span[i]))
            {
                i++;
            }
            if (i == hexStart)
            {
                throw new CelParseException("Invalid hexadecimal literal", start);
            }
            ReadOnlySpan<char> hexDigits = span.Slice(hexStart, i - hexStart);
            bool isUnsignedHex = i < n && (span[i] == 'u' || span[i] == 'U');
            if (isUnsignedHex) i++;

            string fullHexText = span.Slice(start, i - start).ToString();
            if (isUnsignedHex)
            {
                if (!ulong.TryParse(hexDigits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong uHex))
                    throw new CelParseException($"Invalid unsigned hex literal '{fullHexText}'", start);
                return new Token(TokenKind.UIntLiteral, fullHexText, uHex, start);
            }
            if (!long.TryParse(hexDigits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long lHex))
                throw new CelParseException($"Invalid hex integer literal '{fullHexText}'", start);
            return new Token(TokenKind.IntLiteral, fullHexText, lHex, start);
        }

        bool isFloat = false;
        while (i < n && char.IsDigit(span[i])) i++;

        // Fractional part `.digits` (avoid consuming `.` if it's a method call like `10.size()` unless digit follows)
        if (i < n && span[i] == '.' && (i == start || (i + 1 < n && char.IsDigit(span[i + 1]))))
        {
            isFloat = true;
            i++;
            while (i < n && char.IsDigit(span[i])) i++;
        }

        // Scientific exponent `e+10` / `E-6`
        if (i < n && (span[i] == 'e' || span[i] == 'E'))
        {
            isFloat = true;
            i++;
            if (i < n && (span[i] == '+' || span[i] == '-')) i++;
            int expStart = i;
            while (i < n && char.IsDigit(span[i])) i++;
            if (i == expStart)
            {
                throw new CelParseException("Invalid exponent in floating-point literal", start);
            }
        }

        bool isUnsigned = !isFloat && i < n && (span[i] == 'u' || span[i] == 'U');
        if (isUnsigned)
        {
            i++;
        }

        ReadOnlySpan<char> numSpan = span.Slice(start, i - start);
        string numText = numSpan.ToString();

        if (isFloat)
        {
            if (!double.TryParse(numSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double dVal))
                throw new CelParseException($"Invalid floating-point literal '{numText}'", start);
            return new Token(TokenKind.DoubleLiteral, numText, dVal, start);
        }

        if (isUnsigned)
        {
            ReadOnlySpan<char> digitsOnly = numSpan[..^1];
            if (!ulong.TryParse(digitsOnly, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uVal))
                throw new CelParseException($"Invalid unsigned integer literal '{numText}'", start);
            return new Token(TokenKind.UIntLiteral, numText, uVal, start);
        }

        if (!long.TryParse(numSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lVal))
            throw new CelParseException($"Invalid integer literal '{numText}'", start);
        return new Token(TokenKind.IntLiteral, numText, lVal, start);
    }

    private sealed class ParserState(List<Token> tokens)
    {
        private int _pos;

        private Token Current => tokens[_pos];

        public Token Expect(TokenKind kind)
        {
            if (Current.Kind != kind)
            {
                throw new CelParseException($"Expected {kind} but found '{Current.Text}' ({Current.Kind})", Current.Position);
            }
            return tokens[_pos++];
        }

        private bool Match(TokenKind kind)
        {
            if (Current.Kind == kind)
            {
                _pos++;
                return true;
            }
            return false;
        }

        public CelExpr ParseExpression() => ParseConditional();

        private CelExpr ParseConditional()
        {
            var expr = ParseLogicalOr();
            if (Match(TokenKind.Question))
            {
                var trueBranch = ParseExpression();
                Expect(TokenKind.Colon);
                var falseBranch = ParseConditional();
                return new ConditionalExpr(expr, trueBranch, falseBranch);
            }
            return expr;
        }

        private CelExpr ParseLogicalOr()
        {
            var left = ParseLogicalAnd();
            while (Match(TokenKind.OrOr))
            {
                var right = ParseLogicalAnd();
                left = new BinaryExpr("_||_", left, right);
            }
            return left;
        }

        private CelExpr ParseLogicalAnd()
        {
            var left = ParseRelation();
            while (Match(TokenKind.AndAnd))
            {
                var right = ParseRelation();
                left = new BinaryExpr("_&&_", left, right);
            }
            return left;
        }

        private CelExpr ParseRelation()
        {
            var left = ParseAddition();
            while (true)
            {
                if (Match(TokenKind.EqEq))
                    left = new BinaryExpr("_==_", left, ParseAddition());
                else if (Match(TokenKind.NotEq))
                    left = new BinaryExpr("_!=_", left, ParseAddition());
                else if (Match(TokenKind.Lt))
                    left = new BinaryExpr("_<_", left, ParseAddition());
                else if (Match(TokenKind.LtEq))
                    left = new BinaryExpr("_<=_", left, ParseAddition());
                else if (Match(TokenKind.Gt))
                    left = new BinaryExpr("_>_", left, ParseAddition());
                else if (Match(TokenKind.GtEq))
                    left = new BinaryExpr("_>=_", left, ParseAddition());
                else if (Match(TokenKind.In))
                    left = new BinaryExpr("@in", left, ParseAddition());
                else
                    break;
            }
            return left;
        }

        private CelExpr ParseAddition()
        {
            var left = ParseMultiplication();
            while (true)
            {
                if (Match(TokenKind.Plus))
                    left = new BinaryExpr("_+_", left, ParseMultiplication());
                else if (Match(TokenKind.Minus))
                    left = new BinaryExpr("_-_", left, ParseMultiplication());
                else
                    break;
            }
            return left;
        }

        private CelExpr ParseMultiplication()
        {
            var left = ParseUnary();
            while (true)
            {
                if (Match(TokenKind.Star))
                    left = new BinaryExpr("_*_", left, ParseUnary());
                else if (Match(TokenKind.Slash))
                    left = new BinaryExpr("_/_", left, ParseUnary());
                else if (Match(TokenKind.Percent))
                    left = new BinaryExpr("_%_", left, ParseUnary());
                else
                    break;
            }
            return left;
        }

        private CelExpr ParseUnary()
        {
            if (Match(TokenKind.Bang))
            {
                return new UnaryExpr("!_", ParseUnary());
            }
            if (Match(TokenKind.Minus))
            {
                var operand = ParseUnary();
                if (operand is LiteralExpr { Value: long l }) return new LiteralExpr(-l);
                if (operand is LiteralExpr { Value: double d }) return new LiteralExpr(-d);
                return new UnaryExpr("-_", operand);
            }
            return ParsePostfix();
        }

        private CelExpr ParsePostfix()
        {
            var expr = ParsePrimary();
            while (true)
            {
                if (Match(TokenKind.Dot))
                {
                    var memberToken = Expect(TokenKind.Ident);
                    if (Match(TokenKind.LParen))
                    {
                        var args = ParseArgumentList();
                        expr = new CallExpr(expr, memberToken.Text, args);
                    }
                    else
                    {
                        expr = new SelectExpr(expr, memberToken.Text);
                    }
                }
                else if (Match(TokenKind.LBracket))
                {
                    var idx = ParseExpression();
                    Expect(TokenKind.RBracket);
                    expr = new IndexExpr(expr, idx);
                }
                else
                {
                    break;
                }
            }
            return expr;
        }

        private CelExpr ParsePrimary()
        {
            var tok = Current;
            switch (tok.Kind)
            {
                case TokenKind.IntLiteral:
                case TokenKind.UIntLiteral:
                case TokenKind.DoubleLiteral:
                case TokenKind.StringLiteral:
                case TokenKind.True:
                case TokenKind.False:
                case TokenKind.Null:
                    _pos++;
                    return new LiteralExpr(tok.Value);

                case TokenKind.LBracket:
                    _pos++;
                    var elements = new List<CelExpr>();
                    if (Current.Kind != TokenKind.RBracket)
                    {
                        do
                        {
                            if (Current.Kind == TokenKind.RBracket) break;
                            elements.Add(ParseExpression());
                        } while (Match(TokenKind.Comma));
                    }
                    Expect(TokenKind.RBracket);
                    return new ListExpr(elements);

                case TokenKind.LBrace:
                    _pos++;
                    var entries = new List<(CelExpr Key, CelExpr Value)>();
                    if (Current.Kind != TokenKind.RBrace)
                    {
                        do
                        {
                            if (Current.Kind == TokenKind.RBrace) break;
                            var key = ParseExpression();
                            Expect(TokenKind.Colon);
                            var val = ParseExpression();
                            entries.Add((key, val));
                        } while (Match(TokenKind.Comma));
                    }
                    Expect(TokenKind.RBrace);
                    return new MapExpr(entries);

                case TokenKind.LParen:
                    _pos++;
                    var inner = ParseExpression();
                    Expect(TokenKind.RParen);
                    return inner;

                case TokenKind.Ident:
                    _pos++;
                    if (Match(TokenKind.LParen))
                    {
                        var args = ParseArgumentList();
                        return new CallExpr(null, tok.Text, args);
                    }
                    return new IdentExpr(tok.Text);

                default:
                    throw new CelParseException($"Unexpected token '{tok.Text}' ({tok.Kind})", tok.Position);
            }
        }

        private List<CelExpr> ParseArgumentList()
        {
            var args = new List<CelExpr>();
            if (Current.Kind != TokenKind.RParen)
            {
                do
                {
                    if (Current.Kind == TokenKind.RParen) break;
                    args.Add(ParseExpression());
                } while (Match(TokenKind.Comma));
            }
            Expect(TokenKind.RParen);
            return args;
        }
    }
}
