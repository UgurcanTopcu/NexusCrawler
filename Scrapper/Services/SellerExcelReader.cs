using OfficeOpenXml;
using C = Scrapper.Services.HepsiburadaSellerProductCountService.Columns;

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
    /// Reads a previous result/checkpoint workbook. Columns are found by their header titles, so both the old
    /// 5-column layout and the current one (with ratings, Yöntem, Eşleşme, Detay) work.
    /// Returns the rows that can be skipped on a re-run, plus how many "OK" rows were rejected for re-checking.
    /// An OK row is trusted only when it has a numeric count, a seller rating, a single-line store name that
    /// matches the seller (exact / generic-word difference) or was AI-confirmed, and no "kontrol et" note.
    /// </summary>
    public static (Dictionary<string, SellerProductCountResult> Trusted, int Recheck) ReadPreviousResults(Stream excelStream)
    {
        var map = new Dictionary<string, SellerProductCountResult>(StringComparer.OrdinalIgnoreCase);
        var recheck = 0;

        using var package = new ExcelPackage(excelStream);
        var ws = package.Workbook.Worksheets.FirstOrDefault();
        if (ws == null || ws.Dimension == null) return (map, 0);

        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int c = 1; c <= ws.Dimension.Columns; c++)
        {
            var h = ws.Cells[1, c].Value?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(h) && !cols.ContainsKey(h)) cols[h] = c;
        }
        int Col(string name, int fallback = -1) => cols.TryGetValue(name, out var c) ? c : fallback;
        string? Cell(int row, int col) => col > 0 ? ws.Cells[row, col].Value?.ToString()?.Trim() : null;

        // the old layout without headers we know falls back to A/B/C/D/E
        int cSeller = Col(C.Seller, 1), cStore = Col(C.StoreName, 2), cCount = Col(C.ProductCount, 3);
        int cStatus = Col(C.Status, cols.Count <= 5 ? 4 : -1), cUrl = Col(C.StoreUrl, cols.Count <= 5 ? 5 : -1);
        int cRating = Col(C.SellerRating), cRatingCount = Col(C.SellerRatingCount), cProdAvg = Col(C.ProductRatingAvg);
        int cMethod = Col(C.Method), cMatch = Col(C.MatchType), cDetail = Col(C.Detail);
        if (cStatus < 0) return (map, 0);

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        static double? Num(string? s) =>
            double.TryParse(s?.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

        for (int row = 2; row <= ws.Dimension.Rows; row++)
        {
            var seller = Cell(row, cSeller);
            var status = Cell(row, cStatus) ?? "";
            if (string.IsNullOrWhiteSpace(seller) || !status.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
                continue;

            var storeName = cStore > 0 ? ws.Cells[row, cStore].Value?.ToString() : null; // untrimmed: keep line breaks visible
            var matchType = Cell(row, cMatch);
            var countOk = int.TryParse(Convert.ToString(ws.Cells[row, cCount].Value, inv), out var count);
            var rating = Num(Cell(row, cRating));

            var nameOk = matchType == HepsiburadaSellerProductCountService.MatchAiConfirmed
                         || SellerNameMatcher.IsTrusted(SellerNameMatcher.Classify(seller, storeName));
            var suspicious = !countOk
                             || !rating.HasValue                               // no rating yet: fetch it
                             || status.Contains("kontrol", StringComparison.OrdinalIgnoreCase)
                             || !nameOk;                                       // also catches multi-line names
            if (suspicious) { recheck++; continue; }

            map[seller] = new SellerProductCountResult
            {
                Seller = seller,
                StoreName = storeName?.Trim(),
                ProductCount = count,
                SellerRating = rating,
                SellerRatingCount = (int?)Num(Cell(row, cRatingCount)),
                ProductRatingAvg = Num(Cell(row, cProdAvg)),
                Status = status,
                StoreUrl = Cell(row, cUrl),
                Method = Cell(row, cMethod) is { Length: > 0 } m ? m : HepsiburadaSellerProductCountService.MethodPrevious,
                MatchType = matchType is { Length: > 0 } ? matchType : SellerNameMatcher.Label(SellerNameMatcher.Classify(seller, storeName)),
                Detail = Cell(row, cDetail) is { Length: > 0 } d ? d : "Önceki çalışmadan alındı"
            };
        }

        return (map, recheck);
    }
}