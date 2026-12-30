using System.Linq.Expressions;
using EComponent.Cel.QueryEngine.Aip;
using EComponent.Cel.QueryEngine.Evaluators;
using EComponent.Cel.QueryEngine.Sql;

namespace EComponent.Cel.QueryEngine.Linq;

/// <summary>
/// Non-generic entry point for constructing strongly-typed <see cref="CelQuery{T}"/> builders
/// (e.g. <c>CelQuery.For&lt;OrderRecord&gt;(CelNamingPolicy.SnakeCase).Where(o =&gt; ...)</c>).
/// </summary>
public static class CelQuery
{
    public static CelQuery<T> For<T>(
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null)
        => CelQuery<T>.Create(namingPolicy, rootVarName);
}

/// <summary>
/// Fluent builder that composes strongly-typed C# LINQ expressions into Google CEL (AIP-160)
/// filters, AIP-157 FieldMasks, parameterized SQL queries, and in-memory object graph operations.
/// </summary>
public sealed class CelQuery<T>
{
    private readonly List<(string LogicalOp, Expression<Func<T, bool>> Predicate, bool Negated)> _clauses = [];
    private readonly List<string> _maskPaths = [];
    private readonly Dictionary<string, string> _fieldMap = new(StringComparer.OrdinalIgnoreCase);
    private CelNamingPolicy _namingPolicy = CelNamingPolicy.CamelCase;
    private string? _rootVarName;

    public static CelQuery<T> Create(CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase, string? rootVarName = null)
        => new() { _namingPolicy = namingPolicy, _rootVarName = rootVarName };

    public static CelQuery<T> Where(
        Expression<Func<T, bool>> predicate,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null)
        => Create(namingPolicy, rootVarName).And(predicate);

    public CelQuery<T> WithNamingPolicy(CelNamingPolicy policy)
    {
        _namingPolicy = policy;
        return this;
    }

    public CelQuery<T> WithRootVar(string? rootVarName)
    {
        _rootVarName = rootVarName;
        return this;
    }

    public CelQuery<T> MapColumn(string celField, string dbColumn)
    {
        _fieldMap[celField] = dbColumn;
        return this;
    }

    public CelQuery<T> And(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _clauses.Add(("&&", predicate, false));
        return this;
    }

    public CelQuery<T> AndNot(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _clauses.Add(("&&", predicate, true));
        return this;
    }

    public CelQuery<T> Or(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _clauses.Add(("||", predicate, false));
        return this;
    }

    public CelQuery<T> SelectMask<TSelection>(Expression<Func<T, TSelection>> maskSelector)
    {
        var extracted = CelLambdaTranslator.ExtractFieldMaskPaths(
            maskSelector,
            _namingPolicy,
            _fieldMap.Count > 0 ? _fieldMap : null);
        foreach (var path in extracted)
        {
            if (!_maskPaths.Contains(path, StringComparer.Ordinal))
            {
                _maskPaths.Add(path);
            }
        }
        return this;
    }

    /// <summary>
    /// Compiles all composed LINQ predicate clauses into a canonical Google CEL (AIP-160) filter string.
    /// </summary>
    public string ToCelString()
    {
        if (_clauses.Count == 0)
        {
            return string.Empty;
        }

        string? result = null;
        foreach (var (logicalOp, predicate, negated) in _clauses)
        {
            string clauseCel = CelLambdaTranslator.TranslatePredicate(
                predicate,
                _namingPolicy,
                _rootVarName,
                _fieldMap.Count > 0 ? _fieldMap : null);

            if (negated)
            {
                clauseCel = $"!({clauseCel})";
            }

            if (result is null)
            {
                result = clauseCel;
            }
            else if (logicalOp == "||")
            {
                result = $"({result}) || ({clauseCel})";
            }
            else
            {
                result = _clauses.Count > 1 && clauseCel.Contains(" || ", StringComparison.Ordinal)
                    ? $"{result} && ({clauseCel})"
                    : $"{result} && {clauseCel}";
            }
        }

        return result ?? string.Empty;
    }

    /// <summary>
    /// Returns the AIP-157 FieldMask paths selected via <see cref="SelectMask{TSelection}"/>.
    /// </summary>
    public IReadOnlyList<string> ToFieldMaskPaths() => _maskPaths;

    /// <summary>
    /// Returns a comma-separated AIP-157 FieldMask header (e.g. <c>"order_id,status,customer.name"</c>).
    /// </summary>
    public string ToFieldMaskHeader() => string.Join(",", _maskPaths);

    /// <summary>
    /// Resolves the selected AIP-157 FieldMask paths into physical database column names.
    /// </summary>
    public IReadOnlyList<string> ResolveDatabaseColumns(IEnumerable<string>? allowedColumns = null)
        => AipConventions.ResolveFieldMaskColumns(_maskPaths, _fieldMap.Count > 0 ? _fieldMap : null, allowedColumns);

    /// <summary>
    /// Compiles the composed LINQ query through the Google CEL AST pipeline into parameterized SQL.
    /// </summary>
    public SqlTranslationResult ToSql(SqlDialect dialect = SqlDialect.MySql)
        => CelSqlTranslator.CompileAndTranslate(
            ToCelString(),
            _fieldMap.Count > 0 ? _fieldMap : null,
            dialect);

    /// <summary>
    /// Compiles the composed LINQ query using a configured <see cref="CelCompiler"/> instance.
    /// </summary>
    public SqlTranslationResult ToSql(CelCompiler compiler, SqlDialect? dialect = null)
    {
        ArgumentNullException.ThrowIfNull(compiler);
        return compiler.CompileAndTranslate(
            ToCelString(),
            _fieldMap.Count > 0 ? _fieldMap : null,
            dialect);
    }

    public override string ToString() => ToCelString();
}

/// <summary>
/// Strongly-typed LINQ extension methods bridging C# <see cref="Expression{TDelegate}"/> lambdas
/// with <see cref="IQueryable{T}"/>, <see cref="IEnumerable{T}"/>, and <see cref="ObjectCelEvaluator"/>.
/// </summary>
public static class CelLinqExtensions
{
    /// <summary>
    /// Appends a strongly-typed <c>.Where(...)</c> clause to an existing <see cref="CelQuery{T}"/> builder
    /// (such as <c>CelQuery.For&lt;OrderRecord&gt;().Where(o =&gt; ...)</c>).
    /// </summary>
    public static CelQuery<T> Where<T>(this CelQuery<T> query, Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.And(predicate);
    }

    /// <summary>
    /// Translates the C# predicate lambda into Google CEL (AIP-160) and applies it to the <see cref="IQueryable{T}"/>
    /// through the CEL Expression Tree pipeline.
    /// </summary>
    public static IQueryable<T> WhereCel<T>(
        this IQueryable<T> query,
        Expression<Func<T, bool>> predicate,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        string celFilter = CelLambdaTranslator.TranslatePredicate(predicate, CelNamingPolicy.CamelCase, null, fieldMap);
        return query.ApplyCelFilter(celFilter, fieldMap);
    }

    /// <summary>
    /// Translates the C# predicate lambda into Google CEL (AIP-160) and applies it to the <see cref="IEnumerable{T}"/>
    /// through the cached CEL Expression Tree pipeline.
    /// </summary>
    public static IEnumerable<T> WhereCel<T>(
        this IEnumerable<T> source,
        Expression<Func<T, bool>> predicate,
        IReadOnlyDictionary<string, string>? fieldMap = null)
    {
        string celFilter = CelLambdaTranslator.TranslatePredicate(predicate, CelNamingPolicy.CamelCase, null, fieldMap);
        return source.ApplyCelFilter(celFilter, fieldMap);
    }

    /// <summary>
    /// Converts a strongly-typed C# predicate lambda directly into a canonical Google CEL (AIP-160) filter string.
    /// </summary>
    public static string ToCelString<T>(
        this Expression<Func<T, bool>> predicate,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null,
        IReadOnlyDictionary<string, string>? fieldMap = null)
        => CelLambdaTranslator.TranslatePredicate(predicate, namingPolicy, rootVarName, fieldMap);

    /// <summary>
    /// Prunes a nested collection deep inside an immutable record/POCO graph using strongly-typed C# lambdas
    /// for both the collection path and item predicate (Copy-on-Write spine cloning).
    /// </summary>
    public static TRoot FilterGraphByCel<TRoot, TItem>(
        this TRoot root,
        Expression<Func<TRoot, IEnumerable<TItem>?>> collectionSelector,
        Expression<Func<TItem, bool>> itemPredicate,
        bool nonMatchComplement = false)
    {
        string collectionPath = CelLambdaTranslator.ExtractPropertyPath(collectionSelector);
        string itemVarName = itemPredicate.Parameters[0].Name ?? "item";
        string celPredicate = CelLambdaTranslator.TranslatePredicate(itemPredicate, CelNamingPolicy.CamelCase, itemVarName);
        return ObjectCelEvaluator.FilterGraphObject(root, collectionPath, itemVarName, celPredicate, nonMatchComplement);
    }

    /// <summary>
    /// Applies a strongly-typed AIP-157 FieldMask selector expression to a native POCO/record graph
    /// using Copy-on-Write semantics, retaining only the selected properties.
    /// </summary>
    public static T ApplyFieldMaskByCel<T, TSelection>(
        this T source,
        Expression<Func<T, TSelection>> maskSelector)
    {
        var paths = CelLambdaTranslator.ExtractFieldMaskPaths(maskSelector);
        return ObjectCelEvaluator.ApplyObjectFieldMask(source, paths);
    }
}
