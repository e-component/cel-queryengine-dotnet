using System.Text.RegularExpressions;

namespace EComponent.Cel.QueryEngine.Linq;

/// <summary>
/// Naming policy used when translating C# property names in LINQ Expression Trees into Google CEL (AIP-160) identifiers.
/// </summary>
public enum CelNamingPolicy
{
    /// <summary>
    /// Converts PascalCase C# property names to lowerCamelCase (e.g., <c>CurrentStatus</c> -&gt; <c>currentStatus</c>),
    /// matching Protobuf JSON and Google AIP-160 conventions. Honors <c>[JsonPropertyName]</c> when present.
    /// </summary>
    CamelCase = 0,

    /// <summary>
    /// Converts PascalCase C# property names to lower_snake_case (e.g., <c>CurrentStatus</c> -&gt; <c>current_status</c>),
    /// matching Protobuf wire field names and SQL columns. Honors <c>[JsonPropertyName]</c> when present.
    /// </summary>
    SnakeCase = 1,

    /// <summary>
    /// Preserves the exact C# property name (e.g., <c>CurrentStatus</c> -&gt; <c>CurrentStatus</c>).
    /// </summary>
    Exact = 2
}

/// <summary>
/// Provides strongly-typed Google CEL (AIP-160) helper functions and macros for use inside C# LINQ Expression Trees
/// (<c>Expression&lt;Func&lt;T, bool&gt;&gt;</c>) with full Visual Studio, Rider, and VS Code IntelliSense.
/// <para>
/// Every method also includes a native in-memory runtime implementation so the same lambda can be
/// both translated to a canonical CEL string/SQL query and executed directly in .NET memory.
/// </para>
/// </summary>
public static class CelFn
{
    private static readonly TimeSpan RegexSafetyTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Translates to the Google CEL <c>in</c> operator: <c>field in [cand1, cand2, ...]</c>.
    /// </summary>
    public static bool In<TProp>(TProp value, params TProp[] candidates)
        => candidates is not null && Array.IndexOf(candidates, value) >= 0;

    /// <summary>
    /// Translates to the Google CEL <c>in</c> operator: <c>field in [cand1, cand2, ...]</c>.
    /// </summary>
    public static bool In<TProp>(TProp value, IEnumerable<TProp> candidates)
        => candidates is not null && candidates.Contains(value);

    /// <summary>
    /// Translates to the Google CEL RE2 regular expression function: <c>field.matches(pattern)</c>.
    /// Uses <see cref="RegexOptions.NonBacktracking"/> with timeout fallback to prevent catastrophic backtracking (ReDoS).
    /// </summary>
    public static bool Matches(string? value, string regexPattern)
    {
        if (value is null || regexPattern is null) return false;
        try
        {
            return Regex.IsMatch(value, regexPattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexSafetyTimeout);
        }
        catch (NotSupportedException)
        {
            return Regex.IsMatch(value, regexPattern, RegexOptions.CultureInvariant, RegexSafetyTimeout);
        }
    }

    /// <summary>
    /// Translates to the Google CEL presence macro: <c>has(field)</c>.
    /// </summary>
    public static bool Has<TProp>(TProp value)
    {
        if (value is null) return false;
        if (value is string s) return !string.IsNullOrEmpty(s);
        return true;
    }

    /// <summary>
    /// Translates to the Google CEL <c>size(collection)</c> function.
    /// </summary>
    public static int Size<TItem>(IEnumerable<TItem>? collection)
        => collection?.Count() ?? 0;

    /// <summary>
    /// Translates to the Google CEL <c>size(text)</c> function.
    /// </summary>
    public static int Size(string? text)
        => text?.Length ?? 0;

    /// <summary>
    /// Translates to the Google CEL comprehension macro: <c>collection.exists(item, predicate)</c>.
    /// </summary>
    public static bool Exists<TItem>(IEnumerable<TItem>? collection, Func<TItem, bool> predicate)
        => collection is not null && collection.Any(predicate);

    /// <summary>
    /// Translates to the Google CEL comprehension macro: <c>collection.exists_one(item, predicate)</c>.
    /// </summary>
    public static bool ExistsOne<TItem>(IEnumerable<TItem>? collection, Func<TItem, bool> predicate)
    {
        if (collection is null) return false;
        int matches = 0;
        foreach (var item in collection)
        {
            if (predicate(item) && ++matches > 1)
            {
                return false;
            }
        }
        return matches == 1;
    }

    /// <summary>
    /// Translates to the Google CEL comprehension macro: <c>collection.all(item, predicate)</c>.
    /// </summary>
    public static bool All<TItem>(IEnumerable<TItem>? collection, Func<TItem, bool> predicate)
        => collection is not null && collection.All(predicate);
}
