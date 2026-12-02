using OfficeOpenXml;

namespace Scrapper.Services;

/// <summary>
/// Reads the seller name list out of an uploaded workbook: first worksheet, column A.
/// </summary>
public static class SellerExcelReader
{
    private static readonly string[] HeaderValues = { "satıcı", "satici", "seller", "mağaza", "magaza", "store", "satıcı adı" };

    /// <summary>
    /// Skips a header row, blank cells and duplicate names (case-insensitive, order preserved).
    /// Exceptions are not swallowed so an unreadable workbook doesn't look like an empty one.
    /// </summary>
    public static List<string> ReadSellers(Stream excelStream)
    {
        var sellers = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var package = new ExcelPackage(excelStream);
        var worksheet = package.Workbook.Worksheets.FirstOrDefault();
        if (worksheet == null)
            return sellers;

        var rowCount = worksheet.Dimension?.Rows ?? 0;
        int startRow = 1;
        var firstCell = worksheet.Cells[1, 1].Value?.ToString()?.Trim().ToLowerInvariant() ?? "";
        if (HeaderValues.Contains(firstCell))
            startRow = 2;

        for (int row = startRow; row <= rowCount; row++)
        {
            var name = worksheet.Cells[row, 1].Value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (seen.Add(name))
                sellers.Add(name);
        }

        return sellers;
    }

    /// <summary>
    /// Reads a previous result/checkpoint workbook written by this tool
    /// (A Satıcı | B Mağaza Adı | C Ürün Sayısı | D Durum | E Mağaza URL) and returns only the rows
    /// whose Durum starts with "OK" and that have a numeric count - those can be skipped on a re-run.
    /// </summary>
    public static Dictionary<string, SellerProductCountResult> ReadPreviousResults(Stream excelStream)
    {
        var map = new Dictionary<string, SellerProductCountResult>(StringComparer.OrdinalIgnoreCase);

        using var package = new ExcelPackage(excelStream);
        var ws = package.Workbook.Worksheets.FirstOrDefault();
        if (ws == null) return map;

        var rows = ws.Dimension?.Rows ?? 0;
        for (int row = 2; row <= rows; row++)
        {
            var seller = ws.Cells[row, 1].Value?.ToString()?.Trim();
            var status = ws.Cells[row, 4].Value?.ToString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(seller) || !status.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!int.TryParse(Convert.ToString(ws.Cells[row, 3].Value, System.Globalization.CultureInfo.InvariantCulture), out var count))
                continue;

            map[seller] = new SellerProductCountResult
            {
                Seller = seller,
                StoreName = ws.Cells[row, 2].Value?.ToString(),
                ProductCount = count,
                Status = status,
                StoreUrl = ws.Cells[row, 5].Value?.ToString()
            };
        }

        return map;
    }
}