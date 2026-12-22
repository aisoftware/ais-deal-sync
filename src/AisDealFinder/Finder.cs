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
    /// <summary>Outside the neighborhood, a comp's assessed value per sq ft must be within 25% of the subject's.</summary>
    public const decimal AssessedBand = 0.25m;
    /// <summary>An estimate this many times the asking price is more likely a bad estimate than a bargain.</summary>
    public const decimal SuspectValueToList = 2m;

    public const int WeightLongDom = 12, WeightPriceCuts = 8, WeightRemarks = 15, WeightAbsentee = 10, WeightNoHomestead = 5;
    public const int MultiSignalBonus = 10;

    /// <summary>Off-market homes have no asking price to check a value against, so the county's own value stands in.</summary>
    public const decimal SuspectValueToCounty = 1.75m;
    /// <summary>From this many homes on the list, one owner is one conversation.</summary>
    public const int SameOwnerHomes = 3;

    // County records. One late year is common; two or more, or a sale on the calendar, is pressure.
    public const int MinDelinquentYears = 2;
    public const int WeightTaxDeedSale = 30, WeightTaxDeedApplied = 25, WeightPerDelinquentYear = 8, MaxWeightDelinquentYears = 24;
    public const int WeightLisPendens = 20, WeightForeclosureSale = 30;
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

    // Homes found through county records rather than a listing.
    public int RecordHomes { get; set; }
    public int RecordUnmatched { get; set; }
    public int RecordAlreadyListed { get; set; }
    public int RecordNoCoordinates { get; set; }
    public int RecordNoValuation { get; set; }
    /// <summary>Repairs and debts leave no offer worth making.</summary>
    public int RecordNoRoom { get; set; }
    public int OffMarket { get; set; }
}

/// <summary>
/// Deal-finder: one county's active listings with market friction (long days on market, price cuts, as-is wording) and
/// homes the county records show under pressure (back taxes, tax deed sales, foreclosure), listed or not. Both are
/// enriched with owner signals from the DOR roll and valued from nearby qualified DOR sales.
/// Output is a shortlist.v1 file that AisDealSync publishes to DealDesk.
/// </summary>
public static partial class Finder
{
    public const string ListedFlag = "Listed with another brokerage: offers go agent-to-agent, no direct seller contact";
    public const string EncumbranceFlag = "Liens and taxes not yet loaded: title search required before any offer";

    public const string OffMarketFlag = "Not listed for sale: confirm that first, then write to the owner by mail; check the do-not-call list before any call or text";
    public const string ConditionFlag = "Condition unknown: priced for moderate repairs until someone sees it";
    public const string HomesteadTaxDeedFlag = "Homestead facing a tax deed sale: counsel review before any offer";
    public const string PayoffFlag = "Mortgage payoff unknown: the offer math doesn't subtract it";
    public const string NameMatchFlag = "Court filing matched by owner name only: confirm the property on the filing itself";

    public static (Shortlist Shortlist, FinderReport Report) Build(
        IReadOnlyList<NalParcel> roll, IReadOnlyList<BridgeListing> listings, FinderOptions o,
        RecordMatches? records = null, IReadOnlyDictionary<string, GeoPoint>? coordinates = null)
    {
        records ??= RecordMatches.None;
        var report = new FinderReport { ActiveListings = listings.Count, RecordHomes = records.LeadParcels.Count, RecordUnmatched = records.Unmatched };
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

        // Any active listing makes a home listed, including lots and rentals the screen itself skips.
        var listed = listings
            .Where(l => string.IsNullOrWhiteSpace(l.CountyOrParish) || new County(o.CountyName, o.CountyCode).Matches(l.CountyOrParish))
            .Select(l => Match(l, byParcel, byAddress)).OfType<NalParcel>().Select(p => NormalizeParcel(p.ParcelId)).ToHashSet(StringComparer.Ordinal);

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

            var record = records.ByParcel.GetValueOrDefault(NormalizeParcel(parcel.ParcelId));
            if (signals.Count == 0 && record is not { IsLead: true }) { report.NoFriction++; continue; }
            if (record is not null) signals.InsertRange(0, record.Signals);
            var frictionCount = signals.Count;
            signals.AddRange(OwnerSignals(parcel, rollDate));

            var listedSqft = l.LivingArea is > 0 ? (int)l.LivingArea.Value : (int?)null;
            // Some roll areas include space that isn't heated. When the MLS figure is much smaller, use it: it values the home lower.
            var sqft = parcel.LivingSqft is { } rollSqft && !(listedSqft is > 300 && rollSqft > listedSqft * 1.25m) ? rollSqft : listedSqft;
            var yearBuilt = parcel.YearBuilt ?? l.YearBuilt;
            var valuation = comps.Value(parcel, sqft, yearBuilt);
            if (valuation is null || sqft is null) { report.NoValuation++; continue; }

            var tier = condition ?? (yearBuilt is < 1970 ? "moderate" : "cosmetic");
            var offer = Offer(valuation.Value.PricePerSqft, sqft.Value, tier, (record?.TaxesOwed ?? 0) + (record?.Judgment ?? 0));
            var (arv, mao) = (offer.Arv, offer.Mao);
            var listPrice = l.ListPrice ?? 0;

            string exit;
            if (mao <= 0 || listPrice <= 0 || listPrice > mao * FinderConstants.MaxListToMao) exit = "pass";
            else if (record is { PayoffUnknown: true }) exit = "hold";
            else if (tier != "cosmetic" && offer.Fee >= FinderConstants.MinWholesaleFee) exit = "wholesale";
            else exit = "flip";

            deals.Add(Deal(o, parcel, record, offer, valuation.Value, tier, exit, lat, lng, sqft.Value, yearBuilt, signals, frictionCount,
            [
                ListedFlag,
                records.CoverageFlag,
                .. record?.Flags ?? [],
                .. (listPrice > 0 && arv >= listPrice * FinderConstants.SuspectValueToList
                    ? new[] { $"Value is {arv / listPrice:0.0} times the asking price: check the sales yourself before relying on it" } : []),
            ], FirstPart(l.UnparsedAddress), l.City ?? "", l.Zip5));
        }

        foreach (var (key, record) in records.ByParcel)
        {
            if (!record.IsLead || !byParcel.TryGetValue(key, out var parcel)) continue;
            // A listed home was judged above, against its asking price. It must not come back as off-market.
            if (listed.Contains(key)) { report.RecordAlreadyListed++; continue; }
            if (coordinates is null || !coordinates.TryGetValue(key, out var at) || parcel.SitusZip.Length != 5 || parcel.SitusAddress.Length == 0 ||
                at.Lat is < Validator.MinLat or > Validator.MaxLat || at.Lng is < Validator.MinLng or > Validator.MaxLng)
            { report.RecordNoCoordinates++; continue; }
            var valuation = comps.Value(parcel, parcel.LivingSqft, parcel.YearBuilt);
            if (valuation is null) { report.RecordNoValuation++; continue; }

            const string tier = "moderate";
            var offer = Offer(valuation.Value.PricePerSqft, parcel.LivingSqft!.Value, tier, record.TaxesOwed + record.Judgment);
            if (offer.Contract <= 0) { report.RecordNoRoom++; continue; }
            var rollDate = parcel.AssessmentYear > 0 ? $"{parcel.AssessmentYear}-01-01" : o.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var suspect = parcel.JustValue is > 0 and var county && offer.Arv >= county * FinderConstants.SuspectValueToCounty;
            string[] suspectFlag = suspect ? [$"Value is {offer.Arv / parcel.JustValue:0.0} times the county's value: check the sales yourself before relying on it"] : [];
            report.OffMarket++;
            deals.Add(Deal(o, parcel, record, offer, valuation.Value, tier, record.PayoffUnknown || suspect ? "hold" : "wholesale", at.Lat, at.Lng, parcel.LivingSqft.Value,
                parcel.YearBuilt, [.. record.Signals, .. OwnerSignals(parcel, rollDate)], record.Signals.Count,
                [OffMarketFlag, records.CoverageFlag, .. record.Flags, .. suspectFlag, ConditionFlag], "", o.CountyName + " County", ""));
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
        foreach (var owner in shortlist.Where(d => d.OwnerName != "Unknown owner").GroupBy(d => d.OwnerName).Where(g => g.Count() >= FinderConstants.SameOwnerHomes))
            foreach (var d in owner) d.ComplianceFlags.Add($"This owner owns {owner.Count()} homes on this list: make it one conversation");
        report.Shortlisted = shortlist.Count;

        return (new Shortlist
        {
            Schema = Shortlist.SchemaId,
            RunKey = RunKeyFor([o.CountyName], o.AsOf),
            GeneratedAt = DateTimeOffset.UtcNow,
            Source = "AisDealFinder v1 (active listings + county records + DOR roll)",
            Scope = new RunScope { Counties = [o.CountyName] },
            Complete = true,
            Deals = shortlist,
        }, report);
    }

    private readonly record struct OfferMath(decimal Arv, decimal Repairs, decimal Holding, decimal Debts, decimal Mao, decimal Contract)
    {
        public decimal Fee => Mao - Contract;
    }

    private static OfferMath Offer(decimal perSqft, int sqft, string tier, decimal debts)
    {
        var arv = Math.Round(perSqft * sqft / 1000m) * 1000m;
        var repairs = Math.Round(sqft * FinderConstants.RepairPerSqft[tier]);
        var holding = Math.Round(arv * FinderConstants.HoldingAndClosingPct);
        var mao = Math.Round(arv * FinderConstants.ArvMultiplier - repairs - holding - debts);
        return new OfferMath(arv, repairs, holding, debts, mao, Math.Max(0, mao - FinderConstants.TargetWholesaleFee));
    }

    private static IEnumerable<SignalInput> OwnerSignals(NalParcel p, string rollDate)
    {
        if (IsAbsentee(p))
            yield return Signal("absentee", "FL DOR NAL mailing vs. situs", rollDate,
                p.OwnerState is { Length: > 0 } st && !st.Equals("FL", StringComparison.OrdinalIgnoreCase)
                    ? $"Owner mailing address in {st}" : "Owner mailing address differs from the property", FinderConstants.WeightAbsentee);
        if (!p.Homestead)
            yield return Signal("no_homestead", "FL DOR NAL exemptions", rollDate, "No homestead exemption", FinderConstants.WeightNoHomestead);
    }

    private static DealInput Deal(FinderOptions o, NalParcel parcel, ParcelRecord? record, OfferMath offer, (decimal PricePerSqft, int Count, CompArea Area) value,
        string tier, string exit, double lat, double lng, int sqft, int? yearBuilt, List<SignalInput> signals, int pressureSignals, string[] flags,
        string fallbackAddress, string fallbackCity, string fallbackZip)
    {
        var confidence = Math.Min(0.9m, 0.5m + 0.06m * Math.Min(value.Count, 6) - value.Area switch { CompArea.Neighborhood => 0m, CompArea.Zip => 0.05m, _ => 0.1m });
        return new DealInput
        {
            CountyCode = o.CountyCode,
            ParcelId = parcel.ParcelId,
            County = o.CountyName,
            Wave = 1,
            Address = Titleish(parcel.SitusAddress.Length > 0 ? parcel.SitusAddress : fallbackAddress),
            City = Titleish(parcel.SitusCity.Length > 0 ? parcel.SitusCity : fallbackCity),
            Zip = parcel.SitusZip.Length == 5 ? parcel.SitusZip : fallbackZip,
            OwnerName = parcel.OwnerName.Length > 0 ? parcel.OwnerName : "Unknown owner",
            MailingState = parcel.OwnerState.Length > 0 ? parcel.OwnerState : null,
            Homestead = parcel.Homestead,
            YearBuilt = yearBuilt,
            LivingSqft = sqft,
            JustValue = parcel.JustValue,
            FloodZone = null,
            Lat = lat,
            Lng = lng,
            StackScore = Math.Min(100m, signals.Sum(s => s.Weight) + (pressureSignals >= 2 ? FinderConstants.MultiSignalBonus : 0)),
            Confidence = Math.Round(confidence, 2),
            ForeclosureStage = record?.Stage ?? "none",
            DelinquentAmount = record?.TaxesOwed ?? 0,
            CertificateAgeYears = record?.CertificateAgeYears ?? 0,
            Arv = offer.Arv,
            CompCount = value.Count,
            CompMethod = "SDF",
            RepairTier = tier,
            Repairs = offer.Repairs,
            Encumbrances = offer.Debts,
            HoldingCosts = offer.Holding,
            InsuranceCarry = 0,
            Mao = offer.Mao,
            ContractPrice = offer.Contract,
            WholesaleFee = offer.Fee,
            Exit = exit,
            ComplianceFlags =
            [
                .. flags,
                .. value.Area switch
                {
                    CompArea.Neighborhood => Array.Empty<string>(),
                    CompArea.Zip => ["Too few sales in this building or subdivision: value comes from similar homes in the ZIP"],
                    _ => ["Few nearby sales: comps widened to countywide similar homes"],
                },
            ],
            Signals = signals,
        };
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
        ("gutted", Rx(@"\bgutted\b")), ("rehab", Rx(@"\b(needs?|total|full|complete)\s+(a\s+)?(total\s+|full\s+|complete\s+)?rehab\b")),
        ("calling all investors", Rx(@"\bcalling\s+all\s+investors?\b")), ("investor alert", Rx(@"\binvestor\s+alert\b")),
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

/// <summary>Where a home's comparable sales came from, closest first.</summary>
public enum CompArea { Neighborhood, Zip, County }

/// <summary>
/// Comparable sales from the DOR roll: qualified, improved, recent, same property type and similar size.
/// Tried in order: the same subdivision or condo building; then the ZIP; then the county with a similar age. Outside the
/// neighborhood, only homes the county assesses at a similar value per square foot count, so a bayside condo isn't
/// priced from Gulf-front ones.
/// </summary>
internal sealed class CompIndex
{
    private sealed record Comp(NalParcel Parcel, NalSale Sale, decimal PerSqft);

    private readonly List<Comp> _all;
    private readonly ILookup<string, Comp> _byNeighborhood;
    private readonly ILookup<string, Comp> _byZip;

    public CompIndex(IReadOnlyList<NalParcel> residential, DateOnly asOf)
    {
        _all = residential
            .Where(p => p.LivingSqft is > 300)
            .SelectMany(p => p.Sales
                .Where(s => s.IsQualifiedImproved && s.Date > asOf.AddMonths(-FinderConstants.CompMonths) && s.Date <= asOf)
                .Select(s => new Comp(p, s, s.Price / p.LivingSqft!.Value)))
            .Where(c => c.PerSqft is > 20 and < 2000)
            .ToList();
        _byNeighborhood = _all.ToLookup(c => Neighborhood(c.Parcel.ParcelId));
        _byZip = _all.ToLookup(c => c.Parcel.SitusZip);
    }

    /// <summary>
    /// Section, township, range and subdivision: the first ten characters of an Escambia or Santa Rosa parcel number.
    /// Units in one condo building share them.
    /// </summary>
    internal static string Neighborhood(string parcelId)
    {
        var id = Finder.NormalizeParcel(parcelId);
        return id.Length > 10 ? id[..10] : id;
    }

    public (decimal PricePerSqft, int Count, CompArea Area)? Value(NalParcel subject, int? sqft, int? yearBuilt)
    {
        if (sqft is not > 300) return null;
        var near = Similar(_byNeighborhood[Neighborhood(subject.ParcelId)], subject, sqft.Value).ToList();
        if (near.Count >= 3) return (Median(near), near.Count, CompArea.Neighborhood);

        var zip = Similar(_byZip[subject.SitusZip], subject, sqft.Value).Where(c => SameLevel(c.Parcel, subject)).ToList();
        if (zip.Count >= 3) return (Median(zip), zip.Count, CompArea.Zip);

        var wide = Similar(_all, subject, sqft.Value).Where(c => SameLevel(c.Parcel, subject) &&
            (yearBuilt is null || c.Parcel.YearBuilt is null || Math.Abs(c.Parcel.YearBuilt.Value - yearBuilt.Value) <= 15)).ToList();
        // Under three comps the publisher would only hold the deal, so leave it out and count it as unvalued.
        return wide.Count >= 3 ? (Median(wide), wide.Count, CompArea.County) : null;
    }

    /// <summary>The first method, kept only so the backtest can show whether the current one is better.</summary>
    internal decimal? WholeZipValue(NalParcel subject, int sqft)
    {
        var zip = Similar(_byZip[subject.SitusZip], subject, sqft).ToList();
        return zip.Count >= 3 ? Median(zip) : null;
    }

    private static IEnumerable<Comp> Similar(IEnumerable<Comp> comps, NalParcel subject, int sqft)
    {
        var lo = sqft * (1 - FinderConstants.CompSizeBand);
        var hi = sqft * (1 + FinderConstants.CompSizeBand);
        return comps.Where(c => c.Parcel.ParcelId != subject.ParcelId && c.Parcel.DorUseCode == subject.DorUseCode &&
                                c.Parcel.LivingSqft >= lo && c.Parcel.LivingSqft <= hi);
    }

    private static bool SameLevel(NalParcel a, NalParcel b)
    {
        if (a.JustValue is not > 0 || b.JustValue is not > 0 || a.LivingSqft is not > 0 || b.LivingSqft is not > 0) return false;
        var ratio = a.JustValue.Value / a.LivingSqft.Value / (b.JustValue.Value / b.LivingSqft.Value);
        return ratio >= 1 - FinderConstants.AssessedBand && ratio <= 1 + FinderConstants.AssessedBand;
    }

    private static decimal Median(List<Comp> c) => Finder.Median(c.Select(x => x.PerSqft));
}

/// <summary>
/// Checks the valuation against homes that really sold: hide each sale, estimate it from the others, compare.
/// Uses sales from the roll year on, because the county set its values before them.
/// </summary>
public static class Backtest
{
    public sealed record Line(string Method, int Homes, decimal MedianError, decimal Within20, decimal Over50High);

    public static List<Line> Run(IReadOnlyList<NalParcel> roll, DateOnly asOf)
    {
        var homes = roll.Where(p => p.IsResidential).ToList();
        var comps = new CompIndex(homes, asOf);
        var results = new Dictionary<string, List<decimal>>();
        void Add(string method, decimal estimate, decimal actual)
        {
            if (!results.TryGetValue(method, out var l)) results[method] = l = [];
            l.Add(estimate / actual - 1);
        }
        foreach (var p in homes)
        {
            if (p.LivingSqft is not > 300) continue;
            var sale = p.Sales.Where(s => s.IsQualifiedImproved && s.Date.Year >= p.AssessmentYear && s.Date <= asOf &&
                                          s.Price / p.LivingSqft.Value is > 20 and < 2000).MaxBy(s => s.Date);
            if (sale is null) continue;
            // Both methods are scored on the same homes, so the comparison is fair.
            if (comps.Value(p, p.LivingSqft, p.YearBuilt) is not { } now || comps.WholeZipValue(p, p.LivingSqft.Value) is not { } old) continue;
            Add("Before (whole ZIP)", old * p.LivingSqft.Value, sale.Price);
            Add("Now (all)", now.PricePerSqft * p.LivingSqft.Value, sale.Price);
            Add($"  Now, comps from {now.Area}", now.PricePerSqft * p.LivingSqft.Value, sale.Price);
        }
        return results.OrderBy(r => r.Key.StartsWith("Before", StringComparison.Ordinal) ? 0 : r.Key.StartsWith("Now", StringComparison.Ordinal) ? 1 : 2)
            .ThenBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => new Line(r.Key, r.Value.Count, Finder.Median(r.Value.Select(Math.Abs)),
                (decimal)r.Value.Count(e => Math.Abs(e) <= 0.20m) / r.Value.Count,
                (decimal)r.Value.Count(e => e > 0.50m) / r.Value.Count))
            .ToList();
    }
}
