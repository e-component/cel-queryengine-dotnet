using System.Linq.Expressions;
using EComponent.Cel.QueryEngine.Aip;
using EComponent.Cel.QueryEngine.Evaluators;
using EComponent.Cel.QueryEngine.Linq;
using EComponent.Cel.QueryEngine.Sql;

namespace EComponent.Cel.QueryEngine;

/// <summary>
/// Unified facade for Google CEL (AIP-160) SQL translation, LINQ IQueryable compilation,
/// JSON/XML/POCO evaluation, AIP-157 FieldMask projection, and AIP-158 cursor pagination.
/// </summary>
public sealed class CelCompiler
{
    private readonly SqlDialect _defaultDialect;
    private readonly Dictionary<string, string> _fieldMap = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyDictionary<string, string>? FieldMap => _fieldMap.Count > 0 ? _fieldMap : null;

    public static CelCompiler Default { get; } = new();

    public CelCompiler(SqlDialect defaultDialect = SqlDialect.MySql)
    {
        _defaultDialect = defaultDialect;
    }

    public CelCompiler MapColumn(string celField, string dbColumn)
    {
        _fieldMap[celField] = dbColumn;
        return this;
    }

    public SqlTranslationResult TranslateToSql(
        string filter,
        SqlDialect? dialect = null)
        => CelSqlTranslator.CompileAndTranslate(
            filter,
            FieldMap,
            dialect ?? _defaultDialect);

    public SqlTranslationResult CompileAndTranslate(
        string filter,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        SqlDialect? dialect = null)
        => CelSqlTranslator.CompileAndTranslate(
            filter,
            fieldMap ?? FieldMap,
            dialect ?? _defaultDialect);

    public Expression<Func<T, bool>> CompileToExpression<T>(string celFilter)
        => CelExpressionTreeBuilder.CompilePredicate<T>(celFilter, FieldMap);

    public Func<T, bool> CompileToDelegate<T>(string celFilter)
        => CompileToExpression<T>(celFilter).Compile();

    public CelQuery<T> Query<T>(
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null)
        => CelQuery<T>.Create(namingPolicy, rootVarName);

    public IQueryable<T> ApplyFilter<T>(
        IQueryable<T> query,
        string? filter,
        IReadOnlyDictionary<string, string>? fieldMap = null)
        => query.ApplyCelFilter(filter, fieldMap ?? FieldMap);

    // =========================================================================
    // JSON Payloads (System.Text.Json / UTF-8 Bytes)
    // =========================================================================

    public bool EvaluateJson(string filter, string rootVarName, string json)
        => JsonCelEvaluator.EvaluateJson(filter, rootVarName, json);

    public bool EvaluateJson(string json, string filter)
        => JsonCelEvaluator.EvaluateJson(filter, string.Empty, json);

    public bool EvaluateJson(string filter, string rootVarName, ReadOnlyMemory<byte> utf8Json)
        => JsonCelEvaluator.EvaluateJson(filter, rootVarName, utf8Json);

    public bool EvaluateJson(ReadOnlyMemory<byte> utf8Json, string filter)
        => JsonCelEvaluator.EvaluateJson(filter, string.Empty, utf8Json);

    public object? QueryJson(string expression, string rootVarName, string json)
        => JsonCelEvaluator.QueryJson(expression, rootVarName, json);

    public object? QueryJson(string json, string expression)
        => JsonCelEvaluator.QueryJson(expression, string.Empty, json);

    public object? QueryJson(string expression, string rootVarName, ReadOnlyMemory<byte> utf8Json)
        => JsonCelEvaluator.QueryJson(expression, rootVarName, utf8Json);

    public object? QueryJson(ReadOnlyMemory<byte> utf8Json, string expression)
        => JsonCelEvaluator.QueryJson(expression, string.Empty, utf8Json);

    public string FilterJson(
        string json,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
        => JsonCelEvaluator.FilterJson(json, collectionPath, itemVarName, celPredicate, nonMatchComplement);

    // =========================================================================
    // XML & SOAP Payloads (XDocument)
    // =========================================================================

    public bool EvaluateXml(string filter, string rootVarName, string xml)
        => XmlCelEvaluator.EvaluateXml(filter, rootVarName, xml);

    public bool EvaluateXml(string xml, string filter)
        => XmlCelEvaluator.EvaluateXml(filter, string.Empty, xml);

    public object? QueryXml(string expression, string rootVarName, string xml)
        => XmlCelEvaluator.QueryXml(expression, rootVarName, xml);

    public object? QueryXml(string xml, string expression)
        => XmlCelEvaluator.QueryXml(expression, string.Empty, xml);

    public string FilterXml(
        string xml,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
        => XmlCelEvaluator.FilterXml(xml, collectionPath, itemVarName, celPredicate, nonMatchComplement);

    // =========================================================================
    // Native .NET Object Graphs (POCO / Record / Struct)
    // =========================================================================

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use EvaluateObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public bool EvaluateObject<T>(string filter, string rootVarName, T target)
        => ObjectCelEvaluator.EvaluateObject(filter, rootVarName, target);

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use EvaluateObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public bool EvaluateObject<T>(T target, string filter)
        => ObjectCelEvaluator.EvaluateObject(target, filter);

    public static GraphTypeToken<T> RegisterGraphType<T>()
        => ObjectCelEvaluator.RegisterGraphType<T>();

    public static void RegisterGraphTypes(params Type[] rootTypes)
        => ObjectCelEvaluator.RegisterGraphTypes(rootTypes);

    public bool EvaluateTypedObject<T>(GraphTypeToken<T> token, string filter, string rootVarName, T target)
        => ObjectCelEvaluator.EvaluateTypedObject(token, filter, rootVarName, target);

    public bool EvaluateObject<T>(GraphTypeToken<T> token, string filter, string rootVarName, T target)
        => ObjectCelEvaluator.EvaluateObject(token, filter, rootVarName, target);

    public object? QueryTypedObject<T>(GraphTypeToken<T> token, string expression, string rootVarName, T target)
        => ObjectCelEvaluator.QueryTypedObject(token, expression, rootVarName, target);

    public object? QueryObject<T>(GraphTypeToken<T> token, string expression, string rootVarName, T target)
        => ObjectCelEvaluator.QueryObject(token, expression, rootVarName, target);

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use QueryObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public object? QueryObject<T>(string expression, string rootVarName, T target)
        => ObjectCelEvaluator.QueryObject(expression, rootVarName, target);

#if CEL_STRICT_COLD_LOAD
    [Obsolete("CEL_STRICT_COLD_LOAD is enabled: call RegisterGraphType<T>() at startup and use QueryObject(token, ...).", error: true, DiagnosticId = "CEL001")]
#endif
    public object? QueryObject<T>(T target, string expression)
        => ObjectCelEvaluator.QueryObject(target, expression);

    public IReadOnlyList<T> FilterObjects<T>(
        IEnumerable<T> items,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
        => ObjectCelEvaluator.FilterObjects(items, itemVarName, celPredicate, nonMatchComplement);

    public IReadOnlyList<T> FilterObjects<T>(
        IEnumerable<T> items,
        string itemVarName,
        string celPredicate,
        string mode)
        => ObjectCelEvaluator.FilterObjects(items, itemVarName, celPredicate, mode);

    public T FilterGraphObject<T>(
        T root,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        bool nonMatchComplement = false)
        => ObjectCelEvaluator.FilterGraphObject(root, collectionPath, itemVarName, celPredicate, nonMatchComplement);

    public T FilterGraphObject<T>(
        T root,
        string collectionPath,
        string itemVarName,
        string celPredicate,
        string mode)
        => ObjectCelEvaluator.FilterGraphObject(root, collectionPath, itemVarName, celPredicate, mode);

    public T ApplyObjectFieldMask<T>(T source, IEnumerable<string>? maskPaths)
        => ObjectCelEvaluator.ApplyObjectFieldMask(source, maskPaths);

    // =========================================================================
    // AIP-157 FieldMask & AIP-158 Cursor Pagination
    // =========================================================================

    public IReadOnlyList<string> ResolveFieldMaskColumns(
        IEnumerable<string>? maskPaths,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        IEnumerable<string>? allowedColumns = null)
        => AipConventions.ResolveFieldMaskColumns(
            maskPaths,
            fieldMap ?? FieldMap,
            allowedColumns);

    public IReadOnlyList<string> ResolveFieldMaskColumns(
        string? fieldMaskHeader,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        IEnumerable<string>? allowedColumns = null)
        => AipConventions.ResolveFieldMaskColumns(
            fieldMaskHeader,
            fieldMap ?? FieldMap,
            allowedColumns);

    public string EncodePageToken(int offset, string? lastId = null)
        => AipConventions.EncodePageToken(offset, lastId);

    public (int Offset, string? LastId) DecodePageToken(string pageToken)
        => AipConventions.DecodePageToken(pageToken);

    public string EncodeCursor(string id, DateTimeOffset timestamp)
        => AipConventions.EncodeCursor(id, timestamp);

    public (string Id, DateTimeOffset Timestamp) DecodeCursor(string pageToken)
        => AipConventions.DecodeCursor(pageToken);

    // =========================================================================
    // Strongly-Typed LINQ Expression Tree Overloads (IDE Autocomplete & Safety)
    // =========================================================================

    public string TranslateToCel<T>(
        Expression<Func<T, bool>> predicate,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase,
        string? rootVarName = null)
        => CelLambdaTranslator.TranslatePredicate(
            predicate,
            namingPolicy,
            rootVarName,
            FieldMap);

    public SqlTranslationResult TranslateToSql<T>(
        Expression<Func<T, bool>> predicate,
        SqlDialect? dialect = null,
        CelNamingPolicy namingPolicy = CelNamingPolicy.CamelCase)
    {
        string celFilter = TranslateToCel(predicate, namingPolicy);
        return TranslateToSql(celFilter, dialect);
    }

    public IQueryable<T> ApplyFilter<T>(
        IQueryable<T> query,
        Expression<Func<T, bool>> predicate,
        IReadOnlyDictionary<string, string>? fieldMap = null)
        => query.WhereCel(predicate, fieldMap ?? FieldMap);

    public bool EvaluateObject<T>(T target, Expression<Func<T, bool>> predicate)
    {
        string rootVar = predicate.Parameters[0].Name ?? "item";
        string celFilter = CelLambdaTranslator.TranslatePredicate(predicate, CelNamingPolicy.CamelCase, rootVar);
        return ObjectCelEvaluator.EvaluateObject(celFilter, rootVar, target);
    }

    public bool EvaluateTypedObject<T>(GraphTypeToken<T> token, T target, Expression<Func<T, bool>> predicate)
    {
        string rootVar = predicate.Parameters[0].Name ?? "item";
        string celFilter = CelLambdaTranslator.TranslatePredicate(predicate, CelNamingPolicy.CamelCase, rootVar);
        return ObjectCelEvaluator.EvaluateTypedObject(token, celFilter, rootVar, target);
    }

    public IReadOnlyList<T> FilterObjects<T>(
        IEnumerable<T> items,
        Expression<Func<T, bool>> predicate,
        bool nonMatchComplement = false)
    {
        string itemVar = predicate.Parameters[0].Name ?? "item";
        string celFilter = CelLambdaTranslator.TranslatePredicate(predicate, CelNamingPolicy.CamelCase, itemVar);
        return ObjectCelEvaluator.FilterObjects(items, itemVar, celFilter, nonMatchComplement);
    }

    public TRoot FilterGraphObject<TRoot, TItem>(
        TRoot root,
        Expression<Func<TRoot, IEnumerable<TItem>?>> collectionSelector,
        Expression<Func<TItem, bool>> itemPredicate,
        bool nonMatchComplement = false)
        => root.FilterGraphByCel(collectionSelector, itemPredicate, nonMatchComplement);

    public T ApplyObjectFieldMask<T, TSelection>(
        T source,
        Expression<Func<T, TSelection>> maskSelector)
        => source.ApplyFieldMaskByCel(maskSelector);

    public IReadOnlyList<string> ResolveFieldMaskColumns<T, TSelection>(
        Expression<Func<T, TSelection>> maskSelector,
        CelNamingPolicy namingPolicy = CelNamingPolicy.SnakeCase,
        IReadOnlyDictionary<string, string>? fieldMap = null,
        IEnumerable<string>? allowedColumns = null)
    {
        var paths = CelLambdaTranslator.ExtractFieldMaskPaths(
            maskSelector,
            namingPolicy,
            fieldMap ?? FieldMap);
        return ResolveFieldMaskColumns(paths, fieldMap, allowedColumns);
    }

    public IReadOnlyList<string> ResolveFieldMaskColumns<T, TSelection>(
        Expression<Func<T, TSelection>> maskSelector,
        IEnumerable<string>? allowedColumns,
        CelNamingPolicy namingPolicy = CelNamingPolicy.SnakeCase,
        IReadOnlyDictionary<string, string>? fieldMap = null)
        => ResolveFieldMaskColumns(maskSelector, namingPolicy, fieldMap, allowedColumns);
}
