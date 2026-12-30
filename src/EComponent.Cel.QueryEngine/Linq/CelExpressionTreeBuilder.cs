using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using EComponent.Cel.QueryEngine.Ast;
using EComponent.Cel.QueryEngine.Evaluators;

namespace EComponent.Cel.QueryEngine.Linq;

/// <summary>
/// Compiles Google CEL (AIP-160) filter expressions directly into strongly-typed .NET LINQ Expression Trees
/// (<see cref="Expression{TDelegate}"/>) for Entity Framework Core (<see cref="IQueryable{T}"/>) and in-memory collections.
/// <para>
/// Literals are emitted as closure-wrapped member accesses (<c>ConstantBox&lt;T&gt;.Value</c>) rather than raw
/// <see cref="ConstantExpression"/> nodes so Entity Framework Core parameterizes every query value (<c>@__Value_0</c>)
/// and reuses a single compiled SQL plan in <c>CompiledQueryCache</c>.
/// </para>
/// </summary>
public static class CelExpressionTreeBuilder
{
    private sealed class ConstantBox<T>(T value)
    {
        public T Value { get; } = value;
    }

    // Unload-safe per-Type bounded LRU delegate cache (never pins dynamic AssemblyLoadContexts)
    private static readonly ConditionalWeakTable<Type, BoundedLruCache<string, Delegate>> CompiledPredicateCache = new();
    private static readonly ConditionalWeakTable<Type, IReadOnlyDictionary<string, PropertyInfo>> PropertyLookupCache = new();

    public static IQueryable<T> ApplyCelFilter<T>(
        this IQueryable<T> query,
        string? filter,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return query;
        }
        var predicate = CompilePredicate<T>(filter, fieldMap);
        return query.Where(predicate);
    }

    public static IQueryable<T> ApplyCelFilter<T>(
        this IQueryable<T> query,
        string? filter,
        CelCompiler? compiler)
        => query.ApplyCelFilter(filter, compiler?.FieldMap);

    public static IEnumerable<T> ApplyCelFilter<T>(
        this IEnumerable<T> source,
        string? filter,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return source;
        }

        var typeCache = CompiledPredicateCache.GetValue(
            typeof(T),
            static _ => new BoundedLruCache<string, Delegate>(512, StringComparer.Ordinal));

        string cacheKey = BuildCacheKey(filter, fieldMap);
        var cachedFn = (Func<T, bool>)typeCache.GetOrAdd(
            cacheKey,
            _ => CompilePredicate<T>(filter, fieldMap).Compile());

        return source.Where(cachedFn);
    }

    public static Expression<Func<T, bool>> CompilePredicate<T>(
        string filter,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        var ast = CelParser.ParseCached(filter);
        var param = Expression.Parameter(typeof(T), "x");
        var scope = new Dictionary<string, ParameterExpression>(StringComparer.OrdinalIgnoreCase)
        {
            ["x"] = param
        };
        var body = BuildExpression(ast, param, typeof(T), fieldMap, scope);
        if (body.Type != typeof(bool))
        {
            body = Expression.Convert(body, typeof(bool));
        }
        return Expression.Lambda<Func<T, bool>>(body, param);
    }

    private static string BuildCacheKey(string filter, IReadOnlyDictionary<string, string>? fieldMap)
    {
        string trimmed = filter.Trim();
        if (fieldMap is null || fieldMap.Count == 0)
        {
            return trimmed;
        }

        var sb = new StringBuilder(trimmed.Length + fieldMap.Count * 16);
        sb.Append(trimmed);
        foreach (var kv in fieldMap.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value);
        }
        return sb.ToString();
    }

    private static Expression WrapParameterizedConstant(object? rawValue, Type targetType)
    {
        // Keep null as Expression.Constant(null, targetType) so EF Core emits `IS NULL` / `IS NOT NULL`
        if (rawValue is null)
        {
            return Expression.Constant(null, targetType);
        }

        Type nonNullTarget = Nullable.GetUnderlyingType(targetType) ?? targetType;
        object converted = CoerceLiteral(rawValue, nonNullTarget);
        Type boxType = typeof(ConstantBox<>).MakeGenericType(targetType);
        object boxInstance = Activator.CreateInstance(boxType, [converted])!;
        PropertyInfo valueProp = boxType.GetProperty(nameof(ConstantBox<object>.Value))!;
        return Expression.Property(Expression.Constant(boxInstance, boxType), valueProp);
    }

    private static object CoerceLiteral(object rawValue, Type nonNullTarget)
    {
        if (nonNullTarget.IsInstanceOfType(rawValue))
        {
            return rawValue;
        }

        if (nonNullTarget.IsEnum)
        {
            if (rawValue is string enumStr)
            {
                return Enum.Parse(nonNullTarget, enumStr, ignoreCase: true);
            }
            return Enum.ToObject(nonNullTarget, rawValue);
        }

        if (nonNullTarget == typeof(Guid) && rawValue is string guidStr)
        {
            return Guid.Parse(guidStr);
        }

        if (nonNullTarget == typeof(DateTimeOffset) && rawValue is string dtoStr)
        {
            return DateTimeOffset.Parse(dtoStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        if (nonNullTarget == typeof(DateTime) && rawValue is string dtStr)
        {
            return DateTime.Parse(dtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        return Convert.ChangeType(rawValue, nonNullTarget, CultureInfo.InvariantCulture);
    }

    private static Expression BuildExpression(
        CelExpr expr,
        ParameterExpression rootParam,
        Type rootType,
        IReadOnlyDictionary<string, string>? fieldMap,
        IDictionary<string, ParameterExpression> scope)
    {
        switch (expr)
        {
            case LiteralExpr lit:
                return WrapParameterizedConstant(lit.Value, lit.Value?.GetType() ?? typeof(object));

            case IdentExpr id:
                if (scope.TryGetValue(id.Name, out var scopedParam))
                {
                    return scopedParam;
                }
                return ResolveProperty(rootParam, rootType, id.Name, fieldMap);

            case SelectExpr sel:
                return ResolveSelectProperty(sel, rootParam, rootType, fieldMap, scope);

            case IndexExpr idx:
                return BuildIndexExpression(idx, rootParam, rootType, fieldMap, scope);

            case UnaryExpr { Operator: "!_" } u:
                return Expression.Not(BuildExpression(u.Operand, rootParam, rootType, fieldMap, scope));

            case UnaryExpr { Operator: "-_" } u:
                return Expression.Negate(BuildExpression(u.Operand, rootParam, rootType, fieldMap, scope));

            case ConditionalExpr cond:
            {
                var test = BuildExpression(cond.Condition, rootParam, rootType, fieldMap, scope);
                var ifTrue = BuildExpression(cond.TrueBranch, rootParam, rootType, fieldMap, scope);
                var ifFalse = cond.FalseBranch is LiteralExpr falseLit
                    ? WrapParameterizedConstant(falseLit.Value, ifTrue.Type)
                    : AlignTypes(ifTrue, BuildExpression(cond.FalseBranch, rootParam, rootType, fieldMap, scope));
                return Expression.Condition(test, ifTrue, ifFalse);
            }

            case BinaryExpr bin:
                return BuildBinary(bin, rootParam, rootType, fieldMap, scope);

            case CallExpr call:
                return BuildCall(call, rootParam, rootType, fieldMap, scope);

            default:
                throw new NotSupportedException($"Unsupported CEL expression node in LINQ Expression Tree builder: {expr.GetType().Name}");
        }
    }

    private static Expression BuildIndexExpression(
        IndexExpr idx,
        ParameterExpression rootParam,
        Type rootType,
        IReadOnlyDictionary<string, string>? fieldMap,
        IDictionary<string, ParameterExpression> scope)
    {
        var target = BuildExpression(idx.Operand, rootParam, rootType, fieldMap, scope);
        if (target.Type.IsArray)
        {
            var indexArg = idx.Index is LiteralExpr litIdx
                ? WrapParameterizedConstant(litIdx.Value, typeof(int))
                : AlignTypes(Expression.Constant(0), BuildExpression(idx.Index, rootParam, rootType, fieldMap, scope));
            return Expression.ArrayIndex(target, indexArg);
        }

        var indexer = target.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => p.GetIndexParameters().Length == 1);
        if (indexer is not null)
        {
            Type keyType = indexer.GetIndexParameters()[0].ParameterType;
            var keyArg = idx.Index is LiteralExpr litKey
                ? WrapParameterizedConstant(litKey.Value, keyType)
                : AlignTypes(Expression.Default(keyType), BuildExpression(idx.Index, rootParam, rootType, fieldMap, scope));
            return Expression.Property(target, indexer, keyArg);
        }

        var elemType = GetElementType(target.Type);
        if (elemType is not null)
        {
            var indexArg = idx.Index is LiteralExpr litIdx
                ? WrapParameterizedConstant(litIdx.Value, typeof(int))
                : AlignTypes(Expression.Constant(0), BuildExpression(idx.Index, rootParam, rootType, fieldMap, scope));
            var elementAt = typeof(Enumerable)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(Enumerable.ElementAt) && m.GetParameters().Length == 2)
                .MakeGenericMethod(elemType);
            return Expression.Call(elementAt, target, indexArg);
        }

        throw new NotSupportedException($"Cannot apply indexer to type '{target.Type.Name}'.");
    }

    private static Expression BuildBinary(
        BinaryExpr bin,
        ParameterExpression rootParam,
        Type rootType,
        IReadOnlyDictionary<string, string>? fieldMap,
        IDictionary<string, ParameterExpression> scope)
    {
        switch (bin.Operator)
        {
            case "_&&_":
                return Expression.AndAlso(
                    BuildExpression(bin.Left, rootParam, rootType, fieldMap, scope),
                    BuildExpression(bin.Right, rootParam, rootType, fieldMap, scope));

            case "_||_":
                return Expression.OrElse(
                    BuildExpression(bin.Left, rootParam, rootType, fieldMap, scope),
                    BuildExpression(bin.Right, rootParam, rootType, fieldMap, scope));

            case "@in":
            {
                var left = BuildExpression(bin.Left, rootParam, rootType, fieldMap, scope);
                if (bin.Right is ListExpr listExpr)
                {
                    if (listExpr.Elements.Count == 0)
                    {
                        return Expression.Constant(false);
                    }

                    // When all elements are literals, emit `Enumerable.Contains(typedArrayWrapper.Value, left)`
                    // which EF Core translates into a compact parameterized SQL `IN (...)` clause!
                    if (listExpr.Elements.All(static e => e is LiteralExpr { Value: not null }))
                    {
                        Type itemType = left.Type;
                        Type nonNullItem = Nullable.GetUnderlyingType(itemType) ?? itemType;
                        Array typedArr = Array.CreateInstance(itemType, listExpr.Elements.Count);
                        for (int i = 0; i < listExpr.Elements.Count; i++)
                        {
                            var raw = ((LiteralExpr)listExpr.Elements[i]).Value!;
                            object coerced = CoerceLiteral(raw, nonNullItem);
                            typedArr.SetValue(coerced, i);
                        }
                        var arrayExpr = WrapParameterizedConstant(typedArr, typedArr.GetType());
                        var containsMethod = typeof(Enumerable)
                            .GetMethods(BindingFlags.Static | BindingFlags.Public)
                            .First(m => m.Name == nameof(Enumerable.Contains) && m.GetParameters().Length == 2)
                            .MakeGenericMethod(itemType);
                        return Expression.Call(containsMethod, arrayExpr, left);
                    }

                    Expression? combined = null;
                    foreach (var el in listExpr.Elements)
                    {
                        var right = el is LiteralExpr litEl
                            ? WrapParameterizedConstant(litEl.Value, left.Type)
                            : AlignTypes(left, BuildExpression(el, rootParam, rootType, fieldMap, scope));
                        var eq = Expression.Equal(left, right);
                        combined = combined is null ? eq : Expression.OrElse(combined, eq);
                    }
                    return combined ?? Expression.Constant(false);
                }

                var rightCollection = BuildExpression(bin.Right, rootParam, rootType, fieldMap, scope);
                var elemType = GetElementType(rightCollection.Type);
                if (elemType is not null)
                {
                    var containsMethod = typeof(Enumerable)
                        .GetMethods(BindingFlags.Static | BindingFlags.Public)
                        .First(m => m.Name == nameof(Enumerable.Contains) && m.GetParameters().Length == 2)
                        .MakeGenericMethod(elemType);
                    var alignedLeft = left.Type == elemType ? left : Expression.Convert(left, elemType);
                    return Expression.Call(containsMethod, rightCollection, alignedLeft);
                }

                throw new NotSupportedException("Right-hand side of 'in' must be a list literal or enumerable property.");
            }

            default:
            {
                Expression left;
                Expression right;

                if (bin.Right is LiteralExpr rightLit && bin.Left is not LiteralExpr)
                {
                    left = BuildExpression(bin.Left, rootParam, rootType, fieldMap, scope);
                    right = WrapParameterizedConstant(rightLit.Value, left.Type);
                }
                else if (bin.Left is LiteralExpr leftLit && bin.Right is not LiteralExpr)
                {
                    right = BuildExpression(bin.Right, rootParam, rootType, fieldMap, scope);
                    left = WrapParameterizedConstant(leftLit.Value, right.Type);
                }
                else
                {
                    left = BuildExpression(bin.Left, rootParam, rootType, fieldMap, scope);
                    right = AlignTypes(left, BuildExpression(bin.Right, rootParam, rootType, fieldMap, scope));
                }

                return bin.Operator switch
                {
                    "_==_" => Expression.Equal(left, right),
                    "_!=_" => Expression.NotEqual(left, right),
                    "_<_" => Expression.LessThan(left, right),
                    "_<=_" => Expression.LessThanOrEqual(left, right),
                    "_>_" => Expression.GreaterThan(left, right),
                    "_>=_" => Expression.GreaterThanOrEqual(left, right),
                    "_+_" => left.Type == typeof(string)
                        ? Expression.Call(typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!, left, right)
                        : Expression.Add(left, right),
                    "_-_" => Expression.Subtract(left, right),
                    "_*_" => Expression.Multiply(left, right),
                    "_/_" => Expression.Divide(left, right),
                    "_%_" => Expression.Modulo(left, right),
                    _ => throw new NotSupportedException($"Unsupported binary operator '{bin.Operator}'")
                };
            }
        }
    }

    private static Expression BuildCall(
        CallExpr call,
        ParameterExpression rootParam,
        Type rootType,
        IReadOnlyDictionary<string, string>? fieldMap,
        IDictionary<string, ParameterExpression> scope)
    {
        // Global functions: has(x.field), size(x.items), contains(x.str, sub), startsWith, endsWith
        if (call.Target is null)
        {
            if (call.Function == "has" && call.Args.Count == 1)
            {
                var target = BuildExpression(call.Args[0], rootParam, rootType, fieldMap, scope);
                if (target.Type == typeof(string))
                {
                    var isNullOrEmpty = typeof(string).GetMethod(nameof(string.IsNullOrEmpty), [typeof(string)])!;
                    return Expression.Not(Expression.Call(isNullOrEmpty, target));
                }
                if (!target.Type.IsValueType || Nullable.GetUnderlyingType(target.Type) is not null)
                {
                    return Expression.NotEqual(target, Expression.Constant(null, target.Type));
                }
                return Expression.Constant(true);
            }

            if (call.Function == "size" && call.Args.Count == 1)
            {
                return BuildSizeExpression(BuildExpression(call.Args[0], rootParam, rootType, fieldMap, scope));
            }

            if (call.Args.Count == 2 && call.Function is "contains" or "startsWith" or "endsWith")
            {
                var target = BuildExpression(call.Args[0], rootParam, rootType, fieldMap, scope);
                var arg = call.Args[1] is LiteralExpr strLit
                    ? WrapParameterizedConstant(strLit.Value, typeof(string))
                    : BuildExpression(call.Args[1], rootParam, rootType, fieldMap, scope);
                if (target.Type == typeof(string))
                {
                    return BuildNullSafeStringCall(target, call.Function, arg);
                }
            }
        }

        // Receiver methods: str.contains / startsWith / endsWith / matches / size(), collection.exists / exists_one / all
        if (call.Target is not null)
        {
            if (call.Function == "size" && call.Args.Count == 0)
            {
                return BuildSizeExpression(BuildExpression(call.Target, rootParam, rootType, fieldMap, scope));
            }

            if (call.Function is "exists" or "all" or "exists_one" or "existsOne" &&
                call.Args.Count == 2 &&
                call.Args[0] is IdentExpr iterIdent)
            {
                var collectionExpr = BuildExpression(call.Target, rootParam, rootType, fieldMap, scope);
                var elemType = GetElementType(collectionExpr.Type)
                    ?? throw new NotSupportedException($"Cannot apply '{call.Function}' comprehension to non-collection type '{collectionExpr.Type.Name}'.");

                var itemParam = Expression.Parameter(elemType, iterIdent.Name);
                var childScope = new Dictionary<string, ParameterExpression>(scope, StringComparer.OrdinalIgnoreCase)
                {
                    [iterIdent.Name] = itemParam
                };

                var bodyExpr = BuildExpression(call.Args[1], rootParam, rootType, fieldMap, childScope);
                if (bodyExpr.Type != typeof(bool))
                {
                    bodyExpr = Expression.Convert(bodyExpr, typeof(bool));
                }

                var lambda = Expression.Lambda(bodyExpr, itemParam);

                if (call.Function is "exists_one" or "existsOne")
                {
                    var countMethod = typeof(Enumerable)
                        .GetMethods(BindingFlags.Static | BindingFlags.Public)
                        .First(m => m.Name == nameof(Enumerable.Count) && m.GetParameters().Length == 2)
                        .MakeGenericMethod(elemType);
                    return Expression.Equal(Expression.Call(countMethod, collectionExpr, lambda), Expression.Constant(1));
                }

                string linqMethodName = call.Function == "exists" ? nameof(Enumerable.Any) : nameof(Enumerable.All);
                var linqMethod = typeof(Enumerable)
                    .GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .First(m => m.Name == linqMethodName && m.GetParameters().Length == 2)
                    .MakeGenericMethod(elemType);

                return Expression.Call(linqMethod, collectionExpr, lambda);
            }

            if (call.Args.Count == 1)
            {
                var target = BuildExpression(call.Target, rootParam, rootType, fieldMap, scope);
                var arg = call.Args[0] is LiteralExpr strLit
                    ? WrapParameterizedConstant(strLit.Value, typeof(string))
                    : BuildExpression(call.Args[0], rootParam, rootType, fieldMap, scope);

                if (target.Type == typeof(string))
                {
                    if (call.Function == "matches")
                    {
                        var safeMatchesMethod = typeof(CelFn).GetMethod(nameof(CelFn.Matches), [typeof(string), typeof(string)])!;
                        return Expression.Call(safeMatchesMethod, target, arg);
                    }

                    if (call.Function is "contains" or "startsWith" or "endsWith")
                    {
                        return BuildNullSafeStringCall(target, call.Function, arg);
                    }
                }
            }
        }

        throw new NotSupportedException($"Unsupported CEL method call '{call.Function}' in LINQ translator.");
    }

    private static Expression BuildNullSafeStringCall(Expression target, string celFn, Expression arg)
    {
        string methodName = celFn switch
        {
            "contains" => nameof(string.Contains),
            "startsWith" => nameof(string.StartsWith),
            "endsWith" => nameof(string.EndsWith),
            _ => throw new NotSupportedException($"Unsupported string function '{celFn}'.")
        };

        var method = typeof(string).GetMethod(methodName, [typeof(string)])!;
        var notNull = Expression.NotEqual(target, Expression.Constant(null, typeof(string)));
        var callExpr = Expression.Call(target, method, arg);
        return Expression.AndAlso(notNull, callExpr);
    }

    private static Expression BuildSizeExpression(Expression target)
    {
        if (target.Type == typeof(string))
        {
            return Expression.Condition(
                Expression.Equal(target, Expression.Constant(null, typeof(string))),
                Expression.Constant(0),
                Expression.Property(target, nameof(string.Length)));
        }
        if (target.Type.IsArray)
        {
            return Expression.ArrayLength(target);
        }
        var countProp = target.Type.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
        if (countProp is not null && countProp.PropertyType == typeof(int))
        {
            return Expression.Property(target, countProp);
        }
        var elemType = GetElementType(target.Type);
        if (elemType is not null)
        {
            var countMethod = typeof(Enumerable)
                .GetMethods(BindingFlags.Static | BindingFlags.Public)
                .First(m => m.Name == nameof(Enumerable.Count) && m.GetParameters().Length == 1)
                .MakeGenericMethod(elemType);
            return Expression.Call(countMethod, target);
        }
        throw new NotSupportedException($"Cannot compute CEL size() for type '{target.Type.Name}'.");
    }

    private static Type? GetElementType(Type collectionType)
    {
        if (collectionType == typeof(string)) return null;
        if (collectionType.IsArray) return collectionType.GetElementType();
        if (collectionType.IsGenericType && collectionType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return collectionType.GetGenericArguments()[0];
        }
        var enumIface = collectionType.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        return enumIface?.GetGenericArguments()[0];
    }

    private static Expression ResolveSelectProperty(
        SelectExpr sel,
        ParameterExpression rootParam,
        Type rootType,
        IReadOnlyDictionary<string, string>? fieldMap,
        IDictionary<string, ParameterExpression> scope)
    {
        if (sel.Operand is IdentExpr ident)
        {
            if (scope.TryGetValue(ident.Name, out var scopedParam))
            {
                return ResolveProperty(scopedParam, scopedParam.Type, sel.Field, fieldMap);
            }

            // Support root alias prefix like `order.status` where `order` is the entity alias
            var directProp = FindProperty(rootType, ident.Name);
            if (directProp is null)
            {
                return ResolveProperty(rootParam, rootType, sel.Field, fieldMap);
            }
        }

        var parent = BuildExpression(sel.Operand, rootParam, rootType, fieldMap, scope);
        return ResolveProperty(parent, parent.Type, sel.Field, fieldMap);
    }

    private static Expression ResolveProperty(
        Expression instance,
        Type type,
        string fieldName,
        IReadOnlyDictionary<string, string>? fieldMap)
    {
        string targetName = fieldName;
        if (fieldMap is not null && fieldMap.TryGetValue(fieldName, out string? mapped))
        {
            targetName = mapped;
        }

        var prop = FindProperty(type, targetName) ?? FindProperty(type, fieldName);
        if (prop is null)
        {
            throw new InvalidOperationException($"Property '{fieldName}' (mapped: '{targetName}') was not found on type '{type.Name}'.");
        }
        return Expression.Property(instance, prop);
    }

    internal static PropertyInfo? FindProperty(Type type, string name)
    {
        var map = PropertyLookupCache.GetValue(type, BuildPropertyLookup);
        if (map.TryGetValue(name, out var direct))
        {
            return direct;
        }
        string stripped = name.Replace("_", string.Empty).Replace("-", string.Empty);
        return map.TryGetValue(stripped, out var normalized) ? normalized : null;
    }

    private static IReadOnlyDictionary<string, PropertyInfo> BuildPropertyLookup(Type type)
    {
        var dict = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0) continue;
            dict.TryAdd(prop.Name, prop);
            dict.TryAdd(prop.Name.Replace("_", string.Empty), prop);

            var jsonAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
            if (jsonAttr is not null && !string.IsNullOrWhiteSpace(jsonAttr.Name))
            {
                dict.TryAdd(jsonAttr.Name, prop);
                dict.TryAdd(jsonAttr.Name.Replace("_", string.Empty).Replace("-", string.Empty), prop);
            }
        }
        return dict;
    }

    private static Expression AlignTypes(Expression left, Expression right)
    {
        if (left.Type == right.Type) return right;
        if (right is ConstantExpression { Value: null })
        {
            return Expression.Constant(null, left.Type);
        }
        var targetType = Nullable.GetUnderlyingType(left.Type) ?? left.Type;
        if (right is ConstantExpression constExpr && constExpr.Value is not null)
        {
            object converted = CoerceLiteral(constExpr.Value, targetType);
            return WrapParameterizedConstant(converted, left.Type);
        }
        return Expression.Convert(right, left.Type);
    }
}
