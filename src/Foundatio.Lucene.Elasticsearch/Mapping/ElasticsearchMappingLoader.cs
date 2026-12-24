using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Transport;
using Microsoft.Extensions.Logging;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// Fetches a server mapping with the Elasticsearch client, synchronously or asynchronously, and combines the
/// mappings of every index the target (an index name, alias, or pattern) resolves to.
/// </summary>
/// <remarks>
/// When the target resolves to several indices, their mappings are merged in descending ordinal order of index
/// name, so for date or rollover suffixed indices the newest index is authoritative. A field whose type differs
/// between indices keeps the type from the first index in that order and is logged; fields that exist in only
/// some indices are included. A target that doesn't exist has no mapping (null); any other failure throws.
/// </remarks>
internal sealed class ElasticsearchMappingLoader
{
    private const int NotFound = 404;

    private static readonly MappingMerger _anonymousMerger = new();

    private readonly ElasticsearchClient _client;
    private readonly Indices _indices;
    private readonly ILogger _logger;
    private string? _lastConflictSignature;

    public ElasticsearchMappingLoader(ElasticsearchClient client, Indices indices, ILogger logger)
    {
        _client = client;
        _indices = indices;
        _logger = logger;
    }

    public TypeMapping? Load()
    {
        try
        {
            return GetMapping(_client.Indices.GetMapping(new GetMappingRequest(_indices)));
        }
        catch (TransportException ex) when (ex.ApiCallDetails?.HttpStatusCode == NotFound)
        {
            return IndexNotFound(ex.Message);
        }
    }

    public async Task<TypeMapping?> LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return GetMapping(await _client.Indices.GetMappingAsync(new GetMappingRequest(_indices), cancellationToken).ConfigureAwait(false));
        }
        catch (TransportException ex) when (ex.ApiCallDetails?.HttpStatusCode == NotFound)
        {
            return IndexNotFound(ex.Message);
        }
    }

    private TypeMapping? GetMapping(GetMappingResponse response)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("GetMapping response for {Target}: {DebugInformation}", _indices, response.DebugInformation);

        if (!response.IsValidResponse)
        {
            response.TryGetOriginalException(out var exception);
            int? statusCode = response.ApiCallDetails?.HttpStatusCode;
            string? reason = response.ElasticsearchServerError?.Error?.Reason ?? exception?.Message;
            return statusCode == NotFound
                ? IndexNotFound(reason)
                : throw new InvalidOperationException($"Unable to get server mapping for {_indices}: [{statusCode}] {reason}", exception);
        }

        var indices = response.Mappings?
            .Where(pair => pair.Value?.Mappings is not null)
            .OrderByDescending(pair => pair.Key, StringComparer.Ordinal)
            .ToList();

        if (indices is null || indices.Count == 0)
        {
            _logger.LogWarning("Server mapping for {Target} did not contain any index mappings", _indices);
            return null;
        }

        if (indices.Count == 1)
            return indices[0].Value.Mappings;

        return MergeIndexMappings(indices);
    }

    private TypeMapping? IndexNotFound(string? reason)
    {
        _logger.LogWarning("Server mapping for {Target} was not found: {Reason}", _indices, reason);
        return null;
    }

    private TypeMapping MergeIndexMappings(List<KeyValuePair<string, IndexMappingRecord>> indices)
    {
        List<string>? conflicts = null;
        var merger = _logger.IsEnabled(LogLevel.Warning)
            ? new MappingMerger(onTypeConflict: (path, primary, secondary) => (conflicts ??= []).Add($"{path} ({primary.Type} vs {secondary.Type})"))
            : _anonymousMerger;

        var primaryMapping = indices[0].Value.Mappings;
        var properties = primaryMapping.Properties;
        for (int i = 1; i < indices.Count; i++)
            properties = merger.MergeToProperties(IndexRuntimeFields.AddTo(indices[i].Value.Mappings.Properties, indices[i].Value.Mappings.Runtime), properties);

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Merged server mappings of {IndexCount} indices for {Target}: {Indices}",
                indices.Count, _indices, string.Join(", ", indices.Select(pair => pair.Key)));

        LogConflicts(conflicts);

        // A shallow copy keeps every mapping level setting of the authoritative index without mutating the response.
        var merged = MappingProperty.ShallowClone(primaryMapping);
        merged.Properties = properties;
        return merged;
    }

    private void LogConflicts(List<string>? conflicts)
    {
        if (conflicts is null)
        {
            _lastConflictSignature = null;
            return;
        }

        // Reloads repeat the same conflicts; only report them when they change.
        string signature = string.Join(", ", conflicts);
        if (string.Equals(signature, Volatile.Read(ref _lastConflictSignature), StringComparison.Ordinal))
            return;

        Volatile.Write(ref _lastConflictSignature, signature);
        _logger.LogWarning("Server mappings for {Target} define {ConflictCount} fields with different types across indices; the newest index (by descending name) is used: {Conflicts}",
            _indices, conflicts.Count, signature);
    }
}
