using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using EComponent.Cel.QueryEngine.Ast;

namespace EComponent.Cel.QueryEngine.Evaluators;

/// <summary>
/// Evaluates Google CEL (AIP-160) expressions, comprehensions (<c>.all</c>, <c>.exists</c>, <c>.exists_one</c>, <c>.filter</c>, <c>.map</c>),
/// and Copy-on-Write graph pruning over <see cref="JsonDocument"/> / <see cref="JsonElement"/> without mutable DOM allocations.
/// </summary>
public static class JsonCelEvaluator
{
    public static bool EvaluateJson(string filter, string rootVarName, string json)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var result = QueryJson(filter, rootVarName, json);
        return result is true;
    }

    public static bool EvaluateJson(string filter, string rootVarName, ReadOnlyMemory<byte> utf8Json)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var result = QueryJson(filter, rootVarName, utf8Json);
        return result is true;
    }

    public static object? QueryJson(string expression, string rootVarName, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return QueryJsonElement(expression, rootVarName, doc.RootElement);
    }

    public static object? QueryJson(string expression, string rootVarName, ReadOnlyMemory<byte> utf8Json)
    {
        using var doc = JsonDocument.Parse(utf8Json);
        return QueryJsonElement(expression, rootVarName, doc.RootElement);
    }

    public static object? QueryJsonElement(string expression, string rootVarName, JsonElement rootElement)
    {
        var ast = CelParser.ParseCached(expression);
        var scope = BuildElementScope(rootElement, rootVarName);
        return UnwrapElementDeep(EvalAst(ast, scope));
    }

    /// <summary>
    /// Prunes a repeated array inside a JSON document using a Google CEL predicate without mutating caller state
    /// (matching Go's <c>celqueryengine.FilterJSON</c>).
    /// </summary>
    public static string FilterJson(
        string json,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("JSON document cannot be empty.", nameof(json));
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string[] rawParts = collectionPath.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (rawParts.Length == 0)
        {
            throw new ArgumentException("collectionPath cannot be empty.", nameof(collectionPath));
        }

        // Strip optional root alias prefix (e.g. `input.items` or `response.items` -> `items`) if not a top-level property
        string[] parts = rawParts;
        if (parts.Length > 1 && root.ValueKind == JsonValueKind.Object && !TryGetPropertyFlexible(root, parts[0], out _))
        {
            parts = parts[1..];
        }

        // Verify collection path resolves to an Array upfront
        var targetCheck = NavigateElementPath(root, parts);
        if (targetCheck is null || targetCheck.Value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"Collection path '{collectionPath}' did not resolve to a JSON array.");
        }

        var predAst = string.IsNullOrWhiteSpace(celPredicate) ? null : CelParser.ParseCached(celPredicate);
        string effectiveItemVar = string.IsNullOrWhiteSpace(itemVarName) ? "item" : itemVarName.Trim();
        var itemScope = new Dictionary<string, object?>(StringComparer.Ordinal);

        using var ms = new MemoryStream(json.Length);
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteCowFilteredElement(writer, root, parts, 0, effectiveItemVar, predAst, nonMatchComplement, itemScope);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static void WriteCowFilteredElement(
        Utf8JsonWriter writer,
        JsonElement current,
        string[] parts,
        int depth,
        string itemVarName,
        CelExpr? predAst,
        bool nonMatchComplement,
        Dictionary<string, object?> reusableScope)
    {
        if (depth == parts.Length)
        {
            writer.WriteStartArray();
            foreach (var elem in current.EnumerateArray())
            {
                if (predAst is null)
                {
                    elem.WriteTo(writer);
                    continue;
                }
                reusableScope[itemVarName] = elem;
                bool matched = CelRuntimeHelpers.ToBool(EvalAst(predAst, reusableScope));
                if (nonMatchComplement) matched = !matched;
                if (matched)
                {
                    elem.WriteTo(writer);
                }
            }
            writer.WriteEndArray();
            return;
        }

        writer.WriteStartObject();
        string targetPropName = parts[depth];
        foreach (var prop in current.EnumerateObject())
        {
            writer.WritePropertyName(prop.Name);
            if (PropertyNameMatches(prop.Name, targetPropName))
            {
                WriteCowFilteredElement(writer, prop.Value, parts, depth + 1, itemVarName, predAst, nonMatchComplement, reusableScope);
            }
            else
            {
                prop.Value.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
    }

    private static JsonElement? NavigateElementPath(JsonElement current, string[] parts)
    {
        JsonElement cursor = current;
        foreach (string seg in parts)
        {
            if (cursor.ValueKind != JsonValueKind.Object || !TryGetPropertyFlexible(cursor, seg, out cursor))
            {
                return null;
            }
        }
        return cursor;
    }

    internal static Dictionary<string, object?> BuildElementScope(JsonElement rootElement, string rootVarName)
    {
        var scope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["payload"] = rootElement,
            ["doc"] = rootElement
        };

        if (rootElement.ValueKind == JsonValueKind.Object)
        {
            JsonElement effectiveRoot = rootElement;

            // Strict `input` Root Invariant: when rootVarName is "input", NEVER unwrap a child `"input"` node!
            if (!string.IsNullOrWhiteSpace(rootVarName) &&
                !string.Equals(rootVarName, "input", StringComparison.Ordinal) &&
                rootElement.TryGetProperty(rootVarName, out var inner) &&
                inner.ValueKind == JsonValueKind.Object)
            {
                effectiveRoot = inner;
            }

            foreach (var prop in effectiveRoot.EnumerateObject())
            {
                scope[prop.Name] = prop.Value;
            }

            if (!string.IsNullOrWhiteSpace(rootVarName))
            {
                scope[rootVarName] = string.Equals(rootVarName, "input", StringComparison.Ordinal)
                    ? rootElement
                    : effectiveRoot;
            }
        }
        else if (!string.IsNullOrWhiteSpace(rootVarName))
        {
            scope[rootVarName] = rootElement;
        }

        return scope;
    }

    internal static object? EvalAst(CelExpr expr, Dictionary<string, object?> scope)
    {
        switch (expr)
        {
            case LiteralExpr lit:
                return lit.Value;

            case IdentExpr id:
                return scope.TryGetValue(id.Name, out var v) ? UnwrapScalarIfLeaf(v) : null;

            case SelectExpr sel:
            {
                var target = EvalAstRaw(sel.Operand, scope);
                return UnwrapScalarIfLeaf(ResolveFieldRaw(target, sel.Field));
            }

            case IndexExpr idx:
            {
                var target = EvalAstRaw(idx.Operand, scope);
                var indexVal = EvalAst(idx.Index, scope);
                return UnwrapScalarIfLeaf(ResolveIndexRaw(target, indexVal));
            }

            case ListExpr list:
            {
                var evaluated = new List<object?>(list.Elements.Count);
                foreach (var el in list.Elements)
                {
                    evaluated.Add(EvalAst(el, scope));
                }
                return evaluated;
            }

            case MapExpr map:
            {
                var dict = new Dictionary<string, object?>(map.Entries.Count, StringComparer.Ordinal);
                foreach (var (kExpr, vExpr) in map.Entries)
                {
                    string key = Convert.ToString(EvalAst(kExpr, scope), CultureInfo.InvariantCulture) ?? string.Empty;
                    dict[key] = EvalAst(vExpr, scope);
                }
                return dict;
            }

            case UnaryExpr { Operator: "!_" } u:
                return !CelRuntimeHelpers.ToBool(EvalAst(u.Operand, scope));

            case UnaryExpr { Operator: "-_" } u:
            {
                var val = EvalAst(u.Operand, scope);
                if (val is long l) return -l;
                if (val is decimal m) return -m;
                if (val is double d) return -d;
                return -Convert.ToDouble(val, CultureInfo.InvariantCulture);
            }

            case ConditionalExpr cond:
                return CelRuntimeHelpers.ToBool(EvalAst(cond.Condition, scope))
                    ? EvalAst(cond.TrueBranch, scope)
                    : EvalAst(cond.FalseBranch, scope);

            case BinaryExpr bin:
                return EvalBinary(bin, scope);

            case CallExpr call:
                return EvalCall(call, scope);

            default:
                throw new NotSupportedException($"Unsupported AST node: {expr.GetType().Name}");
        }
    }

    private static object? EvalAstRaw(CelExpr expr, Dictionary<string, object?> scope)
    {
        if (expr is IdentExpr id)
        {
            if (scope.TryGetValue(id.Name, out var v)) return v;
            if (id.Name.Contains('_'))
            {
                string hyphenated = id.Name.Replace('_', '-');
                if (scope.TryGetValue(hyphenated, out var hv)) return hv;
            }
            return null;
        }
        if (expr is SelectExpr sel)
        {
            var parent = EvalAstRaw(sel.Operand, scope);
            return ResolveFieldRaw(parent, sel.Field);
        }
        if (expr is IndexExpr idx)
        {
            var parent = EvalAstRaw(idx.Operand, scope);
            var i = EvalAst(idx.Index, scope);
            return ResolveIndexRaw(parent, i);
        }
        return EvalAst(expr, scope);
    }

    private static object? EvalBinary(BinaryExpr bin, Dictionary<string, object?> scope)
    {
        if (bin.Operator == "_&&_")
            return CelRuntimeHelpers.ToBool(EvalAst(bin.Left, scope)) && CelRuntimeHelpers.ToBool(EvalAst(bin.Right, scope));
        if (bin.Operator == "_||_")
            return CelRuntimeHelpers.ToBool(EvalAst(bin.Left, scope)) || CelRuntimeHelpers.ToBool(EvalAst(bin.Right, scope));

        var left = EvalAst(bin.Left, scope);
        var right = bin.Operator == "@in" ? EvalAstRaw(bin.Right, scope) : EvalAst(bin.Right, scope);

        return bin.Operator switch
        {
            "_==_" => CelRuntimeHelpers.AreEqual(left, right),
            "_!=_" => !CelRuntimeHelpers.AreEqual(left, right),
            "_<_" => CelRuntimeHelpers.CompareValues(left, right) < 0,
            "_<=_" => CelRuntimeHelpers.CompareValues(left, right) <= 0,
            "_>_" => CelRuntimeHelpers.CompareValues(left, right) > 0,
            "_>=_" => CelRuntimeHelpers.CompareValues(left, right) >= 0,
            "@in" => EvalJsonIn(left, right),
            "_+_" => CelRuntimeHelpers.EvalAdd(left, right),
            "_-_" => CelRuntimeHelpers.EvalSubtract(left, right),
            "_*_" => CelRuntimeHelpers.EvalMultiply(left, right),
            "_/_" => CelRuntimeHelpers.EvalDivide(left, right),
            "_%_" => CelRuntimeHelpers.EvalModulo(left, right),
            _ => throw new NotSupportedException($"Unsupported binary operator '{bin.Operator}'")
        };
    }

    private static bool EvalJsonIn(object? item, object? collection)
    {
        if (collection is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in je.EnumerateArray())
                {
                    if (CelRuntimeHelpers.AreEqual(item, UnwrapScalarIfLeaf(el))) return true;
                }
                return false;
            }
            if (je.ValueKind == JsonValueKind.Object && item is string key)
            {
                return je.TryGetProperty(key, out _);
            }
        }
        return CelRuntimeHelpers.EvalIn(item, collection, UnwrapScalarIfLeaf);
    }

    private static object? EvalCall(CallExpr call, Dictionary<string, object?> scope)
    {
        // Global functions
        if (call.Target is null)
        {
            if (call.Function == "size" && call.Args.Count == 1)
            {
                return ComputeSize(EvalAstRaw(call.Args[0], scope));
            }
            if (call.Function == "has" && call.Args.Count == 1)
            {
                var raw = EvalAstRaw(call.Args[0], scope);
                if (raw is JsonElement je)
                {
                    return je.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
                }
                return raw is not null;
            }

            var evaluatedArgs = new object?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                evaluatedArgs[i] = EvalAst(call.Args[i], scope);
            }
            if (CelRuntimeHelpers.TryEvalGlobalFunction(call.Function, evaluatedArgs, out var globalRes))
            {
                return globalRes;
            }
        }

        // Namespace-style calls: datetime.now(), base64.encode(x), math.greatest(a, b)
        if (call.Target is IdentExpr nsIdent && !scope.ContainsKey(nsIdent.Name))
        {
            var nsArgs = new object?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                nsArgs[i] = EvalAst(call.Args[i], scope);
            }
            if (CelRuntimeHelpers.TryEvalNamespaceFunction(nsIdent.Name, call.Function, nsArgs, out var nsRes))
            {
                return nsRes;
            }
        }

        // 2-argument comprehension macros: .all(x, pred), .exists(x, pred), .exists_one(x, pred), .filter(x, pred), .map(x, expr)
        if (call.Target is not null && call.Args.Count == 2 && call.Args[0] is IdentExpr iterIdent)
        {
            var items = ToEnumerableList(EvalAstRaw(call.Target, scope));
            string varName = iterIdent.Name;
            var bodyExpr = call.Args[1];
            var childScope = new Dictionary<string, object?>(scope, StringComparer.Ordinal);

            switch (call.Function)
            {
                case "all":
                {
                    foreach (var item in items)
                    {
                        childScope[varName] = item;
                        if (!CelRuntimeHelpers.ToBool(EvalAst(bodyExpr, childScope))) return false;
                    }
                    return true;
                }
                case "exists":
                {
                    foreach (var item in items)
                    {
                        childScope[varName] = item;
                        if (CelRuntimeHelpers.ToBool(EvalAst(bodyExpr, childScope))) return true;
                    }
                    return false;
                }
                case "exists_one" or "existsOne":
                {
                    int matches = 0;
                    foreach (var item in items)
                    {
                        childScope[varName] = item;
                        if (CelRuntimeHelpers.ToBool(EvalAst(bodyExpr, childScope)) && ++matches > 1)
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
                        childScope[varName] = item;
                        if (CelRuntimeHelpers.ToBool(EvalAst(bodyExpr, childScope)))
                        {
                            filtered.Add(UnwrapElementDeep(item));
                        }
                    }
                    return filtered;
                }
                case "map":
                {
                    var mapped = new List<object?>(items.Count);
                    foreach (var item in items)
                    {
                        childScope[varName] = item;
                        mapped.Add(UnwrapElementDeep(EvalAst(bodyExpr, childScope)));
                    }
                    return mapped;
                }
            }
        }

        // 3-argument filtered map macro: .map(x, pred, transform)
        if (call.Target is not null && call.Function == "map" && call.Args.Count == 3 && call.Args[0] is IdentExpr mapIdent)
        {
            var items = ToEnumerableList(EvalAstRaw(call.Target, scope));
            string varName = mapIdent.Name;
            var predExpr = call.Args[1];
            var transformExpr = call.Args[2];
            var childScope = new Dictionary<string, object?>(scope, StringComparer.Ordinal);
            var mapped = new List<object?>();

            foreach (var item in items)
            {
                childScope[varName] = item;
                if (CelRuntimeHelpers.ToBool(EvalAst(predExpr, childScope)))
                {
                    mapped.Add(UnwrapElementDeep(EvalAst(transformExpr, childScope)));
                }
            }
            return mapped;
        }

        // Receiver methods
        if (call.Target is not null)
        {
            var targetRaw = EvalAstRaw(call.Target, scope);
            if (call.Function == "size" && call.Args.Count == 0)
            {
                return ComputeSize(targetRaw);
            }

            var targetUnwrapped = targetRaw is JsonElement je && je.ValueKind == JsonValueKind.Array
                ? UnwrapElementDeep(je)
                : UnwrapScalarIfLeaf(targetRaw);

            var recvArgs = new object?[call.Args.Count];
            for (int i = 0; i < call.Args.Count; i++)
            {
                recvArgs[i] = EvalAst(call.Args[i], scope);
            }
            if (CelRuntimeHelpers.TryEvalReceiverMethod(targetUnwrapped, call.Function, recvArgs, out var recvRes))
            {
                return recvRes;
            }
        }

        throw new NotSupportedException($"Unsupported CEL function call '{call.Function}'");
    }

    private static long ComputeSize(object? val)
    {
        if (val is null) return 0L;
        if (val is JsonElement je)
        {
            return je.ValueKind switch
            {
                JsonValueKind.String => je.GetString()?.Length ?? 0L,
                JsonValueKind.Array => je.GetArrayLength(),
                JsonValueKind.Object => je.EnumerateObject().Count(),
                _ => 0L
            };
        }
        return val switch
        {
            string s => s.Length,
            ICollection col => col.Count,
            IEnumerable en => en.Cast<object?>().Count(),
            _ => 0L
        };
    }

    private static List<object?> ToEnumerableList(object? val)
    {
        if (val is null) return [];
        if (val is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Array)
            {
                int len = je.GetArrayLength();
                var items = new List<object?>(len);
                foreach (var el in je.EnumerateArray())
                {
                    items.Add(el);
                }
                return items;
            }
            if (je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return [];
            }
            // Single-element tolerance (consistent with XML/JSON heterogeneous payloads)
            return [je];
        }
        return val switch
        {
            string s => [s],
            List<object?> list => list,
            IEnumerable<object?> seq => seq.ToList(),
            IEnumerable en => en.Cast<object?>().ToList(),
            _ => [val]
        };
    }

    internal static object? ResolveFieldRaw(object? target, string field)
    {
        if (target is null) return null;

        if (target is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Object && TryGetPropertyFlexible(je, field, out var child))
            {
                return child;
            }
            return null;
        }

        if (target is IDictionary<string, object?> dict)
        {
            if (dict.TryGetValue(field, out var val)) return val;
            if (field.Contains('_'))
            {
                string hyph = field.Replace('_', '-');
                if (dict.TryGetValue(hyph, out var hVal)) return hVal;
            }
            foreach (var kv in dict)
            {
                if (PropertyNameMatches(kv.Key, field)) return kv.Value;
            }
            // XML text leaf convenience: `.value` / `.Value` / `#text` / `_text`
            if (field is "value" or "Value" or "#text" or "_text" && dict.TryGetValue("_text", out var txtVal))
            {
                return txtVal;
            }
            return null;
        }

        return null;
    }

    private static bool TryGetPropertyFlexible(JsonElement obj, string field, out JsonElement value)
    {
        if (obj.TryGetProperty(field, out value))
        {
            return true;
        }
        if (field.Contains('_') && obj.TryGetProperty(field.Replace('_', '-'), out value))
        {
            return true;
        }
        foreach (var prop in obj.EnumerateObject())
        {
            if (PropertyNameMatches(prop.Name, field))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool PropertyNameMatches(string actual, string requested)
    {
        if (string.Equals(actual, requested, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(
            actual.Replace("-", "_"),
            requested.Replace("-", "_"),
            StringComparison.OrdinalIgnoreCase);
    }

    private static object? ResolveIndexRaw(object? target, object? indexVal)
    {
        if (target is null || indexVal is null) return null;

        if (target is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Object && indexVal is string propKey)
            {
                return TryGetPropertyFlexible(je, propKey, out var propVal) ? propVal : null;
            }
            if (je.ValueKind == JsonValueKind.Array)
            {
                int idx = Convert.ToInt32(indexVal, CultureInfo.InvariantCulture);
                int len = je.GetArrayLength();
                return idx >= 0 && idx < len ? je[idx] : null;
            }
            return null;
        }

        if (target is IDictionary<string, object?> dict)
        {
            if (indexVal is string strKey)
            {
                return ResolveFieldRaw(dict, strKey);
            }
            // Single-element `[0]` XML tolerance: when an XML parent has 1 child `<Flight>`, `Flights[0]` returns it!
            int singleIdx = Convert.ToInt32(indexVal, CultureInfo.InvariantCulture);
            return singleIdx == 0 ? dict : null;
        }

        if (target is IList list)
        {
            int idx = Convert.ToInt32(indexVal, CultureInfo.InvariantCulture);
            return idx >= 0 && idx < list.Count ? list[idx] : null;
        }

        // Single scalar XML element tolerance on `[0]`
        if (IsIndexZero(indexVal))
        {
            return target;
        }

        return null;
    }

    private static bool IsIndexZero(object? indexVal) => indexVal switch
    {
        long l => l == 0L,
        int i => i == 0,
        _ => false
    };

    internal static object? UnwrapScalarIfLeaf(object? node)
    {
        if (node is JsonElement el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => UnwrapJsonNumber(el),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => node
            };
        }

        // If an XML element has attributes AND text content (`<Amount currency="USD">1250.50</Amount>`),
        // unwrap `_text` automatically when evaluated as a leaf scalar!
        if (node is Dictionary<string, object?> xmlDict &&
            xmlDict.TryGetValue("_text", out var leafText) &&
            xmlDict.ContainsKey("__xml_mixed_leaf"))
        {
            return leafText;
        }

        return node;
    }

    private static object UnwrapJsonNumber(JsonElement el)
    {
        if (el.TryGetInt64(out long l)) return l;
        if (el.TryGetUInt64(out ulong ul)) return ul;
        if (el.TryGetDecimal(out decimal dec) && !el.GetRawText().AsSpan().ContainsAny('e', 'E'))
        {
            return (double)dec;
        }
        return el.GetDouble();
    }

    internal static object? UnwrapElementDeep(object? node)
    {
        if (node is XmlScalar xs)
        {
            return xs.ParsedValue;
        }
        if (node is JsonElement el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.Array => EnumerateUnwrappedArray(el),
                JsonValueKind.Object => EnumerateUnwrappedObject(el),
                _ => UnwrapScalarIfLeaf(el)
            };
        }
        if (node is Dictionary<string, object?> dict && dict.ContainsKey("__xml_mixed_leaf"))
        {
            var clean = new Dictionary<string, object?>(dict.Count, StringComparer.Ordinal);
            foreach (var kv in dict)
            {
                if (kv.Key != "__xml_mixed_leaf")
                {
                    clean[kv.Key] = UnwrapElementDeep(kv.Value);
                }
            }
            return clean;
        }
        return node;
    }

    private static List<object?> EnumerateUnwrappedArray(JsonElement arr)
    {
        var list = new List<object?>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            list.Add(UnwrapElementDeep(item));
        }
        return list;
    }

    private static Dictionary<string, object?> EnumerateUnwrappedObject(JsonElement obj)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            dict[prop.Name] = UnwrapElementDeep(prop.Value);
        }
        return dict;
    }
}
