using System.Collections.Concurrent;
using Elastic.Clients.Elasticsearch.Mapping;
using Foundatio.Lucene.Ast;
using Foundatio.Lucene.Elasticsearch.Tests.Utility;
using Foundatio.Lucene.Extensions;
using Foundatio.Lucene.Visitors;

namespace Foundatio.Lucene.Elasticsearch.Tests.Unit;

public class FieldResolutionTests
{
    [Theory]
    [InlineData("KEYWORD:x", "{'term':{'keyword':{'value':'x'}}}")]
    [InlineData("Keyword:x", "{'term':{'keyword':{'value':'x'}}}")]
    [InlineData("obj.NAME:x", "{'term':{'obj.name':{'value':'x'}}}")]
    [InlineData("OBJ.Desc:x", "{'match':{'obj.desc':{'query':'x'}}}")]
    [InlineData("multiword:x", "{'match':{'multiWord':{'query':'x'}}}")]
    [InlineData("_exists_:KEYWORD", "{'exists':{'field':'keyword'}}")]
    [InlineData("NUMBER:[1 TO 2]", "{'range':{'number':{'gte':'1','lte':'2'}}}")]
    [InlineData("unmapped:x", "{'term':{'unmapped':{'value':'x'}}}")]
    public void BuildQuery_WithMappingAndDifferentCasing_UsesCanonicalFieldName(string query, string expected)
    {
        var parser = TestMapping.CreateScoringParser();

        var result = parser.BuildQuery(query);

        ElasticAssert.Json(expected, result);
    }

    [Theory]
    [InlineData("alias:x", "{'term':{'alias':{'value':'x'}}}")]
    [InlineData("textAlias:hello", "{'match':{'textAlias':{'query':'hello'}}}")]
    [InlineData("textAlias:\"hello world\"", "{'match_phrase':{'textAlias':{'query':'hello world'}}}")]
    public void BuildQuery_WithMappedFieldAlias_UsesAliasTargetType(string query, string expected)
    {
        var parser = TestMapping.CreateScoringParser();

        var result = parser.BuildQuery(query);

        ElasticAssert.Json(expected, result);
    }

    [Theory]
    [InlineData("user:x", "{'term':{'keyword':{'value':'x'}}}")]
    [InlineData("USER:x", "{'term':{'keyword':{'value':'x'}}}")]
    [InlineData("desc:hello", "{'match':{'obj.desc':{'query':'hello'}}}")]
    [InlineData("data.name:x", "{'term':{'obj.name':{'value':'x'}}}")]
    [InlineData("_exists_:user", "{'exists':{'field':'keyword'}}")]
    [InlineData("count:[1 TO 5]", "{'range':{'number':{'gte':'1','lte':'5'}}}")]
    [InlineData("kids:(kids.name:x)", "{'nested':{'path':'children','query':{'term':{'children.name':{'value':'x'}}}}}")]
    [InlineData("keyword:x", "{'term':{'keyword':{'value':'x'}}}")]
    public void BuildQuery_WithFieldMap_ResolvesAliasesToMappedFields(string query, string expected)
    {
        var parser = TestMapping.CreateScoringParser(c => c.FieldMap = new FieldMap
        {
            { "user", "keyword" },
            { "desc", "obj.desc" },
            { "data", "obj" },
            { "count", "number" },
            { "kids", "children" }
        });

        var result = parser.BuildQuery(query);

        ElasticAssert.Json(expected, result);
    }

    [Fact]
    public void BuildQuery_WithFieldMapPerRequest_OverridesConfiguredFieldMap()
    {
        var parser = TestMapping.CreateScoringParser(c => c.FieldMap = new FieldMap { { "user", "keyword" } });

        var result = parser.BuildQuery("user:x", new ElasticsearchQueryOptions { FieldMap = new FieldMap { { "user", "obj.name" } } });

        ElasticAssert.Json("{'term':{'obj.name':{'value':'x'}}}", result);
    }

    [Fact]
    public void BuildQuery_WithFieldResolver_ResolvesBeforeFieldMap()
    {
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.FieldResolver = (field, _) => field == "who" ? "keyword" : null;
            c.FieldMap = new FieldMap { { "who", "obj.name" }, { "what", "obj.desc" } };
        });

        var result = parser.BuildQuery("who:x what:y");

        ElasticAssert.Json("{'bool':{'must':[{'term':{'keyword':{'value':'x'}}},{'match':{'obj.desc':{'query':'y'}}}]}}", result);
    }

    [Fact]
    public void BuildQuery_WithThrowingFieldResolver_ThrowsValidationException()
    {
        var parser = TestMapping.CreateParser(c => c.FieldResolver = (_, _) => throw new InvalidOperationException("resolver broke"));

        var exception = Assert.Throws<QueryValidationException>(() => parser.BuildQuery("keyword:x"));

        Assert.Contains("could not be resolved", exception.Message);
        Assert.DoesNotContain("resolver broke", exception.Message);
        Assert.Equal("resolver broke", exception.InnerException?.Message);
    }

    [Fact]
    public async Task BuildQueryAsync_WithAsyncFieldResolver_ResolvesFieldsBeforeBuilding()
    {
        var requested = new ConcurrentBag<string>();
        var parser = TestMapping.CreateScoringParser(c => c.AsyncFieldResolver = async (field, _, cancellationToken) =>
        {
            requested.Add(field);
            await Task.Delay(10, cancellationToken);
            return field switch
            {
                "who" => "keyword",
                "when" => "date",
                _ => null
            };
        });

        var result = await parser.BuildQueryAsync("who:x when:>2024-01-01 keyword:y", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["keyword", "when", "who"], requested.Order(StringComparer.Ordinal));
        ElasticAssert.Json("{'bool':{'must':[{'term':{'keyword':{'value':'x'}}},{'range':{'date':{'gt':'2024-01-01||/d'}}},{'term':{'keyword':{'value':'y'}}}]}}", result);
    }

    [Fact]
    public async Task BuildQueryAsync_WithAsyncFieldResolverReturningNull_FallsBackToSyncResolver()
    {
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.AsyncFieldResolver = (field, _, _) => ValueTask.FromResult(field == "a" ? "keyword" : null);
            c.FieldResolver = (field, _) => field == "b" ? "obj.name" : null;
        });

        var result = await parser.BuildQueryAsync("a:x b:y", cancellationToken: TestContext.Current.CancellationToken);

        ElasticAssert.Json("{'bool':{'must':[{'term':{'keyword':{'value':'x'}}},{'term':{'obj.name':{'value':'y'}}}]}}", result);
    }

    [Fact]
    public async Task BuildQueryAsync_WithThrowingAsyncFieldResolver_ThrowsValidationException()
    {
        var parser = TestMapping.CreateParser(c => c.AsyncFieldResolver = (_, _, _) => throw new InvalidOperationException("lookup failed"));

        var exception = await Assert.ThrowsAsync<QueryValidationException>(() => parser.BuildQueryAsync("keyword:x", cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("could not be resolved", exception.Message);
        Assert.DoesNotContain("lookup failed", exception.Message);
        Assert.Equal("lookup failed", exception.InnerException?.Message);
        Assert.Contains(exception.Errors, e => e.Code == QueryErrorCode.UnresolvedField);
    }

    [Fact]
    public void BuildQuery_WithAsyncFieldResolver_ThrowsInvalidOperationException()
    {
        var parser = TestMapping.CreateParser(c => c.AsyncFieldResolver = (field, _, _) => ValueTask.FromResult<string?>(field));

        var exception = Assert.Throws<InvalidOperationException>(() => parser.BuildQuery("keyword:x"));

        Assert.Contains("Async", exception.Message);
    }

    [Theory]
    [InlineData("keyword:value", true)]
    [InlineData("KEYWORD:value", true)]
    [InlineData("alias:value", true)]
    [InlineData("obj.name:value", true)]
    [InlineData("children.grand.name:value", true)]
    [InlineData("text.keyword:value", true)]
    [InlineData("missing:value", false)]
    [InlineData("obj.missing:value", false)]
    [InlineData("_exists_:missing", false)]
    [InlineData("keyword:(a OR b) missing:c", false)]
    public void ValidateQuery_WithUnresolvedFieldsDisallowed_RejectsFieldsMissingFromMapping(string query, bool isValid)
    {
        var parser = TestMapping.CreateParser(c => c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false });

        var result = parser.ValidateQuery(query);

        Assert.Equal(isValid, result.IsValid);
        if (!isValid)
        {
            Assert.NotEmpty(result.UnresolvedFields);
            Assert.Contains(result.ValidationErrors, e => e.Code == QueryErrorCode.UnresolvedField);
        }
    }

    [Fact]
    public void BuildQuery_WithUnresolvedFieldsDisallowed_ReportsOriginalFieldName()
    {
        var parser = TestMapping.CreateParser(c =>
        {
            c.FieldMap = new FieldMap { { "known", "keyword" }, { "ghost", "missing_physical" } };
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
        });

        var valid = parser.BuildQuery("known:value");
        var exception = Assert.Throws<QueryValidationException>(() => parser.BuildQuery("ghost:value"));

        Assert.NotNull(valid.Bool);
        Assert.Contains("resolved", exception.Message);
        Assert.Contains("ghost", exception.Result.ReferencedFields);
        Assert.Contains("ghost", exception.Result.UnresolvedFields);
        Assert.DoesNotContain("missing_physical", exception.Result.UnresolvedFields);
    }

    [Fact]
    public void BuildQuery_WithUnresolvedFieldsAllowed_UsesFieldAsWritten()
    {
        var parser = TestMapping.CreateScoringParser();
        var context = parser.CreateContext();

        var result = parser.BuildQuery("missing:value", context);

        ElasticAssert.Json("{'term':{'missing':{'value':'value'}}}", result);
        Assert.True(context.ValidationResult.IsValid);
        Assert.Contains("missing", context.ValidationResult.UnresolvedFields);
    }

    [Theory]
    [InlineData("query")]
    [InlineData("sort")]
    [InlineData("aggregation")]
    public void Validate_WithUnresolvedFieldsDisallowed_AppliesToEveryExpressionType(string type)
    {
        var parser = TestMapping.CreateParser(c =>
        {
            c.FieldMap = new FieldMap { { "alias2", "keyword" }, { "ghost", "missing" } };
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
        });

        QueryValidationResult Validate(string field) => type switch
        {
            "sort" => parser.ValidateSort(field),
            "aggregation" => parser.ValidateAggregations($"terms:{field}"),
            _ => parser.ValidateQuery($"{field}:value")
        };

        Assert.True(Validate("alias2").IsValid);
        var invalid = Validate("ghost");
        Assert.False(invalid.IsValid);
        Assert.Contains("ghost", invalid.UnresolvedFields);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateQuery_WithMissingDefaultField_RejectsOnlyWhenDefaultFieldsAreUsed(bool mixed)
    {
        var parser = TestMapping.CreateParser(c =>
        {
            c.DefaultFields = mixed ? ["keyword", "missing"] : ["missing"];
            c.Includes = new Dictionary<string, string> { ["fragment"] = "value" };
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
        });

        var usesDefaults = parser.ValidateQuery("value");
        var usesDefaultsInInclude = parser.ValidateQuery("@include:fragment");
        var explicitFields = parser.ValidateQuery("keyword:value OR keyword:(value) OR number:[1 TO 2] OR _exists_:keyword");

        Assert.False(usesDefaults.IsValid);
        Assert.Equal(["missing"], usesDefaults.UnresolvedFields);
        Assert.False(usesDefaultsInInclude.IsValid);
        Assert.True(explicitFields.IsValid, explicitFields.Message);
        Assert.Throws<QueryValidationException>(() => parser.BuildQuery("value"));
    }

    [Fact]
    public void BuildQuery_WithFieldMapToUnmappedField_UsesTargetAndReportsAliasAsUnresolved()
    {
        var parser = TestMapping.CreateScoringParser(c => c.FieldMap = new FieldMap { { "ghost", "dynamic_field" } });
        var context = parser.CreateContext();

        var result = parser.BuildQuery("ghost:value", context);

        ElasticAssert.Json("{'term':{'dynamic_field':{'value':'value'}}}", result);
        Assert.Contains("ghost", context.ValidationResult.UnresolvedFields);
        Assert.Contains("dynamic_field", context.ValidationResult.ResolvedFields);
    }

    [Fact]
    public void BuildQuery_WithRuntimeFieldOnContext_TreatsFieldAsResolvedAndTyped()
    {
        var parser = TestMapping.CreateScoringParser(c => c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false });
        var context = parser.CreateContext();
        context.AddRuntimeField(new ElasticRuntimeField("computed", RuntimeFieldType.Long, "emit(doc['number'].value * 2)"));

        var result = parser.BuildQuery("computed:10 OR COMPUTED:[1 TO 5]", context);

        ElasticAssert.Json("{'bool':{'minimum_should_match':1,'should':[{'term':{'computed':{'value':10}}},{'range':{'computed':{'gte':'1','lte':'5'}}}]}}", result);
        Assert.Empty(context.ValidationResult.UnresolvedFields);
    }

    [Fact]
    public async Task BuildQueryAsync_WithRuntimeFieldResolver_CollectsRuntimeFieldsOnContext()
    {
        var requested = new ConcurrentBag<string>();
        var parser = TestMapping.CreateScoringParser(c => c.RuntimeFieldResolver = (field, _, _) =>
        {
            requested.Add(field);
            return ValueTask.FromResult(field == "computed" ? new ElasticRuntimeField("computed", RuntimeFieldType.Double, "emit(1.5)") : null);
        });
        var context = parser.CreateContext();

        var result = await parser.BuildQueryAsync("computed:1.5 keyword:x", context, TestContext.Current.CancellationToken);

        var runtimeField = Assert.Single(context.RuntimeFields);
        Assert.Equal("computed", runtimeField.Name);
        Assert.Equal(["computed"], requested);
        ElasticAssert.Json("{'bool':{'must':[{'term':{'computed':{'value':1.5}}},{'term':{'keyword':{'value':'x'}}}]}}", result);
        ElasticAssert.Json("{'script':{'source':'emit(1.5)'},'type':'double'}", runtimeField.ToRuntimeField());
    }

    [Fact]
    public void BuildQuery_WithRuntimeFieldResolverDisabledPerRequest_SkipsResolverAndResolutionPhase()
    {
        bool called = false;
        var parser = TestMapping.CreateScoringParser(c => c.RuntimeFieldResolver = (_, _, _) =>
        {
            called = true;
            return ValueTask.FromResult<ElasticRuntimeField?>(null);
        });
        var context = parser.CreateContext(new ElasticsearchQueryOptions { EnableRuntimeFieldResolver = false });

        var result = parser.BuildQuery("computed:1.5", context);

        Assert.False(called);
        Assert.Empty(context.RuntimeFields);
        ElasticAssert.Json("{'term':{'computed':{'value':'1.5'}}}", result);
        Assert.Throws<InvalidOperationException>(() => parser.BuildQuery("computed:1.5"));
    }

    [Fact]
    public async Task Parse_WithAliasesIncludesAndMapping_ReturnsProcessedDocument()
    {
        var parser = TestMapping.CreateParser(c =>
        {
            c.FieldMap = new FieldMap { { "user", "keyword" } };
            c.Includes = new Dictionary<string, string> { ["recent"] = "DATE:>now-1d" };
        });

        var document = parser.Parse("user:x @include:recent");
        var resolved = await parser.ParseAsync("user:x @include:recent", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["keyword", "date"], document.GetReferencedFields());
        Assert.Equal(document.ToDebugString(), resolved.ToDebugString());
        var user = Assert.IsType<FieldQueryNode>(Assert.IsType<BooleanQueryNode>(document.Query).Clauses[0].Query);
        Assert.Equal("user", user.GetOriginalField());
        Assert.Throws<QueryValidationException>(() => parser.Parse("user:(x"));
    }

    [Fact]
    public async Task ValidateSortAndAggregationsAsync_WithRuntimeFieldResolver_ResolveRuntimeFieldsFirst()
    {
        var parser = TestMapping.CreateParser(c =>
        {
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
            c.RuntimeFieldResolver = (field, _, _) => ValueTask.FromResult(field == "computed" ? new ElasticRuntimeField("computed", RuntimeFieldType.Long) : null);
        });

        Assert.Throws<InvalidOperationException>(() => parser.ValidateSort("computed"));
        Assert.Throws<InvalidOperationException>(() => parser.ValidateAggregations("max:computed"));
        Assert.True((await parser.ValidateSortAsync("-computed", cancellationToken: TestContext.Current.CancellationToken)).IsValid);
        Assert.True((await parser.ValidateAggregationsAsync("max:computed", cancellationToken: TestContext.Current.CancellationToken)).IsValid);
        var invalidSort = await parser.ValidateSortAsync("other", cancellationToken: TestContext.Current.CancellationToken);
        var invalidAggregation = await parser.ValidateAggregationsAsync("max:other", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["other"], invalidSort.UnresolvedFields);
        Assert.Equal(["other"], invalidAggregation.UnresolvedFields);
    }

    [Fact]
    public void BuildSortAndAggregations_WithOnlyGeoLocationResolver_DoNotRequireResolution()
    {
        var parser = TestMapping.CreateParser(c => c.GeoLocationResolver = (_, _, _) => ValueTask.FromResult<string?>("51.5,-0.12"));

        Assert.Single(parser.BuildSort("-number"));
        Assert.Single(parser.BuildAggregations("terms:keyword"));
        Assert.Throws<InvalidOperationException>(() => parser.BuildQuery("geo:London"));
    }

    [Fact]
    public async Task BuildQueryAsync_WithRuntimeFieldResolverAndUnresolvedFieldsDisallowed_AcceptsRuntimeFields()
    {
        var parser = TestMapping.CreateParser(c =>
        {
            c.DefaultFields = ["runtime"];
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
            c.RuntimeFieldResolver = (field, _, _) => ValueTask.FromResult(field == "runtime" ? new ElasticRuntimeField("runtime") : null);
        });
        var context = parser.CreateContext();

        var result = await parser.BuildQueryAsync("value", context, TestContext.Current.CancellationToken);

        ElasticAssert.Json("{'bool':{'filter':{'term':{'runtime':{'value':'value'}}}}}", result);
        Assert.Single(context.RuntimeFields);
    }

    [Fact]
    public async Task ValidateQueryAsync_WithRuntimeFieldResolverReturningNull_ReportsUnresolvedFieldOnce()
    {
        int calls = 0;
        var parser = TestMapping.CreateParser(c =>
        {
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
            c.RuntimeFieldResolver = (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<ElasticRuntimeField?>(null);
            };
        });

        var result = await parser.ValidateQueryAsync("missing:value OR missing:other", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsValid);
        Assert.Equal(1, calls);
        Assert.Contains("missing", result.UnresolvedFields);
    }

    [Fact]
    public async Task ValidateQueryAsync_WithThrowingRuntimeFieldResolver_ReportsResolverError()
    {
        var parser = TestMapping.CreateParser(c => c.RuntimeFieldResolver = (_, _, _) => throw new InvalidOperationException("runtime lookup failed"));

        var result = await parser.ValidateQueryAsync("missing:value", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.ValidationErrors);
        Assert.DoesNotContain("runtime lookup failed", result.Message);
        Assert.Equal("runtime lookup failed", error.Exception?.Message);
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("nested")]
    [InlineData("geo")]
    public async Task BuildQueryAsync_WithSeveralLookups_RunsThemAtTheSameTime(string kind)
    {
        // Arrange - every lookup waits until the second one has started.
        int started = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task WaitForOther()
        {
            if (Interlocked.Increment(ref started) == 2)
                bothStarted.SetResult();
            return bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        var parser = TestMapping.CreateScoringParser(c =>
        {
            if (kind == "runtime")
                c.RuntimeFieldResolver = async (field, _, _) => { await WaitForOther(); return new ElasticRuntimeField(field); };
            else if (kind == "nested")
                c.NestedFilterResolver = async (_, _, _) => { await WaitForOther(); return null; };
            else
                c.GeoLocationResolver = async (_, _, _) => { await WaitForOther(); return "1,2"; };
        });
        string query = kind switch { "runtime" => "one:1 two:2", "nested" => "children.name:x children.num:1", _ => "geo:here~1km geo:there~1km" };
        var context = parser.CreateContext();

        // Act
        await parser.BuildQueryAsync(query, context, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, started);
        if (kind == "runtime")
            Assert.Equal(["one", "two"], context.RuntimeFields.Select(f => f.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildQueryAsync_WithRuntimeField_ReloadsTheMappingAtMostOncePerMinute(bool hasSynchronousLoader)
    {
        // Arrange
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        int loads = 0;
        TypeMapping Load() { Interlocked.Increment(ref loads); return TestMapping.Create(); }

        using var resolver = hasSynchronousLoader
            ? ElasticMappingResolver.Create(Load, timeProvider: time)
            : ElasticMappingResolver.CreateWithAsyncLoader(_ => Task.FromResult<TypeMapping?>(Load()), timeProvider: time);
        var parser = new ElasticsearchQueryParser(c =>
        {
            c.MappingResolver = resolver;
            c.RuntimeFieldResolver = (field, _, _) => ValueTask.FromResult(field == "Computed" ? new ElasticRuntimeField("computed") : null);
        });
        async Task BuildFor(string query, int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                await parser.BuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);
                time.Advance(TimeSpan.FromSeconds(1));
            }
        }

        // Act
        await BuildFor("Computed:x", 59);
        int loadsInFirstMinute = loads;
        await BuildFor("Computed:x", 60);
        int loadsInSecondMinute = loads - loadsInFirstMinute;
        loads = 0;
        await BuildFor("Computed:x missing:y", 30);

        // Assert
        Assert.Equal(1, loadsInFirstMinute);
        Assert.Equal(1, loadsInSecondMinute);
        Assert.InRange(loads, 5, 6);
    }

    [Fact]
    public async Task BuildQueryAsync_WithRuntimeFieldResolver_DoesNotResolveMappedFields()
    {
        var requested = new ConcurrentBag<string>();
        var parser = TestMapping.CreateParser(c => c.RuntimeFieldResolver = (field, _, _) =>
        {
            requested.Add(field);
            return ValueTask.FromResult<ElasticRuntimeField?>(null);
        });

        await parser.BuildQueryAsync("keyword:x obj.name:y alias:z", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(requested);
    }

    [Fact]
    public async Task BuildAggregationsAsync_WithRuntimeFieldResolver_UsesRuntimeFieldType()
    {
        var parser = TestMapping.CreateParser(c => c.RuntimeFieldResolver = (field, _, _) =>
            ValueTask.FromResult(field == "score" ? new ElasticRuntimeField("score", RuntimeFieldType.Long, "emit(1)") : null));
        var context = parser.CreateContext();

        var result = await parser.BuildAggregationsAsync("max:score", context, TestContext.Current.CancellationToken);

        ElasticAssert.Json("{'max_score':{'max':{'field':'score'},'meta':{'@field_type':'long'}}}", result);
        Assert.Single(context.RuntimeFields);
    }

    [Fact]
    public async Task BuildSortAsync_WithRuntimeFieldResolver_UsesRuntimeFieldTypeAsUnmappedType()
    {
        var parser = TestMapping.CreateParser(c => c.RuntimeFieldResolver = (field, _, _) =>
            ValueTask.FromResult(field == "score" ? new ElasticRuntimeField("score", RuntimeFieldType.Double, "emit(1)") : null));

        var result = await parser.BuildSortAsync("-score", cancellationToken: TestContext.Current.CancellationToken);

        ElasticAssert.Json("[{'score':{'order':'desc','unmapped_type':'double'}}]", result);
    }

    [Fact]
    public void BuildQuery_WithMappingResolverPerRequest_UsesThatIndexMapping()
    {
        var parser = new ElasticsearchQueryParser(c => c.UseScoring = true);
        var otherMapping = new TypeMapping { Properties = new Properties { { "keyword", new TextProperty() } } };

        var withoutMapping = parser.BuildQuery("keyword:x");
        var withMapping = parser.BuildQuery("keyword:x", new ElasticsearchQueryOptions { MappingResolver = ElasticMappingResolver.Create(otherMapping) });

        ElasticAssert.Json("{'term':{'keyword':{'value':'x'}}}", withoutMapping);
        ElasticAssert.Json("{'match':{'keyword':{'query':'x'}}}", withMapping);
    }

    [Fact]
    public void UseMappings_WithResolver_UsesResolver()
    {
        var resolver = ElasticMappingResolver.Create(TestMapping.Create());
        var parser = new ElasticsearchQueryParser(c =>
        {
            c.UseMappings(resolver);
            c.UseScoring = true;
        });

        var result = parser.BuildQuery("text:hello");

        Assert.Same(resolver, parser.Configuration.MappingResolver);
        ElasticAssert.Json("{'match':{'text':{'query':'hello'}}}", result);
    }
    [Theory]
    [InlineData("hello")]
    [InlineData("@include:outer")]
    [InlineData("@include:OUTER")]
    public async Task BuildQueryAsync_WithAsyncDefaultAlias_UsesResolvedNestedField(string query)
    {
        // Arrange
        var requested = new ConcurrentBag<string>();
        var nestedFields = new List<string>();
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.DefaultFields = ["searchAlias"];
            c.Includes = new Dictionary<string, string> { ["outer"] = "@include:inner", ["inner"] = "hello" };
            c.AsyncFieldResolver = (field, _, _) =>
            {
                requested.Add(field);
                return ValueTask.FromResult(field == "searchAlias" ? "children.name" : null);
            };
            c.NestedFilterResolver = (field, _, _) =>
            {
                nestedFields.Add(field.ResolvedField);
                return ValueTask.FromResult<Elastic.Clients.Elasticsearch.QueryDsl.Query?>(null);
            };
        });

        // Act
        var result = await parser.BuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("searchAlias", Assert.Single(requested));
        Assert.Equal("children.name", Assert.Single(nestedFields));
        ElasticAssert.Json("{'nested':{'path':'children','query':{'term':{'children.name':{'value':'hello'}}}}}", result);
    }

    [Theory]
    [InlineData("keyword:hello")]
    [InlineData("keyword:(@include:inner)")]
    public async Task BuildQueryAsync_WithUnusedAsyncDefaultAlias_DoesNotResolveDefault(string query)
    {
        // Arrange
        var requested = new ConcurrentBag<string>();
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.DefaultFields = ["unusedAlias"];
            c.Includes = new Dictionary<string, string> { ["inner"] = "hello" };
            c.AsyncFieldResolver = (field, _, _) =>
            {
                requested.Add(field);
                if (field == "unusedAlias")
                    throw new InvalidOperationException("unused default");
                return ValueTask.FromResult<string?>(null);
            };
        });

        // Act
        var result = await parser.BuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("keyword", Assert.Single(requested));
        ElasticAssert.Json("{'term':{'keyword':{'value':'hello'}}}", result);
    }

    [Fact]
    public async Task AsyncBuilds_WithVisitorsAddingNestedFields_ApplyNestedFilters()
    {
        // Arrange
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.Includes = new Dictionary<string, string> { ["saved"] = "seller:x" };
            c.NestedFilterResolver = (field, _, _) => ValueTask.FromResult<Elastic.Clients.Elasticsearch.QueryDsl.Query?>(new Elastic.Clients.Elasticsearch.QueryDsl.TermQuery("children.num", 7));
            c.AddQueryVisitor(new ReplaceFieldVisitor("seller", "children.name:x"));
            c.AddSortVisitor(new ReplaceFieldVisitor("seller", "children.name:desc"));
            c.AddAggregationVisitor(new ReplaceFieldVisitor("sellers", "terms:children.name"));
        });
        var token = TestContext.Current.CancellationToken;

        // Act
        var query = await parser.BuildQueryAsync("seller:x", cancellationToken: token);
        var included = await parser.BuildQueryAsync("@include:saved", cancellationToken: token);
        var sort = await parser.BuildSortAsync("seller:x", cancellationToken: token);
        var aggregations = await parser.BuildAggregationsAsync("sellers:x", cancellationToken: token);

        // Assert
        const string filter = "\"filter\":{\"term\":{\"children.num\":{\"value\":7}}}";
        Assert.Contains(filter, ElasticAssert.Serialize(query));
        Assert.Contains(filter, ElasticAssert.Serialize(included));
        Assert.Contains(filter, ElasticAssert.Serialize(sort));
        Assert.Contains(filter, ElasticAssert.Serialize(aggregations));
    }

    [Theory]
    [InlineData("CHILDREN.name:x")]
    [InlineData("nestedAlias:x")]
    [InlineData("mapped:x")]
    [InlineData("hello")]
    [InlineData("hello \"two words\" /re/ [a TO b]")]
    [InlineData("_exists_:children")]
    [InlineData("_exists_:children.name")]
    [InlineData("_missing_:children.grand.name")]
    [InlineData("children:(children.name:a children.grand.name:b)")]
    [InlineData("children.grand:(children.grand.name:a)")]
    [InlineData("children.name:(a OR b*) -resellers.price:>5")]
    [InlineData("children.grand.name:[a TO b] OR NOT children.num:1")]
    public async Task BuildQueryAsync_WithNestedFilterResolver_ResolvesFilterForEveryNestedField(string query)
    {
        // Arrange
        var mapping = TestMapping.Create();
        mapping.Properties!.Add("nestedAlias", new FieldAliasProperty { Path = "children.name" });
        var parser = new ElasticsearchQueryParser(c =>
        {
            c.UseMappings(mapping);
            c.DefaultFields = ["text", "children.text", "children.grand.name"];
            c.FieldMap = new FieldMap { { "mapped", "Children.Name" } };
            c.NestedFilterResolver = (_, _, _) => ValueTask.FromResult<Elastic.Clients.Elasticsearch.QueryDsl.Query?>(new Elastic.Clients.Elasticsearch.QueryDsl.TermQuery("tenant", "t1"));
        });

        // Act
        var result = await parser.BuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains("\"tenant\":{\"value\":\"t1\"}", ElasticAssert.Serialize(result));
    }

    [Fact]
    public async Task BuildQueryAsync_WithNestedFieldAddedAfterFieldResolution_FailsInsteadOfDroppingFilter()
    {
        // Arrange
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.NestedFilterResolver = (_, _, _) => ValueTask.FromResult<Elastic.Clients.Elasticsearch.QueryDsl.Query?>(new Elastic.Clients.Elasticsearch.QueryDsl.TermQuery("children.num", 7));
            c.AddQueryVisitor(new ReplaceFieldVisitor("seller", "children.name:x"), priority: 20);
        });

        // Act
        var exception = await Assert.ThrowsAsync<QueryValidationException>(async () => await parser.BuildQueryAsync("seller:x", cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("nested filter for field (children.name) was not resolved", exception.Message);
    }

    [Fact]
    public async Task BuildQueryAsync_WithVisitorAddingGeoField_ResolvesItsLocation()
    {
        var parser = TestMapping.CreateScoringParser(c =>
        {
            c.GeoLocationResolver = (text, _, _) => ValueTask.FromResult<string?>(text == "London" ? "51.5,-0.12" : null);
            c.AddQueryVisitor(new ReplaceFieldVisitor("near", "geo:London~5km"));
        });

        var result = await parser.BuildQueryAsync("near:x", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("51.5,-0.12", ElasticAssert.Serialize(result));
    }

    private sealed class ReplaceFieldVisitor(string field, string query) : QueryVisitor
    {
        protected override QueryNode Visit(FieldQueryNode node, IQueryVisitorContext context) =>
            node.Field == field ? LuceneQuery.Parse(query).Document.Query! : base.Visit(node, context);
    }

    [Theory]
    [InlineData("_exists_:title", "{'exists':{'field':'title.keyword'}}")]
    [InlineData("_missing_:title", "{'bool':{'must_not':{'exists':{'field':'title.keyword'}}}}")]
    public void BuildQuery_WithExistsOnFieldMappedToItsSubField_ResolvesFieldOnce(string query, string expected)
    {
        // Arrange
        var parser = new ElasticsearchQueryParser(c =>
        {
            c.UseScoring = true;
            c.FieldMap = new FieldMap { { "title", "title.keyword" } };
        });

        // Act
        var result = parser.BuildQuery(query);

        // Assert
        ElasticAssert.Json(expected, result);
    }

    [Theory]
    [InlineData("_id:abc")]
    [InlineData("_index:logs")]
    public async Task BuildQueryAsync_WithMetadataFieldAndUnresolvedFieldsDisallowed_BuildsQueryWithoutReloading(string query)
    {
        // Arrange
        int loads = 0;
        using var resolver = new ElasticMappingResolver(() =>
        {
            Interlocked.Increment(ref loads);
            return TestMapping.Create();
        });
        await resolver.EnsureLoadedAsync(TestContext.Current.CancellationToken);
        var parser = new ElasticsearchQueryParser(c =>
        {
            c.UseScoring = true;
            c.UseMappings(resolver);
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
        });

        // Act
        var result = await parser.BuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        string[] parts = query.Split(':');
        ElasticAssert.Json($"{{'term':{{'{parts[0]}':{{'value':'{parts[1]}'}}}}}}", result);
        Assert.Equal(1, loads);
    }

    [Theory]
    [InlineData("alias:x")]
    [InlineData("_exists_:alias")]
    public void BuildQuery_WithAliasOfRestrictedField_ThrowsValidationException(string query)
    {
        var options = new QueryValidationOptions();
        options.RestrictedFields.Add("keyword");
        var parser = TestMapping.CreateParser(c => c.ValidationOptions = options);

        Assert.Throws<QueryValidationException>(() => parser.BuildQuery(query));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task BuildQueryAsync_WithRuntimeFieldLookups_EnforcesLookupLimit(int fields, bool allowed)
    {
        // Arrange
        int calls = 0;
        var parser = TestMapping.CreateParser(c =>
        {
            c.ValidationOptions = new QueryValidationOptions { MaxResolverLookups = 2 };
            c.RuntimeFieldResolver = (_, _, _) =>
            {
                calls++;
                return ValueTask.FromResult<ElasticRuntimeField?>(null);
            };
        });
        string query = "keyword:x text:y number:1 " + string.Join(" ", Enumerable.Range(0, fields).Select(i => $"custom{i}:x"));

        // Act
        var result = await parser.TryBuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);

        // Assert - mapped fields need no lookup, so they don't count.
        Assert.Equal(allowed, result.IsSuccess);
        Assert.Equal(allowed ? fields : 0, calls);
        if (!allowed)
            Assert.Contains("3 runtime field lookups", result.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildQuery_WhenMappingCannotBeLoaded_ThrowsInvalidOperationException(bool asynchronous)
    {
        // Arrange - not a problem with the query, so it must not look like one.
        using var resolver = new ElasticMappingResolver(() => throw new HttpRequestException("forbidden"));
        var parser = new ElasticsearchQueryParser(c => c.UseMappings(resolver));

        // Act
        var exception = asynchronous
            ? await Record.ExceptionAsync(async () => await parser.TryBuildQueryAsync("status:active", cancellationToken: TestContext.Current.CancellationToken))
            : Record.Exception(() => parser.TryBuildQuery("status:active"));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.IsType<HttpRequestException>(exception.InnerException);
    }

    [Fact]
    public async Task BuildQueryAsync_WithRuntimeFieldResolverTimeout_ThrowsValidationException()
    {
        var parser = TestMapping.CreateParser(c => c.RuntimeFieldResolver = (_, _, _) => throw new TaskCanceledException("lookup timed out"));

        var exception = await Assert.ThrowsAsync<QueryValidationException>(() => parser.BuildQueryAsync("custom:10", cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("could not be resolved", exception.Message);
        Assert.DoesNotContain("lookup timed out", exception.Message);
        Assert.Equal("lookup timed out", exception.InnerException?.Message);
    }
}
