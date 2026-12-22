using System.Globalization;
using System.Text.RegularExpressions;

namespace AisDealSync;

public sealed record DealIssue(int Index, string DealId, string Reason);

public sealed record ValidationReport(
    bool EnvelopeOk,
    List<string> EnvelopeErrors,
    List<DealInput> ValidDeals,
    List<DealIssue> Rejected,
    bool Refused,
    string? RefusalReason)
{
    public int Total => ValidDeals.Count + Rejected.Count;
}

/// <summary>Contract checks from AIS-SPEC-SYNC-001 §3 and the 10% refusal rule in §4.1.</summary>
public static partial class Validator
{
    public const double MaxRejectedShare = 0.10;

    public static readonly HashSet<string> SignalTypes =
    [
        "tax_delinquent", "lis_pendens", "foreclosure_judgment", "sale_scheduled", "probate", "code_case",
        "stalled_permit", "expired_listing", "long_dom", "price_cuts", "distressed_remarks", "absentee", "no_homestead", "long_tenure",
    ];
    public static readonly HashSet<string> ForeclosureStages = ["none", "lis_pendens", "judgment", "sale_scheduled"];
    public static readonly HashSet<string> CompMethods = ["BRIDGE", "SDF", "BOTH"];
    public static readonly HashSet<string> RepairTiers = ["cosmetic", "moderate", "heavy"];
    public static readonly HashSet<string> Exits = ["wholesale", "flip", "list", "hold", "pass", "screen_only"];

    // Florida bounding box (§3): keeps geocoding mistakes and swapped lat/lng out of the deal mart.
    public const double MinLat = 24.3, MaxLat = 31.1, MinLng = -87.7, MaxLng = -79.8;

    [GeneratedRegex("^[0-9]{5}$")] private static partial Regex ZipPattern();

    public static ValidationReport Validate(Shortlist s)
    {
        var envelope = new List<string>();
        if (s.Schema != Shortlist.SchemaId) envelope.Add($"schema must be '{Shortlist.SchemaId}' (got '{s.Schema}')");
        if (string.IsNullOrWhiteSpace(s.RunKey) || s.RunKey.Length is < 3 or > 80) envelope.Add("runKey must be 3-80 characters");
        if (s.GeneratedAt == default) envelope.Add("generatedAt is required");
        if (string.IsNullOrWhiteSpace(s.Source)) envelope.Add("source is required");
        if (s.Scope.Counties.Count == 0) envelope.Add("scope.counties needs at least one county");
        foreach (var r in s.Resolved)
        {
            if (r.CountyCode is < 11 or > 77 || string.IsNullOrWhiteSpace(r.ParcelId) || string.IsNullOrWhiteSpace(r.Reason))
                envelope.Add($"resolution for '{r.ParcelId}' needs countyCode 11-77, parcelId and reason");
        }

        var valid = new List<DealInput>();
        var rejected = new List<DealIssue>();
        var seen = new HashSet<string>();
        for (var i = 0; i < s.Deals.Count; i++)
        {
            var d = s.Deals[i];
            var reason = DealProblem(d, s.Scope.Counties) ?? (seen.Add(d.DealId) ? null : "duplicate parcel in this run");
            if (reason is null) valid.Add(d);
            else rejected.Add(new DealIssue(i, string.IsNullOrWhiteSpace(d.ParcelId) ? $"#{i}" : d.DealId, reason));
        }

        string? refusal = null;
        if (envelope.Count > 0) refusal = "run envelope is invalid";
        else if (s.Deals.Count > 0 && (double)rejected.Count / s.Deals.Count > MaxRejectedShare)
            refusal = $"{rejected.Count} of {s.Deals.Count} deals are invalid (more than {MaxRejectedShare:P0})";

        return new ValidationReport(envelope.Count == 0, envelope, valid, rejected, refusal is not null, refusal);
    }

    /// <summary>First problem with a deal, or null when it is valid.</summary>
    public static string? DealProblem(DealInput d, IReadOnlyCollection<string> scopeCounties)
    {
        if (d.CountyCode is < 11 or > 77) return "countyCode must be a Florida DOR county number (11-77)";
        if (string.IsNullOrWhiteSpace(d.ParcelId)) return "parcelId is required";
        if (d.ParcelId.Trim().StartsWith("MOCK-", StringComparison.OrdinalIgnoreCase)) return "MOCK- parcels can't be published by a real run";
        if (string.IsNullOrWhiteSpace(d.County)) return "county is required";
        if (!scopeCounties.Contains(d.County, StringComparer.OrdinalIgnoreCase)) return $"county '{d.County}' is outside the run scope";
        if (d.Wave is < 1 or > 3) return "wave must be 1, 2 or 3";
        if (string.IsNullOrWhiteSpace(d.Address) || string.IsNullOrWhiteSpace(d.City)) return "address and city are required";
        if (!ZipPattern().IsMatch(d.Zip ?? "")) return "zip must be 5 digits";
        if (string.IsNullOrWhiteSpace(d.OwnerName)) return "ownerName is required";
        if (d.Lat is < MinLat or > MaxLat || d.Lng is < MinLng or > MaxLng)
            return $"lat/lng ({d.Lat}, {d.Lng}) is outside Florida; check for swapped coordinates";
        if (d.Outline is { Count: > 0 } ring)
        {
            if (ring.Count < 4 || ring.Any(p => p.Length != 2)) return "outline must be a closed ring of at least 4 [lng, lat] points";
            if (ring[0][0] != ring[^1][0] || ring[0][1] != ring[^1][1]) return "outline ring must be closed (first point = last point)";
        }
        if (d.StackScore is < 0 or > 100) return "stackScore must be 0-100";
        if (d.Confidence is < 0 or > 1) return "confidence must be 0-1";
        if (!ForeclosureStages.Contains(d.ForeclosureStage)) return $"foreclosureStage '{d.ForeclosureStage}' is not recognized";
        if (!CompMethods.Contains(d.CompMethod)) return $"compMethod '{d.CompMethod}' is not recognized";
        if (!RepairTiers.Contains(d.RepairTier)) return $"repairTier '{d.RepairTier}' is not recognized";
        if (!Exits.Contains(d.Exit)) return $"exit '{d.Exit}' is not recognized";
        if (d.Arv < 0 || d.Repairs < 0 || d.Encumbrances < 0 || d.HoldingCosts < 0 || d.InsuranceCarry < 0 ||
            d.ContractPrice < 0 || d.DelinquentAmount < 0 || d.CompCount < 0 || d.CodeCases < 0 || d.CertificateAgeYears < 0)
            return "amounts and counts can't be negative";
        if (d.Signals.Count == 0) return "at least one signal is required";
        foreach (var sig in d.Signals)
        {
            if (!SignalTypes.Contains(sig.Type)) return $"signal type '{sig.Type}' is not recognized";
            if (string.IsNullOrWhiteSpace(sig.Source)) return $"signal '{sig.Type}' needs a source";
            if (!DateOnly.TryParseExact(sig.SourceDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return $"signal '{sig.Type}' sourceDate must be YYYY-MM-DD";
            if (sig.Weight is < 0 or > 100) return $"signal '{sig.Type}' weight must be 0-100";
        }
        return null;
    }
}
