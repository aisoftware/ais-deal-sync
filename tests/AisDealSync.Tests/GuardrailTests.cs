using AisDealSync;
using Xunit;

namespace AisDealSync.Tests;

public class GuardrailTests
{
    [Fact]
    public void Sdf_confidence_is_capped_and_flagged()
    {
        var d = Guardrails.Apply(TestData.Deal("A") with { CompMethod = "SDF", Confidence = 0.95m });
        Assert.Equal(0.70m, d.Confidence);
        Assert.Contains(Guardrails.SdfFlag, d.ComplianceFlags);
        Assert.Equal("wholesale", d.Exit);
    }

    [Theory]
    [InlineData(2, 0.9)]
    [InlineData(5, 0.55)]
    public void Thin_evidence_forces_hold(int comps, double confidence)
    {
        var d = Guardrails.Apply(TestData.Deal("A") with { CompCount = comps, Confidence = (decimal)confidence, Exit = "flip" });
        Assert.Equal("hold", d.Exit);
    }

    [Fact]
    public void Homestead_in_foreclosure_gets_counsel_review_flag_even_if_input_omits_it()
    {
        var d = Guardrails.Apply(TestData.Deal("A") with { Homestead = true, ForeclosureStage = "lis_pendens", ComplianceFlags = [] });
        Assert.Contains(Guardrails.HomesteadForeclosureFlag, d.ComplianceFlags);
        Assert.Contains(Guardrails.ForeclosureFlag, d.ComplianceFlags);
    }

    [Fact]
    public void Probate_gets_mail_first_flag_and_flags_are_not_duplicated()
    {
        var d = Guardrails.Apply(TestData.Deal("A") with { Probate = true, ComplianceFlags = [Guardrails.ProbateFlag] });
        Assert.Single(d.ComplianceFlags, Guardrails.ProbateFlag);
    }

    [Fact]
    public void Clean_deal_is_unchanged()
    {
        var input = TestData.Deal("A");
        var d = Guardrails.Apply(input);
        Assert.Equal(input.Exit, d.Exit);
        Assert.Equal(input.Confidence, d.Confidence);
        Assert.Empty(d.ComplianceFlags);
    }
}
