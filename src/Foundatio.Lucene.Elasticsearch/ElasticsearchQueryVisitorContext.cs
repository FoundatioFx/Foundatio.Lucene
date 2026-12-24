using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Foundatio.Lucene.Visitors;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// The visitor context used by <see cref="ElasticsearchQueryParser"/>. After a build it also exposes the runtime
/// fields the query needs.
/// </summary>
public class ElasticsearchQueryVisitorContext : QueryVisitorContext
{
    private readonly Lock _runtimeFieldsLock = new();
    private IReadOnlyList<ElasticRuntimeField> _runtimeFields = [];
    private Dictionary<string, string>? _geoLocations;
    private Dictionary<(string Path, string Field), Query?>? _nestedFilters;

    /// <summary>
    /// Whether the query runs in scoring context.
    /// </summary>
    public bool UseScoring { get; set; }

    /// <summary>
    /// The index mapping, or null when none is configured.
    /// </summary>
    public ElasticMappingResolver? MappingResolver { get; set; }

    /// <summary>
    /// The time zone applied to date ranges and date histograms that do not specify one.
    /// </summary>
    public string? DefaultTimeZone { get; set; }

    /// <summary>
    /// Whether nested fields are queried with nested queries.
    /// </summary>
    public bool UseNested { get; set; } = true;

    /// <summary>
    /// Resolves location text in geo distance queries.
    /// </summary>
    public GeoLocationResolver? GeoLocationResolver { get; set; }

    /// <summary>
    /// Provides runtime field definitions for unmapped fields.
    /// </summary>
    public RuntimeFieldResolver? RuntimeFieldResolver { get; set; }

    /// <summary>
    /// Provides extra filters for nested queries, sorts, and aggregations.
    /// </summary>
    public NestedFilterResolver? NestedFilterResolver { get; set; }

    /// <summary>
    /// The start of the time range being queried, used for automatic date histogram intervals.
    /// </summary>
    public DateTimeOffset? StartDate { get; set; }

    /// <summary>
    /// The end of the time range being queried, used for automatic date histogram intervals.
    /// </summary>
    public DateTimeOffset? EndDate { get; set; }

    /// <summary>
    /// Runtime fields the expression uses. Add them to the search request's <c>runtime_mappings</c>.
    /// </summary>
    public IReadOnlyList<ElasticRuntimeField> RuntimeFields => _runtimeFields;

    /// <summary>
    /// Adds a runtime field definition. Resolvers, which can run at the same time, may call this.
    /// </summary>
    public void AddRuntimeField(ElasticRuntimeField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        lock (_runtimeFieldsLock)
        {
            if (!_runtimeFields.Any(f => string.Equals(f.Name, field.Name, StringComparison.OrdinalIgnoreCase)))
                _runtimeFields = [.. _runtimeFields, field];
        }

        RuntimeFieldSink?.AddRuntimeField(field);
    }

    /// <summary>
    /// Another context that also receives every runtime field added to this one and supplies the ones it already has,
    /// used when several expressions are built for the same search request.
    /// </summary>
    internal ElasticsearchQueryVisitorContext? RuntimeFieldSink { get; set; }

    internal ElasticRuntimeField? GetRuntimeField(string field) =>
        _runtimeFields.FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase)) ?? RuntimeFieldSink?.GetRuntimeField(field);

    /// <summary>
    /// Gets the type of a field from its mapping, or else from its runtime field definition.
    /// </summary>
    internal FieldType GetFieldType(string field, ElasticFieldMapping? mapping)
    {
        if (mapping is { Found: true })
            return ElasticMappingResolver.GetFieldType(mapping.Property);

        return GetRuntimeField(field)?.Type switch
        {
            RuntimeFieldType.Boolean => FieldType.Boolean,
            RuntimeFieldType.Date => FieldType.Date,
            RuntimeFieldType.Double => FieldType.Double,
            RuntimeFieldType.Long => FieldType.Long,
            RuntimeFieldType.GeoPoint => FieldType.GeoPoint,
            RuntimeFieldType.Ip => FieldType.Ip,
            RuntimeFieldType.Keyword => FieldType.Keyword,
            _ => FieldType.None
        };
    }

    /// <summary>
    /// Whether field lookups are recorded in the validation result.
    /// </summary>
    internal bool IsTrackingFields { get; private set; } = true;

    /// <summary>
    /// Resolves a field name the expression doesn't use itself, such as one from the field rules.
    /// </summary>
    internal string ResolveWithoutTracking(string field)
    {
        IsTrackingFields = false;
        try
        {
            FieldResolverQueryVisitor.TryResolveField(field, this, out string resolved);
            return resolved;
        }
        finally
        {
            IsTrackingFields = true;
        }
    }

    internal void SetGeoLocation(string text, string location) => (_geoLocations ??= new(StringComparer.Ordinal))[text] = location;

    internal string? GetGeoLocation(string text) => _geoLocations is not null && _geoLocations.TryGetValue(text, out string? location) ? location : null;

    internal void SetNestedFilter(string path, string field, Query? filter) => (_nestedFilters ??= [])[(path, field)] = filter;

    /// <summary>
    /// Gets the filter for a nested field, or null when it has none. A field the resolution phase didn't look up is an
    /// error, because a query that silently leaves out its filter can return documents the filter protects.
    /// </summary>
    internal Query? GetNestedFilter(string path, string field)
    {
        if (NestedFilterResolver is null)
            return null;

        if (_nestedFilters is not null && _nestedFilters.TryGetValue((path, field), out var filter))
            return filter;

        ValidationResult.AddError($"The nested filter for field ({field}) was not resolved. Visitors that add nested fields must run before field resolution.");
        return null;
    }
}
