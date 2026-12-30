# Migrating from Foundatio.Parsers

Foundatio.Lucene replaces Foundatio.Parsers. It supports the same query, sort, and aggregation syntax and the same Elasticsearch features, is much faster (see [Performance](./performance)), and builds Entity Framework Core expressions instead of Dynamic LINQ strings. This guide lists what changes when you migrate.

## Packages

| Foundatio.Parsers | Foundatio.Lucene |
|---|---|
| `Foundatio.Parsers.LuceneQueries` | `Foundatio.Lucene` |
| `Foundatio.Parsers.ElasticQueries` | `Foundatio.Lucene.Elasticsearch` (Elastic.Clients.Elasticsearch 9.x) |
| `Foundatio.Parsers.SqlQueries` | `Foundatio.Lucene.EntityFramework` (LINQ expression trees, no Dynamic LINQ) |

## Synchronous building with an explicit async phase

Foundatio.Parsers was asynchronous from end to end because a few callbacks (field and include resolvers, mapping loads, geo lookups) could be asynchronous. Foundatio.Lucene parses and builds synchronously and runs those callbacks in a separate resolution phase first:

```csharp
// Everything is known up front: synchronous, no allocations for tasks.
var query = parser.BuildQuery("status:open");

// Async dependencies are configured: resolve them, then build.
var query = await parser.BuildQueryAsync("status:open @include:saved");
```

The synchronous methods throw `InvalidOperationException` when the parser has asynchronous dependencies that haven't been resolved. An `ElasticMappingResolver` created from a client is the exception: a synchronous build loads its mapping with a blocking request if it isn't loaded yet. Await `EnsureLoadedAsync` at startup to avoid that.

| Foundatio.Parsers async hook | Foundatio.Lucene |
|---|---|
| `QueryFieldResolver` (`Task<string?>`) | `FieldResolver` (sync) or `AsyncFieldResolver` (resolution phase) |
| `IncludeResolver` (`Task<string?>`) | `Includes` (dictionary) or `IncludeResolver` (resolution phase) |
| Geo location resolver (`UseGeo`) | `GeoLocationResolver` (resolution phase) |
| Server mapping loads | `ElasticMappingResolver.EnsureLoadedAsync` (resolution phase); lookups are synchronous |
| `RuntimeFieldResolver` | `RuntimeFieldResolver` (resolution phase) |
| `NestedFilterResolver` | `NestedFilterResolver` (resolution phase) |
| Async custom visitors | Synchronous visitors; do lookups in a resolver or before building |

Resolvers are asynchronous delegates. A resolver that doesn't do I/O (a static per-tenant nested filter, say) returns `ValueTask.FromResult(...)`, and you call the `Async` methods as you did with Foundatio.Parsers.

## Configuration

Settings that Foundatio.Parsers kept on the visitor context move to options. Configure the parser once, and pass per-request (or per-tenant, per-index) settings as an immutable `ElasticsearchQueryOptions` record, which is safe to cache and share.

| Foundatio.Parsers | Foundatio.Lucene |
|---|---|
| `new ElasticQueryParser(c => ...)` | `new ElasticsearchQueryParser(c => ...)` |
| `c.UseMappings(client, index)`, `c.UseMappings<T>(descriptor, client, index)`, and the other overloads | `c.UseMappings(ElasticMappingResolver.Create(client, index))`, `ElasticMappingResolver.Create<T>(descriptor, client, index)`, and so on; `c.UseMappings(typeMapping)` for a code mapping |
| `c.SetLoggerFactory(factory)` | pass a logger to `ElasticMappingResolver.Create(..., logger)` (the only component that logs) |
| `c.UseFieldMap(map)` | `c.FieldMap = new FieldMap { ... }` (case-insensitive, hierarchical) |
| `c.UseFieldResolver(resolver, priority)` | `c.FieldResolver = ...` or `c.AsyncFieldResolver = ...`; the `priority` arguments of the `Use*` methods are gone (replace or reorder the built-in visitors instead) |
| `c.UseIncludes(...)` | `c.Includes = ...` or `c.IncludeResolver = ...` |
| `c.UseGeo(resolver)` | `c.GeoLocationResolver = ...` (geo queries work without it) |
| `c.UseNested()` | on by default (`c.UseNested = false` to disable) |
| `c.UseNestedFilter(...)` | `c.NestedFilterResolver = ...` |
| `c.UseRuntimeFieldResolver(...)` | `c.RuntimeFieldResolver = ...`; read `context.RuntimeFields` after building |
| `c.UseOptInRuntimeFieldResolver(...)` | set `RuntimeFieldResolver` only in the `ElasticsearchQueryOptions` of the requests that opt in |
| runtime fields added to `context.RuntimeFields` before building | `var context = parser.CreateContext(); context.AddRuntimeField(...)`, then build with that context |
| `c.SetValidationOptions(...)` | `c.ValidationOptions = ...` |
| `c.SetDefaultFields(...)` | `c.DefaultFields = [...]` |
| `c.AddVisitor(visitor, priority)` | `c.AddVisitor(visitor, priority)`: runs on queries, sorts, and aggregations as before (query priorities: includes 0, field resolution 10, validation 30) |
| `c.AddQueryVisitor` / `AddSortVisitor` / `AddAggregationVisitor` | same names |
| `node.SetSort(...)`, `node.SetAggregation(...)` from a visitor | same names (Elasticsearch); custom aggregation types work when a visitor sets the aggregation |
| `parser.ParseAsync(query)` (processed tree) | `parser.Parse(query)` or `parser.ParseAsync(query)` |
| `context.UseScoring` / `UseSearchMode()` | `c.UseScoring`, `c.UseSearchMode()`, or `options.UseScoring` |
| `context.DefaultOperator` | `c.DefaultOperator` or `options.DefaultOperator` (default AND, as before) |
| `context.DefaultTimeZone` | `c.DefaultTimeZone` or `options.DefaultTimeZone` |
| `context.EnableRuntimeFieldResolver(false)` | `options.EnableRuntimeFieldResolver = false` |
| `context.SetValue("StartDate", ...)` | `options.StartDate` / `options.EndDate` |

`BuildAggregationsAsync` returned an `AggregationMap`; `BuildAggregations` returns an `IDictionary<string, Aggregation>` you can assign directly to the search request.

## The syntax tree

The node model is new. Foundatio.Parsers used a binary tree of `GroupNode`s with `Left`/`Right`, and terms carried their field, prefix, and negation. Foundatio.Lucene uses explicit node types:

| Foundatio.Parsers | Foundatio.Lucene |
|---|---|
| `GroupNode` (implicit, `Left`/`Right`/`Operator`) | `BooleanQueryNode` with `Clauses`, each with an `Occur` (`Must`, `Should`, `MustNot`) |
| `GroupNode` with `HasParens` | `GroupNode` |
| `GroupNode` or `TermNode` with `Field` | `FieldQueryNode` wrapping the value |
| `TermNode` with `IsQuotedTerm` / `IsRegexTerm` | `PhraseNode` / `RegexNode` |
| `TermRangeNode` | `RangeNode` |
| `Prefix`, `IsNegated` | the clause's `Occur` (and `Modifier`, which records what was written) |
| `Boost`, `Proximity` (strings) | `BoostText`/`ProximityText` (raw) plus typed `Boost`, `FuzzyDistance`, `Slop` |
| `Data`, `Clone()` | `Data`, `Clone()` |
| `Parent` | not stored; visitors track their own path |

Visitors derive from `QueryVisitor` and override synchronous `Visit` methods, returning the node (or a replacement):

```csharp
public class LowercaseTermsVisitor : QueryVisitor
{
    protected override QueryNode Visit(TermNode node, IQueryVisitorContext context)
    {
        node.Term = node.Term.ToLowerInvariant();
        return node;
    }
}
```

`GenerateQueryVisitor` becomes `QueryStringBuilder.ToQueryString`, `DebugQueryVisitor` becomes `node.ToDebugString()`, and `InvertQueryVisitor`, `RemoveFieldsQueryVisitor`, `CleanupQueryVisitor`, and `GetReferencedFields()` are available with the same purpose.

To override the Elasticsearch query for a node, call `node.SetQuery(query)` from a visitor, as before (on a group it replaces the whole group; see the table below).

## Behavior changes

Most queries behave exactly as before. These are the intentional differences, most of them fixes:

| Area | Foundatio.Parsers | Foundatio.Lucene |
|---|---|---|
| Operator precedence | none; `a AND b OR c` meant `a AND (b OR c)` | NOT, then AND, then OR; `a AND b OR c` means `(a AND b) OR c` |
| `-x` next to an explicit OR | `a OR -b` meant a or not b | `-` always prohibits (Lucene): `a OR -b` means a and not b; write `a OR NOT b` for the alternative |
| `*:*` | an `exists` query on the field `*` | match all |
| Field groups | the field applied only to the group's direct children, so `f:(>=1 AND <10)` silently dropped `<10` | the field applies to everything in the group |
| Invalid input | some errors produced empty or partial queries | every syntax error is reported, with its position |
| Unknown aggregation types | silently produced nothing | validation error |
| Values that don't fit the field type (`number:abc`) | sent to Elasticsearch, which rejected the request | validation error |
| `^` with a number on a date range | a time zone named `2` | validation error (on date ranges `^` is the time zone) |
| Terms order from sub-aggregations | reverse source order | source order |
| `InvertQueryVisitor` | inverted clauses one at a time depending on where scope fields appeared | negates everything outside the scope fields as one unit, which is the exact complement within the scope |
| Includes inside aggregation groups | `@include:x` could be expanded as a saved query | inside an aggregation group `@include` is always the terms/top hits modifier |
| `FieldMap` | case-sensitive | case-insensitive |
| Date terms (`created:2024-01-01`) | a `term` query on the value, without a time zone | a `range` over the whole period (`gte`/`lte` `2024-01-01\|\|/d`) in the default time zone, so it matches every time that day |
| Partial dates in ranges (`created:[2024-01 TO 2024-02]`) | passed through, and Elasticsearch filled missing parts with `01` | rounded to the whole period (`2024-01\|\|/M`), like Lucene |
| Default fields a term can't apply to (`hello` with a numeric default field) | sent to Elasticsearch, which rejected or ignored the clause | that default field is skipped |
| `match_only_text` and `search_as_you_type` fields | treated as exact values, so `message:ERROR` was a `term` query that never matched the lowercased text | analyzed text, like `text` |
| Server mapping that can't be loaded | every field was unmapped | an exception when there is no earlier or code mapping (a missing index is still unmapped) |
| Exceptions thrown by resolvers | passed through or part of the error message | a validation error with a generic message; the original is its `InnerException` |
| Sort `field:value` | the value replaced the field, so `created:desc` sorted on a field named `desc`, and geo distance sorts only worked when built in code | `:asc` and `:desc` set the direction, a value on a `geo_point` field sorts by distance (`location:"51.5,-0.12"`), and other values are validation errors (a visitor can handle them with `SetSort`) |
| Sort `_score`, `_doc` | field sorts on fields named `_score` and `_doc` | score and index-order sorts |
| Date histogram `@missing:date` | parsed in local time | parsed as UTC |
| Date histogram written as a term (`date:created`) | no time zone | the default time zone, like the group form |
| Unknown aggregation modifiers (`@missing` on `min`), invalid intervals and offsets, out-of-range percentiles | ignored or passed through | validation errors |
| `_missing_` on a nested field (`_missing_:children.name`) | some nested document lacks the field, so documents without nested documents didn't match | no nested document has the field, like the Entity Framework provider and the SQL provider in Foundatio.Parsers |
| A bare `*` with default fields | `exists` on a single default field, or `query_string` over several | match all (`field:(*)` is an `exists` query on the field, as before) |
| `node.SetQuery(...)` on a group | the custom query was combined with the group's children | the custom query replaces the group's query |
| Terms aggregation `@field_type` meta on a text field | `text` for `terms:title`, `keyword` for `terms:(title)` | the type of the field that's aggregated (`keyword` for the keyword sub-field) in both forms |
| Syntax errors in provider methods | `QueryValidationException` | `QueryValidationException`, as before, with each syntax error's position and parse error code |
| A `null` query, sort, or aggregation string | treated as empty | `ArgumentNullException` (the EF `Where(query, parser)` and `OrderBy(sort, parser)` extensions still treat null or blank as no filter or sort) |
| `NestedPathResolver` | static helper class | `resolver.GetMapping(field, followAlias: true)` has the `NestedPath` and `NestedPathChain` |

The syntax itself is a superset, except for boosts on `*` (`title:*^2`) and empty range bounds (`price:["" TO 5]`), which are syntax errors: everything else Foundatio.Parsers accepted is accepted, and a few things it rejected now work, such as unquoted times in values (`time:10:30:00`) and escaping any character. In a field group a number before a colon starts a time, so a field with a numeric name needs a backslash there: `obj:(\404:x)`.

## SqlQueries to Entity Framework

`SqlQueryParser` produced Dynamic LINQ text; `EntityFrameworkQueryParser` builds expression trees, so there's no Dynamic LINQ dependency, no `FTS.Contains` function to map, and no way for query values to inject expressions.

| Foundatio.Parsers.SqlQueries | Foundatio.Lucene.EntityFramework |
|---|---|
| `new SqlQueryParser(c => ...)` | `new EntityFrameworkQueryParser(c => ...)` |
| `parser.GetContext(db.Employees.EntityType)` | not needed: `db.Employees.Where(query, parser)` reads the model, or use `c.UseModel(db.Model)` / `options.Model` |
| `await parser.ToDynamicLinqAsync(query, context)` + `Where(parsingConfig, text)` | `query.Where(text, parser)`, `parser.BuildFilter<T>(text)`, or `BuildFilterAsync` for async resolvers |
| `c.SetDefaultFields(fields, SqlSearchOperator.Contains)` | `c.SetDefaultFields(fields, SearchOperator.Contains)` |
| `c.SetFullTextFields([...])` | `c.AddFullTextFields(...)` |
| `c.SetSearchTokenizer(...)` | `c.UseSearchTokenizer(...)`; `FieldInfo` is `Field`, and it also runs for number, date, and other non-string default fields |
| `c.SetDateTimeParser(...)` / `SetDateOnlyParser(...)` | dates are parsed as ISO 8601 and date math with the invariant culture (slash dates are month first: `01/02/2024` is January 2); `c.SetDefaultTimeZone(...)`, `c.SetDateTimeStorageTimeZone(...)`, and `c.TimeProvider` control how they're interpreted. For other formats, rewrite values in a visitor or register the field with a custom expression builder |
| `context.Fields` (every queryable field) | `parser.GetField<T>(name)` for a single field |
| `c.UseIncludes(..., includeName)` | the include field is always `@include`; to keep another name, see [Keeping a custom include name](#keeping-a-custom-include-name) |
| `c.SetFieldDepth(n)` | `c.SetMaxFieldDepth(n)` |
| `c.UseEntityTypePropertyFilter` / `NavigationFilter` / `SkipNavigationFilter` | same names |
| custom `EntityFieldInfo`s on the context + a visitor calling `node.SetQuery("...")` | `EntityFrameworkQueryOptions.AdditionalFields` + `c.UseCustomFieldExpressionBuilder(...)`, or `node.SetFilterExpression(lambda)` from a visitor |
| no sorting | `query.OrderBy(sort, parser)` / `parser.BuildSort<T>(sort)` |

Behavior differences, in addition to the ones above:

- Unknown fields and values that don't fit the field type (`salary:abc`) are validation errors instead of passing through or producing empty output.
- Field groups (`name:(a OR b)`), open-ended ranges (`salary:[* TO 5]`), and date rounding (`now/d`) work, and dates round like Elasticsearch: `created:>2024-01-01` starts on January 2.
- Terms on full-text fields use `CONTAINS` whether or not they have a field. Set `c.MatchFullTextFieldsExactly = true` to keep comparing terms that have a field with `=`. `Contains` default-field searches on full-text fields use the prefix term `"john*"` instead of `"*john*"`, and advanced wildcards on full-text fields fall back to `LIKE` instead of being rejected.
- Field paths may revisit an entity type (`manager.manager.name`), bounded by `MaxFieldDepth`, and field metadata is cached per parser rather than globally.

See [Entity Framework](./entity-framework) for details.

### Keeping a custom include name

If saved queries use another include field, such as `@segment:active`, rename it with a visitor that runs before includes are expanded:

```csharp
public sealed class SegmentIncludeVisitor : QueryVisitor
{
    protected override QueryNode Visit(FieldQueryNode node, IQueryVisitorContext context)
    {
        if (node.Field == "@segment")
            node.Field = "@include";

        return base.Visit(node, context);
    }
}

var parser = new EntityFrameworkQueryParser(c =>
{
    c.AddQueryVisitor(new SegmentIncludeVisitor(), priority: -1);
    c.IncludeResolver = async (name, context, token) => RenameSegments(await LoadSegmentAsync(name, token));
});

// The visitor doesn't see the text of nested includes, so rename them as they're loaded.
static string? RenameSegments(string? query)
{
    if (query is null)
        return null;

    var document = LuceneQuery.Parse(query).Document;
    new SegmentIncludeVisitor().Accept(document, new QueryVisitorContext());
    return QueryStringBuilder.ToQueryString(document);
}
```

## Validation

`QueryValidator` methods are synchronous (`ValidateQuery`, `ValidateSort`, `ValidateAggregations`), and the providers have their own `Validate*` methods (with `Async` versions) that include mapping-based field resolution. `QueryValidationOptions` has the same properties (`AllowedFields`, `RestrictedFields`, `AllowLeadingWildcards`, `AllowUnresolvedFields`, `AllowUnresolvedIncludes`, `AllowedOperations`, `RestrictedOperations`, `AllowedMaxNodeDepth`, `ShouldThrow`) plus `AllowedMaxSortFields`, `MaxIncludeDepth`, `MaxIncludeExpansions`, and `MaxResolverLookups`. Allowed and restricted fields also cover sub-fields, so restricting `secret` restricts `secret.keyword`. When either list is configured, terms without a field are rejected unless there are default fields, and `tophits` source is filtered to the permitted fields. Building a query always enforces validation.

`AllowedOperations` and `RestrictedOperations` now see every operation a query uses (`term`, `phrase`, `prefix`, `wildcard`, `fuzzy`, `regex`, `range`, `exists`, `missing`, `match_all`); Foundatio.Parsers only recorded `exists` and `missing` for queries. For aggregation expressions the operations are still the aggregation types. So if you shared one `QueryValidationOptions` with `AllowedOperations = { "terms", "date" }` between queries and aggregations, queries now fail validation: give aggregation requests their own options with `ElasticsearchQueryOptions.ValidationOptions`.

## Removed

- The Elasticsearch client helpers in `ElasticExtensions` (`GetErrorMessage`, `GetRequest`, `WaitForReady`, `QueryOnQueryString`, `IsBucketAggregation`, `TermsInclude.AddValue`, ...). They aren't about query parsing; copy the ones you use into your application.
- The per-node `@TimeZone` data (`SetTimeZone`/`GetTimeZone`). Set the time zone per request with `DefaultTimeZone`, or per range with `^`.
- `GetReferencedFields(currentGroupOnly)`. `GetReferencedFields()` returns the fields of the whole tree it's called on; call it on a group node for just that group.
