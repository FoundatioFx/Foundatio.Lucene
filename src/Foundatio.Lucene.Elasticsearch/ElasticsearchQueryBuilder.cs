using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Foundatio.Lucene.Ast;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// Converts a processed query tree into Elasticsearch Query DSL. Stateless; all per-query state is in the context.
/// </summary>
internal static partial class ElasticsearchQueryBuilder
{
    private const string QueryStringSpecialCharacters = "+-=!(){}[]^\"~*?:\\/|&<>";

    public static Query Build(QueryDocument document, ElasticsearchQueryVisitorContext context)
    {
        var builder = new Builder(context);
        var query = document.Query is null ? null : builder.Build(document.Query, scopeField: null).Query;
        query ??= new MatchAllQuery();

        context.ValidationResult.ThrowIfInvalid();

        if (!context.UseScoring && !IsFilterOnlyBool(query))
            query = new BoolQuery { Filter = [query] };

        return query;
    }

    internal static bool IsFilterOnlyBool(Query query)
    {
        return query.Bool is { } boolQuery
            && boolQuery.Filter is { Count: > 0 }
            && boolQuery.Must is null or { Count: 0 }
            && boolQuery.Should is null or { Count: 0 }
            && boolQuery.MustNot is null or { Count: 0 };
    }

    /// <summary>
    /// A built query. <see cref="NestedPath"/> is set when the query is a nested query generated for a single nested
    /// field, so it can be merged with sibling clauses on the same nested document.
    /// </summary>
    private readonly record struct Part(Query? Query, string? NestedPath = null, bool IsNestedMergeable = false)
    {
        public static Part None => default;
    }

    private sealed class Builder(ElasticsearchQueryVisitorContext context)
    {
        private readonly QueryValidationResult _result = context.ValidationResult;
        private string? _currentNestedPath;

        public Part Build(QueryNode node, string? scopeField)
        {
            if (node.GetQuery() is { } custom)
                return WrapNested(node, custom, scopeField);

            return node switch
            {
                GroupNode group => BuildGroup(group, scopeField),
                BooleanQueryNode boolean => BuildBoolean(boolean, scopeField),
                NotNode not => BuildNot(not, scopeField),
                FieldQueryNode field => BuildField(field),
                TermNode term => BuildTerm(term, scopeField),
                PhraseNode phrase => BuildPhrase(phrase, scopeField),
                RegexNode regex => BuildRegex(regex, scopeField),
                RangeNode range => BuildRange(range, scopeField),
                ExistsNode exists => BuildExists(exists.Field, missing: false, exists),
                MissingNode missing => BuildExists(missing.Field, missing: true, missing),
                // In a field group (title:(*)) a bare * means the field exists, as in Lucene.
                MatchAllNode when scopeField is not null => BuildExists(scopeField, missing: false, node),
                MatchAllNode => new Part(new MatchAllQuery()),
                _ => Error($"Unsupported query node type '{node.GetType().Name}'.", node)
            };
        }

        private Part WrapNested(QueryNode node, Query query, string? scopeField)
        {
            string? field = node switch
            {
                IFieldNode fieldNode => fieldNode.Field,
                _ => scopeField
            };

            return field is null ? new Part(query) : WrapNested(field, query);
        }

        private Part BuildGroup(GroupNode group, string? scopeField)
        {
            var inner = group.Query is null ? Part.None : Build(group.Query, scopeField);
            if (group.BoostText is null || inner.Query is null)
                return inner;

            if (!TryReadBoost(group.BoostText, group, out float? boost))
                return Part.None;

            if (inner.Query.Nested is { } nested && inner.IsNestedMergeable)
            {
                nested.Query = new BoolQuery { Must = [nested.Query], Boost = boost };
                return new Part(inner.Query);
            }

            return new Part(new BoolQuery { Must = [inner.Query], Boost = boost });
        }

        private Part BuildNot(NotNode not, string? scopeField)
        {
            var inner = not.Query is null ? Part.None : Build(not.Query, scopeField);
            return inner.Query is null ? Part.None : new Part(new BoolQuery { MustNot = [inner.Query] });
        }

        private Part BuildBoolean(BooleanQueryNode node, string? scopeField)
        {
            List<Part>? musts = null, shoulds = null, mustNots = null;
            foreach (var clause in node.Clauses)
            {
                if (clause.Query is null)
                    continue;

                var part = Build(clause.Query, scopeField);
                if (part.Query is null)
                {
                    if (clause.Occur == Occur.Must)
                        _result.AddError($"A required clause did not produce a query: {QueryStringBuilder.ToQueryString(clause.Query)}", clause.Query.StartPosition);
                    continue;
                }

                switch (clause.Occur)
                {
                    case Occur.Must:
                        (musts ??= []).Add(part);
                        break;
                    case Occur.MustNot:
                        (mustNots ??= []).Add(part);
                        break;
                    default:
                        (shoulds ??= []).Add(part);
                        break;
                }
            }

            if (musts is not null)
                musts = MergeNested(musts, Occur.Must);
            if (shoulds is not null)
                shoulds = MergeNested(shoulds, Occur.Should);

            int mustCount = musts?.Count ?? 0, shouldCount = shoulds?.Count ?? 0, mustNotCount = mustNots?.Count ?? 0;
            if (mustCount == 1 && shouldCount == 0 && mustNotCount == 0)
                return musts![0];
            if (shouldCount == 1 && mustCount == 0 && mustNotCount == 0)
                return shoulds![0];
            if (mustCount + shouldCount + mustNotCount == 0)
                return Part.None;

            var boolQuery = new BoolQuery();
            if (mustCount > 0)
            {
                var queries = musts!.Select(p => p.Query!).ToList();
                if (context.UseScoring)
                    boolQuery.Must = queries;
                else
                    boolQuery.Filter = queries;
            }

            // Optional clauses only affect scoring when there are required clauses.
            if (shouldCount > 0 && (mustCount == 0 || context.UseScoring))
            {
                boolQuery.Should = shoulds!.Select(p => p.Query!).ToList();
                if (mustCount == 0)
                    boolQuery.MinimumShouldMatch = 1;
            }

            if (mustNotCount > 0)
                boolQuery.MustNot = mustNots!.Select(p => p.Query!).ToList();

            return new Part(boolQuery);
        }

        /// <summary>
        /// Combines clauses on the same nested path into a single nested query so they must match the same nested
        /// document. Clauses on a deeper nested path are folded into the query of an ancestor path.
        /// </summary>
        private List<Part> MergeNested(List<Part> parts, Occur occur)
        {
            if (parts.Count < 2 || parts.Count(p => p.IsNestedMergeable) < 2)
                return parts;

            var groups = new Dictionary<string, List<Query>>(StringComparer.Ordinal);
            foreach (var part in parts.Where(p => p.IsNestedMergeable))
            {
                string path = part.NestedPath!;
                if (!groups.TryGetValue(path, out var inner))
                    groups[path] = inner = [];
                inner.Add(part.Query!.Nested!.Query);
            }

            AddCommonNestedAncestors(groups);

            // Fold deeper paths into the nearest ancestor path present in this clause set.
            foreach (string path in groups.Keys.OrderByDescending(p => p.Length).ToList())
            {
                string? ancestor = groups.Keys.Where(p => p.Length < path.Length && path.StartsWith(p + ".", StringComparison.Ordinal))
                    .OrderByDescending(p => p.Length)
                    .FirstOrDefault();
                if (ancestor is null)
                    continue;

                var childQueries = groups[path];
                groups.Remove(path);
                groups[ancestor].Add(new NestedQuery(path, Combine(childQueries, occur)));
            }

            var merged = new List<Part>(parts.Count);
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in parts)
            {
                if (!part.IsNestedMergeable)
                {
                    merged.Add(part);
                    continue;
                }

                string path = part.NestedPath!;
                string? root = groups.ContainsKey(path) ? path : groups.Keys.First(p => path.StartsWith(p + ".", StringComparison.Ordinal));
                if (emitted.Add(root))
                    merged.Add(new Part(new NestedQuery(root, Combine(groups[root], occur)), root, IsNestedMergeable: true));
            }

            return merged;
        }

        /// <summary>
        /// Adds the deepest nested path shared by clauses on sibling nested paths (for example <c>parent</c> for
        /// <c>parent.a</c> and <c>parent.b</c>) so they are folded into it and must match the same ancestor document.
        /// </summary>
        private void AddCommonNestedAncestors(Dictionary<string, List<Query>> groups)
        {
            var paths = groups.Keys.ToList();
            for (int i = 0; i < paths.Count; i++)
            {
                for (int j = i + 1; j < paths.Count; j++)
                {
                    if (GetCommonNestedAncestor(paths[i], paths[j]) is { } ancestor)
                        groups.TryAdd(ancestor, []);
                }
            }
        }

        private string? GetCommonNestedAncestor(string first, string second)
        {
            for (int dot = first.LastIndexOf('.'); dot > 0; dot = first.LastIndexOf('.', dot - 1))
            {
                string prefix = first[..dot];
                // Inside an explicit nested group the clauses already apply to one document of that path.
                if (_currentNestedPath is { } current && (current == prefix || current.StartsWith(prefix + ".", StringComparison.Ordinal)))
                    return null;

                if (second.StartsWith(prefix + ".", StringComparison.Ordinal) && GetMapping(prefix) is { Property: NestedProperty })
                    return prefix;
            }

            return null;
        }

        private Query Combine(List<Query> queries, Occur occur)
        {
            if (queries.Count == 1)
                return queries[0];

            if (occur == Occur.Should)
                return new BoolQuery { Should = queries, MinimumShouldMatch = 1 };

            return context.UseScoring ? new BoolQuery { Must = queries } : new BoolQuery { Filter = queries };
        }

        private Part BuildField(FieldQueryNode node)
        {
            if (node.Query is null)
                return Part.None;

            string field = node.Field;
            if (field.Contains('^'))
                return Error($"Field names cannot contain '^': {field}", node);

            if (context.UseNested && GetMapping(field) is { Property: NestedProperty } mapping)
            {
                string path = mapping.FullPath;
                string? previous = _currentNestedPath;
                _currentNestedPath = path;
                try
                {
                    var inner = Build(node.Query, field);
                    if (inner.Query is null)
                        return Part.None;

                    var nestedFilter = context.GetNestedFilter(path, field);
                    return new Part(new NestedQuery(path, ApplyFilter(inner.Query, nestedFilter)));
                }
                finally
                {
                    _currentNestedPath = previous;
                }
            }

            return Build(node.Query, field);
        }

        private Part BuildTerm(TermNode node, string? field)
        {
            if (field is not null && IsGeoField(field))
            {
                return node.IsPrefix || node.IsWildcard
                    ? Error($"Wildcard queries are not supported on field '{field}' of type '{FieldType.GeoPoint}'.", node)
                    : BuildGeoDistance(node.UnescapedTerm, node.ProximityText, node.BoostText, field, node);
            }

            if (!TryCreateTerm(node, out var term))
                return new Part(new MatchNoneQuery());

            if (field is not null)
                return WrapNested(field, BuildSingleFieldTermQuery(term, field, node));

            return BuildDefaultFieldsQuery(term, node);
        }

        private Part BuildPhrase(PhraseNode node, string? field)
        {
            if (field is not null && IsGeoField(field))
                return BuildGeoDistance(node.Phrase, node.ProximityText, node.BoostText, field, node);

            if (!TryReadBoost(node.BoostText, node, out float? boost))
                return new Part(new MatchNoneQuery());

            int? slop = null;
            if (node.ProximityText is { } proximity)
            {
                if (proximity.Length == 0)
                {
                    slop = 0;
                }
                else if (int.TryParse(proximity, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) && value >= 0)
                {
                    slop = value;
                }
                else
                {
                    _result.AddError($"Phrase slop must be a non-negative integer: {proximity}", node.StartPosition);
                    return new Part(new MatchNoneQuery());
                }
            }

            var term = new QueryTerm { Value = node.Phrase, Quoted = true, Slop = slop, Boost = boost };
            if (field is not null)
                return WrapNested(field, BuildSingleFieldTermQuery(term, field, node));

            return BuildDefaultFieldsQuery(term, node);
        }

        private Part BuildRegex(RegexNode node, string? field)
        {
            if (!TryReadBoost(node.BoostText, node, out float? boost))
                return new Part(new MatchNoneQuery());

            var term = new QueryTerm { Value = node.Pattern, Regex = node.Pattern, Expression = $"/{node.Pattern}/", Boost = boost };
            if (field is not null)
                return WrapNested(field, BuildSingleFieldTermQuery(term, field, node));

            return BuildDefaultFieldsQuery(term, node);
        }

        private Part BuildRange(RangeNode node, string? field)
        {
            if (node.ProximityText is not null)
                return Error("'~' is not supported on range queries.", node);

            if (field is not null)
                return BuildSingleFieldRange(node, field);

            if (context.DefaultFields is not { Length: > 0 } defaultFields)
                return Error("Range queries require a field.", node);

            var queries = new List<Query>();
            foreach (string defaultField in defaultFields)
            {
                string resolved = ResolveDefaultField(defaultField);
                if (defaultFields.Length > 1 && !CanSearch(node, resolved))
                    continue;

                if (BuildSingleFieldRange(node, resolved).Query is { } query)
                    queries.Add(query);
            }

            return queries.Count switch
            {
                0 => new Part(new MatchNoneQuery()),
                1 => new Part(queries[0]),
                _ => new Part(new BoolQuery { Should = queries, MinimumShouldMatch = 1 })
            };
        }

        private Part BuildSingleFieldRange(RangeNode node, string field)
        {
            var mapping = GetMapping(field);
            var fieldType = GetFieldType(field, mapping);

            if (fieldType == FieldType.GeoPoint)
            {
                if (node.Min is null || node.Max is null)
                    return Error($"Geo bounding box queries on '{field}' require both corners.", node);

                if (!ElasticsearchGeoPoint.TryParse(node.Min, out _) || !ElasticsearchGeoPoint.TryParse(node.Max, out _))
                    return Error($"Invalid geo bounding box coordinates on '{field}'; {ElasticsearchGeoPoint.CoordinateRequirement}.", node);

                if (!TryReadBoost(node.BoostText, node, out float? boxBoost))
                    return new Part(new MatchNoneQuery());

                var box = GeoBounds.TopLeftBottomRight(new TopLeftBottomRightGeoBounds
                {
                    TopLeft = GeoLocation.Text(node.Min),
                    BottomRight = GeoLocation.Text(node.Max)
                });
                return WrapNested(field, new GeoBoundingBoxQuery(box, field) { Boost = boxBoost });
            }

            if (fieldType is FieldType.Date or FieldType.DateNanos)
            {
                string? timeZone = node.BoostText is null ? context.DefaultTimeZone : ElasticsearchTimeZone.Normalize(node.BoostText);
                if (node.BoostText is not null && float.TryParse(node.BoostText, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    return Error($"The '^' modifier on a date range is its time zone (for example ^\"America/Chicago\" or ^-5h), not a boost: {node.BoostText}", node);

                var dateRange = new DateRangeQuery(field) { TimeZone = timeZone };
                if (node.Min is { } min)
                {
                    if (node.MinInclusive)
                        dateRange.Gte = RoundToPeriod(min);
                    else
                        dateRange.Gt = RoundToPeriod(min);
                }

                if (node.Max is { } max)
                {
                    if (node.MaxInclusive)
                        dateRange.Lte = RoundToPeriod(max);
                    else
                        dateRange.Lt = RoundToPeriod(max);
                }

                return WrapNested(field, dateRange);
            }

            if (!TryReadBoost(node.BoostText, node, out float? boost))
                return new Part(new MatchNoneQuery());

            foreach (string? bound in (string?[])[node.Min, node.Max])
            {
                if (bound is not null && !IsValidRangeBound(bound, fieldType))
                    return Error($"'{bound}' is not a valid range bound for field '{field}' of type '{fieldType}'.", node);
            }

            var range = new TermRangeQuery(field) { Boost = boost };
            if (node.Min is { } lower)
            {
                if (node.MinInclusive)
                    range.Gte = lower;
                else
                    range.Gt = lower;
            }

            if (node.Max is { } upper)
            {
                if (node.MaxInclusive)
                    range.Lte = upper;
                else
                    range.Lt = upper;
            }

            return WrapNested(field, range);
        }

        private Part BuildExists(string field, bool missing, QueryNode node)
        {
            if (field.Length == 0)
                return Error("Exists and missing queries require a field.", node);

            if (field.Contains('^'))
                return Error($"Field names cannot contain '^': {field}", node);

            var part = WrapNested(field, new ExistsQuery(field));
            if (!missing)
                return part;

            return new Part(new BoolQuery { MustNot = [part.Query!] });
        }

        private Part WrapNested(string field, Query query)
        {
            if (!context.UseNested)
                return new Part(query);

            var mapping = GetMapping(field);
            string? path = mapping?.NestedPath;
            if (path is null)
                return new Part(query);

            var filter = context.GetNestedFilter(path, field);
            if (string.Equals(path, _currentNestedPath, StringComparison.Ordinal))
                return new Part(ApplyFilter(query, filter));

            // Inside an explicit nested group, a deeper nested field still needs its own nested query.
            return new Part(new NestedQuery(path, ApplyFilter(query, filter)), path, IsNestedMergeable: true);
        }

        private static Query ApplyFilter(Query query, Query? filter)
        {
            if (filter is null)
                return query;

            return new BoolQuery { Must = [query], Filter = [filter] };
        }

        private Query BuildSingleFieldTermQuery(QueryTerm term, string field, QueryNode node)
        {
            var mapping = GetMapping(field);
            var fieldType = GetFieldType(field, mapping);

            if (!IsSupported(term, fieldType, mapping))
            {
                _result.AddError(IsSpatial(fieldType)
                    ? $"Text can't be searched on field '{field}' of type '{fieldType}'."
                    : $"Wildcard, regex, fuzzy, and phrase-proximity queries are not supported on field '{field}' of type '{fieldType}'.", node.StartPosition);
                return new MatchNoneQuery();
            }

            if (term.Regex is not null)
                return new RegexpQuery(field, term.Regex) { Boost = term.Boost };

            bool analyzed = IsAnalyzed(field, mapping);
            if (term.Wildcard is not null)
            {
                if (analyzed)
                    return ToQueryString(term, [field]);

                if (term.IsPrefix)
                    return new PrefixQuery(field, term.PrefixValue!) { Boost = term.Boost };

                return new WildcardQuery(field) { Value = term.Wildcard, Boost = term.Boost };
            }

            if (term.Quoted && (analyzed || term.Slop is not null))
                return new MatchPhraseQuery(field, term.Value) { Slop = term.Slop, Boost = term.Boost };

            if (analyzed)
                return new MatchQuery(field, term.Value) { Fuzziness = term.Fuzziness, Boost = term.Boost };

            if (term.Fuzziness is not null)
                return new FuzzyQuery(field, term.Value) { Fuzziness = term.Fuzziness, Boost = term.Boost };

            if (!IsValidValue(term.Value, fieldType))
            {
                _result.AddError($"'{term.Value}' is not a valid value for field '{field}' of type '{fieldType}'.", node.StartPosition, QueryErrorCode.TypeConversionError);
                return new MatchNoneQuery();
            }

            // An inclusive range on the same value covers the whole period of a partial date or rounded date math,
            // so created:2024-01 matches all of January (a term query would only match the first instant).
            if (fieldType is FieldType.Date or FieldType.DateNanos)
            {
                string period = RoundToPeriod(term.Value);
                return new DateRangeQuery(field) { Gte = period, Lte = period, TimeZone = context.DefaultTimeZone, Boost = term.Boost };
            }

            return new TermQuery(field, GetTypedValue(term.Value, fieldType)) { Boost = term.Boost };
        }

        /// <summary>
        /// Whether a term can be searched on a field when the field is one of several default fields. Fields the term
        /// can't apply to (a word on a numeric field, a wildcard on a date field) are skipped instead of failing the query.
        /// </summary>
        private bool CanSearch(QueryTerm term, string field)
        {
            var mapping = GetMapping(field);
            var fieldType = GetFieldType(field, mapping);
            return IsSupported(term, fieldType, mapping) && (!IsScalar(fieldType) || IsValidValue(term.Value, fieldType));
        }

        /// <summary>
        /// Whether a range can be searched on a field when the field is one of several default fields.
        /// </summary>
        private bool CanSearch(RangeNode range, string field)
        {
            var fieldType = GetFieldType(field, GetMapping(field));
            return !IsSpatial(fieldType)
                && (range.Min is null || IsValidRangeBound(range.Min, fieldType))
                && (range.Max is null || IsValidRangeBound(range.Max, fieldType));
        }

        /// <summary>
        /// Whether Elasticsearch accepts the kind of term query on the field type. Keys of a <c>flattened</c> field
        /// support exact values and prefixes only.
        /// </summary>
        private static bool IsSupported(QueryTerm term, FieldType fieldType, ElasticFieldMapping? mapping)
        {
            if (IsSpatial(fieldType))
                return false;

            if (mapping is { IsFlattenedKey: true })
                return term.Regex is null && term.Fuzziness is null && (term.Wildcard is null || term.IsPrefix);

            return !IsScalar(fieldType)
                || term.Regex is null && term.Wildcard is null && term.Fuzziness is null && term.Slop is null;
        }

        private bool IsGeoField(string field) => GetFieldType(field, GetMapping(field)) == FieldType.GeoPoint;

        private Part BuildGeoDistance(string text, string? distance, string? boostText, string field, QueryNode node)
        {
            if (!TryReadBoost(boostText, node, out float? boost))
                return new Part(new MatchNoneQuery());

            string location = context.GetGeoLocation(text) ?? text;
            if (string.IsNullOrWhiteSpace(location))
                return Error($"A location is required for geo distance queries on '{field}'.", node);

            if (!ElasticsearchGeoPoint.TryParse(location, out _))
                return Error($"Invalid geo coordinates '{location}'; {ElasticsearchGeoPoint.CoordinateRequirement}.", node);

            if (distance is { Length: > 0 } && !ElasticsearchGeoPoint.IsValidDistance(distance))
                return Error($"Invalid geo distance '{distance}'; use a positive number with an optional unit such as 10mi or 500m.", node);

            var query = new GeoDistanceQuery(distance is { Length: > 0 } ? distance : "10mi", field, GeoLocation.Text(location)) { Boost = boost };
            return WrapNested(field, query);
        }

        private Part BuildDefaultFieldsQuery(QueryTerm term, QueryNode node)
        {
            var fields = context.DefaultFields;
            if (fields is not { Length: > 0 })
                return new Part(BuildAnalyzedFieldsQuery(term, null, node));

            var resolved = fields.Select(ResolveDefaultField).ToArray();
            if (resolved.Length == 1)
                return WrapNested(resolved[0], BuildSingleFieldTermQuery(term, resolved[0], node));

            var byPath = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string field in resolved)
            {
                string path = (context.UseNested ? GetMapping(field)?.NestedPath : null) ?? string.Empty;
                if (!byPath.TryGetValue(path, out var list))
                    byPath[path] = list = [];
                list.Add(field);
            }

            if (byPath.Count == 1 && byPath.ContainsKey(string.Empty))
                return new Part(BuildMultiFieldQuery(term, resolved, node));

            var should = new List<Query>();
            foreach (var (path, pathFields) in byPath)
            {
                if (path.Length == 0)
                {
                    if (pathFields.Count == 1 && !CanSearch(term, pathFields[0]))
                        continue;

                    var query = pathFields.Count == 1 ? BuildSingleFieldTermQuery(term, pathFields[0], node) : BuildMultiFieldQuery(term, pathFields.ToArray(), node);
                    if (query.Bool is { Should: { } rootShould } && query.Bool.Must is null && query.Bool.Filter is null)
                        should.AddRange(rootShould);
                    else
                        should.Add(query);
                    continue;
                }

                var branches = pathFields.Where(f => CanSearch(term, f))
                    .Select(f => ApplyFilter(BuildSingleFieldTermQuery(term, f, node), context.GetNestedFilter(path, f)))
                    .ToList();
                if (branches.Count > 0)
                    should.Add(new NestedQuery(path, branches.Count == 1 ? branches[0] : new BoolQuery { Should = branches }));
            }

            return should.Count == 0 ? new Part(new MatchNoneQuery()) : new Part(new BoolQuery { Should = should });
        }

        private Query BuildMultiFieldQuery(QueryTerm term, string[] fields, QueryNode node)
        {
            var analyzed = new List<string>();
            var nonAnalyzed = new List<string>();
            foreach (string field in fields)
            {
                if (IsAnalyzed(field, GetMapping(field)))
                    analyzed.Add(field);
                else if (CanSearch(term, field))
                    nonAnalyzed.Add(field);
            }

            if (analyzed.Count == 0 && nonAnalyzed.Count == 0)
                return new MatchNoneQuery();

            if (nonAnalyzed.Count == 0)
                return BuildAnalyzedFieldsQuery(term, analyzed.ToArray(), node);

            if (analyzed.Count == 0)
            {
                return nonAnalyzed.Count == 1
                    ? BuildSingleFieldTermQuery(term, nonAnalyzed[0], node)
                    : new BoolQuery { Should = nonAnalyzed.Select(f => BuildSingleFieldTermQuery(term, f, node)).ToList() };
            }

            var queries = new List<Query> { BuildAnalyzedFieldsQuery(term, analyzed.ToArray(), node) };
            queries.AddRange(nonAnalyzed.Select(f => BuildSingleFieldTermQuery(term, f, node)));
            return new BoolQuery { Should = queries };
        }

        private Query BuildAnalyzedFieldsQuery(QueryTerm term, string[]? fields, QueryNode node)
        {
            if (term.Wildcard is not null)
                return ToQueryString(term, fields);

            if (term.Regex is not null)
            {
                if (fields is not { Length: > 0 })
                    return ToQueryString(term, fields);

                if (fields.Length == 1)
                    return new RegexpQuery(fields[0], term.Regex) { Boost = term.Boost };

                return new BoolQuery { Should = fields.Select(f => (Query)new RegexpQuery(f, term.Regex) { Boost = term.Boost }).ToList() };
            }

            if (fields is { Length: 1 })
                return BuildSingleFieldTermQuery(term, fields[0], node);

            var query = new MultiMatchQuery(term.Value)
            {
                Type = term.Quoted ? TextQueryType.Phrase : null,
                Slop = term.Slop,
                Fuzziness = term.Fuzziness,
                Boost = term.Boost
            };
            if (fields is { Length: > 0 })
                query.Fields = fields;

            return query;
        }

        private QueryStringQuery ToQueryString(QueryTerm term, string[]? fields)
        {
            var query = new QueryStringQuery(term.Expression!)
            {
                AllowLeadingWildcard = context.ValidationOptions?.AllowLeadingWildcards ?? true,
                AnalyzeWildcard = true,
                Boost = term.Boost
            };
            if (fields is { Length: > 0 })
                query.Fields = fields;

            return query;
        }

        private bool TryCreateTerm(TermNode node, out QueryTerm term)
        {
            term = default;
            if (!TryReadBoost(node.BoostText, node, out float? boost))
                return false;

            string raw = node.IsPrefix ? node.Term + "*" : node.Term;
            string? wildcard = null, expression = null, prefixValue = null;
            if (node.IsPrefix || node.IsWildcard)
            {
                BuildWildcard(raw, out wildcard, out expression);
                if (node.IsPrefix)
                    prefixValue = node.UnescapedTerm;

                if (raw[0] is '*' or '?' && context.ValidationOptions is { AllowLeadingWildcards: false })
                {
                    _result.AddError($"Terms must not start with a wildcard: {raw}", node.StartPosition, QueryErrorCode.LeadingWildcardNotAllowed);
                    return false;
                }
            }

            Fuzziness? fuzziness = null;
            if (node.ProximityText is { } proximity)
            {
                if (wildcard is not null)
                {
                    _result.AddError($"Fuzziness cannot be combined with wildcard syntax: {QueryStringBuilder.ToQueryString(node)}", node.StartPosition);
                    return false;
                }

                if (!TryReadFuzziness(proximity, out fuzziness))
                {
                    _result.AddError($"Fuzziness must be 0, 1, 2, AUTO, or AUTO:low,high with non-negative integer thresholds and low <= high: {proximity}", node.StartPosition);
                    return false;
                }
            }

            term = new QueryTerm
            {
                Value = node.UnescapedTerm,
                Wildcard = wildcard,
                Expression = expression,
                IsPrefix = node.IsPrefix,
                PrefixValue = prefixValue,
                Fuzziness = fuzziness,
                Boost = boost
            };
            return true;
        }

        private bool TryReadBoost(string? text, QueryNode node, out float? boost)
        {
            boost = null;
            if (text is null)
                return true;

            if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) && value >= 0)
            {
                boost = value;
                return true;
            }

            _result.AddError($"A query boost must be a finite, non-negative number: {text}", node.StartPosition);
            return false;
        }

        private Part Error(string message, QueryNode node)
        {
            _result.AddError(message, node.StartPosition);
            return Part.None;
        }

        private string ResolveDefaultField(string field)
        {
            Foundatio.Lucene.Visitors.FieldResolverQueryVisitor.TryResolveField(field, context, out string resolved);
            return resolved;
        }

        private ElasticFieldMapping? GetMapping(string field)
        {
            return context.MappingResolver?.GetMapping(field, followAlias: true);
        }

        private FieldType GetFieldType(string field, ElasticFieldMapping? mapping) => context.GetFieldType(field, mapping);

        private bool IsAnalyzed(string field, ElasticFieldMapping? mapping)
        {
            return mapping is { Found: true } && context.MappingResolver!.IsPropertyAnalyzed(mapping.Property);
        }
    }

    private static bool IsScalar(FieldType type)
    {
        return type is FieldType.Byte or FieldType.Short or FieldType.Integer or FieldType.Long or FieldType.Float
            or FieldType.HalfFloat or FieldType.Double or FieldType.ScaledFloat or FieldType.TokenCount
            or FieldType.Date or FieldType.DateNanos or FieldType.Boolean or FieldType.Ip
            or FieldType.IntegerRange or FieldType.LongRange or FieldType.FloatRange or FieldType.DoubleRange
            or FieldType.DateRange or FieldType.IpRange;
    }

    private static bool IsSpatial(FieldType type) => type is FieldType.GeoPoint or FieldType.GeoShape or FieldType.Shape;

    /// <summary>
    /// Appends date math rounding to dates that leave out components (<c>2024</c>, <c>2024-01</c>, <c>2024-01-15</c>)
    /// so a bound covers the whole year, month, or day. Elasticsearch rounds <c>gte</c>/<c>lt</c> down and
    /// <c>gt</c>/<c>lte</c> up, so <c>[2024-01 TO 2024-02]</c> is all of January and February. (Without rounding
    /// Elasticsearch fills missing months and days with 01, so <c>lte 2024-02</c> would mean February 1.)
    /// </summary>
    private static string RoundToPeriod(string value)
    {
        return PartialDate().Match(value) switch
        {
            { Success: false } => value,
            { Groups: var groups } when groups["day"].Success => value + "||/d",
            { Groups: var groups } when groups["month"].Success => value + "||/M",
            _ => value + "||/y"
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[0-9]{4}(?<month>-[0-9]{2}(?<day>-[0-9]{2})?)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex PartialDate();

    private static bool IsValidValue(string value, FieldType fieldType)
    {
        return fieldType switch
        {
            FieldType.Date or FieldType.DateNanos or FieldType.DateRange => DateMath.IsValidExpression(value) || long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            FieldType.IntegerRange => IsInRange(value, int.MinValue, int.MaxValue, allowFraction: false),
            FieldType.LongRange => IsInRange(value, long.MinValue, long.MaxValue, allowFraction: false),
            FieldType.FloatRange => float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number) && float.IsFinite(number),
            FieldType.Integer or FieldType.Short or FieldType.Byte or FieldType.Long or FieldType.Float or FieldType.HalfFloat
                or FieldType.Double or FieldType.ScaledFloat or FieldType.TokenCount
                or FieldType.DoubleRange
                => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number),
            FieldType.Boolean => bool.TryParse(value, out _),
            FieldType.Ip => IsValidIp(value, allowPrefixLength: true),
            FieldType.IpRange => IsValidIp(value, allowPrefixLength: false),
            _ => true
        };
    }

    private static bool IsValidRangeBound(string value, FieldType fieldType)
    {
        return fieldType switch
        {
            FieldType.Ip => IsValidIp(value, allowPrefixLength: false),
            // Elasticsearch rejects bounds an integer can't hold, but matches nothing for such a term. It reads the
            // bounds of the smaller types as integers.
            FieldType.Integer or FieldType.Short or FieldType.Byte or FieldType.TokenCount => IsInRange(value, int.MinValue, int.MaxValue),
            FieldType.Long => IsInRange(value, long.MinValue, long.MaxValue),
            _ => IsValidValue(value, fieldType)
        };
    }

    private static bool IsInRange(string value, long min, long max, bool allowFraction = true)
    {
        return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            && number >= min && number <= max && (allowFraction || decimal.IsInteger(number));
    }

    /// <summary>
    /// Whether Elasticsearch accepts an address, optionally in CIDR notation. <see cref="IPAddress"/> also parses
    /// shorthand such as <c>10.1</c> and leading zeros, which Elasticsearch rejects.
    /// </summary>
    private static bool IsValidIp(string value, bool allowPrefixLength)
    {
        int slash = value.IndexOf('/');
        string address = slash < 0 ? value : value[..slash];
        if (address.StartsWith('[') || !IPAddress.TryParse(address, out var parsed))
            return false;

        bool isIPv4 = parsed.AddressFamily == AddressFamily.InterNetwork;
        if (isIPv4 && !string.Equals(address, parsed.ToString(), StringComparison.Ordinal))
            return false;

        return slash < 0
            || allowPrefixLength && !parsed.IsIPv4MappedToIPv6
                && int.TryParse(value.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int prefixLength)
                && prefixLength <= (isIPv4 ? 32 : 128);
    }

    private static FieldValue GetTypedValue(string value, FieldType fieldType)
    {
        return fieldType switch
        {
            FieldType.Integer or FieldType.Short or FieldType.Byte when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intValue) => intValue,
            FieldType.Long when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longValue) => longValue,
            FieldType.Float or FieldType.HalfFloat when float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float floatValue) && float.IsFinite(floatValue) => floatValue,
            FieldType.Double or FieldType.ScaledFloat when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue) => doubleValue,
            FieldType.Boolean when bool.TryParse(value, out bool boolValue) => boolValue,
            _ => value
        };
    }

    private static bool TryReadFuzziness(string value, out Fuzziness? fuzziness)
    {
        fuzziness = null;
        if (value.Length == 0)
        {
            fuzziness = new Fuzziness(2);
        }
        else if (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int distance) && distance is >= 0 and <= 2)
        {
            fuzziness = new Fuzziness(distance);
        }
        else if (string.Equals(value, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            fuzziness = new Fuzziness("AUTO");
        }
        else if (value.StartsWith("AUTO:", StringComparison.OrdinalIgnoreCase))
        {
            string[] thresholds = value[5..].Split(',');
            if (thresholds.Length == 2
                && int.TryParse(thresholds[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int low)
                && int.TryParse(thresholds[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int high)
                && low >= 0 && high >= low)
            {
                fuzziness = new Fuzziness(FormattableString.Invariant($"AUTO:{low},{high}"));
            }
        }

        return fuzziness is not null;
    }

    /// <summary>
    /// Builds the <c>wildcard</c> query pattern (literal <c>* ? \</c> escaped) and a safely escaped
    /// <c>query_string</c> expression that keeps only the wildcard operators, from a raw term.
    /// </summary>
    private static void BuildWildcard(string raw, out string wildcard, out string expression)
    {
        var pattern = new StringBuilder(raw.Length + 4);
        var escaped = new StringBuilder(raw.Length + 4);
        for (int i = 0; i < raw.Length; i++)
        {
            char value = raw[i];
            bool literal = value == '\\';
            if (literal && i + 1 < raw.Length)
                value = raw[++i];

            if (!literal && value is '*' or '?')
            {
                pattern.Append(value);
                escaped.Append(value);
                continue;
            }

            if (value is '*' or '?' or '\\')
                pattern.Append('\\');
            pattern.Append(value);

            if (char.IsWhiteSpace(value) || QueryStringSpecialCharacters.Contains(value))
                escaped.Append('\\');
            escaped.Append(value);
        }

        wildcard = pattern.ToString();
        expression = escaped.ToString();
    }

    private readonly record struct QueryTerm
    {
        public required string Value { get; init; }
        public bool Quoted { get; init; }
        public string? Regex { get; init; }
        public string? Wildcard { get; init; }
        public string? Expression { get; init; }
        public bool IsPrefix { get; init; }
        public string? PrefixValue { get; init; }
        public float? Boost { get; init; }
        public int? Slop { get; init; }
        public Fuzziness? Fuzziness { get; init; }
    }
}
