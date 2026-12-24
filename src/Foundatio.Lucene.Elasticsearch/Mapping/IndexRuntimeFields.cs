using Elastic.Clients.Elasticsearch.Mapping;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// Adds the runtime fields an index mapping defines in its <c>runtime</c> section to its properties. Neither input
/// is modified.
/// </summary>
internal static class IndexRuntimeFields
{
    /// <summary>
    /// Replaces the properties that runtime fields shadow and adds the other runtime fields by their full name.
    /// </summary>
    public static MergedProperties? Overlay(MergedProperties? properties, IDictionary<string, RuntimeField>? runtimeFields)
    {
        var remaining = ToProperties(runtimeFields);
        if (remaining.Count == 0)
            return properties;

        var nodes = Replace(properties?.Nodes ?? [], null, remaining);
        nodes.AddRange(remaining.Select(field => new MergedNode(field.Key, field.Value, null)));
        return new MergedProperties(nodes);
    }

    /// <summary>
    /// Adds runtime fields as top-level properties, for a mapping whose properties give way to those of another one.
    /// </summary>
    public static Properties? AddTo(Properties? properties, IDictionary<string, RuntimeField>? runtimeFields)
    {
        var added = ToProperties(runtimeFields);
        if (added.Count == 0)
            return properties;

        var combined = new Properties();
        foreach (var pair in properties ?? [])
        {
            if (pair.Key.Name is not { } name || !added.ContainsKey(name))
                combined.Add(pair.Key, pair.Value);
        }

        foreach (var (name, property) in added)
            combined.Add(name, property);

        return combined;
    }

    private static List<MergedNode> Replace(IReadOnlyList<MergedNode> nodes, string? parentPath, Dictionary<string, IProperty> remaining)
    {
        var replaced = new List<MergedNode>(nodes.Count);
        foreach (var node in nodes)
        {
            string path = parentPath is null ? node.Name : $"{parentPath}.{node.Name}";
            // Runtime fields belong to the top-level document, so they can't shadow a field of a nested one.
            var children = node.Children is null || node.Property is NestedProperty || remaining.Count == 0
                ? node.Children
                : new MergedProperties(Replace(node.Children.Nodes, path, remaining));

            replaced.Add(new MergedNode(node.Name, remaining.Remove(path, out var runtimeField) ? runtimeField : node.Property, children));
        }

        return replaced;
    }

    private static Dictionary<string, IProperty> ToProperties(IDictionary<string, RuntimeField>? runtimeFields)
    {
        var properties = new Dictionary<string, IProperty>(StringComparer.Ordinal);
        foreach (var (name, field) in runtimeFields ?? new Dictionary<string, RuntimeField>())
        {
            if (field.Type == RuntimeFieldType.Composite)
            {
                foreach (var (subName, subField) in field.Fields ?? new Dictionary<string, CompositeSubField>())
                {
                    if (ToProperty(subField.Type, null) is { } subProperty)
                        properties[$"{name}.{subName}"] = subProperty;
                }
            }
            else if (ToProperty(field.Type, field.Format) is { } property)
            {
                properties[name] = property;
            }
        }

        return properties;
    }

    private static IProperty? ToProperty(RuntimeFieldType type, string? format) => type switch
    {
        RuntimeFieldType.Boolean => new BooleanProperty(),
        RuntimeFieldType.Date => new DateProperty { Format = format },
        RuntimeFieldType.Double => new DoubleNumberProperty(),
        RuntimeFieldType.GeoPoint => new GeoPointProperty(),
        RuntimeFieldType.GeoShape => new GeoShapeProperty(),
        RuntimeFieldType.Ip => new IpProperty(),
        RuntimeFieldType.Keyword => new KeywordProperty(),
        RuntimeFieldType.Long => new LongNumberProperty(),
        _ => null
    };
}
