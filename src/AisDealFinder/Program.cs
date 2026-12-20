using System.Globalization;
using System.Text.Json;
using AisDealSync;

namespace AisDealFinder;

/// <summary>
/// AisDealFinder v0. Exit codes: 0 shortlist written, 1 bad input or invalid output, 2 configuration error, 3 source unreachable.
/// </summary>
public static class Program
{
    private const string Usage = """
        AisDealFinder v0: Escambia stale-listing shortlist for DealDesk

        Usage:
          AisDealFinder run [options]

        Sources (defaults read from environment variables):
          --nal-csv <path>        Read the DOR roll from a CSV export instead of SQL Server
          --bridge-json <path>    Read listings from a saved snapshot instead of the Bridge API
          --out <folder>          Where the shortlist goes (default C:\ais\deal-sync\inbox)
          --snapshots <folder>    Where weekly Bridge snapshots go (default C:\ais\deal-sync\snapshots)
          --as-of <yyyy-MM-dd>    Run date (default today)
          --max <n>               Most deals to include (default 250)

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
        if (args[0] != "run")
        {
            Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");
            return 1;
        }

        Dictionary<string, string> opts;
        try { opts = ParseOptions(args.Skip(1).ToArray()); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 1; }

        try
        {
            return await RunAsync(opts, CancellationToken.None);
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
        var outDir = o.GetValueOrDefault("out", @"C:\ais\deal-sync\inbox");
        var snapDir = o.GetValueOrDefault("snapshots", @"C:\ais\deal-sync\snapshots");

        INalSource nal = o.TryGetValue("nal-csv", out var csv)
            ? new CsvNalSource(csv)
            : new SqlServerNalSource(
                Env("AIS_SQL_CONNECTION") ?? throw new ConfigException("AIS_SQL_CONNECTION is not set (or pass --nal-csv)."),
                Env("AIS_NAL_TABLE") ?? "dbo.FloridaPropertyUpdate");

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

        var roll = await nal.LoadAsync(27, ct);
        Console.WriteLine($"Loaded {roll.Count} Escambia parcels from the DOR roll and {listings.Count} listings.");

        var (shortlist, report) = Finder.Build(roll, listings, new FinderOptions(asOf, max));
        Console.WriteLine(
            $"Listings {report.ActiveListings}, residential active {report.Residential}, other counties {report.OtherCounty}, " +
            $"matched to a parcel {report.Matched} (no match {report.NoParcelMatch}), no coordinates {report.NoCoordinates}, " +
            $"no friction {report.NoFriction}, no comps {report.NoValuation}, duplicates merged {report.DuplicateParcel}, " +
            $"priced above an investor offer {report.Matched - report.NoCoordinates - report.NoFriction - report.NoValuation - report.DuplicateParcel - report.Shortlisted}, " +
            $"shortlisted {report.Shortlisted}.");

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

    private static readonly JsonSerializerOptions WriteOptions = new(Shortlist.Json) { WriteIndented = true };

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v
        : OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) is { Length: > 0 } u ? u
        : null;

    private static readonly HashSet<string> Known = ["nal-csv", "bridge-json", "out", "snapshots", "as-of", "max"];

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
