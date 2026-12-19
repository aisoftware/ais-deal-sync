using AisDealSync;
using Xunit;

namespace AisDealSync.Tests;

public class ValidatorTests
{
    private static string? Problem(DealInput d) => Validator.DealProblem(d, ["Escambia"]);

    [Fact]
    public void Valid_deal_passes() => Assert.Null(Problem(TestData.Deal("A1")));

    [Fact]
    public void Sample_contract_file_is_valid()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "contracts", "sample-shortlist.json");
        var report = Validator.Validate(Shortlist.Load(path));
        Assert.False(report.Refused);
        Assert.Equal(2, report.ValidDeals.Count);
    }

    [Theory]
    [InlineData("MOCK-27-001", "MOCK-")]
    [InlineData("", "parcelId")]
    public void Bad_parcel_ids_are_rejected(string parcelId, string expected) =>
        Assert.Contains(expected, Problem(TestData.Deal(parcelId)));

    [Fact]
    public void Swapped_coordinates_are_rejected() =>
        Assert.Contains("outside Florida", Problem(TestData.Deal("A1") with { Lat = -87.2, Lng = 30.4 }));

    [Fact]
    public void County_outside_scope_is_rejected() =>
        Assert.Contains("outside the run scope", Problem(TestData.Deal("A1", county: "Okaloosa")));

    [Fact]
    public void Bad_zip_enum_and_amounts_are_rejected()
    {
        Assert.Contains("zip", Problem(TestData.Deal("A1") with { Zip = "3250" }));
        Assert.Contains("exit", Problem(TestData.Deal("A1") with { Exit = "sell" }));
        Assert.Contains("compMethod", Problem(TestData.Deal("A1") with { CompMethod = "ZILLOW" }));
        Assert.Contains("negative", Problem(TestData.Deal("A1") with { Repairs = -1 }));
        Assert.Contains("stackScore", Problem(TestData.Deal("A1") with { StackScore = 101 }));
    }

    [Fact]
    public void Signals_are_required_and_checked()
    {
        Assert.Contains("at least one signal", Problem(TestData.Deal("A1") with { Signals = [] }));
        Assert.Contains("not recognized", Problem(TestData.Deal("A1") with { Signals = [TestData.Signal("rumor")] }));
        Assert.Contains("YYYY-MM-DD", Problem(TestData.Deal("A1") with { Signals = [TestData.Signal(date: "12/01/2026")] }));
    }

    [Fact]
    public void Open_outline_ring_is_rejected() =>
        Assert.Contains("closed", Problem(TestData.Deal("A1") with
        {
            Outline = [[-87.2130, 30.4580], [-87.2128, 30.4580], [-87.2128, 30.4582], [-87.2130, 30.4582]],
        }));

    [Fact]
    public void Duplicate_parcels_in_one_run_are_rejected()
    {
        var deals = Enumerable.Range(0, 20).Select(i => TestData.Deal($"P{i}")).Append(TestData.Deal("P0")).ToList();
        var report = Validator.Validate(TestData.Run("dup-run", deals));
        Assert.Single(report.Rejected);
        Assert.Contains("duplicate", report.Rejected[0].Reason);
        Assert.False(report.Refused);
    }

    [Fact]
    public void Run_is_refused_when_more_than_ten_percent_is_invalid()
    {
        var deals = Enumerable.Range(0, 8).Select(i => TestData.Deal($"P{i}"))
            .Concat(Enumerable.Range(0, 2).Select(i => TestData.Deal($"BAD{i}") with { Zip = "x" }));
        var report = Validator.Validate(TestData.Run("bad-run", deals));
        Assert.True(report.Refused);
        Assert.Contains("2 of 10", report.RefusalReason);
    }

    [Fact]
    public void Ten_percent_invalid_is_still_accepted()
    {
        var deals = Enumerable.Range(0, 9).Select(i => TestData.Deal($"P{i}")).Append(TestData.Deal("BAD") with { Zip = "x" });
        Assert.False(Validator.Validate(TestData.Run("ok-run", deals)).Refused);
    }

    [Fact]
    public void Envelope_errors_refuse_the_run()
    {
        var report = Validator.Validate(TestData.Run("r1", [TestData.Deal("A1")]) with { Schema = "v0" });
        Assert.True(report.Refused);
        Assert.Contains(report.EnvelopeErrors, e => e.Contains("schema"));
    }
}
