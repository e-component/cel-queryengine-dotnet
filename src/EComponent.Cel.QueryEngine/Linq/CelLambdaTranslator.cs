using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using EComponent.Cel.QueryEngine.Sql;

namespace EComponent.Cel.QueryEngine.Linq;

/// <summary>
/// Translates strongly-typed C# LINQ Expression Trees (<see cref="Expression{TDelegate}"/>) into canonical
/// Google CEL (AIP-160) filter strings and AIP-157 FieldMask path lists.
/// </summary>
public static class CelLambdaTranslator
{
    /// <summary>
    /// Translates a strongly-typed C# predicate lambda (<c>x =&gt; x.Status == "ACTIVE" &amp;&amp; x.Total &gt;= 100</c>)
    /// into a canonical Google CEL (AIP-160) filter expression string.
    /// </summary>
    public static string TranslatePredicate<T>(
        Expression<Func<T, bool>> predicate,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        var paramScope = new Dictionary<ParameterExpression, string>
        {
            [predicate.Parameters[0]] = string.IsNullOrWhiteSpace(rootVarName) ? string.Empty : rootVarName.Trim()
        };

        return VisitNode(predicate.Body, paramScope, namingPolicy, fieldMap, isTopLevel: true);
    }

    /// <summary>
    /// Extracts AIP-157 FieldMask paths from a strongly-typed C# selector expression
    /// (e.g., <c>x =&gt; new { x.OrderId, x.Customer.Name, Items = x.Items.Select(i =&gt; i.Sku) }</c>).
    /// </summary>
    public static IReadOnlyList<string> ExtractFieldMaskPaths<T, TSelection>(
        Expression<Func<T, TSelection>> selector,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        ArgumentNullException.ThrowIfNull(selector);

        var paths = new List<string>();
        var paramScope = new Dictionary<ParameterExpression, string>
        {
            [selector.Parameters[0]] = string.Empty
        };

        CollectMaskPaths(selector.Body, paramScope, namingPolicy, fieldMap, paths);
        return paths.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Extracts a dot-separated CEL path from a strongly-typed property/collection selector
    /// (e.g., <c>o =&gt; o.Items</c> -&gt; <c>"items"</c> or <c>"order.items"</c>).
    /// </summary>
    public static string ExtractPropertyPath<TRoot, TProp>(
        Expression<Func<TRoot, TProp>> selector,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        ArgumentNullException.ThrowIfNull(selector);

        var paramScope = new Dictionary<ParameterExpression, string>
        {
            [selector.Parameters[0]] = string.IsNullOrWhiteSpace(rootVarName) ? string.Empty : rootVarName.Trim()
        };

        var body = StripConvert(selector.Body);
        if (body is MemberExpression member)
        {
            return BuildMemberPath(member, paramScope, namingPolicy, fieldMap);
        }

        throw new NotSupportedException($"Selector must be a property access expression, got: {selector.Body}");
    }

    private static void CollectMaskPaths(
        Expression expr,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap,
        List<string> results)
    {
        expr = StripConvert(expr);

        switch (expr)
        {
            case NewExpression newExpr:
                foreach (var arg in newExpr.Arguments)
                {
                    CollectMaskPaths(arg, paramScope, namingPolicy, fieldMap, results);
                }
                break;

            case MemberInitExpression initExpr:
                foreach (var binding in initExpr.Bindings)
                {
                    if (binding is MemberAssignment assignment)
                    {
                        CollectMaskPaths(assignment.Expression, paramScope, namingPolicy, fieldMap, results);
                    }
                }
                break;

            case NewArrayExpression arrayExpr:
                foreach (var elem in arrayExpr.Expressions)
                {
                    CollectMaskPaths(elem, paramScope, namingPolicy, fieldMap, results);
                }
                break;

            case MethodCallExpression callExpr when callExpr.Method.Name == nameof(Enumerable.Select) && callExpr.Arguments.Count == 2:
            {
                string collectionPrefix = VisitMemberOrPrefix(callExpr.Arguments[0], paramScope, namingPolicy, fieldMap);
                var lambda = UnwrapLambda(callExpr.Arguments[1]);
                if (lambda is not null && lambda.Parameters.Count == 1)
                {
                    var nestedScope = new Dictionary<ParameterExpression, string>(paramScope)
                    {
                        [lambda.Parameters[0]] = collectionPrefix
                    };
                    CollectMaskPaths(lambda.Body, nestedScope, namingPolicy, fieldMap, results);
                }
                break;
            }

            case MemberExpression memberExpr:
            {
                string path = BuildMemberPath(memberExpr, paramScope, namingPolicy, fieldMap);
                if (!string.IsNullOrEmpty(path))
                {
                    results.Add(path);
                }
                break;
            }

            default:
                throw new NotSupportedException($"Unsupported expression in FieldMask selector: {expr}");
        }
    }

    private static string VisitMemberOrPrefix(
        Expression expr,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        expr = StripConvert(expr);
        if (expr is MemberExpression memberExpr)
        {
            return BuildMemberPath(memberExpr, paramScope, namingPolicy, fieldMap);
        }
        if (expr is ParameterExpression paramExpr && paramScope.TryGetValue(paramExpr, out string? prefix))
        {
            return prefix;
        }
        throw new NotSupportedException($"Unsupported collection prefix in FieldMask selector: {expr}");
    }

    private static string VisitNode(
        Expression expr,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap,
        bool isTopLevel = false)
    {
        expr = StripConvert(expr);

        // If the entire subtree does not reference any lambda parameter, evaluate it via fast reflection!
        if (!ReferencesAnyParameter(expr, paramScope.Keys))
        {
            object? val = EvaluateConstant(expr);
            return FormatLiteral(val);
        }

        switch (expr)
        {
            case BinaryExpression bin:
                return VisitBinary(bin, paramScope, namingPolicy, fieldMap, isTopLevel);

            case UnaryExpression unary:
                return VisitUnary(unary, paramScope, namingPolicy, fieldMap);

            case ConditionalExpression cond:
            {
                string test = VisitNode(cond.Test, paramScope, namingPolicy, fieldMap);
                string ifTrue = VisitNode(cond.IfTrue, paramScope, namingPolicy, fieldMap);
                string ifFalse = VisitNode(cond.IfFalse, paramScope, namingPolicy, fieldMap);
                return isTopLevel ? $"{test} ? {ifTrue} : {ifFalse}" : $"({test} ? {ifTrue} : {ifFalse})";
            }

            case MethodCallExpression call:
                return VisitMethodCall(call, paramScope, namingPolicy, fieldMap);

            case MemberExpression member:
                return VisitMember(member, paramScope, namingPolicy, fieldMap);

            case IndexExpression indexExpr:
            {
                string target = VisitNode(indexExpr.Object!, paramScope, namingPolicy, fieldMap);
                string arg = VisitNode(indexExpr.Arguments[0], paramScope, namingPolicy, fieldMap);
                return $"{target}[{arg}]";
            }

            case ParameterExpression param:
                return paramScope.TryGetValue(param, out string? alias) && !string.IsNullOrEmpty(alias)
                    ? alias
                    : param.Name ?? "x";

            default:
                throw new NotSupportedException($"Unsupported LINQ expression node '{expr.NodeType}' ({expr}) in CEL translator.");
        }
    }

    private static string VisitBinary(
        BinaryExpression bin,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap,
        bool isTopLevel)
    {
        var leftStripped = StripConvert(bin.Left);

        // Handle Enum comparisons where C# compiler inserts Convert(x.EnumProp, Int32) == Constant(int)
        if ((leftStripped.Type.IsEnum || Nullable.GetUnderlyingType(leftStripped.Type)?.IsEnum == true) &&
            !ReferencesAnyParameter(bin.Right, paramScope.Keys))
        {
            var enumType = Nullable.GetUnderlyingType(leftStripped.Type) ?? leftStripped.Type;
            object? rawRight = EvaluateConstant(bin.Right);
            if (rawRight is not null)
            {
                string enumName = Enum.GetName(enumType, rawRight) ?? rawRight.ToString()!;
                string leftCel = VisitNode(leftStripped, paramScope, namingPolicy, fieldMap);
                string op = GetBinaryOp(bin.NodeType);
                return $"{leftCel} {op} {FormatLiteral(enumName)}";
            }
        }

        string left = VisitNode(bin.Left, paramScope, namingPolicy, fieldMap);
        string right = VisitNode(bin.Right, paramScope, namingPolicy, fieldMap);
        string operatorToken = GetBinaryOp(bin.NodeType);

        if (bin.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse)
        {
            string combined = $"{left} {operatorToken} {right}";
            return isTopLevel ? combined : $"({combined})";
        }

        return $"{left} {operatorToken} {right}";
    }

    private static string GetBinaryOp(ExpressionType nodeType) => nodeType switch
    {
        ExpressionType.Equal => "==",
        ExpressionType.NotEqual => "!=",
        ExpressionType.LessThan => "<",
        ExpressionType.LessThanOrEqual => "<=",
        ExpressionType.GreaterThan => ">",
        ExpressionType.GreaterThanOrEqual => ">=",
        ExpressionType.AndAlso => "&&",
        ExpressionType.OrElse => "||",
        ExpressionType.Add => "+",
        ExpressionType.Subtract => "-",
        ExpressionType.Multiply => "*",
        ExpressionType.Divide => "/",
        ExpressionType.Modulo => "%",
        _ => throw new NotSupportedException($"Unsupported binary operator '{nodeType}' in CEL translator.")
    };

    private static string VisitUnary(
        UnaryExpression unary,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        if (unary.NodeType == ExpressionType.Not)
        {
            var inner = StripConvert(unary.Operand);
            if (inner is BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse })
            {
                return $"!({VisitNode(inner, paramScope, namingPolicy, fieldMap, isTopLevel: true)})";
            }
            return $"!{VisitNode(inner, paramScope, namingPolicy, fieldMap)}";
        }

        if (unary.NodeType == ExpressionType.Negate)
        {
            return $"-{VisitNode(unary.Operand, paramScope, namingPolicy, fieldMap)}";
        }

        return VisitNode(unary.Operand, paramScope, namingPolicy, fieldMap);
    }

    private static string VisitMethodCall(
        MethodCallExpression call,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        // 1. CelFn.* static helper methods
        if (call.Method.DeclaringType == typeof(CelFn))
        {
            switch (call.Method.Name)
            {
                case nameof(CelFn.In):
                {
                    string target = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                    var items = EvaluateEnumerable(call.Arguments[1]);
                    return $"{target} in [{string.Join(", ", items.Select(FormatLiteral))}]";
                }

                case nameof(CelFn.Matches):
                {
                    string target = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                    string pattern = VisitNode(call.Arguments[1], paramScope, namingPolicy, fieldMap);
                    return $"{target}.matches({pattern})";
                }

                case nameof(CelFn.Has):
                {
                    string target = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                    return $"has({target})";
                }

                case nameof(CelFn.Size):
                {
                    string target = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                    return $"size({target})";
                }

                case nameof(CelFn.Exists):
                case nameof(CelFn.ExistsOne):
                case nameof(CelFn.All):
                    return TranslateComprehension(
                        call.Arguments[0],
                        call.Arguments[1],
                        call.Method.Name switch
                        {
                            nameof(CelFn.Exists) => "exists",
                            nameof(CelFn.ExistsOne) => "exists_one",
                            _ => "all"
                        },
                        paramScope,
                        namingPolicy,
                        fieldMap);
            }
        }

        // 2. Regex.IsMatch(x.Prop, pattern)
        if (call.Method.DeclaringType == typeof(System.Text.RegularExpressions.Regex) &&
            call.Method.Name == nameof(System.Text.RegularExpressions.Regex.IsMatch) &&
            call.Arguments.Count >= 2)
        {
            string target = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
            string pattern = VisitNode(call.Arguments[1], paramScope, namingPolicy, fieldMap);
            return $"{target}.matches({pattern})";
        }

        // 3. String instance & static methods
        if (call.Method.DeclaringType == typeof(string))
        {
            if (call.Object is not null && call.Arguments.Count == 1)
            {
                string target = VisitNode(call.Object, paramScope, namingPolicy, fieldMap);
                string arg = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);

                return call.Method.Name switch
                {
                    nameof(string.Contains) => $"{target}.contains({arg})",
                    nameof(string.StartsWith) => $"{target}.startsWith({arg})",
                    nameof(string.EndsWith) => $"{target}.endsWith({arg})",
                    nameof(string.Equals) => $"{target} == {arg}",
                    _ => throw new NotSupportedException($"Unsupported string method '{call.Method.Name}' in CEL translator.")
                };
            }

            if (call.Object is null && call.Arguments.Count == 1 &&
                call.Method.Name is nameof(string.IsNullOrEmpty) or nameof(string.IsNullOrWhiteSpace))
            {
                string target = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                return $"{target} == \"\"";
            }
        }

        // 4. Dictionary / List indexer get_Item("key")
        if (call.Method.Name == "get_Item" && call.Object is not null && call.Arguments.Count == 1)
        {
            string target = VisitNode(call.Object, paramScope, namingPolicy, fieldMap);
            string key = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
            return $"{target}[{key}]";
        }

        // 5. Enumerable.Any / Enumerable.All / Enumerable.Count / Enumerable.Contains
        if (call.Method.DeclaringType == typeof(Enumerable) || call.Method.DeclaringType == typeof(Queryable))
        {
            if (call.Method.Name is nameof(Enumerable.Any) or nameof(Enumerable.All))
            {
                if (call.Arguments.Count == 1)
                {
                    string col = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                    return $"size({col}) > 0";
                }
                if (call.Arguments.Count == 2)
                {
                    return TranslateComprehension(
                        call.Arguments[0],
                        call.Arguments[1],
                        call.Method.Name == nameof(Enumerable.Any) ? "exists" : "all",
                        paramScope,
                        namingPolicy,
                        fieldMap);
                }
            }

            if (call.Method.Name == nameof(Enumerable.Count) && call.Arguments.Count == 1)
            {
                string col = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                return $"size({col})";
            }

            if (call.Method.Name == nameof(Enumerable.Contains) && call.Arguments.Count == 2)
            {
                if (!ReferencesAnyParameter(call.Arguments[0], paramScope.Keys) &&
                    ReferencesAnyParameter(call.Arguments[1], paramScope.Keys))
                {
                    string target = VisitNode(call.Arguments[1], paramScope, namingPolicy, fieldMap);
                    var items = EvaluateEnumerable(call.Arguments[0]);
                    return $"{target} in [{string.Join(", ", items.Select(FormatLiteral))}]";
                }

                string collection = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
                string element = VisitNode(call.Arguments[1], paramScope, namingPolicy, fieldMap);
                return $"{element} in {collection}";
            }
        }

        // 6. Instance collection .Contains(...)
        if (call.Method.Name == "Contains" && call.Object is not null && call.Arguments.Count == 1)
        {
            if (!ReferencesAnyParameter(call.Object, paramScope.Keys) &&
                ReferencesAnyParameter(call.Arguments[0], paramScope.Keys))
            {
                string target = VisitNode(call.Object is not null ? call.Arguments[0] : call.Arguments[0], paramScope, namingPolicy, fieldMap);
                var items = EvaluateEnumerable(call.Object!);
                return $"{target} in [{string.Join(", ", items.Select(FormatLiteral))}]";
            }

            string collection = VisitNode(call.Object, paramScope, namingPolicy, fieldMap);
            string element = VisitNode(call.Arguments[0], paramScope, namingPolicy, fieldMap);
            return $"{element} in {collection}";
        }

        throw new NotSupportedException($"Unsupported method call '{call.Method.DeclaringType?.Name}.{call.Method.Name}' in CEL translator.");
    }

    private static string TranslateComprehension(
        Expression collectionExpr,
        Expression predicateArg,
        string macroName,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        string collectionPath = VisitNode(collectionExpr, paramScope, namingPolicy, fieldMap);
        var lambda = UnwrapLambda(predicateArg)
            ?? throw new NotSupportedException($"Comprehension '{macroName}' requires a lambda expression argument.");

        var itemParam = lambda.Parameters[0];
        string itemVarName = string.IsNullOrWhiteSpace(itemParam.Name) ? "item" : itemParam.Name;

        var childScope = new Dictionary<ParameterExpression, string>(paramScope)
        {
            [itemParam] = itemVarName
        };

        string predicateCel = VisitNode(lambda.Body, childScope, namingPolicy, fieldMap, isTopLevel: true);
        return $"{collectionPath}.{macroName}({itemVarName}, {predicateCel})";
    }

    private static string VisitMember(
        MemberExpression member,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        if (member.Expression is not null && ReferencesAnyParameter(member.Expression, paramScope.Keys))
        {
            if ((member.Member.Name == nameof(string.Length) && member.Expression.Type == typeof(string)) ||
                (member.Member.Name is "Count" or "Length" && typeof(IEnumerable).IsAssignableFrom(member.Expression.Type)))
            {
                string target = VisitNode(member.Expression, paramScope, namingPolicy, fieldMap);
                return $"size({target})";
            }

            if (Nullable.GetUnderlyingType(member.Expression.Type) is not null)
            {
                if (member.Member.Name == "HasValue")
                {
                    return $"has({VisitNode(member.Expression, paramScope, namingPolicy, fieldMap)})";
                }
                if (member.Member.Name == "Value")
                {
                    return VisitNode(member.Expression, paramScope, namingPolicy, fieldMap);
                }
            }
        }

        return BuildMemberPath(member, paramScope, namingPolicy, fieldMap);
    }

    private static string BuildMemberPath(
        MemberExpression member,
        IDictionary<ParameterExpression, string> paramScope,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        var segments = new List<string>();
        Expression? current = member;

        while (current is not null)
        {
            current = StripConvert(current);
            if (current is MemberExpression m)
            {
                if (m.Expression is not null &&
                    Nullable.GetUnderlyingType(m.Expression.Type) is not null &&
                    m.Member.Name == "Value")
                {
                    current = m.Expression;
                    continue;
                }

                segments.Add(FormatMemberName(m.Member, namingPolicy, fieldMap));
                current = m.Expression;
            }
            else if (current is ParameterExpression p)
            {
                if (paramScope.TryGetValue(p, out string? prefix) && !string.IsNullOrEmpty(prefix))
                {
                    segments.Add(prefix);
                }
                break;
            }
            else
            {
                break;
            }
        }

        segments.Reverse();
        return string.Join(".", segments);
    }

    private static string FormatMemberName(
        MemberInfo member,
        CelNamingPolicy namingPolicy,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        if (fieldMap is not null && fieldMap.TryGetValue(member.Name, out string? mapped))
        {
            return mapped;
        }

        var jsonAttr = member.GetCustomAttribute<JsonPropertyNameAttribute>();
        if (jsonAttr is not null && !string.IsNullOrWhiteSpace(jsonAttr.Name))
        {
            return jsonAttr.Name;
        }

        return namingPolicy switch
        {
            CelNamingPolicy.CamelCase => ToCamelCase(member.Name),
            CelNamingPolicy.SnakeCase => CelSqlTranslator.ToSnakeCase(member.Name),
            _ => member.Name
        };
    }

    public static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
        {
            return name;
        }

        Span<char> chars = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
        name.AsSpan().CopyTo(chars);
        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }
            bool hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                break;
            }
            chars[i] = char.ToLowerInvariant(chars[i]);
        }
        return new string(chars);
    }

    private static Expression StripConvert(Expression expr)
    {
        while (expr is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.Quote } u)
        {
            expr = u.Operand;
        }
        return expr;
    }

    private static LambdaExpression? UnwrapLambda(Expression expr)
        => StripConvert(expr) as LambdaExpression;

    private static bool ReferencesAnyParameter(Expression? expr, ICollection<ParameterExpression> parameters)
    {
        if (expr is null || parameters.Count == 0) return false;
        var checker = new ParameterReferenceVisitor(parameters);
        checker.Visit(expr);
        return checker.Found;
    }

    /// <summary>
    /// Evaluates parameter-free constant / closure-captured subtrees via direct reflection (<c>FieldInfo</c>/<c>PropertyInfo</c>),
    /// avoiding ~150 µs <c>LambdaExpression.Compile().DynamicInvoke()</c> IL generation overhead per captured variable.
    /// </summary>
    private static object? EvaluateConstant(Expression expr)
    {
        if (TryEvaluateConstantFast(expr, out object? fastVal))
        {
            return fastVal;
        }
        var lambda = Expression.Lambda(expr);
        return lambda.Compile(preferInterpretation: true).DynamicInvoke();
    }

    private static bool TryEvaluateConstantFast(Expression? expr, out object? value)
    {
        switch (expr)
        {
            case null:
                value = null;
                return true;

            case ConstantExpression constExpr:
                value = constExpr.Value;
                return true;

            case MemberExpression memberExpr:
            {
                object? target = null;
                if (memberExpr.Expression is not null && !TryEvaluateConstantFast(memberExpr.Expression, out target))
                {
                    value = null;
                    return false;
                }
                if (memberExpr.Member is FieldInfo fi)
                {
                    value = fi.GetValue(target);
                    return true;
                }
                if (memberExpr.Member is PropertyInfo pi && pi.GetIndexParameters().Length == 0)
                {
                    value = pi.GetValue(target);
                    return true;
                }
                value = null;
                return false;
            }

            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conv:
            {
                if (!TryEvaluateConstantFast(conv.Operand, out object? inner))
                {
                    value = null;
                    return false;
                }
                if (inner is null)
                {
                    value = null;
                    return true;
                }
                Type targetType = Nullable.GetUnderlyingType(conv.Type) ?? conv.Type;
                if (targetType.IsInstanceOfType(inner))
                {
                    value = inner;
                    return true;
                }
                if (targetType.IsEnum)
                {
                    value = Enum.ToObject(targetType, inner);
                    return true;
                }
                if (inner is IConvertible && typeof(IConvertible).IsAssignableFrom(targetType))
                {
                    value = Convert.ChangeType(inner, targetType, CultureInfo.InvariantCulture);
                    return true;
                }
                value = null;
                return false;
            }

            case NewArrayExpression { NodeType: ExpressionType.NewArrayInit } newArr:
            {
                Type elemType = newArr.Type.GetElementType()!;
                Array arr = Array.CreateInstance(elemType, newArr.Expressions.Count);
                for (int i = 0; i < newArr.Expressions.Count; i++)
                {
                    if (!TryEvaluateConstantFast(newArr.Expressions[i], out object? item))
                    {
                        value = null;
                        return false;
                    }
                    arr.SetValue(item, i);
                }
                value = arr;
                return true;
            }

            case BinaryExpression { NodeType: ExpressionType.ArrayIndex } arrIdx:
            {
                if (TryEvaluateConstantFast(arrIdx.Left, out object? arrObj) &&
                    arrObj is Array arr &&
                    TryEvaluateConstantFast(arrIdx.Right, out object? idxObj) &&
                    idxObj is not null)
                {
                    value = arr.GetValue(Convert.ToInt32(idxObj, CultureInfo.InvariantCulture));
                    return true;
                }
                value = null;
                return false;
            }

            default:
                value = null;
                return false;
        }
    }

    private static IReadOnlyList<object?> EvaluateEnumerable(Expression expr)
    {
        var raw = EvaluateConstant(expr);
        if (raw is IEnumerable enumerable and not string)
        {
            var list = new List<object?>();
            foreach (var item in enumerable)
            {
                list.Add(item);
            }
            return list;
        }
        return Array.Empty<object?>();
    }

    public static string FormatLiteral(object? value)
    {
        return value switch
        {
            null => "null",
            bool b => b ? "true" : "false",
            string s => EscapeCelString(s),
            char c => EscapeCelString(c.ToString()),
            ulong ul => $"{ul.ToString(CultureInfo.InvariantCulture)}u",
            uint ui => $"{ui.ToString(CultureInfo.InvariantCulture)}u",
            DateTimeOffset dto => EscapeCelString(dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
            DateTime dt => EscapeCelString(dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)),
            Enum e => EscapeCelString(e.ToString()),
            float f => f.ToString("G", CultureInfo.InvariantCulture),
            double d => d.ToString("G", CultureInfo.InvariantCulture),
            decimal m => m.ToString("G", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => EscapeCelString(value.ToString() ?? string.Empty)
        };
    }

    private static string EscapeCelString(string input)
    {
        var sb = new StringBuilder(input.Length + 2);
        sb.Append('"');
        foreach (char c in input)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private sealed class ParameterReferenceVisitor(ICollection<ParameterExpression> targets) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (targets.Contains(node))
            {
                Found = true;
            }
            return base.VisitParameter(node);
        }
    }
}
