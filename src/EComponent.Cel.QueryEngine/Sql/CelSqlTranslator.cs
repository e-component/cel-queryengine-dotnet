using System.Text;
using EComponent.Cel.QueryEngine.Ast;

namespace EComponent.Cel.QueryEngine.Sql;

public enum SqlDialect
{
    MySql,
    PostgreSql,
    SqlServer,
    Sqlite,
    Oracle
}

public sealed record SqlTranslationResult(
    string WhereClause,
    IReadOnlyList<object?> Parameters,
    IReadOnlyDictionary<string, object?> NamedParameters
);

public static class CelSqlTranslator
{
    /// <summary>
    /// Converts a camelCase or PascalCase identifier to snake_case in a single pass with zero Regex allocations
    /// (matching Go's celqueryengine.ToSnakeCase, including acronym boundaries like <c>HTTPCode</c> -&gt; <c>http_code</c>).
    /// </summary>
    public static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        bool needsTransform = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if ((c >= 'A' && c <= 'Z') || c == '-')
            {
                needsTransform = true;
                break;
            }
        }
        if (!needsTransform)
        {
            return input;
        }

        int maxLen = input.Length * 2;
        Span<char> stackBuf = maxLen <= 256 ? stackalloc char[maxLen] : new char[maxLen];
        int pos = 0;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c >= 'A' && c <= 'Z')
            {
                if (i > 0)
                {
                    char prev = input[i - 1];
                    bool prevIsLowerOrDigit = (prev >= 'a' && prev <= 'z') || (prev >= '0' && prev <= '9');
                    bool prevIsUpperFollowedByLower = (prev >= 'A' && prev <= 'Z') && i + 1 < input.Length && (input[i + 1] >= 'a' && input[i + 1] <= 'z');
                    if (prev != '_' && prev != '-' && prev != '.' && (prevIsLowerOrDigit || prevIsUpperFollowedByLower))
                    {
                        stackBuf[pos++] = '_';
                    }
                }
                stackBuf[pos++] = (char)(c + ('a' - 'A'));
            }
            else if (c == '-')
            {
                stackBuf[pos++] = '_';
            }
            else
            {
                stackBuf[pos++] = c;
            }
        }

        return new string(stackBuf[..pos]);
    }

    /// <summary>
    /// Validates that a SQL column or table.column identifier contains strictly safe characters (<c>[a-zA-Z_][a-zA-Z0-9_]*</c> per segment).
    /// </summary>
    public static void ValidateSqlIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("SQL column identifier cannot be empty.", nameof(identifier));
        }

        ReadOnlySpan<char> span = identifier.AsSpan();
        int segStart = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '.')
            {
                int len = i - segStart;
                if (len == 0)
                {
                    throw new ArgumentException($"Invalid SQL identifier '{identifier}': empty segment.", nameof(identifier));
                }
                char first = span[segStart];
                if (!((first >= 'a' && first <= 'z') || (first >= 'A' && first <= 'Z') || first == '_'))
                {
                    throw new ArgumentException($"Invalid SQL identifier '{identifier}': segment cannot start with '{first}'.", nameof(identifier));
                }
                for (int j = segStart + 1; j < i; j++)
                {
                    char ch = span[j];
                    if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_'))
                    {
                        throw new ArgumentException($"Invalid SQL identifier '{identifier}': illegal character '{ch}'.", nameof(identifier));
                    }
                }
                segStart = i + 1;
            }
        }
    }

    /// <summary>
    /// Compiles a Google CEL (AIP-160) filter expression (using the sharded AST cache) and translates it into a parameterized SQL WHERE clause.
    /// </summary>
    public static SqlTranslationResult CompileAndTranslate(
        string filter,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        SqlDialect dialect = SqlDialect.MySql)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return new SqlTranslationResult(string.Empty, Array.Empty<object?>(), new Dictionary<string, object?>());
        }

        var ast = CelParser.ParseCached(filter);
        var parameters = new List<object?>();
        var namedParams = new Dictionary<string, object?>();

        string whereClause = TranslateNode(ast, fieldMap, dialect, parameters, namedParams);
        return new SqlTranslationResult(whereClause, parameters, namedParams);
    }

    private static string TranslateNode(
        CelExpr expr,
        IReadOnlyDictionary<string, string>? fieldMap,
        SqlDialect dialect,
        List<object?> parameters,
        Dictionary<string, object?> namedParams)
    {
        switch (expr)
        {
            case BinaryExpr bin:
                return TranslateBinary(bin, fieldMap, dialect, parameters, namedParams);

            case UnaryExpr { Operator: "!_" } unary:
                string inner = TranslateNode(unary.Operand, fieldMap, dialect, parameters, namedParams);
                return $"NOT ({inner})";

            case CallExpr call:
                return TranslateCall(call, fieldMap, dialect, parameters, namedParams);

            case IdentExpr or SelectExpr:
                string col = ResolveColumnName(expr, fieldMap, dialect);
                string p = BindParam(true, dialect, parameters, namedParams);
                return $"{col} = {p}";

            case LiteralExpr { Value: bool b }:
                return b ? "1 = 1" : "1 = 0";

            default:
                throw new NotSupportedException($"Unsupported CEL expression node in SQL translator: {expr.GetType().Name}");
        }
    }

    private static string TranslateBinary(
        BinaryExpr bin,
        IReadOnlyDictionary<string, string>? fieldMap,
        SqlDialect dialect,
        List<object?> parameters,
        Dictionary<string, object?> namedParams)
    {
        switch (bin.Operator)
        {
            case "_&&_":
            {
                string left = TranslateNode(bin.Left, fieldMap, dialect, parameters, namedParams);
                string right = TranslateNode(bin.Right, fieldMap, dialect, parameters, namedParams);
                return $"({left} AND {right})";
            }
            case "_||_":
            {
                string left = TranslateNode(bin.Left, fieldMap, dialect, parameters, namedParams);
                string right = TranslateNode(bin.Right, fieldMap, dialect, parameters, namedParams);
                return $"({left} OR {right})";
            }
            case "_==_":
            {
                if (IsNullLiteral(bin.Right))
                {
                    string col = ResolveColumnName(bin.Left, fieldMap, dialect);
                    return $"{col} IS NULL";
                }
                if (IsNullLiteral(bin.Left))
                {
                    string col = ResolveColumnName(bin.Right, fieldMap, dialect);
                    return $"{col} IS NULL";
                }
                return TranslateComparison("=", bin.Left, bin.Right, fieldMap, dialect, parameters, namedParams);
            }
            case "_!=_":
            {
                if (IsNullLiteral(bin.Right))
                {
                    string col = ResolveColumnName(bin.Left, fieldMap, dialect);
                    return $"{col} IS NOT NULL";
                }
                if (IsNullLiteral(bin.Left))
                {
                    string col = ResolveColumnName(bin.Right, fieldMap, dialect);
                    return $"{col} IS NOT NULL";
                }
                return TranslateComparison("<>", bin.Left, bin.Right, fieldMap, dialect, parameters, namedParams);
            }
            case "_<_":
                return TranslateComparison("<", bin.Left, bin.Right, fieldMap, dialect, parameters, namedParams);
            case "_<=_":
                return TranslateComparison("<=", bin.Left, bin.Right, fieldMap, dialect, parameters, namedParams);
            case "_>_":
                return TranslateComparison(">", bin.Left, bin.Right, fieldMap, dialect, parameters, namedParams);
            case "_>=_":
                return TranslateComparison(">=", bin.Left, bin.Right, fieldMap, dialect, parameters, namedParams);
            case "@in":
            {
                string col = ResolveColumnName(bin.Left, fieldMap, dialect);
                if (bin.Right is not ListExpr listExpr)
                {
                    throw new NotSupportedException("The right-hand side of 'in' must be a list literal.");
                }
                if (listExpr.Elements.Count == 0)
                {
                    return "1 = 0";
                }
                if (dialect == SqlDialect.MySql)
                {
                    // Match Go gormeval convention: (`col` IN (?)) with list bound as parameter
                    var listValues = listExpr.Elements.Select(ExtractLiteralValue).ToList();
                    parameters.Add(listValues);
                    namedParams[$"p{parameters.Count - 1}"] = listValues;
                    return $"{col} IN (?)";
                }
                var placeholders = new List<string>(listExpr.Elements.Count);
                foreach (var el in listExpr.Elements)
                {
                    object? val = ExtractLiteralValue(el);
                    placeholders.Add(BindParam(val, dialect, parameters, namedParams));
                }
                return $"{col} IN ({string.Join(", ", placeholders)})";
            }
            default:
                throw new NotSupportedException($"Unsupported binary operator '{bin.Operator}' in SQL translator.");
        }
    }

    private static string TranslateComparison(
        string sqlOp,
        CelExpr left,
        CelExpr right,
        IReadOnlyDictionary<string, string>? fieldMap,
        SqlDialect dialect,
        List<object?> parameters,
        Dictionary<string, object?> namedParams)
    {
        // Support reversed comparisons such as `'PAID' == status` or `100 < amount` -> `amount > 100`
        if (left is LiteralExpr && right is IdentExpr or SelectExpr)
        {
            string flippedOp = sqlOp switch
            {
                "<" => ">",
                "<=" => ">=",
                ">" => "<",
                ">=" => "<=",
                _ => sqlOp
            };
            string reversedCol = ResolveColumnName(right, fieldMap, dialect);
            object? reversedVal = ExtractLiteralValue(left);
            string reversedPlaceholder = BindParam(reversedVal, dialect, parameters, namedParams);
            return $"{reversedCol} {flippedOp} {reversedPlaceholder}";
        }

        string col = ResolveColumnName(left, fieldMap, dialect);
        object? val = ExtractLiteralValue(right);
        string placeholder = BindParam(val, dialect, parameters, namedParams);
        return $"{col} {sqlOp} {placeholder}";
    }

    private static string TranslateCall(
        CallExpr call,
        IReadOnlyDictionary<string, string>? fieldMap,
        SqlDialect dialect,
        List<object?> parameters,
        Dictionary<string, object?> namedParams)
    {
        if (call.Target is null && call.Function == "has" && call.Args.Count == 1)
        {
            string col = ResolveColumnName(call.Args[0], fieldMap, dialect);
            return $"{col} IS NOT NULL";
        }

        // Global 2-argument string functions: contains(col, 'val'), startsWith(col, 'val'), endsWith(col, 'val')
        if (call.Target is null && call.Args.Count == 2 &&
            call.Function is "contains" or "startsWith" or "endsWith")
        {
            string col = ResolveColumnName(call.Args[0], fieldMap, dialect);
            string argStr = Convert.ToString(ExtractLiteralValue(call.Args[1])) ?? string.Empty;
            return BuildLikeClause(col, call.Function, argStr, dialect, parameters, namedParams);
        }

        if (call.Target is not null && call.Args.Count == 1 &&
            call.Function is "contains" or "startsWith" or "endsWith")
        {
            string col = ResolveColumnName(call.Target, fieldMap, dialect);
            string argStr = Convert.ToString(ExtractLiteralValue(call.Args[0])) ?? string.Empty;
            return BuildLikeClause(col, call.Function, argStr, dialect, parameters, namedParams);
        }

        throw new NotSupportedException($"Unsupported CEL function '{call.Function}' in SQL translation.");
    }

    private static string BuildLikeClause(
        string quotedCol,
        string fn,
        string rawArg,
        SqlDialect dialect,
        List<object?> parameters,
        Dictionary<string, object?> namedParams)
    {
        var (escaped, hadMeta) = EscapeLikeLiteral(rawArg);
        string pattern = fn switch
        {
            "contains" => $"%{escaped}%",
            "startsWith" => $"{escaped}%",
            "endsWith" => $"%{escaped}",
            _ => throw new NotSupportedException($"Unsupported LIKE function '{fn}'.")
        };

        string p = BindParam(pattern, dialect, parameters, namedParams);
        return hadMeta ? $"{quotedCol} LIKE {p} ESCAPE '\\'" : $"{quotedCol} LIKE {p}";
    }

    private static (string Escaped, bool HadMeta) EscapeLikeLiteral(string input)
    {
        if (!input.AsSpan().ContainsAny('%', '_', '\\'))
        {
            return (input, false);
        }

        var sb = new StringBuilder(input.Length + 4);
        foreach (char c in input)
        {
            if (c is '%' or '_' or '\\')
            {
                sb.Append('\\');
            }
            sb.Append(c);
        }
        return (sb.ToString(), true);
    }

    private static string ResolveColumnName(
        CelExpr expr,
        IReadOnlyDictionary<string, string>? fieldMap,
        SqlDialect dialect)
    {
        string rawField = expr switch
        {
            IdentExpr id => id.Name,
            SelectExpr sel => sel.Field,
            _ => throw new NotSupportedException($"Expected field identifier or member selection, got {expr.GetType().Name}")
        };

        string fullPath = GetFullDotPath(expr);
        string resolved;

        if (fieldMap is not null)
        {
            if (fieldMap.TryGetValue(fullPath, out string? mappedFull))
                resolved = mappedFull;
            else if (fieldMap.TryGetValue(rawField, out string? mappedField))
                resolved = mappedField;
            else if (fieldMap.TryGetValue(ToSnakeCase(rawField), out string? mappedSnake))
                resolved = mappedSnake;
            else
                resolved = ToSnakeCase(rawField);
        }
        else
        {
            resolved = ToSnakeCase(rawField);
        }

        ValidateSqlIdentifier(resolved);
        return QuoteIdentifier(resolved, dialect);
    }

    private static string GetFullDotPath(CelExpr expr) => expr switch
    {
        IdentExpr id => id.Name,
        SelectExpr sel => $"{GetFullDotPath(sel.Operand)}.{sel.Field}",
        _ => string.Empty
    };

    private static string QuoteIdentifier(string identifier, SqlDialect dialect)
    {
        if (!identifier.Contains('.'))
        {
            return QuoteSegment(identifier, dialect);
        }

        string[] parts = identifier.Split('.');
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = QuoteSegment(parts[i], dialect);
        }
        return string.Join(".", parts);
    }

    private static string QuoteSegment(string segment, SqlDialect dialect) => dialect switch
    {
        SqlDialect.MySql or SqlDialect.Sqlite => $"`{segment}`",
        SqlDialect.PostgreSql or SqlDialect.Oracle => $"\"{segment}\"",
        SqlDialect.SqlServer => $"[{segment}]",
        _ => $"`{segment}`"
    };

    private static string BindParam(
        object? value,
        SqlDialect dialect,
        List<object?> parameters,
        Dictionary<string, object?> namedParams)
    {
        int idx = parameters.Count;
        parameters.Add(value);
        string paramName = $"p{idx}";
        namedParams[paramName] = value;

        return dialect switch
        {
            SqlDialect.MySql or SqlDialect.Sqlite => "?",
            SqlDialect.PostgreSql => $"${idx + 1}",
            SqlDialect.SqlServer => $"@p{idx}",
            SqlDialect.Oracle => $":p{idx}",
            _ => "?"
        };
    }

    private static bool IsNullLiteral(CelExpr expr) => expr is LiteralExpr { Value: null };

    private static object? ExtractLiteralValue(CelExpr expr) => expr switch
    {
        LiteralExpr lit => lit.Value,
        _ => throw new NotSupportedException($"Expected literal value in SQL predicate, got {expr.GetType().Name}")
    };
}
