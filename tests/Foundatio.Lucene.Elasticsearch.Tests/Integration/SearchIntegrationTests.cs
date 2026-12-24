using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.QueryDsl;

namespace Foundatio.Lucene.Elasticsearch.Tests.Integration;

/// <summary>
/// Executes generated aggregations, sorts, and complete search requests to prove Elasticsearch accepts them and
/// returns the expected results.
/// </summary>
[Collection(ElasticsearchCollection.Name)]
[Trait("TestType", "Integration")]
public sealed class SearchIntegrationTests(ElasticsearchFixture fixture)
{
    [Fact]
    public async Task BuildAggregations_WithEveryAggregationType_IsAcceptedAndComputesValues()
    {
        var parser = CreateParser();

        var aggregations = parser.BuildAggregations(
            "min:price max:price avg:price sum:price stats:price exstats:price cardinality:category^100 percentiles:price~50,95 "
            + "missing:tags date:created~1d histogram:price~10 geogrid:location~3 terms:title terms:(tags @include:/data.*/ @exclude:ml) "
            + "terms:(category~5 -max:price +min:price tophits:(_~1 @include:title))");
        var response = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(aggregations), TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        var results = response.Aggregations!;
        Assert.Equal(0, results.GetMin("min_price")!.Value);
        Assert.Equal(59.99, results.GetMax("max_price")!.Value!.Value, 0.001);
        Assert.Equal(179.96, results.GetSum("sum_price")!.Value!.Value, 0.001);
        Assert.Equal(5, results.GetStats("stats_price")!.Count);
        Assert.Equal(3, results.GetCardinality("cardinality_category")!.Value);
        Assert.Equal(1, results.GetMissing("missing_tags")!.DocCount);
        Assert.Equal(4, results.GetDateHistogram("date_created")!.Buckets.Sum(b => b.DocCount));
        Assert.NotEmpty(results.GetGeohashGrid("geogrid_location")!.Buckets);
        Assert.Equal(5, results.GetStringTerms("terms_title")!.Buckets.Count);
        Assert.Equal(["database"], results.GetStringTerms("terms_tags")!.Buckets.Select(b => b.Key.ToString()));

        var categories = results.GetStringTerms("terms_category")!.Buckets.ToList();
        Assert.Equal(["technology", "database", "draft"], categories.Select(b => b.Key.ToString()));
        Assert.All(categories, bucket => Assert.Single(bucket.Aggregations!.GetTopHits("tophits")!.Hits.Hits));
    }

    [Theory]
    [InlineData("", "price,resellers.name", "tophits:_~5", "category,created,id,location,resellers,tags,title", "price")]
    [InlineData("title,cat,resellers", "resellers.price", "tophits:_~5", "category,resellers,title", "name")]
    [InlineData("", "resellers.price", "tophits:(_~5 @include:resellers)", "resellers", "name")]
    public async Task BuildAggregations_WithTopHitsAndFieldRules_ReturnsOnlyPermittedSourceFields(string allowed, string restricted, string expression, string expectedFields, string expectedResellerFields)
    {
        // Arrange
        var options = new QueryValidationOptions();
        foreach (string field in allowed.Split(',', StringSplitOptions.RemoveEmptyEntries))
            options.AllowedFields.Add(field);
        foreach (string field in restricted.Split(','))
            options.RestrictedFields.Add(field);
        var parser = CreateParser(c => c.ValidationOptions = options);

        // Act
        var aggregations = parser.BuildAggregations(expression);
        var response = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(aggregations), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(response.IsValidResponse, response.DebugInformation);
        var sources = response.Aggregations!.GetTopHits("tophits")!.Hits.Hits.Select(h => (System.Text.Json.JsonElement)h.Source!).ToList();
        Assert.Equal(5, sources.Count);
        Assert.Equal(expectedFields.Split(','), sources.SelectMany(s => s.EnumerateObject()).Select(p => p.Name).Distinct().Order());
        var resellers = sources.SelectMany(s => s.GetProperty("resellers").EnumerateArray()).SelectMany(r => r.EnumerateObject());
        Assert.Equal(expectedResellerFields, Assert.Single(resellers.Select(p => p.Name).Distinct()));
    }

    [Theory]
    [InlineData("", "resellers.price")]
    [InlineData("resellers.name", "")]
    [InlineData("resellers", "resellers.price")]
    public async Task BuildAggregations_WithNestedTopHitsAndFieldRules_ReturnsOnlyPermittedSourceFields(string allowed, string restricted)
    {
        // Arrange
        var options = new QueryValidationOptions();
        if (allowed.Length > 0)
            options.AllowedFields.Add(allowed);
        if (restricted.Length > 0)
            options.RestrictedFields.Add(restricted);
        var parser = CreateParser(c => c.ValidationOptions = options);

        // Act
        var aggregations = parser.BuildAggregations("terms:(resellers.name tophits:_~5)");
        var response = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(aggregations), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(response.IsValidResponse, response.DebugInformation);
        var buckets = response.Aggregations!.GetNested("nested_resellers")!.Aggregations!.GetStringTerms("terms_resellers.name")!.Buckets;
        var sources = buckets.SelectMany(b => b.Aggregations!.GetTopHits("tophits")!.Hits.Hits).Select(h => (System.Text.Json.JsonElement)h.Source!).ToList();
        Assert.NotEmpty(sources);
        Assert.Equal(["name"], sources.SelectMany(s => s.EnumerateObject()).Select(p => p.Name).Distinct());
    }

    [Theory]
    [InlineData("title.log:LUCENE", 1)]
    [InlineData("title.log:\"design patterns\"", 1)]
    [InlineData("title.log:(lucene OR database)", 2)]
    [InlineData("title.log:elastic*", 1)]
    [InlineData("title.suggest:LUCENE", 1)]
    [InlineData("title.suggest:\"design patterns\"", 1)]
    public async Task BuildQuery_WithTextLikeTypes_MatchesAnalyzedText(string query, int expected)
    {
        var response = await fixture.SearchAsync<object>(SearchData.Index, CreateParser().BuildQuery(query), null, TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        Assert.Equal(expected, response.Total);
    }

    [Fact]
    public async Task BuildAggregations_WithDateHistogramTimeZoneOffsetAndBounds_IsAccepted()
    {
        var parser = CreateParser();
        var options = new ElasticsearchQueryOptions
        {
            StartDate = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndDate = new DateTimeOffset(2024, 4, 1, 0, 0, 0, TimeSpan.Zero)
        };

        var automatic = parser.BuildAggregations("date:created", options);
        var monthly = parser.BuildAggregations("date:(created~month^\"America/Chicago\" @offset:\"-6h\" @missing:\"2024-01-01\" max:price)", options);

        var automaticResponse = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(automatic), TestContext.Current.CancellationToken);
        var monthlyResponse = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(monthly), TestContext.Current.CancellationToken);

        Assert.True(automaticResponse.IsValidResponse, automaticResponse.DebugInformation);
        Assert.True(monthlyResponse.IsValidResponse, monthlyResponse.DebugInformation);
        Assert.InRange(automaticResponse.Aggregations!.GetDateHistogram("date_created")!.Buckets.Count, 80, 120);
        Assert.Equal(5, monthlyResponse.Aggregations!.GetDateHistogram("date_created")!.Buckets.Sum(b => b.DocCount));
    }

    [Fact]
    public async Task BuildAggregationsAsync_WithNestedAndFilteredAggregations_IsAcceptedAndFiltersNestedDocuments()
    {
        var parser = CreateParser(c => c.NestedFilterResolver = (_, _, _) => ValueTask.FromResult<Query?>(new TermQuery("resellers.name", "Official")));

        var aggregations = await parser.BuildAggregationsAsync("terms:resellers.name max:resellers.price terms:(category -max:resellers.price)", cancellationToken: TestContext.Current.CancellationToken);
        var response = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(aggregations), TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        var nested = response.Aggregations!.GetNested("nested_resellers")!;
        var names = nested.Aggregations!.GetFilter("filtered_terms_resellers.name")!.Aggregations!.GetStringTerms("terms_resellers.name")!;
        Assert.Equal(["Official"], names.Buckets.Select(b => b.Key.ToString()));
        Assert.Equal(55, nested.Aggregations.GetFilter("filtered_max_resellers.price")!.Aggregations!.GetMax("max_resellers.price")!.Value);
        Assert.Equal("technology", response.Aggregations.GetStringTerms("terms_category")!.Buckets.First().Key.ToString());
    }

    [Theory]
    [InlineData("terms:(category -cardinality:title.keyword)", "technology,database,draft")]
    [InlineData("terms:(category +sum:price)", "draft,database,technology")]
    [InlineData("terms:(category -max:resellers.price)", "technology,database,draft")]
    [InlineData("terms:(tags -max:resellers.price +min:price)", "ml,database,search,lucene")]
    public async Task BuildAggregations_WithOrderedSubAggregation_OrdersBucketsInElasticsearch(string expression, string expected)
    {
        var parser = CreateParser();

        var aggregations = parser.BuildAggregations(expression);
        var response = await fixture.SearchAsync<object>(SearchData.Index, null, s => s.Size(0).Aggregations(aggregations), TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        string name = aggregations.Keys.Single();
        Assert.Equal(expected, string.Join(',', response.Aggregations!.GetStringTerms(name)!.Buckets.Select(b => b.Key.ToString())));
    }

    [Theory]
    [InlineData("-price", "5,3,2,1,4")]
    [InlineData("price", "4,1,2,3,5")]
    [InlineData("category -price", "3,4,5,2,1")]
    [InlineData("-cat title", "2,1,5,4,3")]
    [InlineData("-created", "5,3,2,1,4")]
    [InlineData("unknownfield -price", "5,3,2,1,4")]
    [InlineData("-_score -price", "5,3,2,1,4")]
    [InlineData("-resellers.price", "5,3,2,1,4")]
    [InlineData("resellers.price", "1,2,3,5,4")]
    [InlineData("TITLE", "2,3,1,5,4")]
    [InlineData("location:\"51.5,-0.12\"", "3,1,5,2,4")]
    [InlineData("location:gcpvj0", "3,1,5,2,4")]
    public async Task BuildSort_WithSortExpression_IsAcceptedAndOrdersDocuments(string sort, string expected)
    {
        var parser = CreateParser();

        var sorts = parser.BuildSort(sort);
        var response = await fixture.SearchAsync<SearchData.Document>(SearchData.Index, null, s => s.Sort(sorts), TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        Assert.Equal(expected, string.Join(',', response.Hits.Select(h => h.Id)));
    }

    [Fact]
    public async Task BuildSortAsync_WithNestedFilter_SortsByFilteredNestedValues()
    {
        var parser = CreateParser(c => c.NestedFilterResolver = (_, _, _) => ValueTask.FromResult<Query?>(new TermQuery("resellers.name", "Other")));

        var sorts = await parser.BuildSortAsync("resellers.price", cancellationToken: TestContext.Current.CancellationToken);
        var response = await fixture.SearchAsync<SearchData.Document>(SearchData.Index, null, s => s.Sort(sorts), TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        Assert.Equal("1,3,5,2,4", string.Join(',', response.Hits.Select(h => h.Id)));
    }

    [Fact]
    public async Task BuildSearchAsync_WithRuntimeFields_ExecutesQueryAggregationsAndSortTogether()
    {
        var parser = CreateParser(c => c.RuntimeFieldResolver = (field, _, _) => ValueTask.FromResult(field == "doubled"
            ? new ElasticRuntimeField("doubled", RuntimeFieldType.Double, "emit(doc['price'].value * 2)")
            : null));

        var search = await parser.BuildSearchAsync("doubled:>70 category:technology", "max:doubled terms:category", "-doubled", cancellationToken: TestContext.Current.CancellationToken);
        var request = search.ApplyTo(new SearchRequest(SearchData.Index));
        var response = await fixture.Client.SearchAsync<SearchData.Document>(request, TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        Assert.Equal("doubled", Assert.Single(search.RuntimeFields).Name);
        Assert.Equal("5,2", string.Join(',', response.Hits.Select(h => h.Id)));
        Assert.Equal(119.98, response.Aggregations!.GetMax("max_doubled")!.Value!.Value, 0.001);
    }

    [Fact]
    public async Task BuildSearch_WithRuntimeFieldsInTheIndexMapping_UsesTheirTypes()
    {
        // Arrange - "code" is indexed as text and shadowed by a keyword runtime field.
        const string index = "index-runtime-fields";
        var mapping = new TypeMapping
        {
            Runtime = new Dictionary<string, RuntimeField>
            {
                ["doubled"] = new(RuntimeFieldType.Long) { Script = new Script { Source = "emit(doc['number'].value * 2)" } },
                ["code"] = new(RuntimeFieldType.Keyword)
            },
            Properties = new Properties { { "number", new IntegerNumberProperty() }, { "code", new TextProperty() } }
        };
        await fixture.CreateIndexAsync(index, mapping, [new { number = 1, code = "A One" }, new { number = 5, code = "A Two" }, new { number = 9, code = "A Two" }]);
        using var resolver = ElasticMappingResolver.Create(fixture.Client, index);
        var parser = new ElasticsearchQueryParser(c =>
        {
            c.MappingResolver = resolver;
            c.ValidationOptions = new QueryValidationOptions { AllowUnresolvedFields = false };
        });

        // Act
        var search = parser.BuildSearch("doubled:>5 code:\"A Two\"", "max:doubled terms:code", "-doubled");
        var response = await fixture.Client.SearchAsync<object>(search.ApplyTo(new SearchRequest(index)), TestContext.Current.CancellationToken);

        // Assert
        Assert.True(response.IsValidResponse, response.DebugInformation);
        Assert.Equal(2, response.Total);
        Assert.Equal(18, response.Aggregations!.GetMax("max_doubled")!.Value);
        Assert.Equal("A Two", Assert.Single(response.Aggregations!.GetStringTerms("terms_code")!.Buckets).Key.ToString());
    }

    [Fact]
    public async Task BuildSearch_WithDescriptor_ExecutesSearch()
    {
        var parser = CreateParser();
        var search = parser.BuildSearch("title:database OR tags:database", "terms:category", "-price");

        var response = await fixture.Client.SearchAsync<SearchData.Document>(s => s.Indices(SearchData.Index).Apply(search), TestContext.Current.CancellationToken);

        Assert.True(response.IsValidResponse, response.DebugInformation);
        Assert.Equal("3,1", string.Join(',', response.Hits.Select(h => h.Id)));
        Assert.Equal(2, response.Aggregations!.GetStringTerms("terms_category")!.Buckets.Count);
    }

    [Theory]
    [InlineData("location:[45,-125 TO 30,-70]", "1,2,5")]
    [InlineData("location:\"40.7128,-74.0060\"~100km", "1")]
    [InlineData("location:London~50km", "3")]
    [InlineData("-location:London~50km", "1,2,4,5")]
    public async Task BuildQueryAsync_WithGeoQueries_MatchesDocumentsByLocation(string query, string expected)
    {
        var parser = CreateParser(c => c.GeoLocationResolver = (text, _, _) => ValueTask.FromResult<string?>(text == "London" ? "51.5,-0.12" : null));

        var result = await parser.BuildQueryAsync(query, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, await fixture.GetMatchingIdsAsync(SearchData.Index, result, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("cat:technology", "1,2,5")]
    [InlineData("title:database", "3")]
    [InlineData("title:databa*", "3")]
    [InlineData("title:\"design patterns\"", "3")]
    [InlineData("title.keyword:\"Unpublished Draft\"", "4")]
    [InlineData("price:[30 TO 50]", "2,3")]
    [InlineData("created:[2024-01-01 TO 2024-01-31]", "1,2")]
    [InlineData("_missing_:created", "4")]
    [InlineData("database", "1,3")]
    public async Task BuildQuery_WithCatalogQueries_MatchesExpectedDocuments(string query, string expected)
    {
        var parser = CreateParser(c => c.DefaultFields = ["title", "tags"]);

        var result = parser.BuildQuery(query);

        Assert.Equal(expected, await fixture.GetMatchingIdsAsync(SearchData.Index, result, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BuildQuery_WithNumbersOutsideFieldType_AcceptsWhatElasticsearchAccepts()
    {
        const string index = "numeric-limits";
        var mapping = new TypeMapping
        {
            Properties = new Properties
            {
                { "byte", new ByteNumberProperty() }, { "short", new ShortNumberProperty() }, { "integer", new IntegerNumberProperty() },
                { "long", new LongNumberProperty() }, { "float", new FloatNumberProperty() }, { "half", new HalfFloatNumberProperty() },
                { "tokens", new TokenCountProperty { Analyzer = "standard" } }, { "integerRange", new IntegerRangeProperty() },
                { "longRange", new LongRangeProperty() }, { "floatRange", new FloatRangeProperty() }
            }
        };
        await fixture.CreateIndexAsync(index, mapping, [new { id = "1", integer = 1 }]);
        var parser = new ElasticsearchQueryParser(c => c.UseMappings(mapping));

        string[] fields = ["byte", "short", "integer", "long", "float", "half", "tokens", "integerRange", "longRange", "floatRange"];
        string[] values = ["1", "1.5", "1.0", "1e3", "999", "99999", "2147483647", "2147483648", "9223372036854775807", "9223372036854775808", "1e39", "1e100"];
        var checks = fields.SelectMany(f => values, (f, v) => (Field: f, Value: v)).SelectMany(x => (IEnumerable<(string Query, Query Raw)>)
        [
            ($"{x.Field}:{x.Value}", new TermQuery(x.Field, x.Value)),
            ($"{x.Field}:<={x.Value}", new TermRangeQuery(x.Field) { Lte = x.Value })
        ]);

        var differences = new List<string>();
        foreach (var (query, raw) in checks)
        {
            var expected = await fixture.SearchAsync<object>(index, raw, cancellationToken: TestContext.Current.CancellationToken);
            var built = parser.TryBuildQuery(query);
            bool accepted = built.IsSuccess && (await fixture.SearchAsync<object>(index, built.Value, cancellationToken: TestContext.Current.CancellationToken)).IsValidResponse;
            if (built.IsSuccess != expected.IsValidResponse || accepted != expected.IsValidResponse)
                differences.Add($"{query}: Elasticsearch {(expected.IsValidResponse ? "accepts" : "rejects")} it, built: {built.IsSuccess}, accepted: {accepted}");
        }

        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
    }

    private static ElasticsearchQueryParser CreateParser(Action<ElasticsearchQueryParserConfiguration>? configure = null) => new(c =>
    {
        c.UseMappings(SearchData.Mapping);
        configure?.Invoke(c);
    });
}
