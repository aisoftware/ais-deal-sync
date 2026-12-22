using System.Globalization;
using System.Text.Json;
using AisDealSync;

namespace AisDealFinder;

/// <summary>
/// AisDealFinder. Exit codes: 0 shortlist written, 1 bad input or invalid output, 2 configuration error, 3 source unreachable.
/// </summary>
public static class Program
{
    private const string Usage = """
        AisDealFinder: weekly shortlist for DealDesk from listings and county records (Escambia and Santa Rosa)

        Usage:
          AisDealFinder run [options]
          AisDealFinder backtest [--counties <list>] [--nal-csv <path>]   Check the values against homes that sold

        Sources (defaults read from environment variables):
          --counties <list>       Counties to screen (default "Escambia,Santa Rosa")
          --nal-csv <path>        Read the DOR roll from a CSV export instead of SQL Server
          --bridge-json <path>    Read listings from a saved snapshot instead of the Bridge API
          --out <folder>          Where the shortlist goes (default C:\ais\deal-sync\inbox)
          --snapshots <folder>    Where weekly Bridge snapshots go (default C:\ais\deal-sync\snapshots)
          --records <folder>      County record files (default C:\ais\deal-sync\records); see README for the names
          --fetch <yes|no>        Read this week's Escambia tax deed sales from the Clerk's site (default yes)
          --as-of <yyyy-MM-dd>    Run date (default today)
          --max <n>               Most deals to include per county (default 250)

        Environment:
          AIS_SQL_CONNECTION      SQL Server connection string for the DOR roll
          AIS_NAL_TABLE           Table holding the roll (default dbo.FloridaPropertyUpdate)
          BRIDGE_ACCESS_TOKEN     Bridge Data Output server token
          BRIDGE_DATASET          Bridge dataset id (default pensacola)
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }
        if (args[0] is not ("run" or "backtest"))
        {
            Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");
            return 1;
        }

        Dictionary<string, string> opts;
        try { opts = ParseOptions(args.Skip(1).ToArray()); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 1; }

        try
        {
            return args[0] == "run" ? await RunAsync(opts, CancellationToken.None) : await BacktestAsync(opts, CancellationToken.None);
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            return 2;
        }
        catch (Exception ex) when (ex is HttpRequestException or Microsoft.Data.SqlClient.SqlException or TaskCanceledException)
        {
            Console.Error.WriteLine($"Could not reach a data source: {ex.Message}");
            return 3;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException or IOException or FormatException)
        {
            Console.Error.WriteLine($"Could not read input: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken ct)
    {
        var asOf = o.TryGetValue("as-of", out var a)
            ? DateOnly.ParseExact(a, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : DateOnly.FromDateTime(DateTime.Now);
        var max = o.TryGetValue("max", out var m) ? int.Parse(m, CultureInfo.InvariantCulture) : 250;
        var counties = County.Parse(o.GetValueOrDefault("counties", "Escambia,Santa Rosa"));
        var outDir = o.GetValueOrDefault("out", @"C:\ais\deal-sync\inbox");
        var snapDir = o.GetValueOrDefault("snapshots", @"C:\ais\deal-sync\snapshots");

        var recordsDir = o.GetValueOrDefault("records", @"C:\ais\deal-sync\records");
        var fetch = o.GetValueOrDefault("fetch", "yes") switch
        {
            "yes" => true, "no" => false, var x => throw new FormatException($"--fetch is yes or no, not '{x}'."),
        };

        var nal = NalSource(o);

        IReadOnlyList<BridgeListing> listings;
        if (o.TryGetValue("bridge-json", out var snap))
        {
            listings = await new BridgeSnapshotSource(snap).LoadActiveAsync(ct);
        }
        else
        {
            var token = Env("BRIDGE_ACCESS_TOKEN") ?? throw new ConfigException("BRIDGE_ACCESS_TOKEN is not set (or pass --bridge-json).");
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            listings = await new BridgeApiSource(http, Env("BRIDGE_DATASET") ?? "pensacola", token).LoadActiveAsync(ct);
            var saved = await BridgeSnapshotSource.SaveAsync(snapDir, asOf, listings, ct);
            Console.WriteLine($"Saved {listings.Count} active listings to {saved}");
        }

        Console.WriteLine($"Loaded {listings.Count} listings, {listings.Count(Finder.IsHomeForSale)} of them homes for sale.");
        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        if (fetch && counties.Any(c => c.Code == 27)) await FetchTaxDeedSalesAsync(web, recordsDir, asOf, ct);
        var parts = new List<Shortlist>();
        foreach (var county in counties)
        {
            var roll = await nal.LoadAsync(county.Code, ct);
            if (roll.Count == 0)
            {
                // Left out of the run's scope, so its existing deals aren't flagged as missing.
                Console.WriteLine($"WARNING: {county.Name} skipped. The DOR roll has no parcels for county number {county.Code}.");
                continue;
            }
            var book = RecordBook.Load(recordsDir, county, asOf);
            foreach (var w in book.Warnings) Console.WriteLine($"WARNING: {w}");
            foreach (var f in book.Loaded) Console.WriteLine($"{county.Name} records, {f}");
            var records = book.Match(roll, asOf);
            var places = await LocateAsync(new ParcelMap(web, recordsDir), county, records.LeadParcels, ct);
            var (part, r) = Finder.Build(roll, listings, new FinderOptions(asOf, max, county.Name, county.Code), records, places);
            var inCounty = r.Matched + r.NoParcelMatch;
            if (inCounty == 0 || r.Matched == 0)
            {
                Console.WriteLine($"WARNING: {county.Name} skipped. {inCounty} listings, none matched to its {roll.Count} parcels. " +
                    $"Counties in the feed: {string.Join(", ", listings.Select(l => l.CountyOrParish).Distinct().Take(12))}.");
                continue;
            }
            Console.WriteLine(
                $"{county.Name}: {roll.Count} parcels, {inCounty + r.NewBuild} homes for sale, {r.NewBuild} too new for the roll, matched {r.Matched} of the other {inCounty} ({(double)r.Matched / inCounty:P0}), " +
                $"no coordinates {r.NoCoordinates}, no friction {r.NoFriction}, no comps {r.NoValuation}, duplicates merged {r.DuplicateParcel}, " +
                $"priced above an investor offer {r.Matched - r.NoCoordinates - r.NoFriction - r.NoValuation - r.DuplicateParcel - (r.Shortlisted - r.OffMarket)}, " +
                $"shortlisted {r.Shortlisted}.");
            if (book.Records.Count > 0)
                Console.WriteLine($"{county.Name} records: {book.Records.Count} open, {r.RecordUnmatched} not matched to a home, {r.RecordHomes} homes under pressure: {r.RecordAlreadyListed} already listed, " +
                    $"{r.RecordNoCoordinates} without a map location or address, {r.RecordNoValuation} without enough comps, {r.RecordNoRoom} with no room for an offer, {r.OffMarket} off-market deals.");
            if (r.Matched < inCounty / 2)
                Console.WriteLine($"WARNING: under half of {county.Name}'s listings matched a parcel. Its MLS parcel numbers may use another format.");
            parts.Add(part);
        }
        if (parts.Count == 0)
        {
            Console.Error.WriteLine("No county could be screened, so no shortlist was written.");
            return 1;
        }
        var shortlist = Finder.Combine(parts, asOf);

        var check = Validator.Validate(shortlist);
        foreach (var issue in check.Rejected) Console.WriteLine($"  invalid {issue.DealId}: {issue.Reason}");
        if (!check.EnvelopeOk || check.Refused)
        {
            Console.Error.WriteLine($"Shortlist failed validation: {check.RefusalReason ?? string.Join("; ", check.EnvelopeErrors)}");
            return 1;
        }

        // Write to a temporary name, then rename, so the scheduled publisher never picks up a half-written file.
        Directory.CreateDirectory(outDir);
        var final = Path.Combine(outDir, $"{shortlist.RunKey}.json");
        var temp = final + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(shortlist, WriteOptions), ct);
        File.Move(temp, final, overwrite: true);
        Console.WriteLine($"Wrote {shortlist.Deals.Count} deals to {final}");
        return 0;
    }

    /// <summary>A failure here never stops the run: last week's list still works for up to 14 days.</summary>
    private static async Task FetchTaxDeedSalesAsync(HttpClient web, string recordsDir, DateOnly asOf, CancellationToken ct)
    {
        try
        {
            var sales = await new TaxDeedSales(web, TimeSpan.FromSeconds(2)).FetchAsync(asOf, ct);
            Console.WriteLine($"Saved {sales.Count} Escambia tax deed files to {TaxDeedSales.Save(recordsDir, asOf, sales)}");
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            Console.WriteLine($"Escambia tax deed sales weren't read from the web: {ex.Message.TrimEnd('.')}.");
        }
        // The web read failed: use pages a person saved, if there are any.
        try
        {
            if (TaxDeedSales.ReadSavedPages(recordsDir, asOf) is { } pages)
                Console.WriteLine($"Read {pages.Sales.Count} tax deed files from saved pages, into {TaxDeedSales.Save(recordsDir, pages.From, pages.Sales)}");
            else
                Console.WriteLine($"WARNING: no tax deed pages to use. Open {TaxDeedSales.Site}taxsaledates.asp in your browser, open each upcoming date, " +
                    $"and save it (Ctrl+S) in {Path.Combine(recordsDir, TaxDeedSales.PagesFolder)}. Any list saved in the last 14 days still counts.");
        }
        catch (InvalidDataException ex)
        {
            Console.WriteLine($"WARNING: saved tax deed pages not used. {ex.Message}");
        }
    }

    private static async Task<IReadOnlyDictionary<string, GeoPoint>> LocateAsync(ParcelMap map, County county, IReadOnlyList<string> parcels, CancellationToken ct)
    {
        try { return await map.LocateAsync(county, parcels, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Console.WriteLine($"WARNING: the state parcel map is unavailable ({ex.Message}). Homes it hasn't placed before are left out this week.");
            return map.Known(county);
        }
    }

    private static INalSource NalSource(Dictionary<string, string> o) => o.TryGetValue("nal-csv", out var csv)
        ? new CsvNalSource(csv)
        : new SqlServerNalSource(
            Env("AIS_SQL_CONNECTION") ?? throw new ConfigException("AIS_SQL_CONNECTION is not set (or pass --nal-csv)."),
            Env("AIS_NAL_TABLE") ?? "dbo.FloridaPropertyUpdate");

    private static async Task<int> BacktestAsync(Dictionary<string, string> o, CancellationToken ct)
    {
        var asOf = o.TryGetValue("as-of", out var a)
            ? DateOnly.ParseExact(a, "yyyy-MM-dd", CultureInfo.InvariantCulture) : DateOnly.FromDateTime(DateTime.Now);
        var nal = NalSource(o);
        foreach (var county in County.Parse(o.GetValueOrDefault("counties", "Escambia,Santa Rosa")))
        {
            var lines = Backtest.Run(await nal.LoadAsync(county.Code, ct), asOf);
            Console.WriteLine($"{county.Name}{(lines.Count == 0 ? ": no sales to test against." : "")}");
            foreach (var l in lines)
                Console.WriteLine($"  {l.Method,-32} {l.Homes,6} sold homes | typical error {l.MedianError:P0} | within 20% {l.Within20:P0} | over 50% too high {l.Over50High:P0}");
        }
        return 0;
    }

    private static readonly JsonSerializerOptions WriteOptions = new(Shortlist.Json) { WriteIndented = true };

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v
        : OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) is { Length: > 0 } u ? u
        : null;

    private static readonly HashSet<string> Known = ["counties", "nal-csv", "bridge-json", "out", "snapshots", "records", "fetch", "as-of", "max"];

    internal static Dictionary<string, string> ParseOptions(string[] args)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || !Known.Contains(args[i][2..]))
                throw new ArgumentException($"Unknown option '{args[i]}'.");
            if (i + 1 >= args.Length) throw new ArgumentException($"Option '{args[i]}' needs a value.");
            d[args[i][2..]] = args[++i];
        }
        return d;
    }
}

public sealed class ConfigException(string message) : Exception(message);
