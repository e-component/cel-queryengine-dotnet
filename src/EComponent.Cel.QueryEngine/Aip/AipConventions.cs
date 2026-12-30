using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EComponent.Cel.QueryEngine.Sql;

namespace EComponent.Cel.QueryEngine.Aip;

/// <summary>
/// Represents a decoded AIP-158 keyset pagination cursor compatible with Go's <c>celqueryengine.PageCursor</c>.
/// </summary>
public sealed record PageCursor(
    [property: JsonPropertyName("id")] string LastId,
    [property: JsonPropertyName("ts")] long LastUnixNano = 0,
    [property: JsonPropertyName("offset")] int Offset = 0
);

/// <summary>
/// Google AIP-157 FieldMask column projection and AIP-158 Base64 keyset cursor pagination helpers.
/// Matches the exact wire format of Go's <c>github.com/e-component/cel-queryengine</c>.
/// </summary>
public static class AipConventions
{
    /// <summary>
    /// Projects a comma-separated AIP-157 FieldMask header (e.g. <c>"order_id,status,customer.tier"</c>)
    /// into validated physical database column names.
    /// </summary>
    public static IReadOnlyList<string> ResolveFieldMaskColumns(
        string? fieldMaskHeader,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        IEnumerable<string>? allowedColumns = null)
    {
        if (string.IsNullOrWhiteSpace(fieldMaskHeader))
        {
            return Array.Empty<string>();
        }
        string[] paths = fieldMaskHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return ResolveFieldMaskColumns((IEnumerable<string>)paths, fieldMap, allowedColumns);
    }

    /// <summary>
    /// Projects requested FieldMask paths (AIP-157) into validated physical database column names.
    /// Rejects any column identifier containing SQL injection characters and optionally enforces an allowlist.
    /// </summary>
    public static IReadOnlyList<string> ResolveFieldMaskColumns(
        IEnumerable<string>? maskPaths,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        IEnumerable<string>? allowedColumns = null)
    {
        if (maskPaths is null) return Array.Empty<string>();

        HashSet<string>? allowSet = allowedColumns is not null
            ? new HashSet<string>(allowedColumns, StringComparer.OrdinalIgnoreCase)
            : null;

        var cols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in maskPaths)
        {
            string path = rawPath?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(path) || path == "*") continue;

            string colName;
            if (fieldMap is not null)
            {
                if (fieldMap.TryGetValue(path, out string? mapped))
                    colName = mapped;
                else if (fieldMap.TryGetValue(CelSqlTranslator.ToSnakeCase(path), out string? mappedSnake))
                    colName = mappedSnake;
                else
                    colName = CelSqlTranslator.ToSnakeCase(path);
            }
            else
            {
                colName = CelSqlTranslator.ToSnakeCase(path);
            }

            CelSqlTranslator.ValidateSqlIdentifier(colName);

            if (allowSet is not null && !allowSet.Contains(colName) && !allowSet.Contains(path))
            {
                throw new ArgumentException($"FieldMask column '{colName}' (from path '{path}') is not in the allowed columns list.", nameof(maskPaths));
            }

            if (seen.Add(colName))
            {
                cols.Add(colName);
            }
        }

        return cols;
    }

    /// <summary>
    /// Encodes a timestamp (with 100ns tick precision) and unique ID into an opaque Base64 cursor token (AIP-158),
    /// matching Go's <c>EncodeCursor</c> (<c>"{unixNano}|{id}"</c>).
    /// </summary>
    public static string EncodeCursor(string id, DateTimeOffset timestamp)
    {
        if (string.IsNullOrEmpty(id))
        {
            throw new ArgumentException("Cursor ID cannot be empty.", nameof(id));
        }

        long nanos = (timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100L;
        string raw = $"{nanos}|{id}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    /// <summary>
    /// Decodes a Base64 cursor token (AIP-158) back into its timestamp (preserving sub-millisecond tick precision) and unique ID.
    /// </summary>
    public static (string Id, DateTimeOffset Timestamp) DecodeCursor(string pageToken)
    {
        if (string.IsNullOrWhiteSpace(pageToken))
        {
            throw new FormatException("Cursor token cannot be empty.");
        }

        byte[] decodedBytes = DecodeBase64Flexible(pageToken);
        string raw = Encoding.UTF8.GetString(decodedBytes);
        int sep = raw.IndexOf('|');
        if (sep <= 0 || sep == raw.Length - 1)
        {
            throw new FormatException("Malformed cursor token payload.");
        }

        if (!long.TryParse(raw[..sep], out long nanos))
        {
            throw new FormatException("Invalid timestamp in cursor token.");
        }

        string id = raw[(sep + 1)..];
        long utcTicks = DateTimeOffset.UnixEpoch.UtcTicks + (nanos / 100L);
        var timestamp = new DateTimeOffset(utcTicks, TimeSpan.Zero);
        return (id, timestamp);
    }

    /// <summary>
    /// Encodes an offset + optional keyset ID into an opaque URL-safe Base64 AIP-158 <c>page_token</c>.
    /// </summary>
    public static string EncodePageToken(int offset, string? lastId = null)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");
        }
        var cursor = new PageCursor(lastId ?? string.Empty, 0L, offset);
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(cursor);
        return ToBase64Url(utf8);
    }

    /// <summary>
    /// Encodes a Go-compatible <see cref="PageCursor"/> (<c>id</c> + <c>ts</c> Unix nanoseconds) into a URL-safe Base64 token.
    /// </summary>
    public static string EncodeTimestampPageToken(DateTimeOffset lastTimestamp, string lastId)
    {
        long nanos = (lastTimestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100L;
        var cursor = new PageCursor(lastId ?? string.Empty, nanos, 0);
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(cursor);
        return ToBase64Url(utf8);
    }

    /// <summary>
    /// Decodes an AIP-158 <c>page_token</c> encoded by <see cref="EncodePageToken"/> into <c>(Offset, LastId)</c>.
    /// </summary>
    public static (int Offset, string? LastId) DecodePageToken(string pageToken)
    {
        var cursor = DecodePageCursor(pageToken);
        return (cursor.Offset, string.IsNullOrEmpty(cursor.LastId) ? null : cursor.LastId);
    }

    /// <summary>
    /// Decodes a JSON or pipe-delimited AIP-158 <c>page_token</c> into a <see cref="PageCursor"/> (interoperable with Go's <c>DecodePageToken</c>).
    /// </summary>
    public static PageCursor DecodePageCursor(string pageToken)
    {
        if (string.IsNullOrWhiteSpace(pageToken))
        {
            throw new FormatException("Page token cannot be empty.");
        }

        byte[] bytes = DecodeBase64Flexible(pageToken.Trim());
        string raw = Encoding.UTF8.GetString(bytes);

        if (raw.StartsWith('{'))
        {
            var parsed = JsonSerializer.Deserialize<PageCursor>(bytes)
                ?? throw new FormatException("Malformed JSON page token.");
            if (parsed.Offset < 0)
            {
                throw new FormatException("Negative offset in page token.");
            }
            return parsed;
        }

        // Also accept Go/NET "{unixNano}|{id}" pipe format seamlessly
        int sep = raw.IndexOf('|');
        if (sep > 0 && sep < raw.Length - 1 && long.TryParse(raw[..sep], out long nanos))
        {
            return new PageCursor(raw[(sep + 1)..], nanos, 0);
        }

        throw new FormatException("Malformed page token.");
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] DecodeBase64Flexible(string token)
    {
        string normalized = token.Replace('-', '+').Replace('_', '/');
        int mod = normalized.Length % 4;
        if (mod == 2) normalized += "==";
        else if (mod == 3) normalized += "=";
        else if (mod == 1) throw new FormatException("Invalid Base64 token length.");
        return Convert.FromBase64String(normalized);
    }
}
