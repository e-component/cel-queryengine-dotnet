using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using EComponent.Cel.QueryEngine.Ast;

namespace EComponent.Cel.QueryEngine.Evaluators;

/// <summary>
/// Compile-time proof token returned by <see cref="ObjectCelEvaluator.RegisterGraphType{T}"/>
/// proving that <typeparamref name="T"/> and its reachable DAG were cold-registered at startup.
/// </summary>
public readonly struct GraphTypeToken<T>
{
    internal Type RootType { get; }
    internal GraphTypeToken(Type rootType) => RootType = rootType;
}

/// <summary>
/// High-performance, unload-safe Google CEL (AIP-160) evaluator, Copy-on-Write deep graph pruner,
/// and AIP-157 FieldMask projector for native .NET POCO / Record / Struct object graphs.
/// <para>
/// Architecture:
/// 1. Tier 1 (AST Cache): 16-shard <see cref="BoundedLruCache{TKey, TValue}"/> via <see cref="CelParser.ParseCached"/>.
/// 2. Tier 2 (Structural &amp; Topology Cache): <see cref="ConditionalWeakTable{TKey, TValue}"/> keyed by <see cref="Type"/>
///    so dynamically loaded plugin assemblies (<c>AssemblyLoadContext</c>) and generic permutations are never pinned in memory.
/// 3. Lazy Zero-Allocation Root Scope: Resolves only the specific root properties referenced by the CEL AST on demand,
///    avoiding per-item dictionary allocations and avoiding invoking unreferenced property getters.
/// </para>
/// </summary>
public static class ObjectCelEvaluator
{
#if CEL_STRICT_COLD_LOAD
    public const bool StrictColdLoadOnly = true;
#else
    public const bool StrictColdLoadOnly = false;
#endif

    internal sealed record MemberAccessor(
        string CanonicalName,
        Type MemberType,
        Func<object, object?> Getter,
        Action<object, object?>? Setter,
        MemberInfo RawMember
    );

    internal sealed class NodeTypeMetadata
    {
        public required IReadOnlyDictionary<string, MemberAccessor> AccessorsByAlias { get; init; }
        public required IReadOnlyList<MemberAccessor> CanonicalMembers { get; init; }
        public required Func<object, object> ShallowClone { get; init; }
        public required Func<object> CreateZeroed { get; init; }
        public required Func<IEnumerable<object?>, object>? CollectionRebuilder { get; init; }
        public bool IsColdRegistered { get; set; }
    }

    private readonly struct ObjectEvalScope(
        object root,
        NodeTypeMetadata? rootMeta,
        string rootVarName,
        Dictionary<string, object?>? locals = null)
    {
        public object Root { get; } = root;
        public NodeTypeMetadata? RootMeta { get; } = rootMeta;
        public string RootVarName { get; } = rootVarName;
        public Dictionary<string, object?>? Locals { get; } = locals;

        public bool ContainsExplicitBinding(string name)
        {
            if (Locals is not null && Locals.ContainsKey(name)) return true;
            if (name is "payload" or "doc") return true;
            if (!string.IsNullOrEmpty(RootVarName) && string.Equals(name, RootVarName, StringComparison.Ordinal)) return true;
            if (Root is IDictionary dict) return dict.Contains(name);
            return RootMeta is not null && RootMeta.AccessorsByAlias.ContainsKey(name);
        }

        public bool TryResolveRaw(string name, out object? value)
        {
            if (Locals is not null && Locals.TryGetValue(name, out value))
            {
                return true;
            }

            if (name is "payload" or "doc" ||
                (!string.IsNullOrEmpty(RootVarName) && string.Equals(name, RootVarName, StringComparison.Ordinal)))
            {
                value = Root;
                return true;
            }

            if (Root is IDictionary<string, object?> genericDict)
            {
                if (genericDict.TryGetValue(name, out value)) return true;
                if (name.Contains('_') && genericDict.TryGetValue(name.Replace('_', '-'), out value)) return true;
                foreach (var kv in genericDict)
                {
                    if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = kv.Value;
                        return true;
                    }
                }
                value = null;
                return false;
            }

            if (Root is IDictionary dict)
            {
                if (dict.Contains(name))
                {
                    value = dict[name];
                    return true;
                }
                if (name.Contains('_'))
                {
                    string hyph = name.Replace('_', '-');
                    if (dict.Contains(hyph))
                    {
                        value = dict[hyph];
                        return true;
                    }
                }
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key is string ks && string.Equals(ks, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = entry.Value;
                        return true;
                    }
                }
                value = null;
                return false;
            }

            if (RootMeta is not null && RootMeta.AccessorsByAlias.TryGetValue(name, out var accessor))
            {
                value = accessor.Getter(Root);
                return true;
            }

            value = null;
            return false;
        }

        public Dictionary<string, object?> CreateMutableLocals()
        {
            return Locals is not null
                ? new Dictionary<string, object?>(Locals, StringComparer.Ordinal)
                : new Dictionary<string, object?>(4, StringComparer.Ordinal);
        }

        public ObjectEvalScope WithLocals(Dictionary<string, object?> childLocals)
            => new(Root, RootMeta, RootVarName, childLocals);
    }

    // Tier 2: Unload-safe ConditionalWeakTable caches (never pin dynamic AssemblyLoadContexts!)
    private static readonly ConditionalWeakTable<Type, NodeTypeMetadata> StructuralCache = new();
    private static readonly ConditionalWeakTable<Type, ConditionalWeakTable<Type, Action<object, object>>> TransformCache = new();

    private static readonly Func<object, object> MemberwiseCloneDelegate = CompileMemberwiseClone();
    private static readonly AsyncLocal<bool> StrictColdLoadOverride = new();

    /// <summary>
    /// Allows unit tests to toggle StrictColdLoadOnly enforcement for the current async execution flow
    /// (in addition to compile-time <c>#define CEL_STRICT_COLD_LOAD</c>).
    /// </summary>
    public static void SetStrictColdLoadOnlyForTesting(bool strict) => StrictColdLoadOverride.Value = strict;

    private static bool IsStrictColdLoadActive => StrictColdLoadOnly || StrictColdLoadOverride.Value;

    /// <summary>
    /// Cold-Load startup registration: recursively traverses <typeparamref name="T"/> and all reachable types in its DAG
    /// (cycle-safe), compiling all property/field getters, setters, factories, and collection rebuilders ahead of time.
    /// </summary>
    public static GraphTypeToken<T> RegisterGraphType<T>()
    {
        RegisterGraphTypes(typeof(T));
        return new GraphTypeToken<T>(typeof(T));
    }

    /// <summary>
    /// Cold-Load startup registration for one or more root <see cref="Type"/>s and their reachable DAGs.
    /// </summary>
    public static void RegisterGraphTypes(params Type[] rootTypes)
    {
        var visited = new HashSet<Type>();
        foreach (var t in rootTypes)
        {
            if (t is not null)
            {
                RegisterTypeDagRecursive(t, visited);
            }
        }
    }

    private static void RegisterTypeDagRecursive(Type type, HashSet<Type> visited)
    {
        Type effective = Nullable.GetUnderlyingType(type) ?? type;
        if (effective.IsPrimitive || effective == typeof(string) || effective == typeof(decimal) ||
            effective == typeof(DateTime) || effective == typeof(DateTimeOffset) || effective == typeof(TimeSpan) ||
            effective == typeof(Guid) || effective == typeof(object) || effective.IsEnum)
        {
            return;
        }

        if (effective.IsArray)
        {
            BuildAndStoreMetadata(effective, isCold: true);
            RegisterTypeDagRecursive(effective.GetElementType()!, visited);
            return;
        }

        if (!visited.Add(effective))
        {
            return;
        }

        var meta = BuildAndStoreMetadata(effective, isCold: true);

        if (effective.IsGenericType)
        {
            foreach (var ga in effective.GetGenericArguments())
            {
                RegisterTypeDagRecursive(ga, visited);
            }
        }

        foreach (var member in meta.CanonicalMembers)
        {
            RegisterTypeDagRecursive(member.MemberType, visited);
        }
    }

    /// <summary>
    /// Evaluates a Google CEL boolean filter against a Cold-Registered <typeparamref name="T"/> using its compile-time <see cref="GraphTypeToken{T}"/>.
    /// </summary>
    public static bool EvaluateTypedObject<T>(GraphTypeToken<T> token, string filter, string rootVarName, T target)
    {
        _ = token;
        return EvaluateObjectCore(filter, rootVarName, target);
    }

    /// <summary>
    /// Evaluates a Google CEL boolean filter against a Cold-Registered <typeparamref name="T"/> using its compile-time <see cref="GraphTypeToken{T}"/>.
    /// </summary>
    public static bool EvaluateObject<T>(GraphTypeToken<T> token, string filter, string rootVarName, T target)
    {
        _ = token;
        return EvaluateObjectCore(filter, rootVarName, target);
    }

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use EvaluateObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public static bool EvaluateObject<T>(string filter, string rootVarName, T target)
        => EvaluateObjectCore(filter, rootVarName, target);

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use EvaluateObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public static bool EvaluateObject<T>(T target, string filter)
        => EvaluateObjectCore(filter, string.Empty, target);

    private static bool EvaluateObjectCore<T>(string filter, string rootVarName, T target)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }
        if (target is null)
        {
            throw new ArgumentNullException(nameof(target), "Cannot evaluate CEL filter on a null root object.");
        }
        var result = QueryObjectCore(filter, rootVarName, target);
        return result is true;
    }

    public static object? QueryTypedObject<T>(GraphTypeToken<T> token, string expression, string rootVarName, T target)
    {
        _ = token;
        return QueryObjectCore(expression, rootVarName, target);
    }

    public static object? QueryObject<T>(GraphTypeToken<T> token, string expression, string rootVarName, T target)
    {
        _ = token;
        return QueryObjectCore(expression, rootVarName, target);
    }

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use QueryObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public static object? QueryObject<T>(string expression, string rootVarName, T target)
        => QueryObjectCore(expression, rootVarName, target);

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use QueryObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public static object? QueryObject<T>(T target, string expression)
        => QueryObjectCore(expression, string.Empty, target);

    private static object? QueryObjectCore<T>(string expression, string rootVarName, T target)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new ArgumentException("CEL expression cannot be empty.", nameof(expression));
        }
        if (target is null)
        {
            throw new ArgumentNullException(nameof(target), "Cannot query a null root object.");
        }

        var ast = CelParser.ParseCached(expression);
        var scope = CreateLazyRootScope(target, rootVarName);
        return EvalObjectAst(ast, scope);
    }

    public static IReadOnlyList<T> FilterObjects<T>(
        IEnumerable<T> items,
        string itemVarName,
        string celPredicate,
        string mode)
        => FilterObjects(items, itemVarName, celPredicate, IsNonMatchMode(mode));

    /// <summary>
    /// Filters a strongly-typed <see cref="IEnumerable{T}"/> in-memory using a Google CEL predicate
    /// over each element's native object graph without JSON serialization or per-item dictionary allocations.
    /// </summary>
    public static IReadOnlyList<T> FilterObjects<T>(
        IEnumerable<T> items,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrWhiteSpace(celPredicate))
        {
            return items.ToList();
        }

        string effectiveVar = string.IsNullOrWhiteSpace(itemVarName) ? "item" : itemVarName.Trim();
        var ast = CelParser.ParseCached(celPredicate);
        var results = items is ICollection<T> col ? new List<T>(col.Count) : new List<T>();

        Type? lastType = null;
        NodeTypeMetadata? cachedMeta = null;

        foreach (var item in items)
        {
            if (item is null) continue;

            object boxed = item;
            NodeTypeMetadata? itemMeta = null;
            if (boxed is not IDictionary)
            {
                Type runtimeType = boxed.GetType();
                if (!ReferenceEquals(runtimeType, lastType))
                {
                    lastType = runtimeType;
                    cachedMeta = GetOrBuildTypeMetadata(runtimeType);
                }
                itemMeta = cachedMeta;
            }

            var scope = new ObjectEvalScope(boxed, itemMeta, effectiveVar);
            bool matched = CelRuntimeHelpers.ToBool(EvalObjectAst(ast, scope));
            if (nonMatchComplement)
            {
                matched = !matched;
            }
            if (matched)
            {
                results.Add(item);
            }
        }

        return results;
    }

    public static T FilterGraphObject<T>(
        T root,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        string mode)
        => FilterGraphObject(root, collectionPath, itemVarName, celPredicate, IsNonMatchMode(mode));

    /// <summary>
    /// Prunes a nested collection deep inside a native .NET object graph along <paramref name="collectionPath"/>
    /// (e.g. <c>"order.items"</c> or <c>"customer.addresses"</c>) using Copy-on-Write spine cloning.
    /// The caller's original <paramref name="root"/> instance is never mutated.
    /// </summary>
    public static T FilterGraphObject<T>(
        T root,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
    {
        if (root is null) return root;
        if (string.IsNullOrWhiteSpace(collectionPath))
        {
            throw new ArgumentException("collectionPath cannot be empty for FilterGraphObject; use FilterObjects for top-level collections.", nameof(collectionPath));
        }

        var parts = collectionPath.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        var rootMeta = GetOrBuildTypeMetadata(root.GetType());
        if (parts.Length > 1 && !rootMeta.AccessorsByAlias.ContainsKey(parts[0]))
        {
            // Strip optional root alias prefix (e.g. "order.items" -> "items")
            parts = parts[1..];
        }

        return (T)CowFilterPath(root, parts, 0, itemVarName, celPredicate, nonMatchComplement)!;
    }

    private static bool IsNonMatchMode(string? mode) =>
        string.Equals(mode?.Trim(), "NON_MATCH", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode?.Trim(), "COMPLEMENT", StringComparison.OrdinalIgnoreCase);

    private static object? CowFilterPath(
        object? current,
        string[] parts,
        int index,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement)
    {
        if (current is null) return null;

        var meta = GetOrBuildTypeMetadata(current.GetType());
        string seg = parts[index];
        if (!meta.AccessorsByAlias.TryGetValue(seg, out var accessor))
        {
            throw new InvalidOperationException($"Property or field '{seg}' not found on type '{current.GetType().Name}'.");
        }
        if (accessor.Setter is null)
        {
            throw new InvalidOperationException($"Property or field '{accessor.CanonicalName}' on type '{current.GetType().Name}' cannot be mutated even on a Copy-on-Write clone.");
        }

        object cloned = meta.ShallowClone(current);
        object? childValue = accessor.Getter(current);

        if (index == parts.Length - 1)
        {
            if (childValue is null) return cloned;
            if (childValue is not IEnumerable enumerable || childValue is string)
            {
                throw new InvalidOperationException($"Target path '{string.Join(".", parts)}' on '{current.GetType().Name}' is not a collection.");
            }

            string effectiveVar = string.IsNullOrWhiteSpace(itemVarName) ? "item" : itemVarName.Trim();
            var ast = string.IsNullOrWhiteSpace(celPredicate) ? null : CelParser.ParseCached(celPredicate);
            var surviving = new List<object?>();

            Type? lastType = null;
            NodeTypeMetadata? cachedElemMeta = null;

            foreach (var elem in enumerable)
            {
                if (ast is null)
                {
                    surviving.Add(elem);
                    continue;
                }
                if (elem is null) continue;

                NodeTypeMetadata? elemMeta = null;
                if (elem is not IDictionary)
                {
                    Type rt = elem.GetType();
                    if (!ReferenceEquals(rt, lastType))
                    {
                        lastType = rt;
                        cachedElemMeta = GetOrBuildTypeMetadata(rt);
                    }
                    elemMeta = cachedElemMeta;
                }

                var scope = new ObjectEvalScope(elem, elemMeta, effectiveVar);
                bool matched = CelRuntimeHelpers.ToBool(EvalObjectAst(ast, scope));
                if (nonMatchComplement) matched = !matched;
                if (matched)
                {
                    surviving.Add(elem);
                }
            }

            var propCollectionMeta = GetOrBuildTypeMetadata(accessor.MemberType);
            var rebuilder = propCollectionMeta.CollectionRebuilder
                ?? GetOrBuildTypeMetadata(childValue.GetType()).CollectionRebuilder
                ?? (items => items.ToList());

            object rebuiltCollection = rebuilder(surviving);
            accessor.Setter(cloned, rebuiltCollection);
            return cloned;
        }

        object? updatedChild = CowFilterPath(childValue, parts, index + 1, itemVarName, celPredicate, nonMatchComplement);
        accessor.Setter(cloned, updatedChild);
        return cloned;
    }

    /// <summary>
    /// Applies an AIP-157 FieldMask (<paramref name="maskPaths"/>, e.g. <c>["orderId", "customer.name", "items.sku"]</c>)
    /// to a native .NET POCO / Record graph using Copy-on-Write semantics, returning a new <typeparamref name="T"/>
    /// with only masked paths retained and unmasked properties set to <c>default</c>—leaving <paramref name="source"/> untouched.
    /// </summary>
    public static T ApplyObjectFieldMask<T>(T source, IEnumerable<string>? maskPaths)
    {
        if (source is null || maskPaths is null) return source;
        var pathList = maskPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).Select(static p => p.Trim()).ToList();
        if (pathList.Count == 0 || pathList.Contains("*"))
        {
            return source;
        }

        var maskTree = BuildMaskTree(pathList);
        return (T)CowApplyMask(source, maskTree)!;
    }

    private static Dictionary<string, List<string>> BuildMaskTree(IEnumerable<string> paths)
    {
        var tree = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in paths)
        {
            int dot = p.IndexOf('.');
            string head = dot < 0 ? p : p[..dot];
            if (!tree.TryGetValue(head, out var subList))
            {
                subList = [];
                tree[head] = subList;
            }
            if (dot >= 0 && dot + 1 < p.Length)
            {
                subList.Add(p[(dot + 1)..]);
            }
        }
        return tree;
    }

    private static object? CowApplyMask(object? current, Dictionary<string, List<string>> maskTree)
    {
        if (current is null) return null;
        Type type = current.GetType();

        if (type.IsPrimitive || current is string or decimal or DateTime or DateTimeOffset or TimeSpan or Guid or Enum)
        {
            return current;
        }

        var meta = GetOrBuildTypeMetadata(type);

        if (current is IEnumerable enumerable && current is not IDictionary)
        {
            var maskedItems = new List<object?>();
            foreach (var elem in enumerable)
            {
                maskedItems.Add(CowApplyMask(elem, maskTree));
            }
            if (meta.CollectionRebuilder is not null)
            {
                return meta.CollectionRebuilder(maskedItems);
            }
            return maskedItems;
        }

        object maskedClone = meta.CreateZeroed();

        foreach (var (headKey, subPaths) in maskTree)
        {
            if (!meta.AccessorsByAlias.TryGetValue(headKey, out var accessor) || accessor.Setter is null)
            {
                continue;
            }

            object? srcVal = accessor.Getter(current);
            if (srcVal is null) continue;

            if (subPaths.Count == 0)
            {
                accessor.Setter(maskedClone, srcVal);
            }
            else
            {
                var subTree = BuildMaskTree(subPaths);
                object? maskedChild = CowApplyMask(srcVal, subTree);
                if (maskedChild is IEnumerable childEnum && maskedChild is not string && accessor.MemberType != maskedChild.GetType())
                {
                    var propMeta = GetOrBuildTypeMetadata(accessor.MemberType);
                    if (propMeta.CollectionRebuilder is not null)
                    {
                        maskedChild = propMeta.CollectionRebuilder(childEnum.Cast<object?>());
                    }
                }
                accessor.Setter(maskedClone, maskedChild);
            }
        }

        return maskedClone;
    }

    /// <summary>
    /// Transforms a <typeparamref name="TSource"/> instance into a new <typeparamref name="TTarget"/> instance
    /// using a single compiled <see cref="Expression.Block(IEnumerable{Expression})"/> cached in a nested
    /// <see cref="ConditionalWeakTable{TKey, TValue}"/> (zero boxing on matching value-type properties).
    /// </summary>
    public static TTarget TransformObject<TSource, TTarget>(TSource source)
        where TSource : class
        where TTarget : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var srcMeta = GetOrBuildTypeMetadata(typeof(TSource));
        var tgtMeta = GetOrBuildTypeMetadata(typeof(TTarget));

        var innerTable = TransformCache.GetOrCreateValue(typeof(TSource));
        if (!innerTable.TryGetValue(typeof(TTarget), out var copier))
        {
            copier = CompileTransformationBlock(typeof(TSource), srcMeta, typeof(TTarget), tgtMeta);
            innerTable.AddOrUpdate(typeof(TTarget), copier);
        }

        var target = (TTarget)tgtMeta.CreateZeroed();
        copier(source, target);
        return target;
    }

    private static Action<object, object> CompileTransformationBlock(
        Type srcType,
        NodeTypeMetadata srcMeta,
        Type tgtType,
        NodeTypeMetadata tgtMeta)
    {
        var srcObjParam = Expression.Parameter(typeof(object), "srcObj");
        var tgtObjParam = Expression.Parameter(typeof(object), "tgtObj");
        var srcVar = Expression.Variable(srcType, "src");
        var tgtVar = Expression.Variable(tgtType, "tgt");

        var statements = new List<Expression>
        {
            Expression.Assign(srcVar, Expression.Convert(srcObjParam, srcType)),
            Expression.Assign(tgtVar, Expression.Convert(tgtObjParam, tgtType))
        };

        var fallbackActions = new List<Action<object, object>>();

        foreach (var tgtMember in tgtMeta.CanonicalMembers)
        {
            if (tgtMember.Setter is null) continue;
            if (!srcMeta.AccessorsByAlias.TryGetValue(tgtMember.CanonicalName, out var srcMember) ||
                !tgtMember.MemberType.IsAssignableFrom(srcMember.MemberType))
            {
                continue;
            }

            Expression? readExpr = srcMember.RawMember switch
            {
                PropertyInfo sp => Expression.Property(srcVar, sp),
                FieldInfo sf => Expression.Field(srcVar, sf),
                _ => null
            };
            if (readExpr is null) continue;
            if (readExpr.Type != tgtMember.MemberType)
            {
                readExpr = Expression.Convert(readExpr, tgtMember.MemberType);
            }

            if (tgtMember.RawMember is PropertyInfo tp && tp.GetSetMethod(nonPublic: true) is MethodInfo setMethod)
            {
                statements.Add(Expression.Call(tgtVar, setMethod, readExpr));
            }
            else if (tgtMember.RawMember is FieldInfo tf && !tf.IsInitOnly)
            {
                statements.Add(Expression.Assign(Expression.Field(tgtVar, tf), readExpr));
            }
            else
            {
                var getter = srcMember.Getter;
                var setter = tgtMember.Setter;
                fallbackActions.Add((s, t) => setter(t, getter(s)));
            }
        }

        Action<object, object>? compiledBlock = statements.Count > 2
            ? Expression.Lambda<Action<object, object>>(
                Expression.Block([srcVar, tgtVar], statements),
                srcObjParam,
                tgtObjParam).Compile()
            : null;

        if (fallbackActions.Count == 0)
        {
            return compiledBlock ?? (static (_, _) => { });
        }

        return (src, tgt) =>
        {
            compiledBlock?.Invoke(src, tgt);
            foreach (var fb in fallbackActions)
            {
                fb(src, tgt);
            }
        };
    }

    private static ObjectEvalScope CreateLazyRootScope(object root, string rootVarName)
    {
        string trimmedVar = string.IsNullOrWhiteSpace(rootVarName) ? string.Empty : rootVarName.Trim();
        NodeTypeMetadata? meta = root is IDictionary ? null : GetOrBuildTypeMetadata(root.GetType());
        return new ObjectEvalScope(root, meta, trimmedVar);
    }

    private static object? EvalObjectAst(CelExpr expr, in ObjectEvalScope scope)
    {
        switch (expr)
        {
            case LiteralExpr lit:
                return lit.Value;

            case IdentExpr id:
                return scope.TryResolveRaw(id.Name, out var val) ? NormalizeValue(val) : null;

            case SelectExpr sel:
            {
                var parent = EvalObjectAstRaw(sel.Operand, in scope);
                return NormalizeValue(ResolveObjectMember(parent, sel.Field));
            }

            case IndexExpr idx:
            {
                var parent = EvalObjectAstRaw(idx.Operand, in scope);
                var keyOrIdx = EvalObjectAst(idx.Index, in scope);
                return NormalizeValue(ResolveObjectIndex(parent, keyOrIdx));
            }

            case ListExpr list:
            {
                var evaluated = new List<object?>(list.Elements.Count);
                foreach (var el in list.Elements)
                {
                    evaluated.Add(EvalObjectAst(el, in scope));
                }
                return evaluated;
            }

            case MapExpr map:
            {
                var dict = new Dictionary<string, object?>(map.Entries.Count, StringComparer.Ordinal);
                foreach (var (kExpr, vExpr) in map.Entries)
                {
                    string key = Convert.ToString(EvalObjectAst(kExpr, in scope), CultureInfo.InvariantCulture) ?? string.Empty;
                    dict[key] = EvalObjectAst(vExpr, in scope);
                }
                return dict;
            }

            case UnaryExpr { Operator: "!_" } u:
                return !CelRuntimeHelpers.ToBool(EvalObjectAst(u.Operand, in scope));

            case UnaryExpr { Operator: "-_" } u:
            {
                var v = EvalObjectAst(u.Operand, in scope);
                if (v is long l) return -l;
                if (v is int i) return -i;
                if (v is decimal m) return -m;
                if (v is double d) return -d;
                return -Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }

            case ConditionalExpr cond:
                return CelRuntimeHelpers.ToBool(EvalObjectAst(cond.Condition, in scope))
                    ? EvalObjectAst(cond.TrueBranch, in scope)
                    : EvalObjectAst(cond.FalseBranch, in scope);

            case BinaryExpr bin:
                return EvalBinary(bin, in scope);

            case CallExpr call:
                return EvalCall(call, in scope);

            default:
                throw new NotSupportedException($"Unsupported AST node in ObjectCelEvaluator: {expr.GetType().Name}");
        }
    }

    private static object? EvalObjectAstRaw(CelExpr expr, in ObjectEvalScope scope)
    {
        if (expr is IdentExpr id)
        {
            return scope.TryResolveRaw(id.Name, out var v) ? v : null;
        }
        if (expr is SelectExpr sel)
        {
            var parent = EvalObjectAstRaw(sel.Operand, in scope);
            return ResolveObjectMember(parent, sel.Field);
        }
        if (expr is IndexExpr idx)
        {
            var parent = EvalObjectAstRaw(idx.Operand, in scope);
            var indexVal = EvalObjectAst(idx.Index, in scope);
            return ResolveObjectIndex(parent, indexVal);
        }
        return EvalObjectAst(expr, in scope);
    }

    private static object? ResolveObjectMember(object? target, string field)
    {
        if (target is null) return null;

        if (target is IDictionary<string, object?> genericDict)
        {
            if (genericDict.TryGetValue(field, out var direct)) return direct;
            if (field.Contains('_') && genericDict.TryGetValue(field.Replace('_', '-'), out var hyph)) return hyph;
            foreach (var kv in genericDict)
            {
                if (string.Equals(kv.Key, field, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
            return null;
        }

        if (target is IDictionary dict)
        {
            if (dict.Contains(field)) return dict[field];
            if (field.Contains('_'))
            {
                string hyph = field.Replace('_', '-');
                if (dict.Contains(hyph)) return dict[hyph];
            }
            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is string ks && string.Equals(ks, field, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Value;
                }
            }
            return null;
        }

        var meta = GetOrBuildTypeMetadata(target.GetType());
        if (meta.AccessorsByAlias.TryGetValue(field, out var accessor))
        {
            return accessor.Getter(target);
        }

        return null;
    }

    private static object? ResolveObjectIndex(object? target, object? keyOrIndex)
    {
        if (target is null || keyOrIndex is null) return null;

        if (target is IDictionary dict)
        {
            if (dict.Contains(keyOrIndex)) return dict[keyOrIndex];
            string keyStr = Convert.ToString(keyOrIndex, CultureInfo.InvariantCulture) ?? string.Empty;
            if (dict.Contains(keyStr)) return dict[keyStr];
            foreach (DictionaryEntry entry in dict)
            {
                if (string.Equals(Convert.ToString(entry.Key, CultureInfo.InvariantCulture), keyStr, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Value;
                }
            }
            return null;
        }

        // Handle IReadOnlyDictionary<TKey, TValue> (such as Dictionary<string, string> cast to IReadOnlyDictionary)
        Type targetType = target.GetType();
        if (keyOrIndex is string propKey)
        {
            var strIndexer = targetType.GetProperty("Item", [typeof(string)]);
            if (strIndexer is not null)
            {
                var tryGet = targetType.GetMethod("TryGetValue", [typeof(string), strIndexer.PropertyType.MakeByRefType()]);
                if (tryGet is not null)
                {
                    object?[] args = [propKey, null];
                    if ((bool)tryGet.Invoke(target, args)!)
                    {
                        return args[1];
                    }
                    return null;
                }
            }
            return ResolveObjectMember(target, propKey);
        }

        int idx = Convert.ToInt32(keyOrIndex, CultureInfo.InvariantCulture);
        if (target is IList list)
        {
            return idx >= 0 && idx < list.Count ? list[idx] : null;
        }
        if (target is IEnumerable enumerable)
        {
            return idx >= 0 ? enumerable.Cast<object?>().ElementAtOrDefault(idx) : null;
        }
        return null;
    }

    private static object? EvalBinary(BinaryExpr bin, in ObjectEvalScope scope)
    {
        if (bin.Operator == "_&&_")
            return CelRuntimeHelpers.ToBool(EvalObjectAst(bin.Left, in scope)) && CelRuntimeHelpers.ToBool(EvalObjectAst(bin.Right, in scope));
        if (bin.Operator == "_||_")
            return CelRuntimeHelpers.ToBool(EvalObjectAst(bin.Left, in scope)) || CelRuntimeHelpers.ToBool(EvalObjectAst(bin.Right, in scope));

        var left = EvalObjectAst(bin.Left, in scope);
        var right = bin.Operator == "@in" ? EvalObjectAstRaw(bin.Right, in scope) : EvalObjectAst(bin.Right, in scope);

        return bin.Operator switch
        {
            "_==_" => CelRuntimeHelpers.AreEqual(left, right),
            "_!=_" => !CelRuntimeHelpers.AreEqual(left, right),
            "_<_" => CelRuntimeHelpers.CompareValues(left, right) < 0,
            "_<=_" => CelRuntimeHelpers.CompareValues(left, right) <= 0,
            "_>_" => CelRuntimeHelpers.CompareValues(left, right) > 0,
            "_>=_" => CelRuntimeHelpers.CompareValues(left, right) >= 0,
            "@in" => CelRuntimeHelpers.EvalIn(left, right, NormalizeValue),
            "_+_" => CelRuntimeHelpers.EvalAdd(left, right),
            "_-_" => CelRuntimeHelpers.EvalSubtract(left, right),
            "_*_" => CelRuntimeHelpers.EvalMultiply(left, right),
            "_/_" => CelRuntimeHelpers.EvalDivide(left, right),
            "_%_" => CelRuntimeHelpers.EvalModulo(left, right),
            _ => throw new NotSupportedException($"Unsupported binary operator '{bin.Operator}'")
        };
    }

    private static object? EvalCall(CallExpr call, in ObjectEvalScope scope)
    {
        if (call.Target is null)
        {
            if (call.Function == "size" && call.Args.Count == 1)
            {
                return ComputeSize(EvalObjectAstRaw(call.Args[0], in scope));
            }
            if (call.Function == "has" && call.Args.Count == 1)
            {
                return EvalObjectAstRaw(call.Args[0], in scope) is not null;
            }

            var evaluatedArgs = new object?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                evaluatedArgs[i] = EvalObjectAst(call.Args[i], in scope);
            }
            if (CelRuntimeHelpers.TryEvalGlobalFunction(call.Function, evaluatedArgs, out var globalRes))
            {
                return globalRes;
            }
        }

        // Namespace-style calls: datetime.now(), base64.encode(x), math.greatest(a, b)
        if (call.Target is IdentExpr nsIdent && !scope.ContainsExplicitBinding(nsIdent.Name))
        {
            var nsArgs = new object?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                nsArgs[i] = EvalObjectAst(call.Args[i], in scope);
            }
            if (CelRuntimeHelpers.TryEvalNamespaceFunction(nsIdent.Name, call.Function, nsArgs, out var nsRes))
            {
                return nsRes;
            }
        }

        // 2-arg comprehensions: .all, .exists, .exists_one, .filter, .map
        if (call.Target is not null && call.Args.Count == 2 && call.Args[0] is IdentExpr iterIdent)
        {
            var items = ToEnumerableList(EvalObjectAstRaw(call.Target, in scope));
            string varName = iterIdent.Name;
            var bodyExpr = call.Args[1];
            var childLocals = scope.CreateMutableLocals();
            var childScope = scope.WithLocals(childLocals);

            switch (call.Function)
            {
                case "all":
                {
                    foreach (var item in items)
                    {
                        childLocals[varName] = item;
                        if (!CelRuntimeHelpers.ToBool(EvalObjectAst(bodyExpr, in childScope))) return false;
                    }
                    return true;
                }
                case "exists":
                {
                    foreach (var item in items)
                    {
                        childLocals[varName] = item;
                        if (CelRuntimeHelpers.ToBool(EvalObjectAst(bodyExpr, in childScope))) return true;
                    }
                    return false;
                }
                case "exists_one" or "existsOne":
                {
                    int matches = 0;
                    foreach (var item in items)
                    {
                        childLocals[varName] = item;
                        if (CelRuntimeHelpers.ToBool(EvalObjectAst(bodyExpr, in childScope)) && ++matches > 1)
                        {
                            return false;
                        }
                    }
                    return matches == 1;
                }
                case "filter":
                {
                    var filtered = new List<object?>();
                    foreach (var item in items)
                    {
                        childLocals[varName] = item;
                        if (CelRuntimeHelpers.ToBool(EvalObjectAst(bodyExpr, in childScope))) filtered.Add(item);
                    }
                    return filtered;
                }
                case "map":
                {
                    var mapped = new List<object?>(items.Count);
                    foreach (var item in items)
                    {
                        childLocals[varName] = item;
                        mapped.Add(EvalObjectAst(bodyExpr, in childScope));
                    }
                    return mapped;
                }
            }
        }

        // 3-arg filtered map: .map(x, pred, transform)
        if (call.Target is not null && call.Function == "map" && call.Args.Count == 3 && call.Args[0] is IdentExpr mapIdent)
        {
            var items = ToEnumerableList(EvalObjectAstRaw(call.Target, in scope));
            string varName = mapIdent.Name;
            var predExpr = call.Args[1];
            var transformExpr = call.Args[2];
            var childLocals = scope.CreateMutableLocals();
            var childScope = scope.WithLocals(childLocals);
            var mapped = new List<object?>();

            foreach (var item in items)
            {
                childLocals[varName] = item;
                if (CelRuntimeHelpers.ToBool(EvalObjectAst(predExpr, in childScope)))
                {
                    mapped.Add(EvalObjectAst(transformExpr, in childScope));
                }
            }
            return mapped;
        }

        if (call.Target is not null)
        {
            var targetRaw = EvalObjectAstRaw(call.Target, in scope);
            if (call.Function == "size" && call.Args.Count == 0)
            {
                return ComputeSize(targetRaw);
            }

            var targetNorm = NormalizeValue(targetRaw);
            var recvArgs = new object?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                recvArgs[i] = EvalObjectAst(call.Args[i], in scope);
            }
            if (CelRuntimeHelpers.TryEvalReceiverMethod(targetNorm, call.Function, recvArgs, out var recvRes))
            {
                return recvRes;
            }
        }

        throw new NotSupportedException($"Unsupported CEL function call '{call.Function}' in ObjectCelEvaluator.");
    }

    internal static NodeTypeMetadata GetOrBuildTypeMetadata(Type type)
    {
        if (StructuralCache.TryGetValue(type, out var existing))
        {
            if (IsStrictColdLoadActive && !existing.IsColdRegistered)
            {
                throw new InvalidOperationException($"StrictColdLoadOnly violation: Type '{type.FullName}' was not cold-registered via RegisterGraphType<T>() at startup.");
            }
            return existing;
        }

        if (IsStrictColdLoadActive)
        {
            throw new InvalidOperationException($"StrictColdLoadOnly violation: Type '{type.FullName}' was not cold-registered via RegisterGraphType<T>() at startup.");
        }

        return BuildAndStoreMetadata(type, isCold: false);
    }

    private static NodeTypeMetadata BuildAndStoreMetadata(Type type, bool isCold)
    {
        if (StructuralCache.TryGetValue(type, out var existing))
        {
            if (isCold) existing.IsColdRegistered = true;
            return existing;
        }

        var accessors = new Dictionary<string, MemberAccessor>(StringComparer.OrdinalIgnoreCase);
        var canonical = new List<MemberAccessor>();

        void RegisterAliases(string rawName, MemberAccessor acc)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return;
            accessors.TryAdd(rawName, acc);
            string snake = ToSnakeCase(rawName);
            accessors.TryAdd(snake, acc);
            string camel = ToLowerCamelCase(snake);
            accessors.TryAdd(camel, acc);
        }

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0) continue;
            var getter = CompilePropertyGetter(type, prop);
            var setter = CompilePropertyOrBackingFieldSetter(type, prop);
            var acc = new MemberAccessor(prop.Name, prop.PropertyType, getter, setter, prop);
            canonical.Add(acc);
            RegisterAliases(prop.Name, acc);

            var jsonAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
            if (jsonAttr is not null && !string.IsNullOrWhiteSpace(jsonAttr.Name))
            {
                RegisterAliases(jsonAttr.Name, acc);
            }
        }

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            var getter = CompileFieldGetter(type, field);
            var setter = CompileFieldSetter(type, field);
            var acc = new MemberAccessor(field.Name, field.FieldType, getter, setter, field);
            canonical.Add(acc);
            RegisterAliases(field.Name, acc);

            var jsonAttr = field.GetCustomAttribute<JsonPropertyNameAttribute>();
            if (jsonAttr is not null && !string.IsNullOrWhiteSpace(jsonAttr.Name))
            {
                RegisterAliases(jsonAttr.Name, acc);
            }
        }

        var built = new NodeTypeMetadata
        {
            AccessorsByAlias = accessors,
            CanonicalMembers = canonical,
            ShallowClone = MemberwiseCloneDelegate,
            CreateZeroed = CompileFactoryOrUninitialized(type),
            CollectionRebuilder = BuildCollectionRebuilder(type),
            IsColdRegistered = isCold
        };

        StructuralCache.AddOrUpdate(type, built);
        return built;
    }

    private static Func<object, object> CompileMemberwiseClone()
    {
        var method = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var param = Expression.Parameter(typeof(object), "obj");
        var call = Expression.Call(param, method);
        return Expression.Lambda<Func<object, object>>(call, param).Compile();
    }

    private static Func<object> CompileFactoryOrUninitialized(Type type)
    {
        if (type.IsValueType)
        {
            var defaultExpr = Expression.Convert(Expression.Default(type), typeof(object));
            return Expression.Lambda<Func<object>>(defaultExpr).Compile();
        }

        var ctor = type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes);
        if (ctor is not null && !type.IsAbstract)
        {
            var newExpr = Expression.Convert(Expression.New(ctor), typeof(object));
            return Expression.Lambda<Func<object>>(newExpr).Compile();
        }

        return () => RuntimeHelpers.GetUninitializedObject(type);
    }

    private static Func<IEnumerable<object?>, object>? BuildCollectionRebuilder(Type collectionType)
    {
        if (collectionType == typeof(string)) return null;

        if (collectionType.IsArray)
        {
            Type elemType = collectionType.GetElementType()!;
            var method = typeof(ObjectCelEvaluator)
                .GetMethod(nameof(RebuildTypedArray), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(elemType);
            return (Func<IEnumerable<object?>, object>)Delegate.CreateDelegate(typeof(Func<IEnumerable<object?>, object>), method);
        }

        Type? genericElem = null;
        if (collectionType.IsGenericType)
        {
            genericElem = collectionType.GetGenericArguments()[0];
        }
        else
        {
            var ienum = collectionType.GetInterfaces()
                .FirstOrDefault(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            if (ienum is not null)
            {
                genericElem = ienum.GetGenericArguments()[0];
            }
        }

        if (genericElem is not null)
        {
            bool isHashSet = collectionType.IsGenericType &&
                             (collectionType.GetGenericTypeDefinition() == typeof(HashSet<>) ||
                              collectionType.GetGenericTypeDefinition() == typeof(ISet<>));
            string helperName = isHashSet ? nameof(RebuildTypedHashSet) : nameof(RebuildTypedList);
            var method = typeof(ObjectCelEvaluator)
                .GetMethod(helperName, BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(genericElem);
            return (Func<IEnumerable<object?>, object>)Delegate.CreateDelegate(typeof(Func<IEnumerable<object?>, object>), method);
        }

        return null;
    }

    private static object RebuildTypedList<TElem>(IEnumerable<object?> items)
    {
        var list = new List<TElem>();
        foreach (var item in items)
        {
            list.Add((TElem)item!);
        }
        return list;
    }

    private static object RebuildTypedHashSet<TElem>(IEnumerable<object?> items)
    {
        var set = new HashSet<TElem>();
        foreach (var item in items)
        {
            set.Add((TElem)item!);
        }
        return set;
    }

    private static object RebuildTypedArray<TElem>(IEnumerable<object?> items)
    {
        var list = (List<TElem>)RebuildTypedList<TElem>(items);
        return list.ToArray();
    }

    private static Func<object, object?> CompilePropertyGetter(Type declaringType, PropertyInfo prop)
    {
        var objParam = Expression.Parameter(typeof(object), "obj");
        var typedInstance = declaringType.IsValueType
            ? Expression.Unbox(objParam, declaringType)
            : Expression.Convert(objParam, declaringType);
        var propAccess = Expression.Property(typedInstance, prop);
        var boxedResult = Expression.Convert(propAccess, typeof(object));
        return Expression.Lambda<Func<object, object?>>(boxedResult, objParam).Compile();
    }

    private static Action<object, object?>? CompilePropertyOrBackingFieldSetter(Type declaringType, PropertyInfo prop)
    {
        if (declaringType.IsValueType) return null;

        var setMethod = prop.GetSetMethod(nonPublic: true);
        if (setMethod is not null)
        {
            var objParam = Expression.Parameter(typeof(object), "obj");
            var valParam = Expression.Parameter(typeof(object), "val");
            var typedObj = Expression.Convert(objParam, declaringType);
            var typedVal = Expression.Convert(valParam, prop.PropertyType);
            var callSet = Expression.Call(typedObj, setMethod, typedVal);
            return Expression.Lambda<Action<object, object?>>(callSet, objParam, valParam).Compile();
        }

        var backingField = declaringType.GetField($"<{prop.Name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backingField is not null)
        {
            return (target, val) => backingField.SetValue(target, val);
        }

        return null;
    }

    private static Func<object, object?> CompileFieldGetter(Type declaringType, FieldInfo field)
    {
        var objParam = Expression.Parameter(typeof(object), "obj");
        var typedInstance = declaringType.IsValueType
            ? Expression.Unbox(objParam, declaringType)
            : Expression.Convert(objParam, declaringType);
        var fieldAccess = Expression.Field(typedInstance, field);
        var boxedResult = Expression.Convert(fieldAccess, typeof(object));
        return Expression.Lambda<Func<object, object?>>(boxedResult, objParam).Compile();
    }

    private static Action<object, object?>? CompileFieldSetter(Type declaringType, FieldInfo field)
    {
        if (declaringType.IsValueType) return null;
        if (field.IsInitOnly)
        {
            return (target, val) => field.SetValue(target, val);
        }

        var objParam = Expression.Parameter(typeof(object), "obj");
        var valParam = Expression.Parameter(typeof(object), "val");
        var typedObj = Expression.Convert(objParam, declaringType);
        var typedVal = Expression.Convert(valParam, field.FieldType);
        var assign = Expression.Assign(Expression.Field(typedObj, field), typedVal);
        return Expression.Lambda<Action<object, object?>>(assign, objParam, valParam).Compile();
    }

    private static object? NormalizeValue(object? val)
    {
        if (val is null) return null;
        if (val is Enum e) return e.ToString();
        if (val is DateTime dt) return new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt);
        return val;
    }

    private static long ComputeSize(object? val) => val switch
    {
        null => 0L,
        string s => s.Length,
        ICollection col => col.Count,
        IEnumerable en => en.Cast<object?>().Count(),
        _ => 0L
    };

    private static List<object?> ToEnumerableList(object? val) => val switch
    {
        null => [],
        string s => [s],
        List<object?> list => list,
        IEnumerable<object?> seq => seq.ToList(),
        IEnumerable en => en.Cast<object?>().ToList(),
        _ => [val]
    };

    private static string ToSnakeCase(string s)
        => Sql.CelSqlTranslator.ToSnakeCase(s);

    private static string ToLowerCamelCase(string s)
    {
        if (!s.Contains('_'))
        {
            return s.Length > 0 ? char.ToLowerInvariant(s[0]) + s[1..] : s;
        }
        var sb = new StringBuilder(s.Length);
        bool prevUnderscore = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '_')
            {
                prevUnderscore = true;
                continue;
            }
            if (sb.Length == 0)
            {
                sb.Append(char.ToLowerInvariant(c));
                prevUnderscore = false;
                continue;
            }
            if (prevUnderscore)
            {
                sb.Append(char.ToUpperInvariant(c));
                prevUnderscore = false;
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
