using System.Text;
using EComponent.Cel.QueryEngine.Aip;
using EComponent.Cel.QueryEngine.Ast;
using EComponent.Cel.QueryEngine.Evaluators;
using EComponent.Cel.QueryEngine.Linq;
using EComponent.Cel.QueryEngine.Sql;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EComponent.Cel.QueryEngine.Tests;

public sealed class EfOrderRow
{
    public int Id { get; set; }
    public string OrderCode { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public string? Email { get; set; }
    public List<EfOrderLineRow> Lines { get; set; } = [];
}

public sealed class EfOrderLineRow
{
    public int Id { get; set; }
    public int EfOrderRowId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
}

public sealed class TestOrdersDbContext(DbContextOptions<TestOrdersDbContext> options) : DbContext(options)
{
    public DbSet<EfOrderRow> Orders => Set<EfOrderRow>();
    public DbSet<EfOrderLineRow> OrderLines => Set<EfOrderLineRow>();
}

public sealed class LazyGuardEntity
{
    public string Status { get; init; } = "PAID";
    public decimal Total { get; init; } = 150m;
    public decimal Discount { get; init; } = 25m;

    public string UnreferencedExplodingGetter =>
        throw new InvalidOperationException("Unreferenced getter must never be invoked during lazy CEL evaluation!");
}

public sealed class OrderSourceDto
{
    public string OrderId { get; set; } = string.Empty;
    public int SeatCount { get; set; }
    public decimal Amount { get; set; }
}

public sealed class OrderTargetDto
{
    public string OrderId { get; set; } = string.Empty;
    public int SeatCount { get; set; }
    public decimal Amount { get; set; }
}

public class Ga2027OptimizationsTests
{
    [Fact]
    public async Task EfCoreSqlite_ApplyCelFilter_ParameterizesConstantsAndSupportsExistsOneAndNullSafeStrings()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<TestOrdersDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new TestOrdersDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Orders.AddRange(
            new EfOrderRow
            {
                OrderCode = "ORD-100",
                Status = "PAID",
                TotalAmount = 320.50m,
                Email = "pilot@example.com",
                Lines =
                [
                    new EfOrderLineRow { Sku = "CEL-PRO", Quantity = 2 },
                    new EfOrderLineRow { Sku = "CEL-ADDON", Quantity = 1 }
                ]
            },
            new EfOrderRow
            {
                OrderCode = "ORD-200",
                Status = "PAID",
                TotalAmount = 500.00m,
                Email = null, // Null email row must not cause SQL/LINQ failure!
                Lines =
                [
                    new EfOrderLineRow { Sku = "CEL-PRO", Quantity = 1 },
                    new EfOrderLineRow { Sku = "CEL-PRO", Quantity = 3 }
                ]
            },
            new EfOrderRow
            {
                OrderCode = "ORD-300",
                Status = "CANCELLED",
                TotalAmount = 900.00m,
                Email = "ops@example.com",
                Lines = []
            }
        );
        await db.SaveChangesAsync();

        var query = db.Orders
            .AsNoTracking()
            .ApplyCelFilter(
                "'PAID' == status && status in ['PAID', 'BOOKED'] && total_amount >= 200 && email.endsWith('@example.com') && lines.exists_one(l, l.sku == 'CEL-PRO')"
            );

        string generatedSql = query.ToQueryString();
        // Verify constants are parameterized via ConstantBox<T>.Value rather than raw unparameterized inline literals
        Assert.Contains("@__", generatedSql);

        var rows = await query.ToListAsync();
        Assert.Single(rows);
        Assert.Equal("ORD-100", rows[0].OrderCode);
    }

    [Fact]
    public void ParserAndLexer_SupportsHexUintScientificRawStringsCommentsMapsAndSafeSubtractionDesugaring()
    {
        var compiler = new CelCompiler();
        var entity = new LazyGuardEntity { Status = "PAID", Total = 150m, Discount = 25m };

        // 1. Compact subtraction `entity.total-entity.discount` MUST NOT be corrupted into `total_entity`!
        object? netAmount = compiler.QueryObject("entity.total-entity.discount", "entity", entity);
        Assert.Equal(125m, netAmount);

        // 2. Hex, uint, scientific notation, raw strings, comments, and map literals
        const string expr = """
            // Single-line CEL comment
            0x1F == 31 &&
            42u > 40u &&
            1.5e2 == 150.0 &&
            r"C:\cel\raw".contains("\\cel\\") &&
            {"tier": "ENTERPRISE", "seats": 25}["tier"] == "ENTERPRISE"
            """;
        Assert.True(compiler.EvaluateJson("{}", expr));
    }

    [Fact]
    public void JsonCelEvaluator_Preserves64BitSnowflakeIntegersStrictInputRootAndUtf8Bytes()
    {
        // 9007199254740993 and 9007199254740992 are indistinguishable when cast to IEEE-754 double!
        const string json = """
        {
          "snowflake_id": 9007199254740993,
          "response": {
            "status": "OK",
            "items": [
              { "code": "SKU-3001", "stock": 9 },
              { "code": "SKU-3002", "stock": 0 }
            ]
          },
          "input": {
            "nested_echo": true
          },
          "soapui-project": {
            "version": "5.7.0"
          }
        }
        """;

        var compiler = new CelCompiler();
        ReadOnlyMemory<byte> utf8 = Encoding.UTF8.GetBytes(json);

        // Exact 64-bit integer precision
        Assert.False(compiler.EvaluateJson(utf8, "snowflake_id == 9007199254740992"));
        Assert.True(compiler.EvaluateJson(utf8, "snowflake_id == 9007199254740993"));

        // Strict `input` root invariant: `input` ALWAYS refers to the outer root even when JSON contains `"input"` and `"response"` keys!
        Assert.True(compiler.EvaluateJson(
            "input.snowflake_id == 9007199254740993 && input.response.items.exists_one(i, i.stock > 0) && input.input.nested_echo == true && input.soapui-project.version == '5.7.0'",
            "input",
            utf8));

        // 3-arg filtered .map(x, pred, transform)
        var availableCodes = compiler.QueryJson(
            "input.response.items.map(i, i.stock > 0, i.code)",
            "input",
            json) as List<object?>;
        Assert.NotNull(availableCodes);
        Assert.Equal(["SKU-3001"], availableCodes!);

        // Copy-on-Write FilterJson
        string prunedJson = compiler.FilterJson(json, "response.items", "i", "i.stock > 0");
        Assert.Contains("SKU-3001", prunedJson);
        Assert.DoesNotContain("SKU-3002", prunedJson);
    }

    [Fact]
    public void XmlCelEvaluator_DirectDomNormalization_SupportsMixedAttributesValueSingleElementIndexAndFilterXml()
    {
        const string xml = """
        <soap:Envelope xmlns:soap="http://www.w3.org/2003/05/soap-envelope" xmlns:cat="https://example.com/schemas/catalog/v1">
          <soap:Body>
            <cat:CatalogQuoteRS Version="20.1">
              <cat:Offers>
                <cat:Offer OfferID="OFF-1" Provider="ACME">
                  <cat:TotalPrice CurCode="USD">420.50</cat:TotalPrice>
                </cat:Offer>
                <cat:Offer OfferID="OFF-2" Provider="GLOBEX">
                  <cat:TotalPrice CurCode="USD">0</cat:TotalPrice>
                </cat:Offer>
              </cat:Offers>
              <cat:SingleItem Code="ONLY-ONE"/>
            </cat:CatalogQuoteRS>
          </soap:Body>
        </soap:Envelope>
        """;

        var compiler = new CelCompiler();

        // Mixed leaf `<TotalPrice CurCode="USD">420.50</TotalPrice>` supports BOTH `.@CurCode`, `.value`, AND direct numeric comparison!
        // Single element `<SingleItem>` also tolerates `[0]` indexing!
        Assert.True(compiler.EvaluateXml(
            "input.Envelope.Body.CatalogQuoteRS.@Version == '20.1' && " +
            "input.Envelope.Body.CatalogQuoteRS.SingleItem[0].@Code == 'ONLY-ONE' && " +
            "input.Envelope.Body.CatalogQuoteRS.Offers.Offer.exists_one(o, o.@OfferID == 'OFF-1' && o.TotalPrice.@CurCode == 'USD' && o.TotalPrice > 400 && o.TotalPrice.value == 420.50)",
            "input",
            xml));

        // Copy-on-Write FilterXml prunes OFF-2 while preserving namespaces on OFF-1
        string prunedXml = compiler.FilterXml(
            xml,
            "Envelope.Body.CatalogQuoteRS.Offers.Offer",
            "o",
            "o.TotalPrice > 0");
        Assert.Contains("OFF-1", prunedXml);
        Assert.DoesNotContain("OFF-2", prunedXml);
    }

    [Fact]
    public void ObjectCelEvaluator_LazyRootScope_NeverInvokesUnreferencedPropertiesAndSupportsV18Extensions()
    {
        var compiler = new CelCompiler();
        var item = new LazyGuardEntity { Status = "PAID", Total = 250m, Discount = 50m };

        // Must NOT invoke `UnreferencedExplodingGetter`!
        Assert.True(compiler.EvaluateObject("o.status == 'PAID' && o.total >= 200", "o", item));

        var batch = Enumerable.Range(0, 100).Select(i => new LazyGuardEntity
        {
            Status = i % 2 == 0 ? "PAID" : "PENDING",
            Total = 100m + i
        }).ToList();

        var matched = compiler.FilterObjects(batch, "o", "o.status == 'PAID'", mode: "MATCH");
        Assert.Equal(50, matched.Count);

        var nonMatched = compiler.FilterObjects(batch, "o", "o.status == 'PAID'", mode: "NON_MATCH");
        Assert.Equal(50, nonMatched.Count);

        // Go v1.8+ functions: datetime.now(), addDays, format("2006-01-02"), randomInt(min==max), randomLetters, base64, math, string ext
        const string extExpr = """
            datetime.now().addDays(1).format("2006-01-02").size() == 10 &&
            randomInt(7, 7) == 7 &&
            randomLetters(12).size() == 12 &&
            string(base64.decode(base64.encode("cel-2027"))) == "cel-2027" &&
            math.greatest(10, 42, 7) == 42 &&
            "  CEL-Studio  ".trim().lowerAscii().replace("-", "_").split("_").join(":") == "cel:studio"
            """;
        Assert.True(compiler.EvaluateObject(extExpr, "o", item));

        // Compiled Expression.Block TransformObject<TSource, TTarget>
        var src = new OrderSourceDto { OrderId = "ORD-77", SeatCount = 12, Amount = 999.95m };
        var tgt = ObjectCelEvaluator.TransformObject<OrderSourceDto, OrderTargetDto>(src);
        Assert.Equal("ORD-77", tgt.OrderId);
        Assert.Equal(12, tgt.SeatCount);
        Assert.Equal(999.95m, tgt.Amount);
    }

    [Fact]
    public void SqlAndAipConventions_EnforcesSqlInjectionGuardsLikeEscapingSubMillisecondCursorsAndFluentQuery()
    {
        // 1. SQL injection via malicious column map MUST throw ArgumentException
        var badCompiler = new CelCompiler(SqlDialect.PostgreSql)
            .MapColumn("status", "status; DROP TABLE orders--");
        Assert.Throws<ArgumentException>(() => badCompiler.TranslateToSql("status == 'ACTIVE'"));

        // 2. LIKE metacharacters (`%`, `_`) are escaped with `ESCAPE '\'`
        var pgCompiler = new CelCompiler(SqlDialect.PostgreSql)
            .MapColumn("status", "o.status");
        var sql = pgCompiler.TranslateToSql("'PAID' == status && promo_code.contains('50%_OFF') && tag in []");
        Assert.Equal("((\"o\".\"status\" = $1 AND \"promo_code\" LIKE $2 ESCAPE '\\') AND 1 = 0)", sql.WhereClause);
        Assert.Equal("%50\\%\\_OFF%", sql.NamedParameters["p1"]);

        // 3. AIP-157 FieldMask SQLi guard + allowlist enforcement
        Assert.Throws<ArgumentException>(() =>
            AipConventions.ResolveFieldMaskColumns("id,status;DROP TABLE users"));
        Assert.Throws<ArgumentException>(() =>
            AipConventions.ResolveFieldMaskColumns("id,secret_hash", allowedColumns: ["id", "status"]));

        // 4. AIP-158 sub-millisecond tick precision (microseconds/100ns ticks preserved!)
        var preciseTs = DateTimeOffset.Parse("2026-11-12T16:20:30.1234567Z");
        string cursor = AipConventions.EncodeCursor("ORD-NANO-1", preciseTs);
        var (decodedId, decodedTs) = AipConventions.DecodeCursor(cursor);
        Assert.Equal("ORD-NANO-1", decodedId);
        Assert.Equal(preciseTs, decodedTs);

        // 5. Offset + Keyset page_token round-trip & fluent CelQuery.For<T>()
        var compiler = new CelCompiler(SqlDialect.PostgreSql);
        string pageToken = compiler.EncodePageToken(offset: 50, lastId: "ORD-1050");
        var (offset, lastId) = compiler.DecodePageToken(pageToken);
        Assert.Equal(50, offset);
        Assert.Equal("ORD-1050", lastId);

        var fluent = CelQuery.For<OrderEntity>(CelNamingPolicy.SnakeCase)
            .Where(o => o.Status == "ACTIVE" && o.Total >= 100m)
            .SelectMask(o => new { o.Id, o.Status, o.CustomerTier });
        Assert.Equal("id,status,customer_tier", fluent.ToFieldMaskHeader());
    }

    [Fact]
    public void BoundedLruCache_16ShardConcurrentAccess_MaintainsThreadSafetyAndTelemetry()
    {
        var cache = new BoundedLruCache<string, int>(capacity: 128, StringComparer.Ordinal);

        Parallel.For(0, 4000, i =>
        {
            // Mix hot working-set keys (guaranteed hits) and cold unique keys (guaranteed evictions)
            string key = (i & 1) == 0 ? $"hot-expr-{i % 32}" : $"cold-expr-{i}";
            cache.GetOrAdd(key, static k => k.Length);
        });

        Assert.True(cache.Count <= 128);
        Assert.True(cache.Hits > 0);
        Assert.True(cache.Misses > 0);
        Assert.True(cache.Evictions > 0);
    }
}
