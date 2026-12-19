using AisDealSync;

namespace AisDealSync.Tests;

internal static class TestData
{
    public static SignalInput Signal(string type = "tax_delinquent", string date = "2026-05-15", decimal weight = 25) =>
        new() { Type = type, Source = "Escambia Tax Collector delinquent list", SourceDate = date, Detail = $"{type} detail", Weight = weight };

    public static DealInput Deal(string parcelId, string county = "Escambia") => new()
    {
        CountyCode = 27, ParcelId = parcelId, County = county, Wave = 1,
        Address = "100 Test Heron Ln", City = "Pensacola", Zip = "32503",
        OwnerName = "Test Owner", MailingState = "GA", Homestead = false,
        YearBuilt = 1970, LivingSqft = 1400, JustValue = 160000, FloodZone = "X",
        Lat = 30.4581, Lng = -87.2129,
        Outline = [[-87.2130, 30.4580], [-87.2128, 30.4580], [-87.2128, 30.4582], [-87.2130, 30.4582], [-87.2130, 30.4580]],
        StackScore = 60, Confidence = 0.8m, ForeclosureStage = "none",
        DelinquentAmount = 4000, CertificateAgeYears = 2, CodeCases = 1,
        Arv = 300000, CompCount = 5, CompMethod = "BRIDGE", RepairTier = "moderate",
        Repairs = 56000, Encumbrances = 4000, HoldingCosts = 24000, InsuranceCarry = 0,
        Mao = 126000, ContractPrice = 110000, WholesaleFee = 16000, Exit = "wholesale",
        Signals = [Signal(), Signal("absentee", "2026-07-01", 10)],
    };

    public static Shortlist Run(string runKey, IEnumerable<DealInput> deals, string county = "Escambia", bool complete = true,
        IEnumerable<Resolution>? resolved = null) => new()
    {
        Schema = Shortlist.SchemaId, RunKey = runKey, GeneratedAt = new DateTimeOffset(2026, 12, 21, 11, 45, 0, TimeSpan.Zero),
        Source = "test", Scope = new RunScope { Counties = [county] }, Complete = complete,
        Deals = deals.ToList(), Resolved = resolved?.ToList() ?? [],
    };
}
