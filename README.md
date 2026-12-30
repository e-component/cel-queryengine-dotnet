# EComponent.Cel.QueryEngine (.NET 8 & .NET 9) — User & Architecture Guide

[![License: Apache 2.0](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](https://opensource.org/licenses/Apache-2.0)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%209.0-512BD4)](https://dotnet.microsoft.com/)
[![Google AIP-160](https://img.shields.io/badge/Google_AIP-160_%7C_157_%7C_158-F97316)](https://google.aip.dev/160)
[![Powered by CEL Studio](https://img.shields.io/badge/Powered%20by-CEL%20Studio-6366f1)](https://www.cel-studio.io)

**`EComponent.Cel.QueryEngine`** brings Google's **Common Expression Language (CEL — AIP-160)**, **AIP-157 FieldMask projection**, and **AIP-158 cursor pagination** natively to **.NET 8 & .NET 9** — featuring a **Compiled Expression-Tree & `ConditionalWeakTable` Object Graph Evaluator**, **Entity Framework Core (`IQueryable<T>`) LINQ compiler**, **Multi-Dialect Parameterized SQL generator (SQL Server, PostgreSQL, MySQL, SQLite, Oracle)**, and **in-memory JSON / XML / SOAP evaluators** with zero external parser dependencies.

> 💡 **Authoring, debugging, or testing CEL expressions across C# POCOs, EF Core, REST, gRPC, SOAP, MCP, and SQL?**  
> Download **[CEL Studio](https://www.cel-studio.io)** (Free Forever Desktop App for macOS, Windows & Linux) or install the **[CEL Studio VS Code Extension](https://marketplace.visualstudio.com/items?itemName=e-component.vscode-cel-studio)** — featuring live CEL Monaco autocomplete, 1-click C# & Go code generation, a 2D Organic Workflow Debugger, and a built-in MCP Server for AI coding agents.

## Installation

```bash
dotnet add package EComponent.Cel.QueryEngine
```

---

## Table of Contents

1. [Architecture: Two-Tiered Caching & Unload-Safe `ConditionalWeakTable`](#1-architecture-two-tiered-caching--unload-safe-conditionalweaktable)
2. [Complete API & Type Reference](#2-complete-api--type-reference)
3. [Hello Graph: Native .NET Object Graph User Guide (`ObjectCelEvaluator`)](#3-hello-graph-native-net-object-graph-user-guide-objectcelevaluator)
   - [3.1 Mode 1 — Zero-Ceremony Hot-Load ("Hello Graph")](#31-mode-1--zero-ceremony-hot-load-hello-graph)
   - [3.2 Copy-on-Write Deep Graph Pruning (`FilterGraphObject`) & FieldMask (`ApplyObjectFieldMask`)](#32-copy-on-write-deep-graph-pruning-filtergraphobject--fieldmask-applyobjectfieldmask)
   - [3.3 Compiled Topology Mapping (`TransformObject<TSource, TTarget>`)](#33-compiled-topology-mapping-transformobjecttsource-ttarget)
   - [3.4 Mode 2 — Startup Cold-Load (`RegisterGraphType<T>()` & `GraphTypeToken<T>`)](#34-mode-2--startup-cold-load-registergraphtypet--graphtypetokent)
   - [3.5 Mode 3 — Maximum Performance Chasers: Compile-Time `CEL_STRICT_COLD_LOAD`](#35-mode-3--maximum-performance-chasers-compile-time-cel_strict_cold_load)
4. [Entity Framework Core (`IQueryable<T>`) & Multi-Dialect Parameterized SQL](#4-entity-framework-core-iqueryablet--multi-dialect-parameterized-sql)
5. [IDE-First Bidirectional LINQ Expression Trees (`WhereCel`, `CelQuery<T>`, `CelFn` & Typed FieldMasks)](#5-ide-first-bidirectional-linq-expression-trees-wherecel-celqueryt-celfn--typed-fieldmasks)
   - [5.1 Lambda-to-CEL Translation (`TranslateToCel<T>` & Closure Capture)](#51-lambda-to-cel-translation-translatetocelt--closure-capture)
   - [5.2 `CelFn` IDE IntelliSense Helpers (`CelFn.In`, `CelFn.Matches`, `CelFn.Has`, `CelFn.Size`, `CelFn.Exists`, `CelFn.All`)](#52-celfn-ide-intellisense-helpers-celfnin-celfnmatches-celfnhas-celfnsize-celfnexists-celfnall)
   - [5.3 Fluent `CelQuery<T>` Builder (Typed CEL + AIP-157 FieldMask + Multi-Dialect SQL)](#53-fluent-celqueryt-builder-typed-cel--aip-157-fieldmask--multi-dialect-sql)
   - [5.4 Zero-Magic-String Graph Pruning & Typed FieldMask (`FilterGraphByCel` & `ApplyFieldMaskByCel`)](#54-zero-magic-string-graph-pruning--typed-fieldmask-filtergraphbycel--applyfieldmaskbycel)
6. [Wire Payloads Guide: JSON (`System.Text.Json`) & SOAP/XML (`XDocument`)](#6-wire-payloads-guide-json-systemtextjson--soapxml-xdocument)
7. [AIP-157 FieldMask & AIP-158 Cursor Pagination (`AipConventions`)](#7-aip-157-fieldmask--aip-158-cursor-pagination-aipconventions)
8. [License & Companion Projects](#8-license--companion-projects)

---

## 1. Architecture: Two-Tiered Caching & Unload-Safe `ConditionalWeakTable`

Evaluating dynamic expressions over arbitrary C# classes, `record`s, `struct`s, and generic collections (`GraphNode<T>`) using raw `PropertyInfo.GetValue` / `Activator.CreateInstance` causes severe boxing overhead and — if cached naively in a `ConcurrentDictionary<Type, ...>` — **pins dynamically loaded plugin assemblies (`AssemblyLoadContext`) in memory forever**.

`EComponent.Cel.QueryEngine` solves both problems with a **Two-Tiered Caching Architecture**:

```text
                  ┌──────────────────────────────────────────┐
                  │        Incoming Dynamic Request          │
                  └────────────────────┬─────────────────────┘
                                       │
                ┌──────────────────────┴──────────────────────┐
                ▼                                             ▼
  ┌───────────────────────────┐                 ┌───────────────────────────┐
  │     CEL Expression        │                 │  Native C# POCO / Record  │
  │  (Max 8 KB Guardrail)     │                 │   (Classes, Structs,      │
  │                           │                 │    Open Generics)         │
  └─────────────┬─────────────┘                 └─────────────┬─────────────┘
                │                                             │
                ▼                                             ▼
  ┌───────────────────────────┐                 ┌───────────────────────────┐
  │   Tier 1: Bounded LRU     │                 │  Tier 2: Unload-Safe      │
  │       AST Cache           │                 │  ConditionalWeakTable     │
  │  (BoundedLruCache<string, │                 │  <Type, NodeTypeMetadata> │
  │   CelExpr>, Max 1,024)    │                 │  • Compiled IL Getters    │
  └─────────────┬─────────────┘                 │  • Compiled Setters       │
                │                               │  • MemberwiseClone Spine  │
                │                               └─────────────┬─────────────┘
                └──────────────────────┬──────────────────────┘
                                       │
                                       ▼
                        ┌──────────────────────────────┐
                        │   Native-Speed IL Execution  │
                        │ • Zero Reflection on HotPath │
                        │ • ALC Plugin Unload-Safe     │
                        │ • Copy-on-Write Immutability │
                        └──────────────────────────────┘
```

### Core Architectural Guarantees for .NET

| Operation | Traditional Reflection Bottleneck | `EComponent.Cel.QueryEngine` Solution |
| :--- | :--- | :--- |
| **Dynamic Assembly Unloading (`AssemblyLoadContext`)** | Static `ConcurrentDictionary<Type, ...>` holds strong references to `Type`, preventing GC unloading of plugin assemblies. | **`ConditionalWeakTable<Type, NodeTypeMetadata>`** (and nested `ConditionalWeakTable<Type, ConditionalWeakTable<Type, Action<object, object>>>` for topology mappers) uses weak `Type` keys so dynamic assemblies unload cleanly. |
| **Property & Field Read / Write** | `PropertyInfo.GetValue` / `SetValue` boxing and reflection invocation overhead. | Compiled **Expression Tree delegates** (`Func<object, object?>` and `Action<object, object?>`), including backing-field (`<Prop>k__BackingField`) setters for `init`-only C# `record`s. |
| **Fast Node Recreation & Copy-on-Write Spine Cloning** | `Activator.CreateInstance` slow path on every node copy. | Compiled `Expression.New` factory delegates + compiled `Object.MemberwiseClone` spine cloners (`Func<object, object>`). |
| **Graph Topology Transformation (`TSource -> TTarget`)** | Discovering matching properties via reflection on every node instance. | Single compiled `Expression.Block` (`Action<object, object>`) per `(SourceType, TargetType)` pair. |

---

## 2. Complete API & Type Reference

### 2.1 `ObjectCelEvaluator` & `CelCompiler` (Object Graph Reflection)

| Method / Type | Signature | Purpose |
| :--- | :--- | :--- |
| `ObjectCelEvaluator.StrictColdLoadOnly` | `public const bool StrictColdLoadOnly` | `true` when compiled with `#define CEL_STRICT_COLD_LOAD`; `false` by default. |
| `GraphTypeToken<T>` | `public readonly struct GraphTypeToken<T>` | Compile-time proof token returned by `RegisterGraphType<T>()`. |
| `RegisterGraphType<T>()` | `GraphTypeToken<T> RegisterGraphType<T>()` | **Cold-Load**: Recursively traverses `typeof(T)` and all reachable property/collection types in its DAG at startup, compiling IL getters/setters/cloners upfront. |
| `RegisterGraphTypes(...)` | `void RegisterGraphTypes(params Type[] rootTypes)` | **Cold-Load**: Pre-warms the structural DAG cache for an array of root `Type`s. |
| `EvaluateObject` | `bool EvaluateObject(string celFilter, string rootVarName, object? rootObject)` | Evaluates a boolean CEL filter over any C# POCO, `record`, `struct`, or dictionary. *(Emits compiler error `CEL001` if `CEL_STRICT_COLD_LOAD` is defined — use the typed overload below).* |
| `EvaluateObject<T>` | `bool EvaluateObject<T>(GraphTypeToken<T> token, string celFilter, string rootVarName, T rootObject)` | Evaluates a boolean CEL filter against a strongly-typed cold-loaded root `T`. |
| `QueryObject` | `object? QueryObject(string celExpression, string rootVarName, object? rootObject)` | Evaluates any CEL expression (projection, arithmetic, `.filter()`, `.map()`, `.exists()`) over a native C# object graph. |
| `QueryObject<T>` | `object? QueryObject<T>(GraphTypeToken<T> token, string celExpression, string rootVarName, T rootObject)` | Strongly-typed cold-loaded overload of `QueryObject`. |
| `FilterObjects<T>` | `IReadOnlyList<T> FilterObjects<T>(IEnumerable<T> items, string itemVarName, string celPredicate, string mode = "MATCH")` | Filters an `IEnumerable<T>` in-memory using a CEL predicate (`MATCH` or `NON_MATCH`). |
| `FilterGraphObject<T>` | `T FilterGraphObject<T>(T rootObject, string collectionPath, string itemVarName, string celPredicate, string mode = "MATCH")` | **Copy-on-Write**: Prunes a deep nested collection (`List<TItem>`, `TItem[]`, `HashSet<TItem>`) along `collectionPath` without mutating `rootObject`. |
| `ApplyObjectFieldMask<T>` | `T ApplyObjectFieldMask<T>(T source, IEnumerable<string> maskPaths)` | **Copy-on-Write**: Projects an AIP-157 FieldMask onto a C# POCO or `record` graph, resetting unmasked members on a cloned spine without mutating `source`. |
| `TransformObject<TSource, TTarget>` | `TTarget TransformObject<TSource, TTarget>(TSource source)` | Copies compatible properties from `TSource` to a newly constructed `TTarget` using a single cached compiled `Expression.Block`. |
| `BoundedLruCache<TKey, TValue>` | `public sealed class BoundedLruCache<TKey, TValue>` | Thread-safe bounded LRU cache used for compiled CEL AST caching (`DefaultMaxAstCacheEntries = 1024`). |

### 2.2 LINQ (`IQueryable<T>`), SQL, JSON, XML & AIP Conventions

| Method / Class | Signature | Purpose |
| :--- | :--- | :--- |
| `QueryableExtensions.ApplyCelFilter<T>` | `IQueryable<T> ApplyCelFilter<T>(this IQueryable<T> query, string celFilter, CelCompiler? compiler = null)` | Compiles a CEL filter string into an `Expression<Func<T, bool>>` tree for Entity Framework Core / LINQ. |
| `CelCompiler.CompileToExpression<T>` | `Expression<Func<T, bool>> CompileToExpression<T>(string celFilter)` | Compiles a CEL filter directly into a reusable `Expression<Func<T, bool>>`. |
| `CelCompiler.CompileToDelegate<T>` | `Func<T, bool> CompileToDelegate<T>(string celFilter)` | Compiles a CEL filter into an executable `Func<T, bool>` delegate. |
| `CelCompiler.TranslateToSql` | `SqlTranslationResult TranslateToSql(string celFilter, SqlDialect? dialectOverride = null)` | Translates a CEL AST into parameterized SQL (`WhereClause` + `Parameters`) for SQL Server, PostgreSQL, MySQL, SQLite, or Oracle. |
| `JsonCelEvaluator.EvaluateJson` / `QueryJson` | `bool EvaluateJson(string celFilter, string rootVarName, string rawJson)` | Evaluates CEL filters and comprehensions over `System.Text.Json` payloads. |
| `XmlCelEvaluator.EvaluateXml` / `QueryXml` | `bool EvaluateXml(string celFilter, string rootVarName, string rawXml)` | Namespace-agnostic SOAP/XML evaluation over `XDocument`. |
| `AipConventions.ResolveFieldMaskColumns` | `IReadOnlyList<string> ResolveFieldMaskColumns(string? fieldMaskHeader, ...)` | Validates and maps AIP-157 FieldMask paths to database column names. |
| `AipConventions.EncodePageToken` / `DecodePageToken` | `string EncodePageToken(int offset, string? lastId = null)` | Encodes and decodes AIP-158 Base64 cursor pagination tokens. |

---

## 3. Hello Graph: Native .NET Object Graph User Guide (`ObjectCelEvaluator`)

Let's define a domain object graph using modern **C# immutable `record`s** (which use `init`-only backing fields), **nullable intermediate references**, and **nested collections**:

```csharp
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

public sealed record AddressNode(
    [property: JsonPropertyName("city")] string City,
    [property: JsonPropertyName("country")] string Country
);

public sealed record CustomerNode(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("address")] AddressNode? Address // Nullable intermediate node!
);

public sealed record OrderItemNode(
    [property: JsonPropertyName("sku")] string Sku,
    [property: JsonPropertyName("qty")] int Quantity,
    [property: JsonPropertyName("unit_price")] decimal UnitPrice
);

public sealed record DomainOrderGraph(
    [property: JsonPropertyName("order_id")] string OrderId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("total_amount")] decimal TotalAmount,
    [property: JsonPropertyName("customer")] CustomerNode? Customer,
    [property: JsonPropertyName("items")] IReadOnlyList<OrderItemNode> Items,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt
);
```

---

### 3.1 Mode 1 — Zero-Ceremony Hot-Load ("Hello Graph")

By default, pass any C# object directly to `compiler.EvaluateObject`, `compiler.QueryObject`, or `compiler.FilterObjects`. On first encounter of a `Type`, `ObjectCelEvaluator` compiles expression-tree property getters (`PascalCase`, `camelCase`, `snake_case`, and `[JsonPropertyName]`) and caches them in the unload-safe `ConditionalWeakTable<Type, NodeTypeMetadata>`:

```csharp
using System;
using EComponent.Cel.QueryEngine;
using EComponent.Cel.QueryEngine.Evaluators;

var compiler = new CelCompiler();

var order = new DomainOrderGraph(
    OrderId: "ORD-2026-9001",
    Status: "BOOKED",
    TotalAmount: 1450.00m,
    Customer: new CustomerNode(
        Id: "CUST-42",
        Name: "Acme Corp",
        Tier: "ENTERPRISE",
        Address: null // Intermediate reference is null!
    ),
    Items: new[]
    {
        new OrderItemNode("CEL-GW-PRO", 2, 500.00m),
        new OrderItemNode("SANDBOX-ADDON", 1, 450.00m)
    },
    CreatedAt: DateTimeOffset.UtcNow
);

// 1. Boolean Evaluation with Null-Safe Intermediate Navigation
//Even though `order.Customer.Address` is null, `order.customer.address.city != 'GRU'`
// safely evaluates to true without throwing NullReferenceException!
bool isMatched = compiler.EvaluateObject(
    "order.status == 'BOOKED' && " +
    "order.customer.tier == 'ENTERPRISE' && " +
    "!has(order.customer.address) && " +
    "order.customer.address.city != 'GRU' && " +
    "order.items.exists(i, i.sku == 'CEL-GW-PRO' && i.qty >= 2)",
    "order",
    order
);
Console.WriteLine($"Order matched: {isMatched}"); // True

// 2. Arbitrary CEL Projection / Comprehension (`QueryObject`)
var highValueSkus = compiler.QueryObject(
    "order.items.filter(i, i.unit_price >= 500).map(i, i.sku)",
    "order",
    order
);

// 3. Top-Level Generic Collection Filtering (`FilterObjects<T>`)
var filteredItems = compiler.FilterObjects(
    order.Items,
    "item",
    "item.qty >= 2 && item.unit_price >= 100"
);
Console.WriteLine($"Filtered items count: {filteredItems.Count}"); // 1
```

---

### 3.2 Copy-on-Write Deep Graph Pruning (`FilterGraphObject`) & FieldMask (`ApplyObjectFieldMask`)

Even on immutable C# `record`s with `init`-only properties, `FilterGraphObject` and `ApplyObjectFieldMask` clone the spine via compiled `MemberwiseClone` delegates and update only the cloned backing fields — **never mutating the caller's original `order` instance**:

```csharp
// 1. Copy-on-Write Deep Collection Pruning (`FilterGraphObject`)
DomainOrderGraph prunedOrder = compiler.FilterGraphObject(
    order,
    collectionPath: "items", // or deep path like "customer.orders"
    itemVarName: "item",
    celPredicate: "item.qty >= 2"
);

Console.WriteLine(order.Items.Count);       // Still 2 (original record is untouched!)
Console.WriteLine(prunedOrder.Items.Count); // 1 ("CEL-GW-PRO")

// 2. Copy-on-Write AIP-157 FieldMask Projection (`ApplyObjectFieldMask`)
// Retains ONLY order_id, customer.name, and items.sku; resets all other properties on the clone.
DomainOrderGraph maskedOrder = compiler.ApplyObjectFieldMask(
    order,
    new[] { "order_id", "customer.name", "items.sku" }
);

Console.WriteLine(order.TotalAmount);       // Still 1450.00m (original untouched!)
Console.WriteLine(maskedOrder.TotalAmount); // 0m (zeroed on clone)
Console.WriteLine($"{maskedOrder.Customer?.Name} / Tier={maskedOrder.Customer?.Tier ?? "null"}"); // "Acme Corp / Tier=null"
Console.WriteLine($"{maskedOrder.Items[0].Sku} / Price={maskedOrder.Items[0].UnitPrice}");        // "CEL-GW-PRO / Price=0"
```

---

### 3.3 Compiled Topology Mapping (`TransformObject<TSource, TTarget>`)

When mapping between a third-party graph node and an internal DTO, `ObjectCelEvaluator.TransformObject<TSource, TTarget>` compiles a single `Expression.Block` per `(typeof(TSource), typeof(TTarget))` pair and caches it inside a nested `ConditionalWeakTable`:

```csharp
public sealed class OrderSummaryDto
{
    public string OrderId { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal TotalAmount { get; set; }
}

OrderSummaryDto summary = ObjectCelEvaluator.TransformObject<DomainOrderGraph, OrderSummaryDto>(order);
Console.WriteLine($"{summary.OrderId}: {summary.Status} (${summary.TotalAmount})");
```

---

### 3.4 Mode 2 — Startup Cold-Load (`RegisterGraphType<T>()` & `GraphTypeToken<T>`)

To eliminate all expression-tree compilation latency on the first request, pre-register your root graph types at application startup (`Program.cs`):

```csharp
using EComponent.Cel.QueryEngine.Evaluators;

// Pre-compiles IL getters, backing-field setters, and MemberwiseClone spine cloners
// for DomainOrderGraph, CustomerNode, AddressNode, and OrderItemNode at startup:
public static class GraphRegistry
{
    public static readonly GraphTypeToken<DomainOrderGraph> OrderToken =
        ObjectCelEvaluator.RegisterGraphType<DomainOrderGraph>();
}

// Evaluate using the strongly-typed GraphTypeToken<DomainOrderGraph>:
bool matched = ObjectCelEvaluator.EvaluateObject(
    GraphRegistry.OrderToken,
    "order.status == 'BOOKED' && order.total_amount > 1000",
    "order",
    order
);
```

---

### 3.5 Mode 3 — Maximum Performance Chasers: Compile-Time `CEL_STRICT_COLD_LOAD`

For latency-critical services where you want the **C# compiler (`csc`) to reject any untyped Hot-Load call at build time** AND fail in $O(1)$ if an unregistered type ever reaches the evaluator, define **`CEL_STRICT_COLD_LOAD`** in your `.csproj`:

```xml
<PropertyGroup>
  <DefineConstants>$(DefineConstants);CEL_STRICT_COLD_LOAD</DefineConstants>
</PropertyGroup>
```

When `CEL_STRICT_COLD_LOAD` is defined:
1. **Compile-Time Error (`CEL001`)**: Calling untyped `EvaluateObject(string, string, object?)` or `QueryObject(string, string, object?)` triggers an immediate C# compiler error (`[Obsolete(..., error: true, DiagnosticId = "CEL001")]`), forcing all call sites to pass a `GraphTypeToken<T>` obtained from `RegisterGraphType<T>()`.
2. **Runtime $O(1)$ Cold-Load Enforcement**: `ObjectCelEvaluator.StrictColdLoadOnly` is `true`, and `GetOrCreateMetadata(Type)` throws `InvalidOperationException` immediately if a type was not cold-registered at startup.

---

## 4. Entity Framework Core (`IQueryable<T>`) & Multi-Dialect Parameterized SQL

### 4.1 Entity Framework Core / `IQueryable<T>`

```csharp
using EComponent.Cel.QueryEngine.Linq;
using Microsoft.EntityFrameworkCore;

var activeOrders = await dbContext.Orders
    .AsNoTracking()
    .ApplyCelFilter("status == 'ACTIVE' && total_amount >= 150.0 && customer_email.endsWith('@example.com')")
    .ToListAsync();
```

### 4.2 Multi-Dialect Parameterized SQL (Dapper / ADO.NET)

Supports `SqlDialect.PostgreSql`, `SqlDialect.SqlServer`, `SqlDialect.MySql`, `SqlDialect.Sqlite`, and `SqlDialect.Oracle`:

```csharp
using EComponent.Cel.QueryEngine;
using EComponent.Cel.QueryEngine.Sql;

var compiler = new CelCompiler(SqlDialect.PostgreSql)
    .MapColumn("customer_tier", "CustomerTier");

SqlTranslationResult sql = compiler.TranslateToSql(
    "status == 'ACTIVE' && customer_tier in ['GOLD', 'PLATINUM'] && total >= 250"
);

// sql.WhereClause -> (("status" = @p0 AND "CustomerTier" IN (@p1, @p2)) AND "total" >= @p3)
// sql.Parameters  -> { ["@p0"] = "ACTIVE", ["@p1"] = "GOLD", ["@p2"] = "PLATINUM", ["@p3"] = 250L }
```

---

## 5. IDE-First Bidirectional LINQ Expression Trees (`WhereCel`, `CelQuery<T>`, `CelFn` & Typed FieldMasks)

Why write raw string expressions in C# when the Roslyn compiler can inspect `Expression<Func<T, bool>>` and `Expression<Func<T, TSelection>>` expression trees at runtime?

`EComponent.Cel.QueryEngine` provides a **Bidirectional Expression-Tree Engine**:
1. **Forward (`CEL String -> Expression<Func<T, bool>>`)**: `CompileToExpression<T>(celString)` and `IQueryable<T>.ApplyCelFilter(celString)` compile incoming wire CEL strings into native EF Core / LINQ expression trees (including `.exists(...)`, `.all(...)`, `.matches(...)`, `size(...)`, `has(...)`, ternary `?:`, and `[JsonPropertyName]` mapping).
2. **Reverse (`Expression<Func<T, bool>> -> Canonical AIP-160 CEL String & SQL`)**: `CelLambdaTranslator.TranslateToCel<T>` and `CelQuery<T>` inspect strongly-typed C# lambdas (with full Visual Studio / Rider / VS Code IntelliSense and refactoring safety), evaluate captured local closure variables, and emit canonical AIP-160 CEL strings, parameterized SQL, or Copy-on-Write object graph transformations.

### 5.1 Lambda-to-CEL Translation (`TranslateToCel<T>` & Closure Capture)

```csharp
using EComponent.Cel.QueryEngine;
using EComponent.Cel.QueryEngine.Linq;

var compiler = new CelCompiler(SqlDialect.PostgreSql);

// Local C# variables and closures are automatically evaluated and serialized into safe CEL literals:
decimal minAmount = 250.50m;
string requiredDomain = "@example.com";

string celFilter = compiler.TranslateToCel<OrderRecord>(o =>
    o.IsActive &&
    o.TotalAmount >= minAmount &&
    o.CustomerEmail.EndsWith(requiredDomain) &&
    CelFn.In(o.CustomerTier, "GOLD", "PLATINUM") &&
    o.Items.Any(i => i.Sku.StartsWith("CEL-") && i.Quantity >= 2)
);

// celFilter ->
// ((isActive && totalAmount >= 250.50) && customerEmail.endsWith("@example.com")) &&
// customerTier in ["GOLD", "PLATINUM"] &&
// items.exists(i, i.sku.startsWith("CEL-") && i.qty >= 2)
```

> **Naming Policy Support (`CelNamingPolicy`)**:
> - `CelNamingPolicy.CamelCase` (default): converts `o.CustomerTier` to `customerTier` (while always respecting explicit `[JsonPropertyName("...")]` attributes first).
> - `CelNamingPolicy.SnakeCase`: converts `o.CustomerTier` to `customer_tier`.
> - `CelNamingPolicy.Exact`: preserves `o.CustomerTier` as `CustomerTier`.

---

### 5.2 `CelFn` IDE IntelliSense Helpers (`CelFn.In`, `CelFn.Matches`, `CelFn.Has`, `CelFn.Size`, `CelFn.Exists`, `CelFn.All`)

The static `CelFn` helper class exposes CEL-specific operators directly inside C# lambdas **and** executes natively in-memory when compiled as a delegate:

| C# Lambda Syntax | Translated AIP-160 CEL Output |
| :--- | :--- |
| `CelFn.In(o.Status, "BOOKED", "PAID")` or `allowedList.Contains(o.Status)` | `status in ["BOOKED", "PAID"]` |
| `CelFn.Matches(o.OrderId, "^ORD-[0-9]{4}$")` or `Regex.IsMatch(o.OrderId, "...")` | `orderId.matches("^ORD-[0-9]{4}$")` |
| `CelFn.Has(o.Customer.Address)` or `o.Customer != null` | `has(customer.address)` / `customer != null` |
| `CelFn.Size(o.Items) > 0` or `o.Items.Count > 0` | `size(items) > 0` |
| `CelFn.Exists(o.Items, i => i.UnitPrice > 100m)` or `o.Items.Any(i => ...)` | `items.exists(i, i.unitPrice > 100)` |
| `CelFn.All(o.Items, i => i.Quantity > 0)` or `o.Items.All(i => ...)` | `items.all(i, i.qty > 0)` |

---

### 5.3 Fluent `CelQuery<T>` Builder (Typed CEL + AIP-157 FieldMask + Multi-Dialect SQL)

Use `CelQuery.For<T>()` (or `compiler.Query<T>()`) to compose multi-clause filters and anonymous-type AIP-157 FieldMask projections without a single magic string:

```csharp
using EComponent.Cel.QueryEngine;
using EComponent.Cel.QueryEngine.Linq;
using EComponent.Cel.QueryEngine.Sql;

var query = CelQuery.For<OrderRecord>(CelNamingPolicy.SnakeCase)
    .Where(o => o.Status == "ACTIVE" && o.TotalAmount >= 100m)
    .And(o => CelFn.In(o.CustomerTier, "GOLD", "PLATINUM"))
    .AndNot(o => o.CustomerEmail.EndsWith("@competitor.com"))
    .SelectMask(o => new
    {
        o.OrderId,
        o.Status,
        o.TotalAmount,
        o.Customer.Name
    });

// 1. Canonical AIP-160 CEL string (ready to send over gRPC / HTTP query params):
string cel = query.ToCelString();
// -> ((status == "ACTIVE" && total_amount >= 100) && customer_tier in ["GOLD", "PLATINUM"]) && !(customer_email.endsWith("@competitor.com"))

// 2. Canonical AIP-157 FieldMask paths & comma-separated header:
IReadOnlyList<string> maskPaths = query.ToFieldMaskPaths(); // ["order_id", "status", "total_amount", "customer.name"]
string maskHeader = query.ToFieldMaskHeader();              // "order_id,status,total_amount,customer.name"

// 3. Direct Multi-Dialect Parameterized SQL generation:
SqlTranslationResult sql = query.ToSql(new CelCompiler(SqlDialect.PostgreSql));
```

---

### 5.4 Zero-Magic-String Graph Pruning & Typed FieldMask (`FilterGraphByCel` & `ApplyFieldMaskByCel`)

You can also prune nested collections and apply Copy-on-Write FieldMasks on in-memory C# object graphs using strongly-typed lambdas:

```csharp
using EComponent.Cel.QueryEngine.Linq;

// 1. Prune `order.Items` using a typed collection selector + typed item predicate (Copy-on-Write):
DomainOrderGraph prunedOrder = order.FilterGraphByCel(
    collectionSelector: o => o.Items,
    itemPredicate: i => i.UnitPrice > 0m && i.Quantity >= 2
);

// 2. Project an AIP-157 FieldMask using an anonymous C# projection lambda (Copy-on-Write):
DomainOrderGraph maskedOrder = prunedOrder.ApplyFieldMaskByCel(o => new
{
    o.OrderId,
    CustomerName = o.Customer!.Name,
    City = o.Customer.Address!.City
});
```

---

## 6. Wire Payloads Guide: JSON (`System.Text.Json`) & SOAP/XML (`XDocument`)

```csharp
var compiler = new CelCompiler();

// 1. JSON with list comprehensions (.all, .exists, .exists_one, .filter, .map)
bool isPaid = compiler.EvaluateJson(
    jsonPayload,
    "status == 'PAID' && items.all(i, i.qty > 0) && items.exists(i, i.price >= 100)"
);

// 2. SOAP / XML with automatic namespace stripping & attribute projection
bool soapApproved = compiler.EvaluateXml(
    soapEnvelopeXml,
    "Envelope.Body.GetOrderResponse.Status == 'APPROVED' && Envelope.Body.GetOrderResponse.Amount > 1000"
);
```

---

## 7. AIP-157 FieldMask & AIP-158 Cursor Pagination (`AipConventions`)

```csharp
var compiler = new CelCompiler(SqlDialect.PostgreSql);

// 1. Resolve AIP-157 FieldMask into safe SQL column names (via string[] or typed lambda!)
IReadOnlyList<string> columns = compiler.ResolveFieldMaskColumns<OrderRecord, object>(
    o => new { o.OrderId, o.Status, o.TotalAmount },
    allowedColumns: new[] { "order_id", "status", "total_amount", "created_at" },
    namingPolicy: CelNamingPolicy.SnakeCase
);

// 2. Encode & Decode AIP-158 opaque cursor tokens
string nextPageToken = compiler.EncodePageToken(offset: 50, lastId: "ORD-1050");
(int offset, string? lastId) = compiler.DecodePageToken(nextPageToken);
```

---

## 8. License & Companion Projects

- **Go Companion Port**: [`github.com/e-component/cel-queryengine`](https://github.com/e-component/cel-queryengine) — GORM AST translator, Go `reflect` Two-Tiered Object Graph Evaluator, JSON, XML/SOAP, and `protoreflect` evaluator.
- **CEL Studio (Desktop & Enterprise Web)**: [https://www.cel-studio.io](https://www.cel-studio.io)

Copyright © 2026-2027 **e-Component Computing LLC** (`https://github.com/e-component`).  
Licensed under the **Apache License, Version 2.0**. See [LICENSE](LICENSE) for details.
