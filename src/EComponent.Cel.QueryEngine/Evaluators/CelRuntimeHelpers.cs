using System.Collections;
using System.Globalization;
using System.Text;
using EComponent.Cel.QueryEngine.Linq;

namespace EComponent.Cel.QueryEngine.Evaluators;

internal static class CelRuntimeHelpers
{
    private const string AsciiLetters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

    public static bool ToBool(object? val) => val is true || (val is XmlScalar { ParsedValue: true });

    public static bool IsNumeric(object? v) =>
        v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal ||
        (v is XmlScalar xs && IsNumeric(xs.ParsedValue));

    private static object? CoerceXmlScalar(object? v, object? peer)
    {
        if (v is XmlScalar xs)
        {
            return peer is string ? xs.RawText : xs.ParsedValue;
        }
        return v;
    }

    private static bool IsSignedInt(object? v, out long value)
    {
        switch (v)
        {
            case long l: value = l; return true;
            case int i: value = i; return true;
            case short s: value = s; return true;
            case sbyte sb: value = sb; return true;
            case byte b: value = b; return true;
            case ushort us: value = us; return true;
            case uint ui: value = ui; return true;
            default: value = 0; return false;
        }
    }

    public static bool AreEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;

        object? origA = a;
        object? origB = b;
        a = CoerceXmlScalar(origA, origB);
        b = CoerceXmlScalar(origB, origA);
        if (a is XmlScalar xsa) a = xsa.ParsedValue;
        if (b is XmlScalar xsb) b = xsb.ParsedValue;

        if (IsNumeric(a) && IsNumeric(b))
        {
            // Preserve exact 64-bit integer precision (> 2^53) instead of lossy double cast
            if (IsSignedInt(a, out long la) && IsSignedInt(b, out long lb))
            {
                return la == lb;
            }
            if (a is ulong ula && b is ulong ulb)
            {
                return ula == ulb;
            }
            if (a is ulong ula2 && IsSignedInt(b, out long lb2))
            {
                return lb2 >= 0 && ula2 == (ulong)lb2;
            }
            if (IsSignedInt(a, out long la2) && b is ulong ulb2)
            {
                return la2 >= 0 && (ulong)la2 == ulb2;
            }
            if (a is decimal || b is decimal)
            {
                try
                {
                    return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == Convert.ToDecimal(b, CultureInfo.InvariantCulture);
                }
                catch (OverflowException)
                {
                    // Fall through to double comparison for extreme exponents
                }
            }
            return Math.Abs(Convert.ToDouble(a, CultureInfo.InvariantCulture) - Convert.ToDouble(b, CultureInfo.InvariantCulture)) < 1e-9;
        }

        if (a is DateTimeOffset dtoA && b is DateTimeOffset dtoB)
        {
            return dtoA == dtoB;
        }
        if (a is TimeSpan tsA && b is TimeSpan tsB)
        {
            return tsA == tsB;
        }
        if (a is byte[] ba && b is byte[] bb)
        {
            return ba.AsSpan().SequenceEqual(bb);
        }

        return Equals(a, b);
    }

    public static int CompareValues(object? a, object? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null ? 0 : -1;
        }

        object? origA = a;
        object? origB = b;
        a = CoerceXmlScalar(origA, origB);
        b = CoerceXmlScalar(origB, origA);
        if (a is XmlScalar xsa) a = xsa.ParsedValue;
        if (b is XmlScalar xsb) b = xsb.ParsedValue;

        if (IsNumeric(a) && IsNumeric(b))
        {
            if (IsSignedInt(a, out long la) && IsSignedInt(b, out long lb))
            {
                return la.CompareTo(lb);
            }
            if (a is ulong ula && b is ulong ulb)
            {
                return ula.CompareTo(ulb);
            }
            if (a is ulong ula2 && IsSignedInt(b, out long lb2))
            {
                return lb2 < 0 ? 1 : ula2.CompareTo((ulong)lb2);
            }
            if (IsSignedInt(a, out long la2) && b is ulong ulb2)
            {
                return la2 < 0 ? -1 : ((ulong)la2).CompareTo(ulb2);
            }
            if (a is decimal || b is decimal)
            {
                try
                {
                    return Convert.ToDecimal(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(b, CultureInfo.InvariantCulture));
                }
                catch (OverflowException)
                {
                    // Fall through
                }
            }
            return Convert.ToDouble(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(b, CultureInfo.InvariantCulture));
        }

        if (a is DateTimeOffset dtoA && b is DateTimeOffset dtoB)
        {
            return dtoA.CompareTo(dtoB);
        }
        if (a is TimeSpan tsA && b is TimeSpan tsB)
        {
            return tsA.CompareTo(tsB);
        }
        if (a is string sa && b is string sb)
        {
            return string.Compare(sa, sb, StringComparison.Ordinal);
        }

        throw new InvalidOperationException($"Cannot compare values '{a}' and '{b}'");
    }

    public static object EvalAdd(object? left, object? right)
    {
        if (left is XmlScalar lxs) left = right is string ? lxs.RawText : lxs.ParsedValue;
        if (right is XmlScalar rxs) right = left is string ? rxs.RawText : rxs.ParsedValue;
        if (left is string || right is string)
        {
            return $"{left}{right}";
        }
        if (left is DateTimeOffset dto && right is TimeSpan ts)
        {
            return dto.Add(ts);
        }
        if (left is TimeSpan ts1 && right is TimeSpan ts2)
        {
            return ts1.Add(ts2);
        }
        if (left is IList listA && right is IList listB)
        {
            var combined = new List<object?>(listA.Count + listB.Count);
            foreach (var item in listA) combined.Add(item);
            foreach (var item in listB) combined.Add(item);
            return combined;
        }
        if (IsSignedInt(left!, out long la) && IsSignedInt(right!, out long lb))
        {
            return checked(la + lb);
        }
        if (left is ulong ula && right is ulong ulb)
        {
            return checked(ula + ulb);
        }
        if (left is decimal || right is decimal)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) + Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        }
        return Convert.ToDouble(left, CultureInfo.InvariantCulture) + Convert.ToDouble(right, CultureInfo.InvariantCulture);
    }

    public static object EvalSubtract(object? left, object? right)
    {
        if (left is XmlScalar lxs) left = lxs.ParsedValue;
        if (right is XmlScalar rxs) right = rxs.ParsedValue;
        if (left is DateTimeOffset dto1 && right is DateTimeOffset dto2)
        {
            return dto1 - dto2;
        }
        if (left is DateTimeOffset dto && right is TimeSpan ts)
        {
            return dto.Subtract(ts);
        }
        if (left is TimeSpan ts1 && right is TimeSpan ts2)
        {
            return ts1 - ts2;
        }
        if (left is not null && right is not null && IsSignedInt(left, out long la) && IsSignedInt(right, out long lb))
        {
            return checked(la - lb);
        }
        if (left is ulong ula && right is ulong ulb)
        {
            return checked(ula - ulb);
        }
        if (left is decimal || right is decimal)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) - Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        }
        return Convert.ToDouble(left, CultureInfo.InvariantCulture) - Convert.ToDouble(right, CultureInfo.InvariantCulture);
    }

    public static object EvalMultiply(object? left, object? right)
    {
        if (left is XmlScalar lxs) left = lxs.ParsedValue;
        if (right is XmlScalar rxs) right = rxs.ParsedValue;
        if (left is not null && right is not null && IsSignedInt(left, out long la) && IsSignedInt(right, out long lb))
        {
            return checked(la * lb);
        }
        if (left is ulong ula && right is ulong ulb)
        {
            return checked(ula * ulb);
        }
        if (left is decimal || right is decimal)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) * Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        }
        return Convert.ToDouble(left, CultureInfo.InvariantCulture) * Convert.ToDouble(right, CultureInfo.InvariantCulture);
    }

    public static object EvalDivide(object? left, object? right)
    {
        if (left is XmlScalar lxs) left = lxs.ParsedValue;
        if (right is XmlScalar rxs) right = rxs.ParsedValue;
        if (left is not null && right is not null && IsSignedInt(left, out long la) && IsSignedInt(right, out long lb))
        {
            return la / lb;
        }
        if (left is ulong ula && right is ulong ulb)
        {
            return ula / ulb;
        }
        if (left is decimal || right is decimal)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) / Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        }
        return Convert.ToDouble(left, CultureInfo.InvariantCulture) / Convert.ToDouble(right, CultureInfo.InvariantCulture);
    }

    public static object EvalModulo(object? left, object? right)
    {
        if (left is XmlScalar lxs) left = lxs.ParsedValue;
        if (right is XmlScalar rxs) right = rxs.ParsedValue;
        if (left is ulong ula && right is ulong ulb)
        {
            return ula % ulb;
        }
        return Convert.ToInt64(left, CultureInfo.InvariantCulture) % Convert.ToInt64(right, CultureInfo.InvariantCulture);
    }

    public static bool EvalIn(object? item, object? collection, Func<object?, object?>? unwrap = null)
    {
        if (collection is null) return false;
        if (collection is IDictionary dict)
        {
            if (item is not null && dict.Contains(item)) return true;
            string keyStr = Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty;
            return dict.Contains(keyStr);
        }
        if (collection is IEnumerable en and not string)
        {
            foreach (var rawEl in en)
            {
                var el = unwrap is not null ? unwrap(rawEl) : rawEl;
                if (AreEqual(item, el)) return true;
            }
        }
        return false;
    }

    public static bool TryEvalGlobalFunction(string fn, IReadOnlyList<object?> evaluatedArgs, out object? result)
    {
        switch (fn)
        {
            case "now" when evaluatedArgs.Count == 0:
                result = DateTimeOffset.UtcNow;
                return true;

            case "uuid" when evaluatedArgs.Count == 0:
                result = Guid.NewGuid().ToString();
                return true;

            case "randomInt" when evaluatedArgs.Count == 2:
            {
                long min = Convert.ToInt64(evaluatedArgs[0], CultureInfo.InvariantCulture);
                long max = Convert.ToInt64(evaluatedArgs[1], CultureInfo.InvariantCulture);
                result = min >= max ? min : Random.Shared.NextInt64(min, max == long.MaxValue ? long.MaxValue : max + 1);
                return true;
            }

            case "randomLetters" when evaluatedArgs.Count == 1:
            {
                int count = Math.Clamp(Convert.ToInt32(evaluatedArgs[0], CultureInfo.InvariantCulture), 0, 4096);
                Span<char> chars = count <= 256 ? stackalloc char[count] : new char[count];
                for (int i = 0; i < count; i++)
                {
                    chars[i] = AsciiLetters[Random.Shared.Next(AsciiLetters.Length)];
                }
                result = new string(chars);
                return true;
            }

            case "int" when evaluatedArgs.Count == 1:
            {
                var arg = evaluatedArgs[0];
                result = arg switch
                {
                    DateTimeOffset dto => dto.ToUnixTimeSeconds(),
                    TimeSpan ts => (long)ts.TotalSeconds,
                    bool b => b ? 1L : 0L,
                    string s => long.Parse(s.Trim(), CultureInfo.InvariantCulture),
                    _ => Convert.ToInt64(arg, CultureInfo.InvariantCulture)
                };
                return true;
            }

            case "uint" when evaluatedArgs.Count == 1:
            {
                var arg = evaluatedArgs[0];
                result = arg switch
                {
                    string s => ulong.Parse(s.Trim(), CultureInfo.InvariantCulture),
                    _ => Convert.ToUInt64(arg, CultureInfo.InvariantCulture)
                };
                return true;
            }

            case "double" when evaluatedArgs.Count == 1:
                result = Convert.ToDouble(evaluatedArgs[0], CultureInfo.InvariantCulture);
                return true;

            case "string" when evaluatedArgs.Count == 1:
            {
                var arg = evaluatedArgs[0];
                result = arg switch
                {
                    null => "null",
                    bool b => b ? "true" : "false",
                    byte[] bytes => Encoding.UTF8.GetString(bytes),
                    DateTimeOffset dto => dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                    _ => arg.ToString() ?? string.Empty
                };
                return true;
            }

            case "bool" when evaluatedArgs.Count == 1:
            {
                var arg = evaluatedArgs[0];
                result = arg switch
                {
                    bool b => b,
                    string s => bool.Parse(s.Trim()),
                    _ => Convert.ToBoolean(arg, CultureInfo.InvariantCulture)
                };
                return true;
            }

            case "bytes" when evaluatedArgs.Count == 1:
                result = evaluatedArgs[0] switch
                {
                    byte[] b => b,
                    string s => Encoding.UTF8.GetBytes(s),
                    _ => Encoding.UTF8.GetBytes(Convert.ToString(evaluatedArgs[0], CultureInfo.InvariantCulture) ?? string.Empty)
                };
                return true;

            case "timestamp" when evaluatedArgs.Count == 1:
                result = evaluatedArgs[0] switch
                {
                    DateTimeOffset dto => dto,
                    DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt),
                    long unixSec => DateTimeOffset.FromUnixTimeSeconds(unixSec),
                    string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    _ => throw new InvalidOperationException($"Cannot convert '{evaluatedArgs[0]}' to CEL timestamp.")
                };
                return true;

            case "duration" when evaluatedArgs.Count == 1:
                result = ParseCelDuration(Convert.ToString(evaluatedArgs[0], CultureInfo.InvariantCulture) ?? "0s");
                return true;

            case "contains" when evaluatedArgs.Count == 2:
                result = (Convert.ToString(evaluatedArgs[0], CultureInfo.InvariantCulture) ?? string.Empty)
                    .Contains(Convert.ToString(evaluatedArgs[1], CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
                return true;

            case "startsWith" when evaluatedArgs.Count == 2:
                result = (Convert.ToString(evaluatedArgs[0], CultureInfo.InvariantCulture) ?? string.Empty)
                    .StartsWith(Convert.ToString(evaluatedArgs[1], CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
                return true;

            case "endsWith" when evaluatedArgs.Count == 2:
                result = (Convert.ToString(evaluatedArgs[0], CultureInfo.InvariantCulture) ?? string.Empty)
                    .EndsWith(Convert.ToString(evaluatedArgs[1], CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
                return true;

            case "matches" when evaluatedArgs.Count == 2:
                result = CelFn.Matches(
                    Convert.ToString(evaluatedArgs[0], CultureInfo.InvariantCulture),
                    Convert.ToString(evaluatedArgs[1], CultureInfo.InvariantCulture) ?? string.Empty);
                return true;

            default:
                result = null;
                return false;
        }
    }

    public static bool TryEvalNamespaceFunction(string ns, string fn, IReadOnlyList<object?> args, out object? result)
    {
        switch (ns)
        {
            case "datetime":
                if (fn == "now" && args.Count == 0)
                {
                    result = DateTimeOffset.UtcNow;
                    return true;
                }
                break;

            case "base64":
                if (fn == "encode" && args.Count == 1)
                {
                    byte[] bytes = args[0] switch
                    {
                        byte[] b => b,
                        string s => Encoding.UTF8.GetBytes(s),
                        _ => Encoding.UTF8.GetBytes(Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty)
                    };
                    result = Convert.ToBase64String(bytes);
                    return true;
                }
                if (fn == "decode" && args.Count == 1)
                {
                    string b64 = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
                    result = Convert.FromBase64String(b64);
                    return true;
                }
                break;

            case "math":
                switch (fn)
                {
                    case "greatest" when args.Count >= 1:
                    {
                        IEnumerable<object?> seq = args.Count == 1 && args[0] is IEnumerable en and not string
                            ? en.Cast<object?>()
                            : args;
                        object? best = null;
                        foreach (var item in seq)
                        {
                            if (best is null || CompareValues(item, best) > 0) best = item;
                        }
                        result = best;
                        return true;
                    }
                    case "least" when args.Count >= 1:
                    {
                        IEnumerable<object?> seq = args.Count == 1 && args[0] is IEnumerable en and not string
                            ? en.Cast<object?>()
                            : args;
                        object? best = null;
                        foreach (var item in seq)
                        {
                            if (best is null || CompareValues(item, best) < 0) best = item;
                        }
                        result = best;
                        return true;
                    }
                    case "abs" when args.Count == 1:
                        result = args[0] is long l ? Math.Abs(l) : Math.Abs(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                        return true;
                    case "ceil" when args.Count == 1:
                        result = Math.Ceiling(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                        return true;
                    case "floor" when args.Count == 1:
                        result = Math.Floor(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                        return true;
                    case "round" when args.Count == 1:
                        result = Math.Round(Convert.ToDouble(args[0], CultureInfo.InvariantCulture), MidpointRounding.AwayFromZero);
                        return true;
                }
                break;
        }

        result = null;
        return false;
    }

    public static bool TryEvalReceiverMethod(object? target, string fn, IReadOnlyList<object?> args, out object? result)
    {
        if (target is XmlScalar xsTarget)
        {
            target = xsTarget.RawText;
        }
        if (target is string s)
        {
            switch (fn)
            {
                case "contains" when args.Count == 1:
                    result = s.Contains(Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
                    return true;
                case "startsWith" when args.Count == 1:
                    result = s.StartsWith(Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
                    return true;
                case "endsWith" when args.Count == 1:
                    result = s.EndsWith(Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty, StringComparison.Ordinal);
                    return true;
                case "matches" when args.Count == 1:
                    result = CelFn.Matches(s, Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty);
                    return true;
                case "lowerAscii" when args.Count == 0:
                    result = s.ToLowerInvariant();
                    return true;
                case "upperAscii" when args.Count == 0:
                    result = s.ToUpperInvariant();
                    return true;
                case "trim" when args.Count == 0:
                    result = s.Trim();
                    return true;
                case "reverse" when args.Count == 0:
                {
                    char[] arr = s.ToCharArray();
                    Array.Reverse(arr);
                    result = new string(arr);
                    return true;
                }
                case "charAt" when args.Count == 1:
                {
                    int idx = Convert.ToInt32(args[0], CultureInfo.InvariantCulture);
                    result = idx >= 0 && idx < s.Length ? s[idx].ToString() : string.Empty;
                    return true;
                }
                case "indexOf" when args.Count is 1 or 2:
                {
                    string needle = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
                    int offset = args.Count == 2 ? Convert.ToInt32(args[1], CultureInfo.InvariantCulture) : 0;
                    result = (long)s.IndexOf(needle, offset, StringComparison.Ordinal);
                    return true;
                }
                case "lastIndexOf" when args.Count is 1 or 2:
                {
                    string needle = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
                    result = args.Count == 2
                        ? (long)s.LastIndexOf(needle, Convert.ToInt32(args[1], CultureInfo.InvariantCulture), StringComparison.Ordinal)
                        : (long)s.LastIndexOf(needle, StringComparison.Ordinal);
                    return true;
                }
                case "substring" when args.Count is 1 or 2:
                {
                    int start = Convert.ToInt32(args[0], CultureInfo.InvariantCulture);
                    int end = args.Count == 2 ? Convert.ToInt32(args[1], CultureInfo.InvariantCulture) : s.Length;
                    result = s[start..end];
                    return true;
                }
                case "replace" when args.Count is 2 or 3:
                {
                    string oldVal = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
                    string newVal = Convert.ToString(args[1], CultureInfo.InvariantCulture) ?? string.Empty;
                    if (args.Count == 2 || Convert.ToInt32(args[2], CultureInfo.InvariantCulture) < 0)
                    {
                        result = s.Replace(oldVal, newVal, StringComparison.Ordinal);
                        return true;
                    }
                    int limit = Convert.ToInt32(args[2], CultureInfo.InvariantCulture);
                    if (limit == 0 || string.IsNullOrEmpty(oldVal))
                    {
                        result = s;
                        return true;
                    }
                    var sb = new StringBuilder(s.Length);
                    int pos = 0;
                    int count = 0;
                    while (count < limit)
                    {
                        int found = s.IndexOf(oldVal, pos, StringComparison.Ordinal);
                        if (found < 0) break;
                        sb.Append(s, pos, found - pos).Append(newVal);
                        pos = found + oldVal.Length;
                        count++;
                    }
                    sb.Append(s, pos, s.Length - pos);
                    result = sb.ToString();
                    return true;
                }
                case "split" when args.Count is 1 or 2:
                {
                    string sep = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
                    if (args.Count == 2)
                    {
                        int maxParts = Convert.ToInt32(args[1], CultureInfo.InvariantCulture);
                        if (maxParts == 0)
                        {
                            result = new List<object?>();
                            return true;
                        }
                        if (maxParts > 0)
                        {
                            result = s.Split(sep, maxParts, StringSplitOptions.None).Cast<object?>().ToList();
                            return true;
                        }
                    }
                    result = s.Split(sep, StringSplitOptions.None).Cast<object?>().ToList();
                    return true;
                }
            }
        }

        if (target is DateTimeOffset dto)
        {
            switch (fn)
            {
                case "addDays" when args.Count == 1:
                    result = dto.AddDays(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                    return true;
                case "addHours" when args.Count == 1:
                    result = dto.AddHours(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                    return true;
                case "addMinutes" when args.Count == 1:
                    result = dto.AddMinutes(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                    return true;
                case "addSeconds" when args.Count == 1:
                    result = dto.AddSeconds(Convert.ToDouble(args[0], CultureInfo.InvariantCulture));
                    return true;
                case "format" when args.Count == 1:
                {
                    string fmt = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? "O";
                    // Support common Go reference layout `2006-01-02` seamlessly alongside .NET format specifiers
                    string dotnetFmt = fmt
                        .Replace("2006", "yyyy", StringComparison.Ordinal)
                        .Replace("01", "MM", StringComparison.Ordinal)
                        .Replace("02", "dd", StringComparison.Ordinal)
                        .Replace("15", "HH", StringComparison.Ordinal)
                        .Replace("04", "mm", StringComparison.Ordinal)
                        .Replace("05", "ss", StringComparison.Ordinal);
                    result = dto.ToUniversalTime().ToString(dotnetFmt, CultureInfo.InvariantCulture);
                    return true;
                }
                case "getFullYear" when args.Count == 0:
                    result = (long)dto.UtcDateTime.Year;
                    return true;
                case "getMonth" when args.Count == 0:
                    result = (long)(dto.UtcDateTime.Month - 1); // CEL months are 0-based (0..11)
                    return true;
                case "getDayOfMonth" when args.Count == 0:
                    result = (long)(dto.UtcDateTime.Day - 1);
                    return true;
                case "getHours" when args.Count == 0:
                    result = (long)dto.UtcDateTime.Hour;
                    return true;
                case "getMinutes" when args.Count == 0:
                    result = (long)dto.UtcDateTime.Minute;
                    return true;
                case "getSeconds" when args.Count == 0:
                    result = (long)dto.UtcDateTime.Second;
                    return true;
                case "toUnixSeconds" when args.Count == 0:
                    result = dto.ToUnixTimeSeconds();
                    return true;
                case "toUnixMilliseconds" when args.Count == 0:
                    result = dto.ToUnixTimeMilliseconds();
                    return true;
            }
        }

        if (target is TimeSpan ts)
        {
            switch (fn)
            {
                case "getHours" when args.Count == 0:
                    result = (long)ts.TotalHours;
                    return true;
                case "getMinutes" when args.Count == 0:
                    result = (long)ts.TotalMinutes;
                    return true;
                case "getSeconds" when args.Count == 0:
                    result = (long)ts.TotalSeconds;
                    return true;
                case "getMilliseconds" when args.Count == 0:
                    result = (long)ts.TotalMilliseconds;
                    return true;
            }
        }

        if (target is IEnumerable en and not string && fn == "join" && args.Count is 0 or 1)
        {
            string sep = args.Count == 1 ? Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
            var parts = new List<string>();
            foreach (var item in en)
            {
                parts.Add(Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty);
            }
            result = string.Join(sep, parts);
            return true;
        }

        result = null;
        return false;
    }

    private static TimeSpan ParseCelDuration(string raw)
    {
        string s = raw.Trim();
        if (s.EndsWith("ms", StringComparison.Ordinal) && double.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
            return TimeSpan.FromMilliseconds(ms);
        if (s.EndsWith('h') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
            return TimeSpan.FromHours(h);
        if (s.EndsWith('m') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double m))
            return TimeSpan.FromMinutes(m);
        if (s.EndsWith('s') && double.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            return TimeSpan.FromSeconds(sec);
        return TimeSpan.Parse(s, CultureInfo.InvariantCulture);
    }
}
