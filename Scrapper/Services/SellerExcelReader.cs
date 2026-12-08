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

        // Columns are located by header text so both the old 5-column layout and the new one are read.
        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var colCount = ws.Dimension?.Columns ?? 0;
        for (int c = 1; c <= colCount; c++)
        {
            var h = ws.Cells[1, c].Value?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(h)) cols[h] = c;
        }
        int Col(string name, int fallback) => cols.TryGetValue(name, out var c) ? c : fallback;
        int cSeller = Col("Satıcı", 1), cStore = Col("Mağaza Adı", 2), cCount = Col("Ürün Sayısı", 3),
            cStatus = Col("Durum", 4), cUrl = Col("Mağaza URL", 5);
        int cScore = Col("Satıcı Puanı", 0), cRating = Col("Ürün Puan Ort.", 0), cSource = Col("Kaynak", 0), cOld = Col("Eski Ürün Sayısı", 0);

        string? Text(int row, int col) => col > 0 ? ws.Cells[row, col].Value?.ToString()?.Trim() : null;
        decimal? Dec(int row, int col)
        {
            var t = Text(row, col);
            return !string.IsNullOrEmpty(t) && decimal.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
        }

        var rows = ws.Dimension?.Rows ?? 0;
        for (int row = 2; row <= rows; row++)
        {
            var seller = Text(row, cSeller);
            var status = Text(row, cStatus) ?? "";
            if (string.IsNullOrWhiteSpace(seller) || !status.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!int.TryParse(Convert.ToString(ws.Cells[row, cCount].Value, System.Globalization.CultureInfo.InvariantCulture), out var count))
                continue;

            map[seller] = new SellerProductCountResult
            {
                Seller = seller,
                StoreName = Text(row, cStore),
                ProductCount = count,
                Status = status,
                StoreUrl = Text(row, cUrl),
                SellerScore = Dec(row, cScore),
                RatingAverage = Dec(row, cRating),
                Source = Text(row, cSource),
                OldProductCount = Dec(row, cOld) is { } o ? (int)o : null
            };
        }

        return map;
    }
}