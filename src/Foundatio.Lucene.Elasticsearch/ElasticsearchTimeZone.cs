using System.Globalization;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// Normalizes time zone modifiers. UTC offsets, which can be written as time units (<c>1h</c>, <c>-5h</c>, <c>+330m</c>),
/// become <c>±hh:mm</c>; anything else (<c>America/Chicago</c>, <c>UTC</c>) is passed through.
/// </summary>
internal static class ElasticsearchTimeZone
{
    public static string? Normalize(string? timeZone)
    {
        if (string.IsNullOrWhiteSpace(timeZone))
            return null;

        if (!DateMath.TryParseUtcOffset(timeZone, out var offset))
            return timeZone;

        string sign = offset < TimeSpan.Zero ? "-" : "+";
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{offset:hh\\:mm}");
    }
}
