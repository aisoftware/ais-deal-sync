using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AisDealFinder;

public readonly record struct GeoPoint(double Lat, double Lng);

/// <summary>
/// Places parcels that aren't listed on the map, from the Florida Department of Revenue's public statewide parcel service.
/// Answers are kept in the records folder: the state updates the map once a year, so each parcel is asked for once.
/// </summary>
public sealed partial class ParcelMap(HttpClient http, string folder)
{
    public const string Service =
        "https://services9.arcgis.com/Gh9awoU677aKree0/arcgis/rest/services/Florida_Statewide_Cadastral/FeatureServer/0/query";
    private const int Batch = 50;

    public async Task<Dictionary<string, GeoPoint>> LocateAsync(County county, IReadOnlyCollection<string> parcelIds, CancellationToken ct)
    {
        var path = CachePath(county);
        var known = Known(county);
        var missing = parcelIds.Select(Finder.NormalizeParcel).Where(p => p.Length > 0 && !known.ContainsKey(p)).Distinct().ToList();
        foreach (var batch in missing.Chunk(Batch))
        {
            foreach (var (id, at) in await AskAsync(county, batch, ct)) known[id] = at;
        }
        if (missing.Count > 0) WriteCache(path, known);
        return known;
    }

    /// <summary>Parcels placed on earlier runs.</summary>
    public Dictionary<string, GeoPoint> Known(County county) => ReadCache(CachePath(county));
    private string CachePath(County county) => Path.Combine(folder, "parcel-coordinates", $"{county.Code}.csv");

    private async Task<List<(string, GeoPoint)>> AskAsync(County county, string[] ids, CancellationToken ct)
    {
        var spellings = ids.SelectMany(Spellings).Select(s => $"'{s}'");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["where"] = $"CO_NO={county.Code} AND PARCEL_ID IN ({string.Join(',', spellings)})",
            ["outFields"] = "PARCEL_ID", ["returnGeometry"] = "false", ["returnCentroid"] = "true", ["outSR"] = "4326", ["f"] = "json",
        });
        using var res = await http.PostAsync(Service, form, ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"The state parcel map returned {(int)res.StatusCode}.");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        // ArcGIS reports its errors inside a 200 reply.
        if (doc.RootElement.TryGetProperty("error", out var e)) throw new HttpRequestException($"The state parcel map refused the request: {e}");
        var found = new List<(string, GeoPoint)>();
        foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            if (f.TryGetProperty("centroid", out var c) && c.ValueKind == JsonValueKind.Object)
                found.Add((Finder.NormalizeParcel(f.GetProperty("attributes").GetProperty("PARCEL_ID").GetString() ?? ""),
                    new GeoPoint(Math.Round(c.GetProperty("y").GetDouble(), 6), Math.Round(c.GetProperty("x").GetDouble(), 6))));
        }
        return found;
    }

    /// <summary>The state map writes Santa Rosa parcels with dashes (03-2S-27-2575-00B00-0110) and Escambia ones without.</summary>
    private static IEnumerable<string> Spellings(string id)
    {
        yield return id;
        var m = SantaRosaParcel().Match(id);
        if (m.Success) yield return string.Join('-', m.Groups.Cast<Group>().Skip(1).Select(g => g.Value));
    }

    private static Dictionary<string, GeoPoint> ReadCache(string path)
    {
        var d = new Dictionary<string, GeoPoint>(StringComparer.Ordinal);
        if (!File.Exists(path)) return d;
        foreach (var row in Csv.Parse(File.ReadAllText(path)).Where(r => r.Count == 3))
        {
            if (double.TryParse(row[1], CultureInfo.InvariantCulture, out var lat) && double.TryParse(row[2], CultureInfo.InvariantCulture, out var lng))
                d[row[0]] = new GeoPoint(lat, lng);
        }
        return d;
    }

    private static void WriteCache(string path, Dictionary<string, GeoPoint> known)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, known.OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => string.Create(CultureInfo.InvariantCulture, $"{k.Key},{k.Value.Lat},{k.Value.Lng}")));
    }

    [GeneratedRegex("^(..)(..)(..)(....)(.....)(....)$")] private static partial Regex SantaRosaParcel();
}
