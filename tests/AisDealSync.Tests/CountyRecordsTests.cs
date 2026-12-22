using System.Net;
using AisDealFinder;
using AisDealSync;
using Xunit;

namespace AisDealSync.Tests;

public class CountyRecordsTests : IDisposable
{
    private static readonly DateOnly AsOf = new(2026, 12, 22);
    private static readonly County Escambia = County.Known[0], SantaRosa = County.Known[1];
    private readonly string _dir = Directory.CreateTempSubdirectory("records").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static NalParcel Home(string id, string account = "", string owner = "DOE JANE", string addr = "23 ELM ST",
        bool homestead = false, decimal? assessed = null, int county = 27, params NalSale[] sales) => new()
    {
        ParcelId = id, Account = account, CountyCode = county, AssessmentYear = 2025, DorUseCode = "1", LivingSqft = 1200, YearBuilt = 1985,
        Homestead = homestead, AssessedValue = assessed, OwnerName = owner, OwnerState = "FL", OwnerAddress = addr, SitusAddress = addr,
        SitusCity = "PENSACOLA", SitusZip = "32505", JustValue = 150000, Sales = sales,
    };

    /// <summary>A subject home plus five $180,000 sales in its own subdivision ($150 per sq ft).</summary>
    private static List<NalParcel> Roll(NalParcel subject) =>
    [
        subject,
        .. Enumerable.Range(1, 5).Select(i => Home($"{subject.ParcelId[..10]}9{i:D5}", $"99000{i:D4}", $"SELLER NUMBER {i}", $"{100 + i} ELM ST",
            county: subject.CountyCode, sales: new NalSale(AsOf.AddMonths(-5), 180000, 1, "I"))),
    ];

    private const string Id = "162S304000040003", Account = "060680000";
    private static readonly Dictionary<string, GeoPoint> At = new() { [Id] = new(30.4336, -87.2505) };

    private RecordBook Load(County county, string name, string csv)
    {
        File.WriteAllText(Path.Combine(_dir, name), csv);
        return RecordBook.Load(_dir, county, AsOf);
    }

    private (Shortlist S, FinderReport R) Run(RecordBook book, List<NalParcel> roll, List<BridgeListing>? listings = null,
        Dictionary<string, GeoPoint>? at = null, County? county = null) =>
        Finder.Build(roll, listings ?? [], new FinderOptions(AsOf, 250, (county ?? Escambia).Name, (county ?? Escambia).Code),
            book.Match(roll, AsOf), at ?? At);

    private const string DeedHeader = "Parcel ID,Account,Certificate Year,Sale Date,Status,Opening Bid,Property Address,File\n";
    private const string DeedFile = "escambia-tax-deed-sales-2026-12-22.csv";

    // ---------------------------------------------------------------- the clerk's page

    private const string DatesPage = """
        <ul><li><a href="/taxsale/taxsaleMobile.asp?saledate=2/3/2027">2/3/2027</a></li>
        <li><a href='/taxsale/taxsaleMobile.asp?saledate=1/6/2027'>1/6/2027</a></li>
        <li><a href="/taxsale/taxsaleMobile.asp?saledate=12/2/2026">12/2/2026</a></li></ul>
        """;

    private const string SalePage = """
        <table><tr><td></td></tr><tr><td>Tax Deed Properties For Sale</td></tr></table>
        <table><tr><td><table border=1>
        <tr><th>View Image</th><th>Clerk<br>File #</th><th>Account</th><th>Certificate Number</th><th>Reference</th><th>Sales Date</th><th>Status</th>
            <th>Opening Bid Amount</th><th>Legal Description</th><th>Surplus Balance</th><th>Property Address</th><th>.</th></tr>
        <tr><td><a href="/taxsale/x.asp?case=2024_TD_002706"><img></a></td><td>0227-08</td><td><a href="http://x/?a=1">060680000</a></td><td>02706</td>
            <td>162S304000040003</td><td>Feb 3 2027</td><td><b></b></td><td>**$8,310.50</td><td>LT 4 BLK C</td><td></td><td>23 ELM ST 32505</td><td></td>
        <tr><td><a href="/taxsale/x.asp?case=2024_TD_002687"><img></a></td><td>0227-06</td><td>060540000</td><td>02687</td>
            <td>162S302400032021</td><td>Feb 3 2027</td><td><b><i>REDEEMED</i></b></td><td>**$2,505.92</td><td>LOT 32</td><td></td><td>233 TEST AVE 32505</td><td></td></tr>
        </table></td></tr></table>
        """;

    [Fact]
    public void Clerk_dates_page_gives_only_upcoming_sales() =>
        Assert.Equal([new DateOnly(2027, 1, 6), new DateOnly(2027, 2, 3)], TaxDeedSales.ParseDates(DatesPage, AsOf));

    [Fact]
    public void Clerk_sale_page_gives_parcel_bid_status_and_certificate_year()
    {
        var sales = TaxDeedSales.ParseSales(SalePage);
        Assert.Equal(2, sales.Count);
        Assert.Equal(new TaxDeedSale("162S304000040003", "060680000", 2024, new DateOnly(2027, 2, 3), "", 8310.50m, "23 ELM ST 32505", "0227-08"), sales[0]);
        Assert.Equal("REDEEMED", sales[1].Status);
    }

    [Fact]
    public void A_page_without_the_sale_table_is_an_error_not_an_empty_list() =>
        Assert.Throws<InvalidDataException>(() => TaxDeedSales.ParseSales("<html>Checking your browser</html>"));

    [Fact]
    public async Task Fetch_reads_each_upcoming_date_and_saves_a_file_the_loader_understands()
    {
        var web = new FakeWeb(u => u.Contains("saledates") ? DatesPage : u.Contains("2/3/2027") ? SalePage : SalePage.Replace("Feb 3 2027", "Jan 6 2027").Replace("0040003", "0040004"));
        var sales = await new TaxDeedSales(new HttpClient(web), TimeSpan.Zero).FetchAsync(AsOf, CancellationToken.None);
        Assert.Equal(3, web.Urls.Count);
        Assert.Equal(4, sales.Count);
        TaxDeedSales.Save(_dir, AsOf, sales);
        var book = RecordBook.Load(_dir, Escambia, AsOf);
        Assert.Equal(2, book.Records.Count);          // the two redeemed ones are gone
        Assert.All(book.Records, r => Assert.Equal(RecordKind.TaxDeedSale, r.Kind));
    }

    [Fact]
    public async Task Fetch_reports_a_refusal_instead_of_working_around_it()
    {
        var web = new FakeWeb(_ => "no", HttpStatusCode.Forbidden);
        await Assert.ThrowsAsync<HttpRequestException>(() => new TaxDeedSales(new HttpClient(web), TimeSpan.Zero).FetchAsync(AsOf, CancellationToken.None));
        Assert.Single(web.Urls);
    }

    [Fact]
    public async Task A_browser_check_is_named_so_the_person_knows_what_to_do()
    {
        var web = new FakeWeb(_ => "Just a moment...", HttpStatusCode.Forbidden, challenge: true);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => new TaxDeedSales(new HttpClient(web), TimeSpan.Zero).FetchAsync(AsOf, CancellationToken.None));
        Assert.Contains("browser check", ex.Message);
    }

    private void SavePage(string name, string html, DateOnly on)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, TaxDeedSales.PagesFolder)).FullName;
        File.WriteAllText(Path.Combine(folder, name), html);
        File.SetLastWriteTime(Path.Combine(folder, name), on.ToDateTime(new TimeOnly(9, 0)));
    }

    [Fact]
    public void Pages_saved_by_hand_are_read_and_the_newest_copy_of_a_sale_wins()
    {
        SavePage("Escambia Tax Sale.html", SalePage, AsOf.AddDays(-3));
        SavePage("Escambia Tax Sale (1).html", SalePage.Replace("<b></b>", "<b>REDEEMED</b>"), AsOf.AddDays(-1));
        SavePage("Escambia Tax Sale (2).htm", SalePage.Replace("Feb 3 2027", "Jan 6 2027"), AsOf.AddDays(-2));
        SavePage("old.html", SalePage.Replace("Feb 3 2027", "Mar 3 2027"), AsOf.AddDays(-20));
        var saved = TaxDeedSales.ReadSavedPages(_dir, AsOf);
        Assert.Equal(AsOf.AddDays(-2), saved!.Value.From);            // as fresh as the oldest page used
        Assert.Equal([new DateOnly(2027, 1, 6), new DateOnly(2027, 2, 3)], saved.Value.Sales.Select(x => x.SaleDate).Distinct().Order());
        Assert.All(saved.Value.Sales.Where(x => x.SaleDate.Month == 2), x => Assert.Equal("REDEEMED", x.Status));
    }

    [Fact]
    public void No_saved_pages_is_not_an_empty_list() => Assert.Null(TaxDeedSales.ReadSavedPages(_dir, AsOf));

    [Fact]
    public void A_saved_page_that_is_not_a_sale_list_is_named()
    {
        SavePage("wrong.html", "<html>hello</html>", AsOf);
        Assert.Contains("wrong.html", Assert.Throws<InvalidDataException>(() => TaxDeedSales.ReadSavedPages(_dir, AsOf)).Message);
    }

    // ---------------------------------------------------------------- off-market deals

    [Fact]
    public void Home_facing_a_tax_deed_sale_becomes_an_off_market_deal_with_the_taxes_subtracted()
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,8310.50,23 ELM ST,0227-08\n");
        var (s, r) = Run(book, Roll(Home(Id, Account)));
        var d = Assert.Single(s.Deals);
        Assert.Equal(1, r.OffMarket);
        Assert.Equal(8310.50m, d.DelinquentAmount);
        Assert.Equal(8310.50m, d.Encumbrances);
        Assert.Equal(2, d.CertificateAgeYears);
        Assert.Equal("moderate", d.RepairTier);
        Assert.Equal(Math.Round(180000 * 0.7m - 48000 - 14400 - 8310.50m), d.Mao);
        Assert.Equal("none", d.ForeclosureStage);
        Assert.Equal(30.4336, d.Lat);
        Assert.Contains("Feb 3, 2027", d.Signals[0].Detail);
        Assert.Equal("tax_delinquent", d.Signals[0].Type);
        Assert.DoesNotContain(Finder.ListedFlag, d.ComplianceFlags);
        Assert.Contains(Finder.OffMarketFlag, d.ComplianceFlags);
        Assert.Contains(Finder.ConditionFlag, d.ComplianceFlags);
        Assert.Contains(d.ComplianceFlags, f => f.Contains("redeem", StringComparison.Ordinal));
        Assert.True(Validator.Validate(s) is { EnvelopeOk: true, Refused: false, Rejected.Count: 0 });
    }

    [Theory]
    [InlineData(100000, "hold", true)]       // valued at 1.8 times the county's figure
    [InlineData(120000, "wholesale", false)] // 1.5 times
    public void An_off_market_value_far_above_the_countys_is_held(int countyValue, string exit, bool flagged)
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,8310.50,23 ELM ST,0227-08\n");
        var d = Assert.Single(Run(book, Roll(Home(Id, Account) with { JustValue = countyValue })).S.Deals);
        Assert.Equal(exit, d.Exit);
        Assert.Equal(flagged, d.ComplianceFlags.Any(f => f.Contains("times the county's value", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public void Homes_with_one_owner_say_so(int homes, bool flagged)
    {
        var ids = Enumerable.Range(1, homes).Select(i => $"162S30400004{i:D4}").ToList();
        var book = Load(Escambia, DeedFile, DeedHeader + string.Concat(ids.Select(i => $"{i},,2024,2027-02-03,,8310.50,,F\n")));
        var roll = Roll(Home(ids[0]));
        roll.AddRange(ids.Skip(1).Select((i, n) => Home(i, addr: $"{n + 50} ELM ST")));
        var deals = Run(book, roll, at: ids.ToDictionary(i => i, _ => new GeoPoint(30.43, -87.25))).S.Deals;
        Assert.Equal(homes, deals.Count);
        Assert.All(deals, d => Assert.Equal(flagged, d.ComplianceFlags.Any(f => f.Contains($"owns {homes} homes on this list", StringComparison.Ordinal))));
    }

    [Fact]
    public void Homestead_opening_bid_leaves_out_half_the_assessed_value()
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,47000,23 ELM ST,0227-08\n");
        var (s, _) = Run(book, Roll(Home(Id, Account, homestead: true, assessed: 80000)));
        var d = Assert.Single(s.Deals);
        Assert.Equal(7000, d.DelinquentAmount);       // 47,000 less half of 80,000
        Assert.Contains(Finder.HomesteadTaxDeedFlag, d.ComplianceFlags);
    }

    [Theory]
    [InlineData("REDEEMED", "2027-02-03")]
    [InlineData("SOLD", "2027-02-03")]
    [InlineData("", "2026-12-02")]
    public void Redeemed_sold_and_past_sales_are_ignored(string status, string date)
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,{date},{status},8310.50,23 ELM ST,0227-08\n");
        Assert.Empty(Run(book, Roll(Home(Id, Account))).S.Deals);
    }

    [Fact]
    public void A_record_home_without_coordinates_is_counted_not_published()
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,8310.50,23 ELM ST,0227-08\n");
        var (s, r) = Run(book, Roll(Home(Id, Account)), at: []);
        Assert.Empty(s.Deals);
        Assert.Equal(1, r.RecordNoCoordinates);
    }

    [Fact]
    public void A_home_whose_debt_eats_the_offer_is_left_out()
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,60000,23 ELM ST,0227-08\n");
        var (s, r) = Run(book, Roll(Home(Id, Account)));
        Assert.Empty(s.Deals);
        Assert.Equal(1, r.RecordNoRoom);
    }

    // ---------------------------------------------------------------- tax files from the counties

    private const string CertHeader = "Account Number,Cert Buyer,Tax Yr,Cert # ,Cert Status,Deed Status,Face Amount,Date Redeemed,Owner Name Line 1\n";

    [Fact]
    public void Two_open_certificates_make_a_lead_matched_by_account_number()
    {
        var book = Load(Escambia, "escambia-certificates-2026-12-20.csv", CertHeader +
            "06-0680-000,X,2023,11,Issued,,\"$1,500.25\",,DOE\n06-0680-000,X,2024,12,Purchased,,1600.00,,DOE\n06-0680-000,X,2022,10,Redeemed,,900,07/01/2024,DOE\n");
        var d = Assert.Single(Run(book, Roll(Home(Id, Account))).S.Deals);
        Assert.Equal(3100.25m, d.DelinquentAmount);
        Assert.Equal(2, d.CertificateAgeYears);       // the 2023 tax was sold as a certificate in 2024
        Assert.Contains("2 years", d.Signals[0].Detail);
    }

    [Fact]
    public void One_open_certificate_is_not_enough_on_its_own()
    {
        var book = Load(Escambia, "escambia-certificates-2026-12-20.csv", CertHeader + "060680000,X,2025,12,Issued,,1600.00,,DOE\n");
        Assert.Empty(Run(book, Roll(Home(Id, Account))).S.Deals);
    }

    [Fact]
    public void The_same_year_in_two_tax_files_is_counted_once_and_this_years_bill_is_not_late()
    {
        Load(Escambia, "escambia-certificates-2026-12-20.csv", CertHeader + "060680000,X,2023,1,Issued,,1500,,DOE\n060680000,X,2024,2,Issued,,1500,,DOE\n");
        var book = Load(Escambia, "escambia-unpaid-taxes-2026-12-20.csv", "Account Number,Tax Year,Amount Due\n060680000,2024,1700\n060680000,2026,1650\n");
        Assert.Equal(3200, Assert.Single(Run(book, Roll(Home(Id, Account))).S.Deals).DelinquentAmount);
    }

    [Fact]
    public void Santa_rosa_files_match_by_parcel_number()
    {
        const string sr = "032S27257500B000110";
        var book = Load(SantaRosa, "santa-rosa-certificates-2026-12-20.csv", CertHeader +
            "03-2S-27-2575-00B00-0110,X,2023,1,Issued,,1500,,DOE\n03-2S-27-2575-00B00-0110,X,2024,2,Issued,,1500,,DOE\n");
        var (s, _) = Run(book, Roll(Home(sr, county: 67)), at: new() { [sr] = new(30.447, -86.942) }, county: SantaRosa);
        Assert.Equal("fl-67-" + sr, Assert.Single(s.Deals).DealId);
    }

    [Fact]
    public void Only_this_countys_files_are_read_and_the_newest_tax_file_wins()
    {
        Load(Escambia, "santa-rosa-certificates-2026-12-20.csv", CertHeader + "1,X,2023,1,Issued,,1,,DOE\n");
        Load(Escambia, "escambia-certificates-2026-11-01.csv", CertHeader + "2,X,2023,1,Issued,,1,,DOE\n3,X,2023,1,Issued,,1,,DOE\n");
        var book = Load(Escambia, "escambia-certificates-2026-12-20.csv", CertHeader + "2,X,2023,1,Issued,,1,,DOE\n");
        Assert.Equal("2", Assert.Single(book.Records).Account);
    }

    [Fact]
    public void Old_files_are_skipped_with_a_warning()
    {
        var book = Load(Escambia, "escambia-tax-deed-sales-2026-12-01.csv", DeedHeader + $"{Id},{Account},2024,2027-02-03,,8310.50,23 ELM ST,0227-08\n");
        Assert.Empty(book.Records);
        Assert.Contains("2026-12-01", Assert.Single(book.Warnings));
    }

    [Fact]
    public void A_file_with_unrecognized_columns_or_name_is_reported()
    {
        Load(Escambia, "escambia-certificates-2026-12-20.csv", "Foo,Bar\n1,2\n");
        var book = Load(Escambia, "escambia-mystery-2026-12-20.csv", "Foo,Bar\n1,2\n");
        Assert.Equal(2, book.Warnings.Count);
        Assert.Contains(book.Warnings, w => w.Contains("Foo, Bar", StringComparison.Ordinal));
        Assert.Contains(book.Warnings, w => w.Contains("mystery", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- court filings

    private const string LisHeader = "Record Date,Doc Type,Direct Name,Reverse Name,Case Number,Legal\n";
    private const string LisFile = "escambia-lis-pendens-2026-12-20.csv";

    [Fact]
    public void Lis_pendens_matched_by_a_unique_owner_name_is_held_and_flagged()
    {
        var book = Load(Escambia, LisFile, LisHeader + "12/01/2026,LIS PENDENS,\"BIG BANK NA\",\"DOE, JANE\",2026 CA 001234,LT 4\n");
        var d = Assert.Single(Run(book, Roll(Home(Id, Account))).S.Deals);
        Assert.Equal("lis_pendens", d.ForeclosureStage);
        Assert.Equal("hold", d.Exit);                 // payoff unknown, so there is no real offer number yet
        Assert.Contains(Finder.NameMatchFlag, d.ComplianceFlags);
        Assert.Contains(Finder.PayoffFlag, d.ComplianceFlags);
        Assert.Contains("2026 CA 001234", d.Signals[0].Detail);
    }

    [Fact]
    public void A_name_shared_by_two_owners_is_not_matched()
    {
        var book = Load(Escambia, LisFile, LisHeader + "12/01/2026,LIS PENDENS,BIG BANK NA,\"DOE, JANE\",2026 CA 001234,LT 4\n");
        var roll = Roll(Home(Id, Account));
        roll.Add(Home("162S304000040099", owner: "JANE DOE", addr: "9 OAK ST"));
        var (s, r) = Run(book, roll);
        Assert.Empty(s.Deals);
        Assert.Equal(1, r.RecordUnmatched);
    }

    [Fact]
    public void A_company_name_is_never_matched_to_an_owner()
    {
        var book = Load(Escambia, LisFile, LisHeader + "12/01/2026,LIS PENDENS,BIG BANK NA,SOMEONE ELSE,2026 CA 001234,LT 4\n");
        Assert.Empty(Run(book, Roll(Home(Id, Account, owner: "BIG BANK NA"))).S.Deals);
    }

    [Fact]
    public void A_released_case_and_an_old_filing_are_dropped()
    {
        var book = Load(Escambia, LisFile, LisHeader +
            "10/01/2026,LIS PENDENS,BIG BANK NA,\"DOE, JANE\",2026 CA 1,LT 4\n11/01/2026,RELEASE LIS PENDENS,BIG BANK NA,\"DOE, JANE\",2026-CA-1,LT 4\n" +
            "01/05/2024,LIS PENDENS,BIG BANK NA,\"DOE, JANE\",2024 CA 9,LT 4\n");
        Assert.Empty(book.Records);
    }

    [Fact]
    public void Lis_pendens_files_add_up_across_weeks()
    {
        Load(Escambia, "escambia-lis-pendens-2026-12-13.csv", LisHeader + "12/01/2026,LIS PENDENS,B,\"DOE, JANE\",A1,L\n");
        Assert.Equal(2, Load(Escambia, LisFile, LisHeader + "12/15/2026,LIS PENDENS,B,\"ROE, RICHARD\",A2,L\n").Records.Count);
    }

    [Fact]
    public void Foreclosure_sale_subtracts_the_judgment_and_sets_the_stage()
    {
        var book = Load(Escambia, "escambia-foreclosure-sales-2026-12-20.csv",
            "Parcel ID,Case Number,Sale Date,Status,Final Judgment Amount,Property Address\n" + $"{Id},2025 CA 7,01/20/2027,Scheduled,\"$20,000.00\",23 ELM ST\n");
        var d = Assert.Single(Run(book, Roll(Home(Id, Account, homestead: true))).S.Deals);
        Assert.Equal("sale_scheduled", d.ForeclosureStage);
        Assert.Equal(20000, d.Encumbrances);
        Assert.Equal("wholesale", d.Exit);
        Assert.Contains(Guardrails.HomesteadForeclosureFlag, Guardrails.Apply(d).ComplianceFlags);
    }

    // ---------------------------------------------------------------- listings and records together

    private static BridgeListing Listed(decimal price, int dom = 5) => new()
    {
        ListingKey = "K1", ListingId = "MLS1", StandardStatus = "Active", PropertyType = "Residential", ParcelNumber = Id, PostalCode = "32505",
        Latitude = 30.45, Longitude = -87.25, ListPrice = price, OriginalListPrice = price, DaysOnMarket = dom, CountyOrParish = "Escambia - Fl",
    };

    [Fact]
    public void A_listed_home_with_a_tax_deed_sale_is_one_listed_deal()
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,8310.50,23 ELM ST,0227-08\n");
        var (s, r) = Run(book, Roll(Home(Id, Account)), [Listed(60000)]);
        var d = Assert.Single(s.Deals);               // no market friction, but the tax sale is reason enough
        Assert.Contains(Finder.ListedFlag, d.ComplianceFlags);
        Assert.DoesNotContain(Finder.OffMarketFlag, d.ComplianceFlags);
        Assert.Equal(8310.50m, d.Encumbrances);
        Assert.Equal(0, r.OffMarket);
    }

    [Fact]
    public void An_overpriced_listed_home_does_not_come_back_as_off_market()
    {
        var book = Load(Escambia, DeedFile, DeedHeader + $"{Id},{Account},2024,2027-02-03,,8310.50,23 ELM ST,0227-08\n");
        Assert.Empty(Run(book, Roll(Home(Id, Account)), [Listed(400000)]).S.Deals);
    }

    [Fact]
    public void The_tax_flag_says_exactly_what_was_checked()
    {
        var none = RecordBook.Load(_dir, Escambia, AsOf);
        Assert.Equal(Finder.EncumbranceFlag, none.CoverageFlag);
        Assert.Contains("upcoming tax deed sales only", Load(Escambia, DeedFile, DeedHeader).CoverageFlag);
        var full = Load(Escambia, "escambia-certificates-2026-12-20.csv", CertHeader + "2,X,2023,1,Issued,,1,,DOE\n").CoverageFlag;
        Assert.Contains("tax certificates", full);
        Assert.Contains("title search", full);
    }

    // ---------------------------------------------------------------- the state parcel map

    [Fact]
    public async Task Parcel_map_asks_for_both_spellings_and_remembers_the_answer()
    {
        var web = new FakeWeb(_ => """{"features":[{"attributes":{"PARCEL_ID":"03-2S-27-2575-00B00-0110"},"centroid":{"x":-86.9424,"y":30.4470}}]}""");
        var map = new ParcelMap(new HttpClient(web), _dir);
        var first = await map.LocateAsync(SantaRosa, ["032S27257500B000110"], CancellationToken.None);
        Assert.Equal(new GeoPoint(30.4470, -86.9424), first["032S27257500B000110"]);
        Assert.Contains("CO_NO=67", web.Bodies[0]);
        Assert.Contains("'03-2S-27-2575-00B00-0110'", web.Bodies[0]);
        await new ParcelMap(new HttpClient(web), _dir).LocateAsync(SantaRosa, ["032S27257500B000110"], CancellationToken.None);
        Assert.Single(web.Urls);
    }

    [Fact]
    public async Task Parcel_map_reports_an_error_hidden_in_a_200_reply()
    {
        var web = new FakeWeb(_ => """{"error":{"code":400,"message":"Invalid query"}}""");
        await Assert.ThrowsAsync<HttpRequestException>(() => new ParcelMap(new HttpClient(web), _dir).LocateAsync(Escambia, [Id], CancellationToken.None));
    }

    private sealed class FakeWeb(Func<string, string> reply, HttpStatusCode code = HttpStatusCode.OK, bool challenge = false) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Urls.Add(req.RequestUri!.ToString());
            if (req.Content is not null) Bodies.Add(WebUtility.UrlDecode(await req.Content.ReadAsStringAsync(ct)));
            var res = new HttpResponseMessage(code) { Content = new StringContent(reply(WebUtility.UrlDecode(req.RequestUri.ToString()))) };
            if (challenge) res.Headers.Add("cf-mitigated", "challenge");
            return res;
        }
    }
}
