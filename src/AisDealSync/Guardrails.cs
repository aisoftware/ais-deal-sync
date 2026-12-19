namespace AisDealSync;

/// <summary>
/// Compliance guardrails the publisher enforces whatever the input says (AIS-SPEC-SYNC-001 §4.2).
/// Wording matches the flags DealDesk already shows.
/// </summary>
public static class Guardrails
{
    public const decimal SdfConfidenceCap = 0.70m;
    public const int MinComps = 3;
    public const decimal MinConfidence = 0.60m;

    public const string HomesteadForeclosureFlag = "Homestead in foreclosure: s. 501.1377 counsel review before any offer";
    public const string ProbateFlag = "Probate: mail-first, address the personal representative";
    public const string ForeclosureFlag = "Foreclosure: mail-first, no implied court or lender affiliation";
    public const string SdfFlag = "SDF comps: confidence capped at 0.7";

    public static DealInput Apply(DealInput d)
    {
        var confidence = d.CompMethod == "SDF" ? Math.Min(d.Confidence, SdfConfidenceCap) : d.Confidence;
        var exit = d.CompCount < MinComps || confidence < MinConfidence ? "hold" : d.Exit;

        var flags = new List<string>();
        void Add(string f) { if (!string.IsNullOrWhiteSpace(f) && !flags.Contains(f)) flags.Add(f.Trim()); }
        foreach (var f in d.ComplianceFlags) Add(f);
        var inForeclosure = d.ForeclosureStage != "none";
        if (d.Homestead && inForeclosure) Add(HomesteadForeclosureFlag);
        if (d.Probate) Add(ProbateFlag);
        if (inForeclosure) Add(ForeclosureFlag);
        if (d.CompMethod == "SDF") Add(SdfFlag);

        return d with { Confidence = confidence, Exit = exit, ComplianceFlags = flags };
    }
}
