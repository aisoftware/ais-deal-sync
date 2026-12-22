using System.Globalization;
using System.Text.RegularExpressions;
using AisDealSync;

namespace AisDealFinder;

public enum RecordKind { TaxDeedSale, TaxCertificate, UnpaidTax, LisPendens, ForeclosureSale }

/// <summary>One row from a county file. Which fields are filled depends on the kind.</summary>
public sealed record CountyRecord(RecordKind Kind, DateOnly FileDate)
{
    public string Parcel { get; init; } = "";
    public string Account { get; init; } = "";
    public string Address { get; init; } = "";
    public IReadOnlyList<string> Names { get; init; } = [];
    public DateOnly? Date { get; init; }
    public decimal? Amount { get; init; }
    /// <summary>The tax year owed; for a tax deed sale, the year its certificate was issued.</summary>
    public int? Year { get; init; }
    public bool DeedApplied { get; init; }
    public string Case { get; init; } = "";
}

/// <summary>What the county records say about one home, ready for the finder.</summary>
public sealed record ParcelRecord
{
    public List<SignalInput> Signals { get; } = [];
    public List<string> Flags { get; } = [];
    /// <summary>Serious enough to look at the home for this alone. One late year isn't.</summary>
    public bool IsLead { get; set; }
    public decimal TaxesOwed { get; set; }
    public decimal Judgment { get; set; }
    public int CertificateAgeYears { get; set; }
    public string Stage { get; set; } = "none";
    public bool PayoffUnknown { get; set; }
}

/// <summary>Records joined to the roll. Keys are normalized parcel numbers.</summary>
public sealed record RecordMatches(IReadOnlyDictionary<string, ParcelRecord> ByParcel, string CoverageFlag, int Unmatched)
{
    public static readonly RecordMatches None = new(new Dictionary<string, ParcelRecord>(), Finder.EncumbranceFlag, 0);
    public IReadOnlyList<string> LeadParcels => ByParcel.Where(p => p.Value.IsLead).Select(p => p.Key).ToList();
}

/// <summary>
/// The county files in the records folder. Names decide what a file is: {county}-{kind}-{yyyy-MM-dd}.csv, where kind is
/// tax-deed-sales, certificates, unpaid-taxes, lis-pendens or foreclosure-sales.
/// </summary>
public sealed partial class RecordBook
{
    private sealed record KindRule(RecordKind Kind, string Label, int WarnDays, int SkipDays, bool AddsUp);

    // A paid-off tax bill or a cancelled sale makes a stale lead, so old files are warned about, then ignored.
    private static readonly Dictionary<string, KindRule> Kinds = new(StringComparer.Ordinal)
    {
        ["tax-deed-sales"] = new(RecordKind.TaxDeedSale, "upcoming tax deed sales", 8, 14, false),
        ["certificates"] = new(RecordKind.TaxCertificate, "tax certificates", 45, 120, false),
        ["unpaid-taxes"] = new(RecordKind.UnpaidTax, "unpaid tax accounts", 45, 120, false),
        ["lis-pendens"] = new(RecordKind.LisPendens, "foreclosure filings", 45, int.MaxValue, true),
        ["foreclosure-sales"] = new(RecordKind.ForeclosureSale, "foreclosure sales", 14, 45, false),
    };
    public const int LisPendensMonths = 18;

    public List<CountyRecord> Records { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> Loaded { get; } = [];
    private readonly HashSet<RecordKind> _kinds = [];

    public static RecordBook Load(string folder, County county, DateOnly asOf)
    {
        var book = new RecordBook();
        if (!Directory.Exists(folder)) return book;
        var prefix = county.Name.ToLowerInvariant().Replace(' ', '-') + "-";
        var files = new List<(string Path, KindRule Rule, DateOnly Date)>();
        foreach (var path in Directory.GetFiles(folder, "*.csv").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var m = DatedName().Match(name[prefix.Length..]);
            if (!m.Success || !Kinds.TryGetValue(m.Groups[1].Value, out var rule) || !Fields.Date(m.Groups[2].Value, out var date))
            {
                book.Warnings.Add($"{Path.GetFileName(path)} ignored: name it {prefix}<kind>-yyyy-MM-dd.csv, where <kind> is {string.Join(", ", Kinds.Keys)}.");
                continue;
            }
            files.Add((path, rule, date));
        }
        foreach (var group in files.GroupBy(f => f.Rule))
        {
            // A tax list is the whole picture, so only the newest counts. Filings arrive in batches and add up.
            var newest = group.Max(f => f.Date);
            var age = asOf.DayNumber - newest.DayNumber;
            if (age > group.Key.SkipDays)
            {
                book.Warnings.Add($"{prefix}* {group.Key.Label}: the newest file is from {newest:yyyy-MM-dd}, too old to use. Skipped.");
                continue;
            }
            if (age > group.Key.WarnDays) book.Warnings.Add($"{prefix}* {group.Key.Label}: the newest file is from {newest:yyyy-MM-dd}. Ask the county for a fresh one.");
            foreach (var f in group.Where(f => group.Key.AddsUp || f.Date == newest).OrderBy(f => f.Date)) book.Read(f.Path, f.Rule, f.Date, asOf);
        }
        book.DropReleasedCases();
        return book;
    }

    // ------------------------------------------------------------------ reading a file

    private static readonly string[] ParcelCols = ["parcel id", "parcel number", "parcel no", "parcel #", "parcel", "reference", "folio"];
    private static readonly string[] AccountCols = ["account number", "account no", "account #", "account", "alt key"];
    private static readonly string[] YearCols = ["certificate year", "tax yr", "tax year", "roll year", "year"];
    private static readonly string[] AmountCols = ["opening bid", "opening bid amount", "final judgment amount", "judgment amount", "final judgment",
        "amount due", "total due", "balance due", "unpaid balance", "balance", "face amount", "amount"];
    private static readonly string[] StatusCols = ["cert status", "certificate status", "auction status", "status", "account status"];
    private static readonly string[] SaleDateCols = ["sale date", "sales date", "auction date"];
    private static readonly string[] FiledDateCols = ["record date", "recorded date", "rec date", "recording date", "filed date", "filing date", "file date", "date"];
    private static readonly string[] CaseCols = ["case number", "case no", "case #", "case", "file"];
    private static readonly string[] TypeCols = ["doc type", "document type", "instrument type", "type"];
    private static readonly string[] AddressCols = ["property address", "situs address", "address", "location"];
    private static readonly string[] NameCols = ["defendant", "defendants", "direct name", "reverse name", "indirect name", "grantor", "grantee", "party 1", "party 2",
        "from", "to", "name", "names"];
    private static readonly HashSet<string> ClosedCertificates = new(StringComparer.OrdinalIgnoreCase) { "Redeemed", "Canceled", "Cancelled", "Deleted", "Expired", "Surrendered", "Paid", "Paid In Full" };

    private void Read(string path, KindRule rule, DateOnly fileDate, DateOnly asOf)
    {
        var rows = Csv.Parse(File.ReadAllText(path));
        var header = rows.Count == 0 ? [] : rows[0].Select(h => Spaces().Replace(h.Trim().TrimStart('\uFEFF'), " ").ToLowerInvariant()).ToList();
        int Col(string[] names) => names.Select(n => header.IndexOf(n)).FirstOrDefault(i => i >= 0, -1);
        int parcel = Col(ParcelCols), account = Col(AccountCols), year = Col(YearCols), amount = Col(AmountCols), status = Col(StatusCols),
            saleDate = Col(SaleDateCols), filed = Col(FiledDateCols), caseNo = Col(CaseCols), type = Col(TypeCols), address = Col(AddressCols),
            redeemed = Col(["date redeemed", "redeemed date"]), deed = Col(["deed status"]);
        var names = NameCols.Select(n => header.IndexOf(n)).Where(i => i >= 0).ToList();

        var located = parcel >= 0 || account >= 0 || address >= 0 || names.Count > 0;
        var usable = rule.Kind switch
        {
            RecordKind.TaxDeedSale or RecordKind.ForeclosureSale => located && saleDate >= 0,
            RecordKind.TaxCertificate or RecordKind.UnpaidTax => (parcel >= 0 || account >= 0) && year >= 0 && amount >= 0,
            _ => located && filed >= 0,
        };
        if (!usable)
        {
            Warnings.Add($"{Path.GetFileName(path)} not used: its columns aren't ones I recognize for {rule.Label}. Found: {string.Join(", ", rows.Count == 0 ? [] : rows[0].Take(20))}.");
            return;
        }

        var before = Records.Count;
        foreach (var row in rows.Skip(1).Where(r => r.Count > 1))
        {
            string T(int i) => i >= 0 && i < row.Count ? row[i].Trim() : "";
            var state = T(status);
            var record = new CountyRecord(rule.Kind, fileDate)
            {
                Parcel = Finder.NormalizeParcel(T(parcel)),
                Account = Finder.NormalizeParcel(T(account)),
                Address = T(address),
                Names = names.Select(T).Where(n => n.Length > 0).ToList(),
                Amount = Fields.Money(T(amount)),
                Year = NalParcel.Int(T(year)),
                Case = T(caseNo),
            };
            switch (rule.Kind)
            {
                case RecordKind.TaxDeedSale or RecordKind.ForeclosureSale:
                    if (!Fields.Date(T(saleDate), out var on) || on < asOf) continue;
                    // The clerk leaves the status empty while a sale is on; other lists say Scheduled or Active.
                    if (state.Length > 0 && !OpenSale().IsMatch(state)) continue;
                    record = record with { Date = on };
                    break;
                case RecordKind.TaxCertificate:
                    if (T(redeemed).Length > 0 || ClosedCertificates.Contains(state)) continue;
                    record = record with { DeedApplied = T(deed) is "Applied" or "Certified" or "Pending" };
                    break;
                case RecordKind.UnpaidTax:
                    if (ClosedCertificates.Contains(state)) continue;
                    break;
                case RecordKind.LisPendens:
                    if (!Fields.Date(T(filed), out var f)) continue;
                    var kind = T(type);
                    if (kind.Length > 0 && !LisPendensType().IsMatch(kind)) continue;
                    if (f < asOf.AddMonths(-LisPendensMonths)) continue;
                    record = record with { Date = f };
                    if (Release().IsMatch(kind)) { _released.Add(Finder.NormalizeParcel(record.Case)); continue; }
                    break;
            }
            if (rule.Kind is RecordKind.TaxCertificate or RecordKind.UnpaidTax && (record.Amount is not > 0 || record.Year is null || !IsLate(record.Year.Value, asOf))) continue;
            Records.Add(record);
        }
        _kinds.Add(rule.Kind);
        Loaded.Add($"{Path.GetFileName(path)}: {Records.Count - before} open of {rows.Count - 1}");
    }

    private readonly HashSet<string> _released = [];
    private void DropReleasedCases() => Records.RemoveAll(r => r.Kind == RecordKind.LisPendens && r.Case.Length > 0 && _released.Contains(Finder.NormalizeParcel(r.Case)));

    /// <summary>Florida property taxes become delinquent on April 1 of the following year.</summary>
    private static bool IsLate(int taxYear, DateOnly asOf) => asOf >= new DateOnly(taxYear + 1, 4, 1);

    /// <summary>Says exactly what was checked, so nobody reads "no back taxes shown" as "no back taxes".</summary>
    public string CoverageFlag
    {
        get
        {
            var taxes = Kinds.Values.Where(k => k.Kind is RecordKind.TaxDeedSale or RecordKind.TaxCertificate or RecordKind.UnpaidTax && _kinds.Contains(k.Kind)).Select(k => k.Label).ToList();
            if (taxes.Count == 0) return Finder.EncumbranceFlag;
            var only = _kinds.Contains(RecordKind.TaxCertificate) || _kinds.Contains(RecordKind.UnpaidTax) ? "" : " only";
            return $"Back taxes checked against {string.Join(", ", taxes)}{only}; mortgages and other liens aren't loaded: title search required before any offer";
        }
    }

    // ------------------------------------------------------------------ joining to the roll

    public RecordMatches Match(IReadOnlyList<NalParcel> roll, DateOnly asOf)
    {
        var homes = roll.Where(p => p.IsResidential).ToList();
        var byParcel = new Dictionary<string, NalParcel>(StringComparer.Ordinal);
        var byAccount = new Dictionary<string, NalParcel>(StringComparer.Ordinal);
        foreach (var p in homes)
        {
            byParcel.TryAdd(Finder.NormalizeParcel(p.ParcelId), p);
            if (p.Account.Length > 0) byAccount.TryAdd(Finder.NormalizeParcel(p.Account), p);
        }
        // An address or a name only counts when exactly one home answers to it.
        var byAddress = homes.Where(p => p.SitusAddress.Length > 0).ToLookup(p => Finder.NormalizeAddress(p.SitusAddress));
        var byName = homes.Select(p => (Key: NameKey(p.OwnerName), p)).Where(x => x.Key.Length > 0).ToLookup(x => x.Key, x => x.p);
        static NalParcel? One(IEnumerable<NalParcel> found) => found.Take(2).ToList() is [var only] ? only : null;

        (NalParcel? Home, bool ByName) Find(CountyRecord r)
        {
            if (r.Parcel.Length > 0) return (byParcel.GetValueOrDefault(r.Parcel), false);
            if (r.Account.Length > 0) return (byAccount.GetValueOrDefault(r.Account) ?? byParcel.GetValueOrDefault(r.Account), false);
            if (r.Address.Length > 0 && One(byAddress[Finder.NormalizeAddress(r.Address.Split(',')[0])]) is { } a) return (a, false);
            var named = r.Names.Select(NameKey).Where(k => k.Length > 0).Distinct().Select(k => One(byName[k])).OfType<NalParcel>().Distinct().ToList();
            return (named is [var n] ? n : null, true);
        }

        var unmatched = 0;
        var grouped = new Dictionary<string, (NalParcel Home, List<(CountyRecord R, bool ByName)> Rows)>(StringComparer.Ordinal);
        foreach (var r in Records)
        {
            var (home, named) = Find(r);
            if (home is null) { unmatched++; continue; }
            var key = Finder.NormalizeParcel(home.ParcelId);
            if (!grouped.TryGetValue(key, out var g)) grouped[key] = g = (home, []);
            g.Rows.Add((r, named));
        }
        return new RecordMatches(grouped.ToDictionary(g => g.Key, g => Summarize(g.Value.Home, g.Value.Rows, asOf), StringComparer.Ordinal), CoverageFlag, unmatched);
    }

    private static ParcelRecord Summarize(NalParcel home, List<(CountyRecord R, bool ByName)> rows, DateOnly asOf)
    {
        var p = new ParcelRecord();
        static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Long(DateOnly d) => d.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        static string Usd(decimal v) => v.ToString("$#,0", CultureInfo.InvariantCulture);
        void Signal(string type, string source, DateOnly date, string detail, int weight) =>
            p.Signals.Add(new SignalInput { Type = type, Source = source, SourceDate = Iso(date), Detail = detail, Weight = weight });

        var sale = rows.Where(x => x.R.Kind == RecordKind.TaxDeedSale).Select(x => x.R).MinBy(r => r.Date);
        var years = rows.Where(x => x.R.Kind is RecordKind.TaxCertificate or RecordKind.UnpaidTax).Select(x => x.R)
            .GroupBy(r => r.Year!.Value).Select(g => (Year: g.Key, Amount: g.Max(r => r.Amount!.Value))).OrderBy(y => y.Year).ToList();
        if (sale is not null)
        {
            var bid = sale.Amount ?? 0;
            // s. 197.502(6)(c): on a homestead the opening bid adds half the assessed value, which isn't money owed.
            var half = home.Homestead && home.AssessedValue is > 0 ? home.AssessedValue.Value / 2 : 0;
            p.TaxesOwed = Math.Max(bid > half ? bid - half : bid, years.Sum(y => y.Amount));
            p.CertificateAgeYears = sale.Year is { } y ? Math.Max(0, asOf.Year - y) : 0;
            p.IsLead = true;
            Signal("tax_delinquent", $"Clerk of Court tax deed file {sale.Case}".TrimEnd(), sale.FileDate,
                $"Tax deed sale {Long(sale.Date!.Value)}, opening bid {Usd(bid)}" + (half > 0 && bid > half ? $" (about {Usd(p.TaxesOwed)} owed)" : ""), FinderConstants.WeightTaxDeedSale);
            p.Flags.Add($"Tax deed sale on {Long(sale.Date.Value)}: the owner can still redeem, and a purchase has to close and pay the taxes before then. Confirm the payoff with the clerk");
            if (home.Homestead) p.Flags.Add(Finder.HomesteadTaxDeedFlag);
        }
        else if (years.Count > 0)
        {
            var applied = rows.Any(x => x.R.DeedApplied);
            var latest = rows.Where(x => x.R.Kind is RecordKind.TaxCertificate or RecordKind.UnpaidTax).Max(x => x.R.FileDate);
            p.TaxesOwed = years.Sum(y => y.Amount);
            p.CertificateAgeYears = Math.Max(0, asOf.Year - years[0].Year - 1);   // certificates are sold the year after the tax year
            p.IsLead = applied || years.Count >= FinderConstants.MinDelinquentYears;
            Signal("tax_delinquent", "County Tax Collector", latest,
                $"{Usd(p.TaxesOwed)} unpaid over {years.Count} year{(years.Count == 1 ? "" : "s")} ({string.Join(", ", years.Select(y => y.Year))}), before interest" + (applied ? "; tax deed applied for" : ""),
                applied ? FinderConstants.WeightTaxDeedApplied : Math.Min(FinderConstants.WeightPerDelinquentYear * years.Count, FinderConstants.MaxWeightDelinquentYears));
        }

        var lis = rows.Where(x => x.R.Kind == RecordKind.LisPendens).ToList();
        var auction = rows.Where(x => x.R.Kind == RecordKind.ForeclosureSale).ToList();
        if (lis.Count > 0)
        {
            var r = lis.MaxBy(x => x.R.Date).R;
            p.Stage = "lis_pendens";
            Signal("lis_pendens", "Clerk of Court Official Records", r.Date!.Value, $"Lis pendens recorded {Long(r.Date.Value)}{(r.Case.Length > 0 ? $", case {r.Case}" : "")}", FinderConstants.WeightLisPendens);
        }
        if (auction.Count > 0)
        {
            var r = auction.MinBy(x => x.R.Date).R;
            p.Stage = "sale_scheduled";
            p.Judgment = r.Amount ?? 0;
            Signal("sale_scheduled", "Clerk of Court foreclosure sale list", r.FileDate,
                $"Foreclosure sale {Long(r.Date!.Value)}{(r.Amount is > 0 ? $", judgment {Usd(r.Amount.Value)}" : "")}{(r.Case.Length > 0 ? $", case {r.Case}" : "")}", FinderConstants.WeightForeclosureSale);
        }
        if (p.Stage != "none")
        {
            p.IsLead = true;
            p.PayoffUnknown = p.Judgment <= 0;
            if (p.PayoffUnknown) p.Flags.Add(Finder.PayoffFlag);
            if (lis.Concat(auction).Any(x => x.ByName)) p.Flags.Add(Finder.NameMatchFlag);
        }
        return p;
    }

    private static readonly HashSet<string> NoiseWords = ["JR", "SR", "II", "III", "IV", "ETAL", "ET", "AL", "EST", "ESTATE", "OF", "THE", "AND", "HEIRS", "UNKNOWN", "SPOUSE", "TRUSTEE"];

    /// <summary>"DOE, JANE A" and "Jane A Doe" give the same key. Companies give none: a lender's name must never pick a home.</summary>
    internal static string NameKey(string name)
    {
        if (Company().IsMatch(name)) return "";
        var words = NotLetters().Replace(name.ToUpperInvariant(), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !NoiseWords.Contains(w)).Order(StringComparer.Ordinal).ToList();
        return words.Count(w => w.Length > 1) < 2 ? "" : string.Join(' ', words);
    }

    [GeneratedRegex(@"^(.+?)-(\d{4}-\d{2}-\d{2})$")] private static partial Regex DatedName();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex("[^A-Z ]")] private static partial Regex NotLetters();
    [GeneratedRegex(@"^(scheduled|active|open|pending|for sale|waiting)", RegexOptions.IgnoreCase)] private static partial Regex OpenSale();
    [GeneratedRegex(@"lis\s*pend|\bLP\b|\bRLP\b", RegexOptions.IgnoreCase)] private static partial Regex LisPendensType();
    [GeneratedRegex(@"release|discharge|dismiss|cancel|withdraw|\bRLP\b", RegexOptions.IgnoreCase)] private static partial Regex Release();
    [GeneratedRegex(@"\b(BANK|LLC|L L C|INC|CORP|CORPORATION|CO|COMPANY|LP|LLP|LTD|NA|N A|TRUST|TR|FUND|MORTGAGE|LOANS?|LENDING|SERVICING|SERVICES|CREDIT|UNION|ASSN|ASSOCIATION|HOA|COUNTY|CITY|STATE|UNITED STATES|DEPARTMENT|SECRETARY|HOUSING|CHURCH|PROPERTIES|HOLDINGS|INVESTMENTS?|PARTNERS|GROUP|HOMES|FINANCIAL|CAPITAL|SAVINGS)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Company();
}
