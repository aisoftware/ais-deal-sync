using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AisDealFinder;

/// <summary>An active listing from the Bridge Data Output RESO Web API (PAR, dataset "pensacola").</summary>
public sealed record BridgeListing
{
    public string ListingKey { get; init; } = "";
    public string? ListingId { get; init; }
    public string? StandardStatus { get; init; }
    public string? PropertyType { get; init; }
    public string? ParcelNumber { get; init; }
    public string? UnparsedAddress { get; init; }
    public string? City { get; init; }
    public string? PostalCode { get; init; }
    public string? CountyOrParish { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public decimal? ListPrice { get; init; }
    public decimal? OriginalListPrice { get; init; }
    public int? DaysOnMarket { get; init; }
    public int? CumulativeDaysOnMarket { get; init; }
    public DateTimeOffset? OnMarketDate { get; init; }
    public DateTimeOffset? ListingContractDate { get; init; }
    public decimal? LivingArea { get; init; }
    public int? YearBuilt { get; init; }
    public string? PublicRemarks { get; init; }

    /// <summary>Days on market as the MLS reports it, else counted from the on-market or contract date.</summary>
    public int? EffectiveDaysOnMarket(DateOnly asOf)
    {
        if (CumulativeDaysOnMarket is > 0) return CumulativeDaysOnMarket;
        if (DaysOnMarket is > 0) return DaysOnMarket;
        var start = OnMarketDate ?? ListingContractDate;
        return start is null ? null : Math.Max(0, asOf.DayNumber - DateOnly.FromDateTime(start.Value.UtcDateTime).DayNumber);
    }

    public string Zip5 => PostalCode is { Length: >= 5 } z ? z[..5] : "";
}

public interface IBridgeSource
{
    Task<IReadOnlyList<BridgeListing>> LoadActiveAsync(CancellationToken ct);
}

public static class BridgeJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        WriteIndented = false,
    };
}

/// <summary>Pages through Property in the Bridge OData API. Token comes from BRIDGE_ACCESS_TOKEN and is sent as a header.</summary>
public sealed class BridgeApiSource(HttpClient http, string dataset, string token) : IBridgeSource
{
    public async Task<IReadOnlyList<BridgeListing>> LoadActiveAsync(CancellationToken ct)
    {
        var url = $"https://api.bridgedataoutput.com/api/v2/OData/{Uri.EscapeDataString(dataset)}/Property" +
                  "?$filter=" + Uri.EscapeDataString("StandardStatus eq 'Active'") + "&$top=200";
        var list = new List<BridgeListing>();
        for (var page = 0; url is not null && page < 500; page++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException($"Bridge returned {(int)res.StatusCode}: {Trim(body)}");
            }
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            var doc = await JsonSerializer.DeserializeAsync<ODataPage>(stream, BridgeJson.Options, ct)
                      ?? throw new InvalidDataException("Empty Bridge response.");
            list.AddRange(doc.Value);
            url = doc.NextLink;
        }
        return list;
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private sealed record ODataPage
    {
        public List<BridgeListing> Value { get; init; } = [];
        [JsonPropertyName("@odata.nextLink")] public string? NextLink { get; init; }
    }
}

/// <summary>Reads listings from a saved snapshot (the weekly file this tool writes, or a test fixture).</summary>
public sealed class BridgeSnapshotSource(string path) : IBridgeSource
{
    public async Task<IReadOnlyList<BridgeListing>> LoadActiveAsync(CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<List<BridgeListing>>(s, BridgeJson.Options, ct) ?? [];
    }

    /// <summary>Saves this week's active listings so listings that vanish without selling can be found later.</summary>
    public static async Task<string> SaveAsync(string folder, DateOnly asOf, IReadOnlyList<BridgeListing> listings, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"bridge-active-{asOf:yyyy-MM-dd}.json");
        await using var s = File.Create(path);
        await JsonSerializer.SerializeAsync(s, listings, BridgeJson.Options, ct);
        return path;
    }
}
