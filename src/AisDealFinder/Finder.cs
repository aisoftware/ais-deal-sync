using System.Globalization;
using System.Text.RegularExpressions;
using AisDealSync;

namespace AisDealFinder;

/// <summary>
/// v0 constants. Every one is a PLACEHOLDER until the AIS-PRMPT-002 Phase 3 backtest calibrates it.
/// Kept in step with DealDesk's src/lib/deal-math.ts.
/// </summary>
public static class FinderConstants
{
    public const decimal ArvMultiplier = 0.70m;
    public static readonly IReadOnlyDictionary<string, decimal> RepairPerSqft =
        new Dictionary<string, decimal> { ["cosmetic"] = 20, ["moderate"] = 40, ["heavy"] = 65 };
    public const decimal HoldingAndClosingPct = 0.08m;
    public const decimal TargetWholesaleFee = 10000m;
    public const decimal MinWholesaleFee = 8000m;
    /// <summary>A list price up to 35% above MAO is still worth an offer; beyond that, pass.</summary>
    public const decimal MaxListToMao = 1.35m;
    public const int MinDaysOnMarket = 90;
    public const decimal PriceCutShare = 0.05m;
    public const int CompMonths = 24;
    public const decimal CompSizeBand = 0.25m;

    public const int WeightLongDom = 12, WeightPriceCuts = 8, WeightRemarks = 15, WeightAbsentee = 10, WeightNoHomestead = 5;
    public const int MultiSignalBonus = 10;
}

/// <summary>A county the finder can screen, with its Florida Department of Revenue county number.</summary>
public sealed record County(string Name, int Code)
{
    public static readonly IReadOnlyList<County> Known = [new("Escambia", 27), new("Santa Rosa", 67)];

    /// <summary>Reads a comma-separated list such as "Escambia,Santa Rosa".</summary>
    public static List<County> Parse(string list)
    {
        var names = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) throw new FormatException("--counties needs at least one county.");
        return names.Select(n => Known.FirstOrDefault(c => SameName(c.Name, n))
                ?? throw new FormatException($"Unknown county '{n}'. Supported: {string.Join(", ", Known.Select(c => c.Name))}."))
            .Distinct().ToList();
    }

    /// <summary>
    /// True for "Santa Rosa", "SantaRosa", "Santa Rosa County" and "Santa Rosa - Fl". The MLS writes Escambia as
    /// "Escambia - Fl" because Alabama has an Escambia County too, so "Escambia - Al" must not match.
    /// </summary>
    public bool Matches(string mlsCounty) => SameName(Name, mlsCounty);

    private static bool SameName(string a, string b) => Key(a) == Key(b);
    private static string Key(string s)
    {
        s = Regex.Replace(s, @"[\s\-,(]+(FL|Florida)\)?\s*$", "", RegexOptions.IgnoreCase);
        var k = new string(s.Where(char.IsLetter).ToArray()).ToUpperInvariant();
        return k.EndsWith("COUNTY", StringComparison.Ordinal) ? k[..^6] : k;
    }
}

public sealed record FinderOptions(DateOnly AsOf, int MaxDeals = 250, string CountyName = "Escambia", int CountyCode = 27);

public sealed record FinderReport
{
    public int ActiveListings { get; set; }
    public int Residential { get; set; }
    public int OtherCounty { get; set; }
    public int Matched { get; set; }
    public int NoParcelMatch { get; set; }
    /// <summary>Unmatched homes built in or after the roll year: the roll still shows them as land.</summary>
    public int NewBuild { get; set; }
    public int NoCoordinates { get; set; }
    public int NoFriction { get; set; }
    public int NoValuation { get; set; }
    public int DuplicateParcel { get; set; }
    public int Shortlisted { get; set; }
}

/// <summary>
/// Deal-finder v0: one county's active listings with market friction (long days on market, price cuts, as-is wording),
/// enriched with owner signals from the DOR roll and valued from nearby qualified DOR sales.
/// Output is a shortlist.v1 file that AisDealSync publishes to DealDesk.
/// </summary>
public static partial class Finder
{
    public const string ListedFlag = "Listed with another brokerage: offers go agent-to-agent, no direct seller contact";
    public const string EncumbranceFlag = "Liens and taxes not yet loaded: title search required before any offer";

    public static (Shortlist Shortlist, FinderReport Report) Build(
        IReadOnlyList<NalParcel> roll, IReadOnlyList<BridgeListing> listings, FinderOptions o)
    {
        var report = new FinderReport { ActiveListings = listings.Count };
        var residential = roll.Where(p => p.IsResidential && p.CountyCode == o.CountyCode).ToList();
        var byParcel = new Dictionary<string, NalParcel>(StringComparer.Ordinal);
        var byAddress = new Dictionary<string, NalParcel>(StringComparer.Ordinal);
        foreach (var p in residential)
        {
            byParcel.TryAdd(NormalizeParcel(p.ParcelId), p);
            if (p.SitusAddress.Length > 0 && p.SitusZip.Length == 5) byAddress.TryAdd($"{NormalizeAddress(p.SitusAddress)}|{p.SitusZip}", p);
        }
        var rollYear = residential.Count > 0 ? residential.Max(p => p.AssessmentYear) : int.MaxValue;
        var comps = new CompIndex(residential, o.AsOf);

        var active = listings
            .Where(l => string.IsNullOrEmpty(l.StandardStatus) || l.StandardStatus.Equals("Active", StringComparison.OrdinalIgnoreCase))
            .Where(IsHomeForSale)
            .ToList();
        report.Residential = active.Count;

        // Days-on-market baseline per ZIP across all active residential listings.
        var medianDom = active
            .Select(l => (l.Zip5, Dom: l.EffectiveDaysOnMarket(o.AsOf)))
            .Where(x => x.Dom is not null && x.Zip5.Length == 5)
            .GroupBy(x => x.Zip5)
            .Where(g => g.Count() >= 5)   // too few listings to say what is normal for the ZIP
            .ToDictionary(g => g.Key, g => Median(g.Select(x => (decimal)x.Dom!.Value)));

        var deals = new List<DealInput>();
        foreach (var l in active)
        {
            // The PAR MLS covers neighbouring counties too; each county is screened on its own pass.
            if (!string.IsNullOrWhiteSpace(l.CountyOrParish) &&
                !new County(o.CountyName, o.CountyCode).Matches(l.CountyOrParish))
            { report.OtherCounty++; continue; }
            var parcel = Match(l, byParcel, byAddress);
            if (parcel is null)
            {
                if (l.YearBuilt >= rollYear) report.NewBuild++; else report.NoParcelMatch++;
                continue;
            }
            report.Matched++;
            if (l.Latitude is not { } lat || l.Longitude is not { } lng ||
                lat is < Validator.MinLat or > Validator.MaxLat || lng is < Validator.MinLng or > Validator.MaxLng)
            { report.NoCoordinates++; continue; }

            var asOfText = o.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var mlsSource = $"Bridge / PAR MLS #{l.ListingId ?? l.ListingKey}, list {Money(l.ListPrice ?? 0)}";
            var rollDate = parcel.AssessmentYear > 0 ? $"{parcel.AssessmentYear}-01-01" : asOfText;
            var signals = new List<SignalInput>();

            var dom = l.EffectiveDaysOnMarket(o.AsOf);
            var zipMedian = medianDom.TryGetValue(l.Zip5, out var m) ? m : 0m;
            if (dom is { } d && d >= Math.Max(FinderConstants.MinDaysOnMarket, 2 * zipMedian))
                signals.Add(Signal("long_dom", mlsSource, asOfText,
                    $"{d} days on market (ZIP {l.Zip5} median {zipMedian:0})", FinderConstants.WeightLongDom));

            if (l.OriginalListPrice is > 0 && l.ListPrice is > 0 &&
                (l.OriginalListPrice.Value - l.ListPrice.Value) / l.OriginalListPrice.Value >= FinderConstants.PriceCutShare)
            {
                var cut = (l.OriginalListPrice.Value - l.ListPrice.Value) / l.OriginalListPrice.Value;
                signals.Add(Signal("price_cuts", mlsSource, asOfText,
                    $"Down {cut:P0} from {Money(l.OriginalListPrice.Value)} to {Money(l.ListPrice.Value)}", FinderConstants.WeightPriceCuts));
            }

            var (condition, phrases) = ClassifyRemarks(l.PublicRemarks);
            if (condition == "heavy")
                signals.Add(Signal("distressed_remarks", mlsSource, asOfText,
                    $"Listing says: {string.Join(", ", phrases)}", FinderConstants.WeightRemarks));

            if (signals.Count == 0) { report.NoFriction++; continue; }
            var frictionCount = signals.Count;

            if (IsAbsentee(parcel))
                signals.Add(Signal("absentee", "FL DOR NAL mailing vs. situs", rollDate,
                    parcel.OwnerState is { Length: > 0 } st && !st.Equals("FL", StringComparison.OrdinalIgnoreCase)
                        ? $"Owner mailing address in {st}" : "Owner mailing address differs from the property", FinderConstants.WeightAbsentee));
            if (!parcel.Homestead)
                signals.Add(Signal("no_homestead", "FL DOR NAL exemptions", rollDate, "No homestead exemption", FinderConstants.WeightNoHomestead));

            var sqft = parcel.LivingSqft ?? (l.LivingArea is > 0 ? (int)l.LivingArea.Value : null);
            var yearBuilt = parcel.YearBuilt ?? l.YearBuilt;
            var valuation = comps.Value(parcel, sqft, yearBuilt);
            if (valuation is null || sqft is null) { report.NoValuation++; continue; }

            var tier = condition ?? (yearBuilt is < 1970 ? "moderate" : "cosmetic");
            var arv = Math.Round(valuation.Value.PricePerSqft * sqft.Value / 1000m) * 1000m;
            var repairs = Math.Round(sqft.Value * FinderConstants.RepairPerSqft[tier]);
            var holding = Math.Round(arv * FinderConstants.HoldingAndClosingPct);
            var mao = Math.Round(arv * FinderConstants.ArvMultiplier - repairs - holding);
            var contract = Math.Max(0, mao - FinderConstants.TargetWholesaleFee);
            var fee = mao - contract;
            var listPrice = l.ListPrice ?? 0;

            string exit;
            if (mao <= 0 || listPrice <= 0 || listPrice > mao * FinderConstants.MaxListToMao) exit = "pass";
            else if (tier != "cosmetic" && fee >= FinderConstants.MinWholesaleFee) exit = "wholesale";
            else exit = "flip";

            var stack = Math.Min(100m, signals.Sum(s => s.Weight) + (frictionCount >= 2 ? FinderConstants.MultiSignalBonus : 0));
            var confidence = Math.Min(0.9m, 0.5m + 0.06m * Math.Min(valuation.Value.Count, 6) - (valuation.Value.Widened ? 0.1m : 0));

            deals.Add(new DealInput
            {
                CountyCode = o.CountyCode,
                ParcelId = parcel.ParcelId,
                County = o.CountyName,
                Wave = 1,
                Address = Titleish(parcel.SitusAddress.Length > 0 ? parcel.SitusAddress : FirstPart(l.UnparsedAddress)),
                City = Titleish(parcel.SitusCity.Length > 0 ? parcel.SitusCity : l.City ?? ""),
                Zip = parcel.SitusZip.Length == 5 ? parcel.SitusZip : l.Zip5,
                OwnerName = parcel.OwnerName.Length > 0 ? parcel.OwnerName : "Unknown owner",
                MailingState = parcel.OwnerState.Length > 0 ? parcel.OwnerState : null,
                Homestead = parcel.Homestead,
                YearBuilt = yearBuilt,
                LivingSqft = sqft,
                JustValue = parcel.JustValue,
                FloodZone = null,
                Lat = lat,
                Lng = lng,
                StackScore = stack,
                Confidence = Math.Round(confidence, 2),
                ForeclosureStage = "none",
                Arv = arv,
                CompCount = valuation.Value.Count,
                CompMethod = "SDF",
                RepairTier = tier,
                Repairs = repairs,
                Encumbrances = 0,
                HoldingCosts = holding,
                InsuranceCarry = 0,
                Mao = mao,
                ContractPrice = contract,
                WholesaleFee = fee,
                Exit = exit,
                ComplianceFlags =
                [
                    ListedFlag,
                    EncumbranceFlag,
                    .. (valuation.Value.Widened ? new[] { "Few nearby sales: comps widened to countywide similar homes" } : []),
                ],
                Signals = signals,
            });
        }

        // One parcel can carry more than one active listing (relisted, or listed twice); keep the strongest.
        var unique = deals
            .GroupBy(d => d.ParcelKey)
            .Select(g => g.OrderByDescending(d => d.StackScore).ThenBy(d => d.ContractPrice).First())
            .ToList();
        report.DuplicateParcel = deals.Count - unique.Count;

        var shortlist = unique
            .Where(d => d.Exit != "pass")
            .OrderByDescending(d => d.StackScore).ThenByDescending(d => d.Mao)
            .Take(o.MaxDeals)
            .ToList();
        report.Shortlisted = shortlist.Count;

        return (new Shortlist
        {
            Schema = Shortlist.SchemaId,
            RunKey = RunKeyFor([o.CountyName], o.AsOf),
            GeneratedAt = DateTimeOffset.UtcNow,
            Source = "AisDealFinder v0 (active listings + DOR roll)",
            Scope = new RunScope { Counties = [o.CountyName] },
            Complete = true,
            Deals = shortlist,
        }, report);
    }

    /// <summary>
    /// Homes for sale only. The feed also carries "Residential Lease": a monthly rent read as a price would look like
    /// a bargain on every one of them. A listing with no type is left out, because it could be either.
    /// </summary>
    internal static bool IsHomeForSale(BridgeListing l) =>
        l.PropertyType is { } t && t.Contains("Residential", StringComparison.OrdinalIgnoreCase) &&
        !t.Contains("Lease", StringComparison.OrdinalIgnoreCase) && !t.Contains("Rent", StringComparison.OrdinalIgnoreCase);

    private static string RunKeyFor(IEnumerable<string> counties, DateOnly asOf) =>
        $"{string.Join('-', counties.Select(c => c.ToLowerInvariant().Replace(' ', '-')))}-listings-{asOf:yyyy-MM-dd}";

    /// <summary>
    /// Joins the county passes into one shortlist, because the weekly script publishes one file. Only counties that were
    /// actually screened may be passed in: the publisher flags missing deals in every county the scope names.
    /// </summary>
    public static Shortlist Combine(IReadOnlyList<Shortlist> parts, DateOnly asOf)
    {
        if (parts.Count == 0) throw new InvalidDataException("No county was screened.");
        var counties = parts.SelectMany(p => p.Scope.Counties).ToList();
        return parts[0] with
        {
            RunKey = RunKeyFor(counties, asOf),
            Scope = new RunScope { Counties = counties },
            Deals = parts.SelectMany(p => p.Deals).OrderByDescending(d => d.StackScore).ThenByDescending(d => d.Mao).ToList(),
        };
    }

    // ------------------------------------------------------------------ matching

    private static NalParcel? Match(BridgeListing l, Dictionary<string, NalParcel> byParcel, Dictionary<string, NalParcel> byAddress)
    {
        if (!string.IsNullOrWhiteSpace(l.ParcelNumber) && byParcel.TryGetValue(NormalizeParcel(l.ParcelNumber), out var p)) return p;
        var addr = FirstPart(l.UnparsedAddress);
        return addr.Length > 0 && l.Zip5.Length == 5 && byAddress.TryGetValue($"{NormalizeAddress(addr)}|{l.Zip5}", out var a) ? a : null;
    }

    internal static string NormalizeParcel(string id) => NonAlnum().Replace(id.ToUpperInvariant(), "");

    private static readonly Dictionary<string, string> Suffixes = new(StringComparer.Ordinal)
    {
        ["STREET"] = "ST", ["AVENUE"] = "AVE", ["DRIVE"] = "DR", ["ROAD"] = "RD", ["LANE"] = "LN", ["COURT"] = "CT",
        ["CIRCLE"] = "CIR", ["BOULEVARD"] = "BLVD", ["PLACE"] = "PL", ["TERRACE"] = "TER", ["HIGHWAY"] = "HWY",
        ["PARKWAY"] = "PKWY", ["TRAIL"] = "TRL", ["NORTH"] = "N", ["SOUTH"] = "S", ["EAST"] = "E", ["WEST"] = "W",
        ["APARTMENT"] = "UNIT", ["APT"] = "UNIT", ["#"] = "UNIT",
    };

    internal static string NormalizeAddress(string address)
    {
        var words = NonAlnumSpace().Replace(address.ToUpperInvariant().Replace("#", " # "), " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => Suffixes.TryGetValue(w, out var s) ? s : w)
            .Where(w => w != "UNIT");
        return string.Join(' ', words);
    }

    private static string FirstPart(string? unparsed) => (unparsed ?? "").Split(',')[0].Trim();

    internal static bool IsAbsentee(NalParcel p)
    {
        if (p.OwnerState.Length > 0 && !p.OwnerState.Equals("FL", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.OwnerAddress.Length == 0 || p.SitusAddress.Length == 0) return false;
        return NormalizeAddress(p.OwnerAddress) != NormalizeAddress(p.SitusAddress);
    }

    // ------------------------------------------------------------------ remarks

    private static readonly (string Phrase, Regex Pattern)[] HeavyPhrases =
    [
        ("as-is", Rx(@"\bas[\s-]is\b")), ("investor special", Rx(@"\binvestor\s+special\b")), ("handyman", Rx(@"\bhandyman\b")),
        ("fixer", Rx(@"\bfixer(\s+upper)?\b")), ("needs work", Rx(@"\bneeds\s+(a\s+lot\s+of\s+|some\s+)?work\b")),
        ("TLC", Rx(@"\btlc\b")), ("cash only", Rx(@"\bcash\s+(only|buyers?\s+only)\b")), ("tear down", Rx(@"\btear[\s-]?down\b")),
        ("fire damage", Rx(@"\bfire\s+damage")), ("water damage", Rx(@"\bwater\s+damage")), ("foundation issues", Rx(@"\bfoundation\s+(issue|problem|repair)")),
        ("estate sale", Rx(@"\bestate\s+sale\b")), ("bring all offers", Rx(@"\bbring\s+(all\s+)?offers\b")),
    ];

    private static readonly Regex ModeratePattern =
        Rx(@"\b(needs?\s+updat\w*|cosmetic|sweat\s+equity|bring\s+your\s+(ideas|vision|paintbrush)|original\s+condition|dated)\b");

    /// <summary>Returns the repair tier suggested by the listing remarks (null when they say nothing) and the phrases found.</summary>
    internal static (string? Tier, List<string> Phrases) ClassifyRemarks(string? remarks)
    {
        if (string.IsNullOrWhiteSpace(remarks)) return (null, []);
        var heavy = HeavyPhrases.Where(h => h.Pattern.IsMatch(remarks)).Select(h => h.Phrase).ToList();
        if (heavy.Count > 0) return ("heavy", heavy);
        return ModeratePattern.IsMatch(remarks) ? ("moderate", []) : (null, []);
    }

    // ------------------------------------------------------------------ helpers

    private static SignalInput Signal(string type, string source, string date, string detail, int weight) =>
        new() { Type = type, Source = source, SourceDate = date, Detail = detail, Weight = weight };

    internal static decimal Median(IEnumerable<decimal> values)
    {
        var v = values.OrderBy(x => x).ToList();
        if (v.Count == 0) return 0;
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2m;
    }

    private static string Money(decimal v) => v.ToString("$#,0", CultureInfo.InvariantCulture);

    private static readonly HashSet<string> KeepUpper = ["N", "S", "E", "W", "NE", "NW", "SE", "SW"];

    internal static string Titleish(string s) =>
        string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w =>
            KeepUpper.Contains(w.ToUpperInvariant()) ? w.ToUpperInvariant()
            : char.IsLetter(w[0]) ? char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()
            : w));

    private static Regex Rx(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [GeneratedRegex("[^A-Z0-9]")] private static partial Regex NonAlnum();
    [GeneratedRegex("[^A-Z0-9# ]")] private static partial Regex NonAlnumSpace();
}

/// <summary>Comparable sales from the DOR roll: qualified, improved, recent, same property type.</summary>
internal sealed class CompIndex(IReadOnlyList<NalParcel> residential, DateOnly asOf)
{
    private readonly List<(NalParcel Parcel, NalSale Sale, decimal PerSqft)> _sales = residential
        .Where(p => p.LivingSqft is > 300)
        .SelectMany(p => p.Sales
            .Where(s => s.IsQualifiedImproved && s.Date > asOf.AddMonths(-FinderConstants.CompMonths) && s.Date <= asOf)
            .Select(s => (p, s, s.Price / p.LivingSqft!.Value)))
        .Where(x => x.Item3 is > 20 and < 2000)
        .ToList();

    public (decimal PricePerSqft, int Count, bool Widened)? Value(NalParcel subject, int? sqft, int? yearBuilt)
    {
        if (sqft is not > 300) return null;
        var lo = sqft.Value * (1 - FinderConstants.CompSizeBand);
        var hi = sqft.Value * (1 + FinderConstants.CompSizeBand);
        bool Similar((NalParcel Parcel, NalSale Sale, decimal PerSqft) c) =>
            c.Parcel.ParcelId != subject.ParcelId && c.Parcel.DorUseCode == subject.DorUseCode &&
            c.Parcel.LivingSqft >= lo && c.Parcel.LivingSqft <= hi;

        var local = _sales.Where(c => Similar(c) && c.Parcel.SitusZip == subject.SitusZip).ToList();
        if (local.Count >= 3) return (Finder.Median(local.Select(c => c.PerSqft)), local.Count, false);

        var wide = _sales.Where(c => Similar(c) &&
            (yearBuilt is null || c.Parcel.YearBuilt is null || Math.Abs(c.Parcel.YearBuilt.Value - yearBuilt.Value) <= 15)).ToList();
        // Under three comps the publisher would only hold the deal, so leave it out and count it as unvalued.
        return wide.Count >= 3 ? (Finder.Median(wide.Select(c => c.PerSqft)), wide.Count, true) : null;
    }
}
