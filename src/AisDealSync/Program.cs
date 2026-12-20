using System.Text.Json;
using AisDealSync;

// AIS-SPEC-SYNC-001 §6. Exit codes: 0 ok · 1 refused · 2 publish failed · 3 configuration error.
return await Cli.RunAsync(args);

internal static class Cli
{
    private const string Usage = """
        ais-deal-sync — publish the Florida deal shortlist to DealDesk (AIS-SPEC-SYNC-001)

          AisDealSync validate --input <file>
          AisDealSync publish  --input <file> [--dry-run] [--force]
          AisDealSync status   [--limit 10]

        Environment: DEALDESK_DATABASE_URL = Neon unpooled connection string (publish, status)
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 3 : 0;
        }

        try
        {
            return args[0] switch
            {
                "validate" => Validate(Opt(args, "--input") ?? throw new ConfigException("--input is required")),
                "publish" => await PublishAsync(
                    Opt(args, "--input") ?? throw new ConfigException("--input is required"),
                    new PublishOptions(DryRun: Has(args, "--dry-run"), Force: Has(args, "--force"))),
                "status" => await StatusAsync(int.TryParse(Opt(args, "--limit"), out var n) ? Math.Clamp(n, 1, 200) : 10),
                _ => throw new ConfigException($"Unknown command '{args[0]}'.\n\n{Usage}"),
            };
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            return 3;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            Console.Error.WriteLine($"Could not read the shortlist: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Publish failed: {ex.Message}");
            return 2;
        }
    }

    private static int Validate(string path)
    {
        var report = Validator.Validate(Shortlist.Load(path));
        PrintReport(report);
        if (report.Refused)
        {
            Console.WriteLine($"REFUSED: {report.RefusalReason}");
            return 1;
        }
        Console.WriteLine($"OK: {report.ValidDeals.Count} deals ready to publish, {report.Rejected.Count} rejected.");
        return 0;
    }

    private static async Task<int> PublishAsync(string path, PublishOptions options)
    {
        var shortlist = Shortlist.Load(path);
        var publisher = new Publisher(Config.RequireConnectionString());
        var r = await publisher.PublishAsync(shortlist, options);
        foreach (var issue in r.RejectedDeals) Console.WriteLine($"  rejected {issue.DealId}: {issue.Reason}");
        Console.WriteLine(
            $"{r.Status.ToUpperInvariant()} run '{shortlist.RunKey}'{(r.RunId is { } id ? $" (#{id})" : "")}: " +
            $"{r.Inserted} added, {r.Updated} updated, {r.Unchanged} unchanged, {r.Dropped} dropped, " +
            $"{r.Resolved} resolved, {r.Rejected} rejected.");
        if (r.Message is not null) Console.WriteLine(r.Message);
        return r.Status == "refused" ? 1 : 0;
    }

    private static async Task<int> StatusAsync(int limit)
    {
        var runs = await new Publisher(Config.RequireConnectionString()).RecentRunsAsync(limit);
        if (runs.Count == 0) Console.WriteLine("No sync runs yet.");
        foreach (var r in runs)
        {
            var when = (r.FinishedAt ?? r.StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            Console.WriteLine(
                $"#{r.Id,-4} {when}  {r.Status,-9} {r.RunKey ?? r.Source,-32} +{r.Inserted} ~{r.Updated} ={r.Unchanged} " +
                $"-{r.Dropped} resolved {r.Resolved} rejected {r.Rejected}");
            if (r.Status is "failed" or "refused" && r.Notes is not null) Console.WriteLine($"      {r.Notes}");
        }
        return 0;
    }

    private static void PrintReport(ValidationReport report)
    {
        foreach (var e in report.EnvelopeErrors) Console.WriteLine($"  envelope: {e}");
        foreach (var i in report.Rejected) Console.WriteLine($"  rejected {i.DealId}: {i.Reason}");
    }

    private static string? Opt(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static bool Has(string[] args, string name) => args.Contains(name);
}
