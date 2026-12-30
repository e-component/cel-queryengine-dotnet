using System.Text.Json.Serialization;
using EComponent.Cel.QueryEngine.Aip;
using EComponent.Cel.QueryEngine.Evaluators;
using EComponent.Cel.QueryEngine.Linq;
using EComponent.Cel.QueryEngine.Sql;
using Xunit;

namespace EComponent.Cel.QueryEngine.Tests;

public sealed record OrderLineItemEntity(
    [property: JsonPropertyName("sku")] string Sku,
    [property: JsonPropertyName("unitPrice")] decimal UnitPrice,
    [property: JsonPropertyName("qty")] int Quantity
);

public sealed record ShippingAddressEntity(
    string Street,
    string City,
    string Country
);

public sealed record CustomerProfileEntity(
    string CustomerId,
    string Name,
    string Tier,
    IReadOnlyDictionary<string, string> Tags,
    ShippingAddressEntity? Address = null
);

public sealed record UnregisteredDynamicEntity(
    string Code,
    int Value
);

public sealed record DomainOrderGraph(
    string OrderId,
    string Status,
    decimal TotalAmount,
    DateTimeOffset CreatedAt,
    CustomerProfileEntity? Customer,
    IReadOnlyList<OrderLineItemEntity> Items,
    string? Notes = null
);

public sealed record OrderEntity(
    string Id,
    string Status,
    decimal Total,
    string CustomerTier,
    string Email
);

public class CelQueryEngineTests
{
    [Fact]
    public void TranslateToSql_MySqlDialect_GeneratesParameterizedQuery()
    {
        var compiler = new CelCompiler(SqlDialect.MySql)
            .MapColumn("status", "Status")
            .MapColumn("total", "Total")
            .MapColumn("customer_tier", "CustomerTier");

        var result = compiler.TranslateToSql(
            "status == 'ACTIVE' && total >= 150.5 && customer_tier in ['GOLD', 'PLATINUM']"
        );

        Assert.Equal("((`Status` = ? AND `Total` >= ?) AND `CustomerTier` IN (?))", result.WhereClause);
        Assert.Equal("ACTIVE", result.NamedParameters["p0"]);
        Assert.Equal(150.5d, result.NamedParameters["p1"]);
        var listParam = Assert.IsType<List<object?>>(result.NamedParameters["p2"]);
        Assert.Equal(new object?[] { "GOLD", "PLATINUM" }, listParam);
    }

    [Fact]
    public void TranslateToSql_PostgreSqlDialect_UsesNumberedParametersAndQuotes()
    {
        var compiler = new CelCompiler(SqlDialect.PostgreSql);
        var result = compiler.TranslateToSql(
            "email.endsWith('@example.com') && status != 'CANCELLED'"
        );

        Assert.Equal("(\"email\" LIKE $1 AND \"status\" <> $2)", result.WhereClause);
        Assert.Equal("%@example.com", result.NamedParameters["p0"]);
        Assert.Equal("CANCELLED", result.NamedParameters["p1"]);
    }

    [Fact]
    public void TranslateToSql_SqlServerDialect_UsesBracketIdentifiersAndStringFunctions()
    {
        var compiler = new CelCompiler(SqlDialect.SqlServer);
        var result = compiler.TranslateToSql(
            "name.startsWith('CEL') && description.contains('Engine')"
        );

        Assert.Equal("([name] LIKE @p0 AND [description] LIKE @p1)", result.WhereClause);
        Assert.Equal("CEL%", result.NamedParameters["p0"]);
        Assert.Equal("%Engine%", result.NamedParameters["p1"]);
    }

    [Fact]
    public void ApplyCelFilter_LinqQueryable_FiltersInMemoryAndQueryableEntities()
    {
        var orders = new List<OrderEntity>
        {
            new("ORD-1", "ACTIVE", 250.00m, "GOLD", "alice@example.com"),
            new("ORD-2", "PENDING", 80.00m, "SILVER", "bob@example.com"),
            new("ORD-3", "ACTIVE", 520.00m, "PLATINUM", "carol@example.com"),
            new("ORD-4", "ACTIVE", 45.00m, "GOLD", "dave@example.com")
        }.AsQueryable();

        var filtered = orders
            .ApplyCelFilter("status == 'ACTIVE' && total >= 100 && email.endsWith('@example.com')")
            .ToList();

        Assert.Equal(2, filtered.Count);
        Assert.Equal("ORD-1", filtered[0].Id);
        Assert.Equal("ORD-3", filtered[1].Id);
    }

    [Fact]
    public void EvaluateJson_SupportsComprehensionMacrosAllExistsFilterMap()
    {
        const string json = """
        {
          "order_id": "ORD-900",
          "status": "PAID",
          "items": [
            { "sku": "CEL-PRO", "qty": 2, "price": 49.0 },
            { "sku": "CEL-ENT", "qty": 1, "price": 199.0 }
          ]
        }
        """;

        var compiler = new CelCompiler();

        Assert.True(compiler.EvaluateJson(
            json,
            "status == 'PAID' && items.all(i, i.qty > 0) && items.exists(i, i.price >= 100)"
        ));

        var expensiveSkus = compiler.QueryJson(
            json,
            "items.filter(i, i.price >= 100).map(i, i.sku)"
        ) as List<object?>;

        Assert.NotNull(expensiveSkus);
        Assert.Single(expensiveSkus!);
        Assert.Equal("CEL-ENT", expensiveSkus[0]);
    }

    [Fact]
    public void EvaluateXml_StripsSoapNamespacesAndEvaluatesBody()
    {
        const string soapXml = """
        <soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/" xmlns:ord="https://example.com/orders">
          <soapenv:Header/>
          <soapenv:Body>
            <ord:GetOrderResponse id="ORD-777">
              <ord:Status>APPROVED</ord:Status>
              <ord:Amount>1250.50</ord:Amount>
            </ord:GetOrderResponse>
          </soapenv:Body>
        </soapenv:Envelope>
        """;

        var compiler = new CelCompiler();
        bool matches = compiler.EvaluateXml(
            soapXml,
            "Envelope.Body.GetOrderResponse.Status == 'APPROVED' && Envelope.Body.GetOrderResponse.Amount > 1000 && Envelope.Body.GetOrderResponse.id == 'ORD-777'"
        );

        Assert.True(matches);
    }

    [Fact]
    public void AipConventions_FieldMaskAndCursorPagination_RoundTripCleanly()
    {
        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["status"] = "Status",
            ["customer_tier"] = "CustomerTier"
        };

        var cols = AipConventions.ResolveFieldMaskColumns(new[] { "status", "customer_tier", "unknown_col" }, allowed);
        Assert.Equal(new[] { "Status", "CustomerTier", "unknown_col" }, cols);

        var expectedTs = DateTimeOffset.Parse("2026-10-23T18:00:00Z");
        string token = AipConventions.EncodeCursor("ORD-999", expectedTs);
        var (id, ts) = AipConventions.DecodeCursor(token);

        Assert.Equal("ORD-999", id);
        Assert.Equal(expectedTs, ts);
    }

    [Fact]
    public void EvaluateObject_NativePocoGraph_SupportsNestedObjectsDictionariesAndComprehensionsWithoutJsonSerialization()
    {
        var order = new DomainOrderGraph(
            OrderId: "ORD-9001",
            Status: "BOOKED",
            TotalAmount: 1450.75m,
            CreatedAt: DateTimeOffset.UtcNow.AddHours(-2),
            Customer: new CustomerProfileEntity(
                CustomerId: "CUST-77",
                Name: "Alice Mercer",
                Tier: "ENTERPRISE",
                Tags: new Dictionary<string, string>
                {
                    ["region"] = "LATAM",
                    ["acquirer"] = "MERCADO_PAGO"
                }),
            Items:
            [
                new OrderLineItemEntity("CEL-SOLO", 99.0m, 2),
                new OrderLineItemEntity("CEL-ENT", 1252.75m, 1)
            ],
            Notes: null
        );

        var compiler = new CelCompiler();

        // 1. Evaluate using PascalCase, camelCase, snake_case, nested properties, dictionaries, and comprehensions
        bool matched = compiler.EvaluateObject(
            "order.OrderId == 'ORD-9001' && order.status == 'BOOKED' && total_amount > 1000 && customer.tier == 'ENTERPRISE' && customer.tags['acquirer'] == 'MERCADO_PAGO' && items.exists(i, i.sku == 'CEL-ENT' && i.qty == 1) && !has(order.notes)",
            "order",
            order
        );
        Assert.True(matched);

        // 2. Query projection over native POCO slice
        var skus = compiler.QueryObject(
            "order.items.filter(i, i.unitPrice > 100).map(i, i.Sku)",
            "order",
            order
        ) as List<object?>;

        Assert.NotNull(skus);
        Assert.Single(skus!);
        Assert.Equal("CEL-ENT", skus[0]);
    }

    [Fact]
    public void FilterObjects_StronglyTypedCollection_FiltersMatchAndComplementWithoutJsonSerialization()
    {
        var orders = new List<DomainOrderGraph>
        {
            new("ORD-1", "PAID", 199.0m, DateTimeOffset.UtcNow, new("C1", "Alice", "SOLO", new Dictionary<string, string>()), []),
            new("ORD-2", "PENDING", 49.0m, DateTimeOffset.UtcNow, new("C2", "Bob", "FREE", new Dictionary<string, string>()), []),
            new("ORD-3", "PAID", 1990.0m, DateTimeOffset.UtcNow, new("C3", "Carol", "ENTERPRISE", new Dictionary<string, string>()), [])
        };

        var compiler = new CelCompiler();

        var paid = compiler.FilterObjects(orders, "o", "o.status == 'PAID' && o.customer.tier in ['SOLO', 'ENTERPRISE']");
        Assert.Equal(2, paid.Count);
        Assert.Equal("ORD-1", paid[0].OrderId);
        Assert.Equal("ORD-3", paid[1].OrderId);

        var unpaid = compiler.FilterObjects(orders, "o", "o.status == 'PAID'", nonMatchComplement: true);
        Assert.Single(unpaid);
        Assert.Equal("ORD-2", unpaid[0].OrderId);
    }

    [Fact]
    public void EvaluateObject_NullSafeIntermediateReferences_NeverThrowsNullReferenceException()
    {
        var orderWithNullAddress = new DomainOrderGraph(
            OrderId: "ORD-NULL-1",
            Status: "PENDING",
            TotalAmount: 100m,
            CreatedAt: DateTimeOffset.UtcNow,
            Customer: new CustomerProfileEntity("C1", "No Address User", "SOLO", new Dictionary<string, string>(), Address: null),
            Items: []
        );

        var compiler = new CelCompiler();
        bool matched = compiler.EvaluateObject(
            "order.customer.address.city == 'Sao Paulo'",
            "order",
            orderWithNullAddress
        );
        Assert.False(matched);

        var orderWithNullCustomer = orderWithNullAddress with { Customer = null };
        bool matchedNullCust = compiler.EvaluateObject(
            "!has(order.customer) && order.customer.address.country != 'BR'",
            "order",
            orderWithNullCustomer
        );
        Assert.True(matchedNullCust);
    }

    [Fact]
    public void FilterGraphObject_CopyOnWriteSpineCloning_NeverMutatesOriginalRecordOrPocoGraph()
    {
        var original = new DomainOrderGraph(
            OrderId: "ORD-COW-1",
            Status: "PAID",
            TotalAmount: 1500m,
            CreatedAt: DateTimeOffset.UtcNow,
            Customer: new CustomerProfileEntity("C1", "Alice", "ENTERPRISE", new Dictionary<string, string>()),
            Items:
            [
                new OrderLineItemEntity("CEL-FREE", 0m, 1),
                new OrderLineItemEntity("CEL-SOLO", 99m, 2),
                new OrderLineItemEntity("CEL-ENT", 399m, 5)
            ]
        );

        var compiler = new CelCompiler();

        var prunedMatch = compiler.FilterGraphObject(
            original,
            "order.items",
            "item",
            "item.unitPrice > 0",
            nonMatchComplement: false
        );

        var prunedComplement = compiler.FilterGraphObject(
            original,
            "items",
            "item",
            "item.unitPrice > 0",
            nonMatchComplement: true
        );

        // Original MUST remain 100% untouched (3 items)
        Assert.Equal(3, original.Items.Count);
        Assert.NotSame(original, prunedMatch);

        // MATCH copy has 2 paid items
        Assert.Equal(2, prunedMatch.Items.Count);
        Assert.Equal("CEL-SOLO", prunedMatch.Items[0].Sku);
        Assert.Equal("CEL-ENT", prunedMatch.Items[1].Sku);

        // Complement copy has 1 free item
        Assert.Single(prunedComplement.Items);
        Assert.Equal("CEL-FREE", prunedComplement.Items[0].Sku);
    }

    [Fact]
    public void ApplyObjectFieldMask_CopyOnWriteProjection_RetainsMaskedPathsAndZeroesUnmaskedFields()
    {
        var original = new DomainOrderGraph(
            OrderId: "ORD-MASK-1",
            Status: "PAID",
            TotalAmount: 999.99m,
            CreatedAt: DateTimeOffset.UtcNow,
            Customer: new CustomerProfileEntity(
                CustomerId: "CUST-SECRET",
                Name: "Alice Mercer",
                Tier: "ENTERPRISE",
                Tags: new Dictionary<string, string>(),
                Address: new ShippingAddressEntity("Secret St 100", "Sao Paulo", "BR")
            ),
            Items:
            [
                new OrderLineItemEntity("CEL-ENT", 399.0m, 2)
            ]
        );

        var compiler = new CelCompiler();
        var masked = compiler.ApplyObjectFieldMask(original,
        [
            "orderId",
            "customer.name",
            "customer.address.city",
            "items.sku"
        ]);

        // Original must remain untouched!
        Assert.Equal(999.99m, original.TotalAmount);
        Assert.Equal("CUST-SECRET", original.Customer!.CustomerId);
        Assert.Equal("Secret St 100", original.Customer.Address!.Street);
        Assert.Equal(399.0m, original.Items[0].UnitPrice);

        // Masked copy retains ONLY masked paths and defaults all unmasked properties
        Assert.Equal("ORD-MASK-1", masked.OrderId);
        Assert.Equal(0m, masked.TotalAmount);
        Assert.Null(masked.Status);
        Assert.Equal("Alice Mercer", masked.Customer!.Name);
        Assert.Null(masked.Customer.CustomerId);
        Assert.Equal("Sao Paulo", masked.Customer.Address!.City);
        Assert.Null(masked.Customer.Address.Street);
        Assert.Single(masked.Items);
        Assert.Equal("CEL-ENT", masked.Items[0].Sku);
        Assert.Equal(0m, masked.Items[0].UnitPrice);
    }

    [Fact]
    public void StrictColdLoadOnly_FailsFastOnUnregisteredTypeAndSucceedsOnColdRegisteredToken()
    {
        var token = CelCompiler.RegisterGraphType<DomainOrderGraph>();
        var compiler = new CelCompiler();

        ObjectCelEvaluator.SetStrictColdLoadOnlyForTesting(true);
        try
        {
            var order = new DomainOrderGraph("ORD-1", "PAID", 100m, DateTimeOffset.UtcNow, null, []);
            bool ok = compiler.EvaluateTypedObject(token, "order.status == 'PAID'", "order", order);
            Assert.True(ok);

            var unregistered = new UnregisteredDynamicEntity("X", 42);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                compiler.EvaluateObject("item.code == 'X'", "item", unregistered));
            Assert.Contains("StrictColdLoadOnly violation", ex.Message);
        }
        finally
        {
            ObjectCelEvaluator.SetStrictColdLoadOnlyForTesting(false);
        }
    }

    [Fact]
    public void BoundedLruCache_EvictsLeastRecentlyUsedEntriesAtCapacity()
    {
        var lru = new BoundedLruCache<string, int>(capacity: 4);
        for (int i = 0; i < 10; i++)
        {
            lru.Put($"expr-{i}", i);
        }

        Assert.Equal(4, lru.Count);
        Assert.False(lru.TryGet("expr-0", out _));
        Assert.True(lru.TryGet("expr-9", out int latest));
        Assert.Equal(9, latest);
    }

    [Fact]
    public void CelLambdaTranslator_TranslatesComplexCSharpLambdasWithClosureCaptureAndMacrosToCanonicalCel()
    {
        decimal minAmount = 250.5m;
        string[] allowedTiers = ["SOLO", "ENTERPRISE"];

        var query = CelQuery<DomainOrderGraph>
            .Where(o => o.Status == "PAID" && o.TotalAmount >= minAmount)
            .And(o => o.Customer != null && CelFn.In(o.Customer.Tier, allowedTiers))
            .And(o => o.Customer!.Tags["acquirer"] == "MERCADO_PAGO" && CelFn.Matches(o.OrderId, "^ORD-[0-9]+$"))
            .And(o => o.Items.Any(i => i.UnitPrice > 100 && i.Quantity >= 1))
            .SelectMask(o => new
            {
                o.OrderId,
                o.Status,
                CustomerName = o.Customer!.Name,
                Items = o.Items.Select(i => new { i.Sku, i.UnitPrice })
            });

        string cel = query.ToCelString();
        Assert.Equal(
            "status == \"PAID\" && totalAmount >= 250.5 && customer != null && customer.tier in [\"SOLO\", \"ENTERPRISE\"] && customer.tags[\"acquirer\"] == \"MERCADO_PAGO\" && orderId.matches(\"^ORD-[0-9]+$\") && items.exists(i, i.unitPrice > 100 && i.qty >= 1)",
            cel
        );

        var masks = query.ToFieldMaskPaths();
        Assert.Equal(new[] { "orderId", "status", "customer.name", "items.sku", "items.unitPrice" }, masks);
    }

    [Fact]
    public void WhereCel_And_TranslateToSql_StronglyTypedLinqExtensionMethods_ExecuteEndToEnd()
    {
        var orders = new List<OrderEntity>
        {
            new("ORD-10", "ACTIVE", 300.00m, "GOLD", "engineer@example.com"),
            new("ORD-20", "PENDING", 90.00m, "SILVER", "guest@example.com"),
            new("ORD-30", "ACTIVE", 750.00m, "PLATINUM", "architect@example.com")
        }.AsQueryable();

        var compiler = new CelCompiler(SqlDialect.MySql)
            .MapColumn("status", "Status")
            .MapColumn("total", "Total")
            .MapColumn("customerTier", "CustomerTier");

        var sql = compiler.TranslateToSql<OrderEntity>(
            o => o.Status == "ACTIVE" && o.Total >= 200m && CelFn.In(o.CustomerTier, "GOLD", "PLATINUM")
        );

        Assert.Equal("((`Status` = ? AND `Total` >= ?) AND `CustomerTier` IN (?))", sql.WhereClause);

        var matched = orders
            .WhereCel(o => o.Status == "ACTIVE" && o.Total >= 200m && o.Email.EndsWith("@example.com") && CelFn.Matches(o.Id, "^ORD-[0-9]+$"))
            .ToList();

        Assert.Equal(2, matched.Count);
        Assert.Equal("ORD-10", matched[0].Id);
        Assert.Equal("ORD-30", matched[1].Id);
    }

    [Fact]
    public void StronglyTypedGraphFilterAndFieldMask_ZeroMagicStrings_CopyOnWriteSemantics()
    {
        var original = new DomainOrderGraph(
            OrderId: "ORD-LINQ-1",
            Status: "PAID",
            TotalAmount: 1500m,
            CreatedAt: DateTimeOffset.UtcNow,
            Customer: new CustomerProfileEntity(
                CustomerId: "CUST-99",
                Name: "Alice Mercer",
                Tier: "ENTERPRISE",
                Tags: new Dictionary<string, string>(),
                Address: new ShippingAddressEntity("Av Paulista 1000", "Sao Paulo", "BR")
            ),
            Items:
            [
                new OrderLineItemEntity("CEL-FREE", 0m, 1),
                new OrderLineItemEntity("CEL-SOLO", 99m, 2),
                new OrderLineItemEntity("CEL-ENT", 399m, 5)
            ]
        );

        var compiler = new CelCompiler();

        // 1. Strongly-typed deep collection graph pruning (no strings!)
        var paidItemsOnly = compiler.FilterGraphObject(
            original,
            o => o.Items,
            item => item.UnitPrice > 0m && item.Quantity >= 2
        );

        Assert.Equal(3, original.Items.Count);
        Assert.Equal(2, paidItemsOnly.Items.Count);
        Assert.Equal("CEL-SOLO", paidItemsOnly.Items[0].Sku);
        Assert.Equal("CEL-ENT", paidItemsOnly.Items[1].Sku);

        // 2. Strongly-typed FieldMask projection (no strings!)
        var projected = compiler.ApplyObjectFieldMask(
            original,
            o => new
            {
                o.OrderId,
                CustomerName = o.Customer!.Name,
                City = o.Customer.Address!.City,
                Items = o.Items.Select(i => i.Sku)
            }
        );

        Assert.Equal("ORD-LINQ-1", projected.OrderId);
        Assert.Null(projected.Status);
        Assert.Equal(0m, projected.TotalAmount);
        Assert.Equal("Alice Mercer", projected.Customer!.Name);
        Assert.Null(projected.Customer.CustomerId);
        Assert.Equal("Sao Paulo", projected.Customer.Address!.City);
        Assert.Null(projected.Customer.Address.Street);
        Assert.Equal(3, projected.Items.Count);
        Assert.Equal("CEL-FREE", projected.Items[0].Sku);
        Assert.Equal(0m, projected.Items[0].UnitPrice);
    }
}
