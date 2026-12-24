using System.Globalization;
using System.Text.RegularExpressions;
using Elastic.Clients.Elasticsearch;

namespace Foundatio.Lucene.Elasticsearch;

/// <summary>
/// Checks the points and distances of geo queries and sorts, so mistakes are validation errors instead of failed searches.
/// </summary>
internal static partial class ElasticsearchGeoPoint
{
    public const string CoordinateRequirement = "latitude must be between -90 and 90 and longitude between -180 and 180, both finite";

    [GeneratedRegex("^(?<value>[0-9.]+(?:[eE][+-]?[0-9]+)?) *(?:mi|miles|yd|yards|ft|feet|in|inch|km|kilometers|m|meters|cm|centimeters|mm|millimeters|NM|nmi|nauticalmiles)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DistanceRegex();

    /// <summary>
    /// Reads a <c>lat,lon</c> point. <paramref name="point"/> is null for anything else (such as a geohash), which is
    /// left to Elasticsearch. Returns false when the coordinates are out of range.
    /// </summary>
    public static bool TryParse(string value, out LatLonGeoLocation? point)
    {
        point = null;
        string[] parts = value.Split(',');
        if (parts.Length != 2
            || !double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            || !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
            return true;

        if (lat is not (>= -90 and <= 90) || lon is not (>= -180 and <= 180))
            return false;

        point = new LatLonGeoLocation { Lat = lat, Lon = lon };
        return true;
    }

    public static bool IsValidDistance(string value)
    {
        return DistanceRegex().Match(value) is { Success: true } match
            && double.TryParse(match.Groups["value"].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out double distance)
            && double.IsFinite(distance) && distance > 0;
    }
}
