using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Mapping;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// Converts sort fields into Elasticsearch sort options.
/// </summary>
internal static class ElasticsearchSortBuilder
{
    public static List<SortOptions> Build(IReadOnlyList<SortField> fields, ElasticsearchQueryVisitorContext context)
    {
        var sorts = new List<SortOptions>(fields.Count);
        foreach (var field in fields)
        {
            if (field.GetData<SortOptions>(ElasticsearchNodeExtensions.SortKey) is { } custom)
            {
                sorts.Add(custom);
                continue;
            }

            var order = field.Direction == SortDirection.Descending ? SortOrder.Desc : SortOrder.Asc;
            switch (field.Field)
            {
                case "_score" or "_doc" when field.Value is not null:
                    AddValueError(field, context);
                    continue;
                case "_score":
                    sorts.Add(new SortOptions { Score = new ScoreSort { Order = order } });
                    continue;
                case "_doc":
                    sorts.Add(new SortOptions { Doc = new ScoreSort { Order = order } });
                    continue;
            }

            if (field.Field.Contains('^'))
            {
                context.ValidationResult.AddError($"Field names cannot contain '^': {field.Field}", field.Position);
                continue;
            }

            var resolver = context.MappingResolver;
            string sortField = resolver?.GetSortFieldName(field.Field) ?? field.Field;
            var fieldType = context.GetFieldType(field.Field, resolver?.GetMapping(sortField, followAlias: true));

            if (field.Value is { } value)
            {
                if (fieldType == FieldType.GeoPoint)
                {
                    if (ParseLocation(value, field, context) is { } location)
                    {
                        var geoSort = new GeoDistanceSort { Field = sortField, Location = [location], Order = order, DistanceType = GeoDistanceType.Arc, IgnoreUnmapped = true };
                        if (context.UseNested && resolver?.GetMapping(field.Field, followAlias: true) is { NestedPath: { } geoNestedPath } geoMapping)
                            geoSort.Nested = BuildNestedSort(geoMapping.NestedPathChain, context.GetNestedFilter(geoNestedPath, field.Field));

                        sorts.Add(new SortOptions { GeoDistance = geoSort });
                    }
                }
                else
                    AddValueError(field, context);

                continue;
            }

            var fieldSort = new FieldSort(sortField)
            {
                Order = order,
                UnmappedType = GetUnmappedType(fieldType)
            };

            if (context.UseNested && resolver?.GetMapping(field.Field, followAlias: true) is { NestedPath: { } nestedPath } mapping)
                fieldSort.Nested = BuildNestedSort(mapping.NestedPathChain, context.GetNestedFilter(nestedPath, field.Field));

            sorts.Add(new SortOptions { Field = fieldSort });
        }

        context.ValidationResult.ThrowIfInvalid();
        return sorts;
    }

    private static void AddValueError(SortField field, ElasticsearchQueryVisitorContext context)
    {
        context.ValidationResult.AddError($"Sort values are only supported on geo_point fields, where they sort by distance ({field.OriginalField}:{field.Value}).", field.Position, QueryErrorCode.UnsupportedQueryType);
    }

    /// <summary>
    /// The type an index that doesn't have the field sorts it as. It has to exist without further settings and be
    /// comparable with the values of the indices that do have the field.
    /// </summary>
    private static FieldType GetUnmappedType(FieldType fieldType) => fieldType switch
    {
        FieldType.None or FieldType.Flattened => FieldType.Keyword,
        FieldType.ScaledFloat => FieldType.Double,
        FieldType.TokenCount => FieldType.Integer,
        _ => fieldType
    };

    /// <summary>
    /// Reads a <c>lat,lon</c> point; anything else (a geohash) is passed to Elasticsearch as text.
    /// </summary>
    private static GeoLocation? ParseLocation(string value, SortField field, ElasticsearchQueryVisitorContext context)
    {
        if (ElasticsearchGeoPoint.TryParse(value, out var point))
            return point is null ? GeoLocation.Text(value) : GeoLocation.LatitudeLongitude(point);

        context.ValidationResult.AddError($"Invalid geo sort coordinates '{value}'; {ElasticsearchGeoPoint.CoordinateRequirement}.", field.Position);
        return null;
    }

    private static NestedSortValue BuildNestedSort(IReadOnlyList<string> chain, Elastic.Clients.Elasticsearch.QueryDsl.Query? filter)
    {
        NestedSortValue? inner = null;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var nested = new NestedSortValue { Path = chain[i], Nested = inner };
            if (i == chain.Count - 1 && filter is not null)
                nested.Filter = filter;

            inner = nested;
        }

        return inner!;
    }
}
