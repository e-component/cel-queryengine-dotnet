using System.Globalization;
using System.Xml.Linq;
using EComponent.Cel.QueryEngine.Ast;

namespace EComponent.Cel.QueryEngine.Evaluators;

internal readonly record struct XmlScalar(string RawText, object ParsedValue)
{
    public override string ToString() => RawText;
}

/// <summary>
/// Evaluates Google CEL expressions and Copy-on-Write DOM pruning directly against SOAP 1.1/1.2 Envelopes,
/// enterprise XML schemas, and ISO 20022 XML over <see cref="XDocument"/> without intermediate JSON serialization.
/// </summary>
public static class XmlCelEvaluator
{
    public static bool EvaluateXml(string filter, string rootVarName, string xml)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        var result = QueryXml(filter, rootVarName, xml);
        return result is true;
    }

    public static object? QueryXml(string expression, string rootVarName, string xml)
    {
        var doc = XDocument.Parse(xml);
        if (doc.Root is null) return null;

        var ast = CelParser.ParseCached(expression);
        object? rootConverted = ConvertElement(doc.Root);
        string rootElementName = doc.Root.Name.LocalName;

        var outerWrapper = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [rootElementName] = rootConverted
        };

        var scope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [rootElementName] = rootConverted,
            ["payload"] = outerWrapper,
            ["doc"] = outerWrapper
        };

        // Strict `input` Root Invariant: `input` ALWAYS binds to `{ [RootElement]: ... }` across the full XML document!
        if (string.Equals(rootVarName, "input", StringComparison.Ordinal))
        {
            scope["input"] = outerWrapper;
        }
        else if (!string.IsNullOrWhiteSpace(rootVarName))
        {
            scope[rootVarName] = rootConverted;
            if (rootConverted is Dictionary<string, object?> rootProps)
            {
                foreach (var kv in rootProps)
                {
                    scope.TryAdd(kv.Key, kv.Value);
                }
            }
        }

        // Hoist SOAP `Envelope.Body` children for convenience on bare/Envelope queries when NOT in strict `input` mode
        if (!string.Equals(rootVarName, "input", StringComparison.Ordinal) &&
            string.Equals(rootElementName, "Envelope", StringComparison.OrdinalIgnoreCase) &&
            rootConverted is Dictionary<string, object?> envDict)
        {
            scope.TryAdd("Envelope", envDict);
            if (envDict.TryGetValue("Body", out var bodyVal) && bodyVal is Dictionary<string, object?> bodyDict)
            {
                scope.TryAdd("Body", bodyDict);
                foreach (var kv in bodyDict)
                {
                    scope.TryAdd(kv.Key, kv.Value);
                }
            }
        }

        return JsonCelEvaluator.UnwrapElementDeep(JsonCelEvaluator.EvalAst(ast, scope));
    }

    /// <summary>
    /// Prunes repeating XML child elements at <paramref name="collectionPath"/> using a Google CEL predicate
    /// over a cloned <see cref="XDocument"/> (Copy-on-Write, namespace-agnostic, matching Go's <c>FilterXML</c>).
    /// </summary>
    public static string FilterXml(
        string xml,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            throw new ArgumentException("XML payload cannot be empty.", nameof(xml));
        }

        var originalDoc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var clonedDoc = new XDocument(originalDoc);
        if (clonedDoc.Root is null)
        {
            return xml;
        }

        string[] rawParts = collectionPath.Trim().Split(['.', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (rawParts.Length == 0)
        {
            throw new ArgumentException("collectionPath cannot be empty.", nameof(collectionPath));
        }

        int startIdx = 0;
        if (string.Equals(rawParts[0], "input", StringComparison.Ordinal) ||
            string.Equals(rawParts[0], "response", StringComparison.Ordinal) ||
            string.Equals(rawParts[0], "doc", StringComparison.Ordinal))
        {
            startIdx++;
        }
        if (startIdx < rawParts.Length &&
            string.Equals(rawParts[startIdx], clonedDoc.Root.Name.LocalName, StringComparison.OrdinalIgnoreCase))
        {
            startIdx++;
        }

        string[] relParts = rawParts[startIdx..];
        if (relParts.Length == 0)
        {
            throw new ArgumentException($"collectionPath '{collectionPath}' resolves to the document root rather than a child element list.", nameof(collectionPath));
        }

        var parentElements = ResolveParentElements(clonedDoc.Root, relParts[..^1]);
        string targetLocalName = relParts[^1];
        var predAst = string.IsNullOrWhiteSpace(celPredicate) ? null : CelParser.ParseCached(celPredicate);
        string effectiveVar = string.IsNullOrWhiteSpace(itemVarName) ? "item" : itemVarName.Trim();
        var reusableScope = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var parent in parentElements)
        {
            var candidates = parent.Elements()
                .Where(e => ElementNameMatches(e.Name.LocalName, targetLocalName))
                .ToList();

            foreach (var elem in candidates)
            {
                if (predAst is null) continue;
                object? converted = ConvertElement(elem);
                reusableScope[effectiveVar] = converted;
                bool matched = CelRuntimeHelpers.ToBool(JsonCelEvaluator.EvalAst(predAst, reusableScope));
                if (nonMatchComplement) matched = !matched;
                if (!matched)
                {
                    elem.Remove();
                }
            }
        }

        return clonedDoc.Declaration is not null
            ? $"{clonedDoc.Declaration}{Environment.NewLine}{clonedDoc}"
            : clonedDoc.ToString(SaveOptions.DisableFormatting);
    }

    private static List<XElement> ResolveParentElements(XElement root, string[] parentSegments)
    {
        List<XElement> current = [root];
        foreach (string seg in parentSegments)
        {
            var next = new List<XElement>();
            foreach (var el in current)
            {
                foreach (var child in el.Elements())
                {
                    if (ElementNameMatches(child.Name.LocalName, seg))
                    {
                        next.Add(child);
                    }
                }
            }
            if (next.Count == 0 && current.Count == 1 && ReferenceEquals(current[0], root) &&
                string.Equals(root.Name.LocalName, "Envelope", StringComparison.OrdinalIgnoreCase))
            {
                // Allow SOAP shorthand paths omitting `Envelope.Body` (e.g. `GetOrderResponse.Items.Item`)
                var body = root.Elements().FirstOrDefault(static e => string.Equals(e.Name.LocalName, "Body", StringComparison.OrdinalIgnoreCase));
                if (body is not null)
                {
                    foreach (var child in body.Elements())
                    {
                        if (ElementNameMatches(child.Name.LocalName, seg))
                        {
                            next.Add(child);
                        }
                    }
                }
            }
            current = next;
        }
        return current;
    }

    private static bool ElementNameMatches(string actual, string requested) =>
        string.Equals(actual, requested, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(actual.Replace('-', '_'), requested.Replace('-', '_'), StringComparison.OrdinalIgnoreCase);

    internal static object? ConvertElement(XElement element)
    {
        bool hasElements = element.HasElements;
        bool hasRealAttrs = false;

        if (element.HasAttributes)
        {
            foreach (var a in element.Attributes())
            {
                if (!a.IsNamespaceDeclaration)
                {
                    hasRealAttrs = true;
                    break;
                }
            }
        }

        if (!hasElements && !hasRealAttrs)
        {
            return ParseScalarValue(element.Value);
        }

        var obj = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (hasRealAttrs)
        {
            foreach (var attr in element.Attributes())
            {
                if (attr.IsNamespaceDeclaration) continue;
                object? parsedAttr = ParseScalarValue(attr.Value);
                obj[attr.Name.LocalName] = parsedAttr;
            }
        }

        if (hasElements)
        {
            foreach (var child in element.Elements())
            {
                string key = child.Name.LocalName;
                object? convertedChild = ConvertElement(child);
                if (!obj.TryGetValue(key, out var existing))
                {
                    obj[key] = convertedChild;
                }
                else if (existing is List<object?> list)
                {
                    list.Add(convertedChild);
                }
                else
                {
                    obj[key] = new List<object?> { existing, convertedChild };
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(element.Value))
        {
            object? scalarText = ParseScalarValue(element.Value);
            obj["_text"] = scalarText;
            obj["value"] = scalarText;
            obj["__xml_mixed_leaf"] = true;
        }

        return obj;
    }

    private static object ParseScalarValue(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)) return new XmlScalar(trimmed, true);
        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase)) return new XmlScalar(trimmed, false);

        bool hasLeadingZero = trimmed.Length > 1 &&
                              (trimmed[0] == '0' || (trimmed[0] == '-' && trimmed.Length > 2 && trimmed[1] == '0')) &&
                              trimmed[1] != '.';

        if (!hasLeadingZero)
        {
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                return new XmlScalar(trimmed, l);
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
                return new XmlScalar(trimmed, d);
        }

        return trimmed;
    }
}
