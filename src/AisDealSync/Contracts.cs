using System.Text.Json;
using System.Text.Json.Serialization;

namespace AisDealSync;

/// <summary>shortlist.v1 run envelope (AIS-SPEC-SYNC-001 §3).</summary>
public sealed record Shortlist
{
    public const string SchemaId = "ais.dealdesk.shortlist/v1";

    public string Schema { get; init; } = "";
    public string RunKey { get; init; } = "";
    public DateTimeOffset GeneratedAt { get; init; }
    public string Source { get; init; } = "";
    public RunScope Scope { get; init; } = new();
    public bool Complete { get; init; }
    public List<DealInput> Deals { get; init; } = [];
    public List<Resolution> Resolved { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static Shortlist Load(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<Shortlist>(stream, Json)
               ?? throw new InvalidDataException("Shortlist file is empty.");
    }
}

public sealed record RunScope
{
    public List<string> Counties { get; init; } = [];
}

public sealed record Resolution
{
    public int CountyCode { get; init; }
    public string ParcelId { get; init; } = "";
    public string Reason { get; init; } = "";
}

public sealed record SignalInput
{
    public string Type { get; init; } = "";
    public string Source { get; init; } = "";
    public string SourceDate { get; init; } = "";
    public string Detail { get; init; } = "";
    public decimal Weight { get; init; }
}

public sealed record DealInput
{
    public int CountyCode { get; init; }
    public string ParcelId { get; init; } = "";
    public string County { get; init; } = "";
    public int Wave { get; init; }
    public string Address { get; init; } = "";
    public string City { get; init; } = "";
    public string Zip { get; init; } = "";
    public string OwnerName { get; init; } = "";
    public string? MailingState { get; init; }
    public bool Homestead { get; init; }
    public int? YearBuilt { get; init; }
    public int? LivingSqft { get; init; }
    public decimal? JustValue { get; init; }
    public string? FloodZone { get; init; }
    public double Lat { get; init; }
    public double Lng { get; init; }
    public List<double[]>? Outline { get; init; }
    public decimal StackScore { get; init; }
    public decimal Confidence { get; init; }
    public string ForeclosureStage { get; init; } = "none";
    public decimal DelinquentAmount { get; init; }
    public int CertificateAgeYears { get; init; }
    public bool Probate { get; init; }
    public int CodeCases { get; init; }
    public decimal Arv { get; init; }
    public int CompCount { get; init; }
    public string CompMethod { get; init; } = "";
    public string RepairTier { get; init; } = "";
    public decimal Repairs { get; init; }
    public decimal Encumbrances { get; init; }
    public decimal HoldingCosts { get; init; }
    public decimal InsuranceCarry { get; init; }
    public decimal Mao { get; init; }
    public decimal ContractPrice { get; init; }
    public decimal WholesaleFee { get; init; }
    public string Exit { get; init; } = "";
    public List<string> ComplianceFlags { get; init; } = [];
    public List<SignalInput> Signals { get; init; } = [];

    /// <summary>Stored parcel key: {countyCode}-{parcelId}.</summary>
    [JsonIgnore] public string ParcelKey => Keys.Parcel(CountyCode, ParcelId);

    /// <summary>Stable DealDesk deal id: fl-{countyCode}-{parcelId}.</summary>
    [JsonIgnore] public string DealId => Keys.Deal(CountyCode, ParcelId);
}

public static class Keys
{
    public static string Parcel(int countyCode, string parcelId) => $"{countyCode}-{parcelId.Trim()}";
    public static string Deal(int countyCode, string parcelId) => $"fl-{countyCode}-{parcelId.Trim()}";
}
