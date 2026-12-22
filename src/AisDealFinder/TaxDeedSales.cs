using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace AisDealFinder;

/// <param name="CertificateYear">Year the oldest certificate behind the sale was issued, from the clerk's case number.</param>
/// <param name="Status">Empty while the sale is still on. The clerk writes REDEEMED, SOLD and so on once it isn't.</param>
public sealed record TaxDeedSale(string ParcelId, string Account, int? CertificateYear, DateOnly SaleDate, string Status,
    decimal OpeningBid, string Address, string FileNumber);

/// <summary>
/// Upcoming Escambia tax deed sales from the Clerk of Court's own public pages. One page lists the dates, one page per date
/// lists the properties, so a weekly run reads about seven pages, two seconds apart. A refusal is reported, never worked around.
/// Santa Rosa publishes its sales only on RealAuction, whose terms bar automated reading, so it has no fetcher.
/// </summary>
public sealed partial class TaxDeedSales(HttpClient http, TimeSpan pause)
{
    public const string Site = "https://public.escambiaclerk.com/taxsale/";
    public const string UserAgent = "AisDealFinder/1.0 (+https://www.thinkai.com)";

    public async Task<List<TaxDeedSale>> FetchAsync(DateOnly asOf, CancellationToken ct)
    {
        var dates = ParseDates(await GetAsync("taxsaledates.asp", ct), asOf);
        if (dates.Count == 0) throw new InvalidDataException("The clerk's page lists no upcoming tax deed sale dates.");
        var all = new List<TaxDeedSale>();
        foreach (var d in dates)
        {
            await Task.Delay(pause, ct);
            all.AddRange(ParseSales(await GetAsync($"taxsaleMobile.asp?saledate={d.Month}/{d.Day}/{d.Year}", ct)));
        }
        return all;
    }

    private async Task<string> GetAsync(string page, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Site + page);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var res = await http.SendAsync(req, ct);
        // Cloudflare's way of asking for a person. A program shouldn't answer it.
        if (res.Headers.Contains("cf-mitigated")) throw new HttpRequestException("the clerk's site asked for a browser check, which only a person can pass");
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"The clerk's site returned {(int)res.StatusCode} for {page}.");
        return await res.Content.ReadAsStringAsync(ct);
    }

    public const string PagesFolder = "clerk-pages";
    private const int PageDays = 14;

    /// <summary>
    /// Sale pages a person saved from the browser, for when the site won't serve a program. Null when there are none.
    /// If one sale date was saved twice, the newer copy counts. The list is only as fresh as its oldest page.
    /// </summary>
    internal static (DateOnly From, List<TaxDeedSale> Sales)? ReadSavedPages(string records, DateOnly asOf)
    {
        var folder = Path.Combine(records, PagesFolder);
        if (!Directory.Exists(folder)) return null;
        var newest = new Dictionary<DateOnly, (DateTime Saved, List<TaxDeedSale> Sales)>();
        foreach (var path in Directory.GetFiles(folder).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".html" or ".htm"))
        {
            var saved = File.GetLastWriteTime(path);
            if (asOf.DayNumber - DateOnly.FromDateTime(saved).DayNumber > PageDays) continue;
            List<TaxDeedSale> sales;
            try { sales = ParseSales(File.ReadAllText(path)); }
            catch (InvalidDataException ex) { throw new InvalidDataException($"{Path.GetFileName(path)}: {ex.Message}"); }
            foreach (var g in sales.GroupBy(s => s.SaleDate))
                if (!newest.TryGetValue(g.Key, out var had) || saved > had.Saved) newest[g.Key] = (saved, g.ToList());
        }
        return newest.Count == 0 ? null
            : (DateOnly.FromDateTime(newest.Values.Min(v => v.Saved)), newest.OrderBy(n => n.Key).SelectMany(n => n.Value.Sales).ToList());
    }

    internal static List<DateOnly> ParseDates(string html, DateOnly asOf) =>
        SaleDateLink().Matches(html)
            .Select(m => DateOnly.TryParseExact(m.Groups[1].Value, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : default)
            .Where(d => d >= asOf).Distinct().Order().ToList();

    internal static List<TaxDeedSale> ParseSales(string html)
    {
        var doc = new HtmlParser().ParseDocument(html);
        // The page nests tables for layout; the one that matters has these two headings in its own first row.
        foreach (var table in doc.QuerySelectorAll("table").OfType<IHtmlTableElement>())
        {
            var rows = table.Rows.ToList();
            var head = rows.FindIndex(r => Headings(r) is var h && h.Contains("reference") && h.Contains("opening bid amount"));
            if (head < 0) continue;
            var headings = Headings(rows[head]);
            int Col(string name) => headings.IndexOf(name) is >= 0 and var i ? i
                : throw new InvalidDataException($"The clerk's sale table no longer has a '{name}' column.");
            int parcel = Col("reference"), account = Col("account"), date = Col("sales date"), status = Col("status"), bid = Col("opening bid amount"),
                address = Col("property address"), file = Col("clerk file #");
            var sales = new List<TaxDeedSale>();
            foreach (var row in rows.Skip(head + 1).Where(r => r.Cells.Length >= headings.Count - 1))
            {
                string Text(int i) => i < row.Cells.Length ? Flat(row.Cells[i].TextContent) : "";
                if (Text(parcel).Length == 0) continue;
                if (!Fields.Date(Text(date), out var on)) throw new InvalidDataException($"The clerk's sale table has an unreadable date: '{Text(date)}'.");
                var year = CaseYear().Match(row.InnerHtml);
                sales.Add(new TaxDeedSale(Text(parcel), Text(account), year.Success ? int.Parse(year.Groups[1].Value, CultureInfo.InvariantCulture) : null,
                    on, Text(status), Fields.Money(Text(bid)) ?? 0, Text(address), Text(file)));
            }
            return sales;
        }
        throw new InvalidDataException("The clerk's page has no tax deed sale table. The site may have changed or refused the request.");
    }

    private static List<string> Headings(IHtmlTableRowElement r) => r.Cells.Select(c => Flat(string.Join(' ', c.GetDescendants().OfType<IText>().Select(t => t.Data))).ToLowerInvariant()).ToList();
    private static string Flat(string s) => Spaces().Replace(s, " ").Trim();

    /// <summary>Saves the week's list in the records folder, where it is read like any other county file.</summary>
    public static string Save(string folder, DateOnly asOf, IReadOnlyList<TaxDeedSale> sales)
    {
        Directory.CreateDirectory(folder);
        static string Q(string s) => $"\"{s.Replace("\"", "\"\"")}\"";
        var sb = new StringBuilder("Parcel ID,Account,Certificate Year,Sale Date,Status,Opening Bid,Property Address,File\n");
        foreach (var s in sales)
            sb.Append(CultureInfo.InvariantCulture, $"{Q(s.ParcelId)},{Q(s.Account)},{s.CertificateYear},{s.SaleDate:yyyy-MM-dd},{Q(s.Status)},{s.OpeningBid},{Q(s.Address)},{Q(s.FileNumber)}\n");
        var path = Path.Combine(folder, $"escambia-tax-deed-sales-{asOf:yyyy-MM-dd}.csv");
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    [GeneratedRegex(@"saledate=(\d{1,2}/\d{1,2}/\d{4})", RegexOptions.IgnoreCase)] private static partial Regex SaleDateLink();
    [GeneratedRegex(@"case=(\d{4})_TD_", RegexOptions.IgnoreCase)] private static partial Regex CaseYear();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}

/// <summary>Reads the dates and amounts county files use.</summary>
internal static class Fields
{
    private static readonly string[] Dates =
        ["yyyy-MM-dd", "M/d/yyyy", "MM/dd/yyyy", "M-d-yyyy", "MMM d yyyy", "MMM d, yyyy", "yyyyMMdd", "M/d/yyyy h:mm:ss tt", "M/d/yyyy h:mm tt", "M/d/yyyy H:mm", "yyyy-MM-dd HH:mm:ss"];

    public static bool Date(string s, out DateOnly d)
    {
        var ok = DateTime.TryParseExact(s.Trim(), Dates, CultureInfo.InvariantCulture, DateTimeStyles.AllowInnerWhite, out var t);
        d = DateOnly.FromDateTime(t);
        return ok;
    }

    public static decimal? Money(string s) =>
        decimal.TryParse(s.Replace("*", "").Replace("$", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
}
