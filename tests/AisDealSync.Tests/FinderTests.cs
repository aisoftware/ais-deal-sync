using AisDealFinder;
using AisDealSync;
using Xunit;

namespace AisDealSync.Tests;

public class FinderTests
{
    private static readonly DateOnly AsOf = new(2026, 12, 21);

    private static NalParcel Parcel(string id, string addr, int sqft, string zip = "32505", bool homestead = false,
        string ownerState = "FL", string ownerAddr = "", int yearBuilt = 1985, string use = "1", params NalSale[] sales) =>
        new()
        {
            ParcelId = id, CountyCode = 27, AssessmentYear = 2025, DorUseCode = use, LivingSqft = sqft, YearBuilt = yearBuilt,
            Homestead = homestead, OwnerName = "TEST OWNER", OwnerState = ownerState,
            OwnerAddress = ownerAddr.Length > 0 ? ownerAddr : addr, SitusAddress = addr, SitusCity = "PENSACOLA", SitusZip = zip,
            JustValue = 150000, Sales = sales,
        };

    private static NalSale Sold(decimal price, int monthsAgo = 6) => new(AsOf.AddMonths(-monthsAgo), price, 1, "I");

    /// <summary>Five qualified sales of 1,200 sqft homes in 32505 at $150/sqft.</summary>
    private static List<NalParcel> CompsAt150() =>
        Enumerable.Range(1, 5).Select(i => Parcel($"COMP{i:D12}", $"{100 + i} TEST ST", 1200, sales: Sold(180000))).ToList();

    private static BridgeListing Listing(string parcel, decimal price, decimal? original = null, int dom = 30,
        string? remarks = null, string zip = "32505", string? address = null) => new()
    {
        ListingKey = "K" + parcel, ListingId = "MLS" + parcel[^4..], StandardStatus = "Active", PropertyType = "Residential",
        ParcelNumber = parcel, UnparsedAddress = address, PostalCode = zip, Latitude = 30.45, Longitude = -87.25,
        ListPrice = price, OriginalListPrice = original ?? price, DaysOnMarket = dom, PublicRemarks = remarks,
    };

    [Fact]
    public void Stale_listing_with_as_is_remarks_becomes_a_wholesale_deal()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000001", "500 MAIN ST", 1200, ownerState: "GA"));
        var listing = Listing("SUBJ-0000-0000-001", 40000, original: 48000, dom: 200, remarks: "Sold AS-IS. Investor special, cash only.");

        var (s, report) = Finder.Build(roll, [listing], new FinderOptions(AsOf));

        Assert.Equal(1, report.Shortlisted);
        var d = Assert.Single(s.Deals);
        Assert.Equal("SUBJ00000000001", d.ParcelId);
        Assert.Equal("heavy", d.RepairTier);
        Assert.Equal(180000, d.Arv);                 // 1,200 sqft × $150
        Assert.Equal(1200 * 65, d.Repairs);
        Assert.Equal(180000 * 0.7m - 78000 - 14400, d.Mao);
        Assert.Equal("wholesale", d.Exit);
        Assert.Equal("SDF", d.CompMethod);
        Assert.Contains(Finder.ListedFlag, d.ComplianceFlags);
        Assert.Contains(Finder.EncumbranceFlag, d.ComplianceFlags);
        Assert.Equal(["long_dom", "price_cuts", "distressed_remarks", "absentee", "no_homestead"], d.Signals.Select(x => x.Type));
        Assert.Equal(Math.Min(100, 12 + 8 + 15 + 10 + 5 + 10), d.StackScore);
        Assert.True(Validator.Validate(s) is { Refused: false, Rejected.Count: 0 });
    }

    [Fact]
    public void Listing_without_market_friction_is_skipped()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000002", "502 MAIN ST", 1200));
        var (s, report) = Finder.Build(roll, [Listing("SUBJ00000000002", 70000, dom: 10)], new FinderOptions(AsOf));
        Assert.Empty(s.Deals);
        Assert.Equal(1, report.NoFriction);
    }

    [Fact]
    public void Overpriced_listing_is_passed_and_left_out()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000003", "504 MAIN ST", 1200));
        var (s, _) = Finder.Build(roll, [Listing("SUBJ00000000003", 179000, dom: 300)], new FinderOptions(AsOf));
        Assert.Empty(s.Deals);
    }

    [Fact]
    public void Matches_by_address_when_the_listing_has_no_parcel_number()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000004", "506 N MAIN STREET", 1200));
        var l = Listing("XXXX00000000004", 60000, dom: 250, address: "506 North Main St, Pensacola, FL 32505") with { ParcelNumber = null };
        var (s, report) = Finder.Build(roll, [l], new FinderOptions(AsOf));
        Assert.Equal(1, report.Matched);
        Assert.Equal("SUBJ00000000004", Assert.Single(s.Deals).ParcelId);
    }

    [Fact]
    public void Long_dom_threshold_follows_the_zip_median()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000005", "508 MAIN ST", 1200));
        // Other listings in the ZIP sit for 120 days, so 150 days is not unusual (threshold 240).
        var others = Enumerable.Range(0, 5).Select(i => Listing($"OTHR0000000000{i}", 100000, dom: 120)).ToList();
        var (s, _) = Finder.Build(roll, [.. others, Listing("SUBJ00000000005", 60000, dom: 150)], new FinderOptions(AsOf));
        Assert.Empty(s.Deals);
    }

    [Fact]
    public void Widens_comps_countywide_when_the_zip_is_thin()
    {
        var roll = Enumerable.Range(1, 4).Select(i => Parcel($"COMP{i:D12}", $"{i} ELM ST", 1150, zip: "32503", sales: Sold(172500))).ToList();
        roll.Add(Parcel("SUBJ00000000006", "510 MAIN ST", 1200));
        var (s, _) = Finder.Build(roll, [Listing("SUBJ00000000006", 40000, dom: 400, remarks: "needs work")], new FinderOptions(AsOf));
        var d = Assert.Single(s.Deals);
        Assert.Equal(4, d.CompCount);
        Assert.Contains(d.ComplianceFlags, f => f.Contains("widened"));
        Assert.Equal(0.64m, d.Confidence);   // 0.5 + 0.06×4 − 0.1
    }

    [Fact]
    public void Ignores_unqualified_old_and_differently_typed_sales()
    {
        var roll = new List<NalParcel>
        {
            Parcel("C1", "1 A ST", 1200, sales: new NalSale(AsOf.AddMonths(-3), 180000, 11, "I")),   // quit claim
            Parcel("C2", "2 A ST", 1200, sales: Sold(180000, monthsAgo: 30)),                       // too old
            Parcel("C3", "3 A ST", 1200, use: "4", sales: Sold(180000)),                            // condo
            Parcel("C4", "4 A ST", 3000, sales: Sold(450000)),                                      // too big
            Parcel("SUBJ00000000007", "512 MAIN ST", 1200),
        };
        var (s, report) = Finder.Build(roll, [Listing("SUBJ00000000007", 50000, dom: 400)], new FinderOptions(AsOf));
        Assert.Empty(s.Deals);
        Assert.Equal(1, report.NoValuation);
    }

    [Fact]
    public void Envelope_is_a_complete_escambia_run()
    {
        var (s, _) = Finder.Build([], [], new FinderOptions(AsOf));
        Assert.Equal(Shortlist.SchemaId, s.Schema);
        Assert.Equal("escambia-listings-2026-12-21", s.RunKey);
        Assert.True(s.Complete);
        Assert.Equal(["Escambia"], s.Scope.Counties);
    }

    [Fact]
    public void Two_listings_on_one_parcel_become_one_deal()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000008", "514 MAIN ST", 1200));
        var a = Listing("SUBJ00000000008", 40000, dom: 400, remarks: "as-is");
        var b = Listing("SUBJ00000000008", 40000, dom: 10, remarks: "as-is") with { ListingKey = "K2" };
        var (s, report) = Finder.Build(roll, [a, b], new FinderOptions(AsOf));
        Assert.Single(s.Deals);
        Assert.Equal(1, report.DuplicateParcel);
        Assert.Contains(s.Deals[0].Signals, x => x.Type == "long_dom");
    }

    [Fact]
    public void Listings_in_other_counties_are_counted_and_skipped()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000009", "516 MAIN ST", 1200));
        var l = Listing("SUBJ00000000009", 40000, dom: 400) with { CountyOrParish = "Santa Rosa" };
        var (s, report) = Finder.Build(roll, [l, l with { CountyOrParish = "Escambia", ListingKey = "K9" }], new FinderOptions(AsOf));
        Assert.Equal(1, report.OtherCounty);
        Assert.Single(s.Deals);
    }

    [Theory]
    [InlineData("Santa Rosa")]
    [InlineData("SantaRosa")]
    [InlineData("Santa Rosa County")]
    public void Santa_rosa_is_screened_against_its_own_roll(string mlsCounty)
    {
        var roll = CompsAt150().Select(p => p with { CountyCode = 67 }).ToList();
        roll.Add(Parcel("SUBJ00000000010", "518 MAIN ST", 1200) with { CountyCode = 67 });
        var l = Listing("SUBJ00000000010", 40000, dom: 400) with { CountyOrParish = mlsCounty };
        var (s, _) = Finder.Build(roll, [l], new FinderOptions(AsOf, 250, "Santa Rosa", 67));
        var d = Assert.Single(s.Deals);
        Assert.Equal("fl-67-SUBJ00000000010", d.DealId);
        Assert.Equal("Santa Rosa", d.County);
        Assert.Equal("santa-rosa-listings-2026-12-21", s.RunKey);
    }

    [Theory]
    [InlineData("Escambia - Fl", true)]
    [InlineData("Escambia", true)]
    [InlineData("Escambia (FL)", true)]
    [InlineData("Escambia County, Florida", true)]
    [InlineData("Escambia - Al", false)]
    [InlineData("Santa Rosa", false)]
    public void Escambia_matches_the_mls_label_but_not_alabama(string mls, bool expected) =>
        Assert.Equal(expected, County.Known[0].Matches(mls));

    [Theory]
    [InlineData("Residential", 1)]
    [InlineData("Residential Attached", 1)]
    [InlineData("Residential Income", 1)]
    [InlineData("Residential Lease", 0)]
    [InlineData("Land", 0)]
    [InlineData(null, 0)]
    public void Only_homes_for_sale_are_screened(string? type, int expected)
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000012", "522 MAIN ST", 1200));
        var l = Listing("SUBJ00000000012", 2000, dom: 400) with { PropertyType = type };
        Assert.Equal(expected, Finder.Build(roll, [l], new FinderOptions(AsOf)).Shortlist.Deals.Count);
    }

    [Fact]
    public void New_builds_missing_from_the_roll_are_counted_apart()
    {
        var l = Listing("NEWBUILD0000001", 300000) with { YearBuilt = 2026 };
        var (_, r) = Finder.Build(CompsAt150(), [l, l with { ParcelNumber = "OLD000000000001", YearBuilt = 1990 }], new FinderOptions(AsOf));
        Assert.Equal((1, 1), (r.NewBuild, r.NoParcelMatch));
    }

    [Fact]
    public void A_condo_is_valued_from_its_own_building_not_the_beachfront()
    {
        NalParcel Condo(string id, decimal just, decimal? sold = null) =>
            Parcel(id, "1 BAY DR", 700, use: "4", sales: sold is { } p ? [Sold(p)] : []) with { JustValue = just };
        var roll = new List<NalParcel> { Condo("502S305085703001", 105000) };
        roll.AddRange(Enumerable.Range(1, 3).Select(i => Condo($"502S30508570{i + 3}001", 105000, 70000)));   // same building
        roll.AddRange(Enumerable.Range(1, 20).Select(i => Condo($"353S3210{i:D2}100001", 300000, 350000)));   // Gulf front, same ZIP
        var v = new CompIndex(roll, AsOf).Value(roll[0], 700, 1985);
        Assert.Equal((100m, 3, CompArea.Neighborhood), v);
    }

    [Fact]
    public void Zip_comps_must_be_assessed_at_a_similar_level()
    {
        var subject = Parcel("AAAAAAAAAA000001", "1 A ST", 1200) with { JustValue = 120000 };
        var roll = new List<NalParcel> { subject };
        roll.AddRange(Enumerable.Range(1, 3).Select(i => Parcel($"BBBBBBBB{i:D2}000001", "2 B ST", 1200, sales: Sold(144000)) with { JustValue = 125000 }));
        roll.AddRange(Enumerable.Range(1, 9).Select(i => Parcel($"CCCCCCCC{i:D2}000001", "3 C ST", 1200, sales: Sold(600000)) with { JustValue = 500000 }));
        Assert.Equal((120m, 3, CompArea.Zip), new CompIndex(roll, AsOf).Value(subject, 1200, 1985));
    }

    [Fact]
    public void Backtest_scores_both_methods_on_the_same_homes()
    {
        var lines = Backtest.Run(CompsAt150(), AsOf);
        Assert.Equal(["Before (whole ZIP)", "Now (all)", "  Now, comps from Neighborhood"], lines.Select(l => l.Method));
        Assert.All(lines, l => Assert.Equal((5, 0m, 1m), (l.Homes, l.MedianError, l.Within20)));
    }

    [Fact]
    public void Counties_combine_into_one_valid_run()
    {
        var roll = CompsAt150();
        roll.Add(Parcel("SUBJ00000000011", "520 MAIN ST", 1200));
        var l = Listing("SUBJ00000000011", 40000, dom: 400);
        var (esc, _) = Finder.Build(roll, [l with { CountyOrParish = "Escambia" }], new FinderOptions(AsOf));
        var (sr, _) = Finder.Build(roll.Select(p => p with { CountyCode = 67 }).ToList(),
            [l with { CountyOrParish = "Santa Rosa" }], new FinderOptions(AsOf, 250, "Santa Rosa", 67));
        var both = Finder.Combine([esc, sr], AsOf);
        Assert.Equal("escambia-santa-rosa-listings-2026-12-21", both.RunKey);
        Assert.Equal(["Escambia", "Santa Rosa"], both.Scope.Counties);
        Assert.Equal(2, both.Deals.Count);   // same parcel number, different county: two deals
        Assert.True(Validator.Validate(both) is { EnvelopeOk: true, Refused: false, Rejected.Count: 0 });
    }

    [Fact]
    public void County_list_is_parsed_and_unknown_names_are_refused()
    {
        Assert.Equal([27, 67], County.Parse("escambia, Santa Rosa").Select(c => c.Code));
        Assert.Throws<FormatException>(() => County.Parse("Escambia,Mobile"));
    }

    [Theory]
    [InlineData("Charming home, sold as is", "heavy")]
    [InlineData("Handyman special with TLC", "heavy")]
    [InlineData("The interior has been gutted", "heavy")]
    [InlineData("Ready for a total rehab", "heavy")]
    [InlineData("Freshly rehabbed kitchen", null)]
    [InlineData("Needs updating but great bones", "moderate")]
    [InlineData("Move-in ready, new roof", null)]
    [InlineData("Basis of the price is the market", null)]
    public void Classifies_listing_remarks(string remarks, string? tier) =>
        Assert.Equal(tier, Finder.ClassifyRemarks(remarks).Tier);

    [Fact]
    public void Absentee_uses_state_or_a_different_mailing_address()
    {
        Assert.True(Finder.IsAbsentee(Parcel("P", "1 A ST", 1000, ownerState: "TX")));
        Assert.True(Finder.IsAbsentee(Parcel("P", "1 A ST", 1000, ownerAddr: "PO BOX 12")));
        Assert.False(Finder.IsAbsentee(Parcel("P", "1 A STREET", 1000, ownerAddr: "1 A ST")));
    }

    [Fact]
    public void Reads_the_roll_from_csv_with_null_text()
    {
        var path = Path.GetTempFileName();
        try
        {
            var header = string.Join(',', NalParcel.Columns);
            string Row(string id, string co) => string.Join(',', NalParcel.Columns.Select(c => c switch
            {
                "CO_NO" => co, "PARCEL_ID" => id, "ASMNT_YR" => "2025", "DOR_UC" => "001", "TOT_LVG_AREA" => "1,200".Replace(",", ""),
                "EXMPT_01" => "NULL", "OWN_NAME" => "\"SMITH, JOHN\"", "PHY_ADDR1" => "9 OAK ST", "PHY_ZIPCD" => "32505.0",
                "SALE_PRC1" => "180000", "SALE_YR1" => "2026", "SALE_MO1" => "3", "QUAL_CD1" => "01", "VI_CD1" => "I",
                _ => "NULL",
            }));
            File.WriteAllText(path, $"{header}\r\n{Row("000S007900000002", "27")}\r\n{Row("OTHERCOUNTY", "28")}\r\n");
            var rows = new CsvNalSource(path).LoadAsync(27, CancellationToken.None).Result;
            var p = Assert.Single(rows);
            Assert.Equal("1", p.DorUseCode);
            Assert.True(p.IsResidential);
            Assert.False(p.Homestead);
            Assert.Equal("SMITH, JOHN", p.OwnerName);
            Assert.Equal("32505", p.SitusZip);
            Assert.True(Assert.Single(p.Sales).IsQualifiedImproved);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Options_reject_unknown_flags() =>
        Assert.Throws<ArgumentException>(() => AisDealFinder.Program.ParseOptions(["--county", "x"]));
}
