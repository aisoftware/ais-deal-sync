using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace AisDealFinder;

/// <summary>One parcel from the FL DOR Name-Address-Legal roll (FloridaPropertyUpdate), only the fields v0 uses.</summary>
public sealed record NalParcel
{
    public required string ParcelId { get; init; }
    public int CountyCode { get; init; }
    public int AssessmentYear { get; init; }
    public string DorUseCode { get; init; } = "";
    public decimal? JustValue { get; init; }
    /// <summary>Assessed value after the homestead cap.</summary>
    public decimal? AssessedValue { get; init; }
    /// <summary>The Tax Collector's account number (DOR ALT_KEY). Escambia fills it in; Santa Rosa leaves it empty.</summary>
    public string Account { get; init; } = "";
    public int? YearBuilt { get; init; }
    public int? LivingSqft { get; init; }
    public bool Homestead { get; init; }
    public string OwnerName { get; init; } = "";
    public string OwnerAddress { get; init; } = "";
    public string OwnerCity { get; init; } = "";
    public string OwnerState { get; init; } = "";
    public string SitusAddress { get; init; } = "";
    public string SitusCity { get; init; } = "";
    public string SitusZip { get; init; } = "";
    public IReadOnlyList<NalSale> Sales { get; init; } = [];

    /// <summary>DOR use codes v0 treats as housing: 1 single family, 2 mobile home, 4 condominium, 8 multifamily under 10 units.</summary>
    public static readonly HashSet<string> ResidentialUseCodes = ["1", "2", "4", "8"];
    public bool IsResidential => ResidentialUseCodes.Contains(DorUseCode);

    // Roll columns read by every source. Keep the SQL SELECT and the CSV reader on this one list.
    public static readonly string[] Columns =
    [
        "CO_NO", "PARCEL_ID", "ALT_KEY", "ASMNT_YR", "DOR_UC", "JV", "AV_HMSTD", "AV_NSD", "ACT_YR_BLT", "EFF_YR_BLT", "TOT_LVG_AREA", "EXMPT_01",
        "QUAL_CD1", "VI_CD1", "SALE_PRC1", "SALE_YR1", "SALE_MO1",
        "QUAL_CD2", "VI_CD2", "SALE_PRC2", "SALE_YR2", "SALE_MO2",
        "OWN_NAME", "OWN_ADDR1", "OWN_CITY", "OWN_STATE", "PHY_ADDR1", "PHY_CITY", "PHY_ZIPCD",
    ];

    public static NalParcel FromRow(Func<string, string?> get)
    {
        string S(string k) => Clean(get(k));
        return new NalParcel
        {
            ParcelId = S("PARCEL_ID"),
            Account = S("ALT_KEY"),
            AssessedValue = Dec(S("AV_HMSTD")) is > 0 and var h ? h : Dec(S("AV_NSD")),
            CountyCode = Int(S("CO_NO")) ?? 0,
            AssessmentYear = Int(S("ASMNT_YR")) ?? 0,
            DorUseCode = (Int(S("DOR_UC")) ?? -1).ToString(CultureInfo.InvariantCulture),
            JustValue = Dec(S("JV")),
            YearBuilt = Int(S("ACT_YR_BLT")) ?? Int(S("EFF_YR_BLT")),
            LivingSqft = Int(S("TOT_LVG_AREA")),
            Homestead = (Dec(S("EXMPT_01")) ?? 0) > 0,
            OwnerName = S("OWN_NAME"),
            OwnerAddress = S("OWN_ADDR1"),
            OwnerCity = S("OWN_CITY"),
            OwnerState = S("OWN_STATE"),
            SitusAddress = S("PHY_ADDR1"),
            SitusCity = S("PHY_CITY"),
            SitusZip = S("PHY_ZIPCD") is { Length: >= 5 } z ? z[..5] : "",
            Sales = new[] { Sale(S, "1"), Sale(S, "2") }.OfType<NalSale>().ToList(),
        };
    }

    private static NalSale? Sale(Func<string, string> s, string n)
    {
        var price = Dec(s($"SALE_PRC{n}"));
        var year = Int(s($"SALE_YR{n}"));
        if (price is null or <= 0 || year is null) return null;
        var month = Math.Clamp(Int(s($"SALE_MO{n}")) ?? 6, 1, 12);
        return new NalSale(new DateOnly(year.Value, month, 1), price.Value, Int(s($"QUAL_CD{n}")) ?? -1, s($"VI_CD{n}"));
    }

    /// <summary>The roll stores missing values as empty or the literal text NULL, and numbers as text.</summary>
    internal static string Clean(string? v) =>
        v is null || v.Equals("NULL", StringComparison.OrdinalIgnoreCase) ? "" : v.Trim();

    internal static int? Int(string v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? (int)decimal.Truncate(d) : null;

    internal static decimal? Dec(string v) =>
        decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}

/// <param name="Qualification">DOR sale qualification code: 1 and 2 are qualified arm's-length transfers.</param>
public sealed record NalSale(DateOnly Date, decimal Price, int Qualification, string VacantOrImproved)
{
    public bool IsQualifiedImproved => Qualification is 1 or 2 && VacantOrImproved.Equals("I", StringComparison.OrdinalIgnoreCase);
}

public interface INalSource
{
    Task<IReadOnlyList<NalParcel>> LoadAsync(int countyCode, CancellationToken ct);
}

/// <summary>Reads the roll from SQL Server on ais. Values are fetched as text, the way FloridaPropertyUpdate stores them.</summary>
public sealed class SqlServerNalSource(string connectionString, string table) : INalSource
{
    public async Task<IReadOnlyList<NalParcel>> LoadAsync(int countyCode, CancellationToken ct)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(table, @"^[A-Za-z0-9_\.\[\]]+$"))
            throw new ArgumentException($"Table name '{table}' contains characters that aren't allowed.");
        var cols = string.Join(", ", NalParcel.Columns.Select(c => $"CAST([{c}] AS nvarchar(200)) AS [{c}]"));
        // CO_NO is text in FloridaPropertyUpdate; compare as text so the index (if any) is used.
        var sql = $"SELECT {cols} FROM {table} WHERE LTRIM(RTRIM(CAST(CO_NO AS nvarchar(10)))) = @co";
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 600 };
        cmd.Parameters.AddWithValue("@co", countyCode.ToString(CultureInfo.InvariantCulture));
        var list = new List<NalParcel>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var ordinals = NalParcel.Columns.ToDictionary(c => c, r.GetOrdinal, StringComparer.OrdinalIgnoreCase);
        while (await r.ReadAsync(ct))
        {
            list.Add(NalParcel.FromRow(k => r.IsDBNull(ordinals[k]) ? null : r.GetString(ordinals[k])));
        }
        return list;
    }
}

/// <summary>Reads a CSV export of the roll (header row with DOR column names). Used for testing and one-off runs.</summary>
public sealed class CsvNalSource(string path) : INalSource
{
    public async Task<IReadOnlyList<NalParcel>> LoadAsync(int countyCode, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        var rows = Csv.Parse(text);
        if (rows.Count == 0) return [];
        var header = rows[0].Select(h => h.Trim().TrimStart('\uFEFF')).ToList();
        var index = header.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i, StringComparer.OrdinalIgnoreCase);
        var missing = NalParcel.Columns.Where(c => !index.ContainsKey(c)).ToList();
        if (missing.Count > 0) throw new InvalidDataException($"CSV is missing roll columns: {string.Join(", ", missing)}");
        return rows.Skip(1)
            .Where(row => row.Count == header.Count)
            .Select(row => NalParcel.FromRow(k => row[index[k]]))
            .Where(p => p.CountyCode == countyCode && p.ParcelId.Length > 0)
            .ToList();
    }
}

/// <summary>Minimal RFC 4180 CSV reader (quoted fields, doubled quotes, CRLF or LF).</summary>
public static class Csv
{
    public static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
                continue;
            }
            switch (c)
            {
                case '"': quoted = true; break;
                case ',': row.Add(field.ToString()); field.Clear(); break;
                case '\r': break;
                case '\n': row.Add(field.ToString()); field.Clear(); rows.Add(row); row = []; break;
                default: field.Append(c); break;
            }
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        return rows;
    }
}
