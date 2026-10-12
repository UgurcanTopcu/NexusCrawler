using OfficeOpenXml;
using OfficeOpenXml.Drawing.Chart;
using OfficeOpenXml.Style;
using Scrapper.Models;
using System.Drawing;

namespace Scrapper.Services;

/// <summary>
/// Analysis workbook for the bulk keyword ("search by name") mode.
///
/// The keyword scraper stamps every product with its search term in
/// <see cref="AkakceProductInfo.CategoryName"/>, so the search term is the grouping key for
/// every sheet here. The workbook leads with a dashboard, then drills into seller/merchant
/// intelligence and brand share, then gives one sheet per search term.
///
/// Price maths always comes from <see cref="AkakceSellerInfo.Price"/> (numeric) - the
/// LowestPrice/HighestPrice fields on the product are display strings ("54.999,00 TL").
/// </summary>
public class AkakceKeywordSearchExcelExporter
{
    private const int TOP_N = 10;
    private const string UnknownLabel = "Unknown";

    private static readonly Color HeaderBlue = Color.FromArgb(31, 78, 121);
    private static readonly Color HeaderGreen = Color.FromArgb(14, 100, 55);
    private static readonly Color HeaderOrange = Color.FromArgb(191, 143, 0);
    private static readonly Color HeaderPurple = Color.FromArgb(155, 89, 182);
    private static readonly Color HeaderRed = Color.FromArgb(146, 43, 33);
    private static readonly Color RowAlt = Color.FromArgb(242, 242, 242);
    private static readonly Color GoodBg = Color.FromArgb(198, 239, 206);
    private static readonly Color BadBg = Color.FromArgb(255, 199, 206);
    private static readonly Color WarnBg = Color.FromArgb(255, 235, 156);
    private static readonly Color BestRowBg = Color.FromArgb(226, 239, 218);
    private static readonly Color KpiLabelBg = Color.FromArgb(222, 235, 247);

    /// <summary>
    /// Build the full keyword-analysis workbook. Throws when there is nothing to export so
    /// the caller's TryExport error path still surfaces in the SSE log.
    /// </summary>
    public void Export(List<AkakceProductInfo> products, string filePath)
    {
        if (products.Count == 0)
            throw new Exception("No products data to export");

        var rows = BuildProductRows(products);
        var listings = BuildListings(rows);
        var keywords = rows
            .Select(r => r.Keyword)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool multiKeyword = keywords.Count > 1;
        bool hasListings = listings.Count > 0;

        // EPPlus license already set in Program.cs
        using var package = new ExcelPackage();

        CreateDashboardSheet(package, rows, listings, keywords);
        CreateAllProductsSheet(package, rows);

        if (hasListings)
        {
            if (multiKeyword)
                CreateKeywordComparisonSheet(package, rows, listings, keywords);

            CreateSellerIntelligenceSheet(package, listings, keywords);

            if (multiKeyword)
                CreateSellerKeywordMatrixSheet(package, listings, keywords);

            CreateBrandShareSheet(package, rows, keywords);

            if (multiKeyword)
                CreateBrandKeywordMatrixSheet(package, rows, keywords);

            CreateAllListingsSheet(package, listings);
        }

        if (rows.Any(r => r.Product.HasVariants))
            CreateVariantsSheet(package, rows);

        package.SaveAs(new FileInfo(filePath));
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Internal model - flatten once, then every sheet is LINQ over these
    // ──────────────────────────────────────────────────────────────────────────

    /// <summary>One scraped product, with its search term, search rank and numeric price stats.</summary>
    private sealed class ProductRow
    {
        public string Keyword = string.Empty;
        public int SearchRank;
        public AkakceProductInfo Product = null!;

        /// <summary>All sellers, flattened across variants.</summary>
        public List<AkakceSellerInfo> Sellers = new();

        public decimal Cheapest;
        public decimal Highest;
        public decimal MedianPrice;
        public AkakceSellerInfo? CheapestSeller;
        public int FreeShippingCount;
        public int InStockCount;

        public string Brand => Clean(Product.Brand);
        public string ProductId => Product.ProductId;

        /// <summary>Highest/cheapest - 1, as a fraction. 0 when there is no usable price.</summary>
        public double Spread => Cheapest > 0 ? (double)((Highest - Cheapest) / Cheapest) : 0;
    }

    /// <summary>One seller offer on one product (or product variant).</summary>
    private sealed record Listing(
        string Keyword,
        int SearchRank,
        string ProductId,
        string ProductName,
        string VariantName,
        string ListingKey,
        string Brand,
        string ProductUrl,
        decimal ProductCheapest,
        AkakceSellerInfo Seller)
    {
        /// <summary>How much more than the cheapest offer on the same listing, as a fraction.</summary>
        public double Premium => ProductCheapest > 0 && Seller.Price > 0
            ? (double)((Seller.Price - ProductCheapest) / ProductCheapest)
            : 0;
    }

    private static List<ProductRow> BuildProductRows(List<AkakceProductInfo> products)
    {
        var rows = new List<ProductRow>(products.Count);
        var rankPerKeyword = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var product in products)
        {
            var keyword = Clean(product.CategoryName);
            rankPerKeyword.TryGetValue(keyword, out int rank);
            rankPerKeyword[keyword] = ++rank;

            var sellers = product.HasVariants
                ? product.Variants.SelectMany(v => v.Sellers).ToList()
                : product.Sellers.ToList();

            var prices = sellers.Where(s => s.Price > 0).Select(s => s.Price).ToList();

            rows.Add(new ProductRow
            {
                Keyword = keyword,
                SearchRank = rank,
                Product = product,
                Sellers = sellers,
                Cheapest = prices.Count > 0 ? prices.Min() : 0,
                Highest = prices.Count > 0 ? prices.Max() : 0,
                MedianPrice = Median(prices),
                CheapestSeller = sellers.Where(s => s.Price > 0).OrderBy(s => s.Price).FirstOrDefault(),
                FreeShippingCount = sellers.Count(s => s.FreeShipping),
                InStockCount = sellers.Count(s => s.InStock)
            });
        }

        return rows;
    }

    private static List<Listing> BuildListings(List<ProductRow> rows)
    {
        var listings = new List<Listing>();

        foreach (var row in rows.Where(r => r.Product.IsSuccess && !string.IsNullOrWhiteSpace(r.ProductId)))
        {
            var product = row.Product;

            if (product.HasVariants)
            {
                foreach (var variant in product.Variants)
                {
                    var variantPrices = variant.Sellers.Where(s => s.Price > 0).Select(s => s.Price).ToList();
                    decimal variantCheapest = variantPrices.Count > 0 ? variantPrices.Min() : 0;

                    foreach (var seller in variant.Sellers)
                    {
                        listings.Add(new Listing(
                            row.Keyword, row.SearchRank, product.ProductId, product.Name,
                            variant.VariantName, GetListingKey(product.ProductId, variant.VariantName),
                            row.Brand, product.ProductUrl, variantCheapest, seller));
                    }
                }

                continue;
            }

            foreach (var seller in product.Sellers)
            {
                listings.Add(new Listing(
                    row.Keyword, row.SearchRank, product.ProductId, product.Name,
                    string.Empty, GetListingKey(product.ProductId, null),
                    row.Brand, product.ProductUrl, row.Cheapest, seller));
            }
        }

        return listings;
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 1: Dashboard
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateDashboardSheet(
        ExcelPackage package,
        List<ProductRow> rows,
        List<Listing> listings,
        List<string> keywords)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F4CA Dashboard");

        ws.Cells[1, 1, 1, 8].Merge = true;
        ws.Cells[1, 1].Value = "Akakce Keyword Search - Analysis Summary";
        ws.Cells[1, 1].Style.Font.Size = 16;
        ws.Cells[1, 1].Style.Font.Bold = true;
        ws.Cells[1, 1].Style.Font.Color.SetColor(Color.White);
        ws.Cells[1, 1].Style.Fill.PatternType = ExcelFillStyle.Solid;
        ws.Cells[1, 1].Style.Fill.BackgroundColor.SetColor(HeaderBlue);
        ws.Cells[1, 1].Style.HorizontalAlignment = ExcelHorizontalAlignment.Center;
        ws.Row(1).Height = 26;

        ws.Cells[2, 1, 2, 8].Merge = true;
        ws.Cells[2, 1].Value = $"{keywords.Count} search term(s) - {rows.Count} product(s) - "
                             + $"{listings.Count} seller listing(s)";
        ws.Cells[2, 1].Style.Font.Italic = true;

        var allPrices = listings.Where(l => l.Seller.Price > 0).Select(l => l.Seller.Price).ToList();
        var productsWithPrice = rows.Where(r => r.Cheapest > 0).ToList();
        int succeeded = rows.Count(r => r.Product.IsSuccess);

        var kpis = new (string Label, object? Value, string? Format)[]
        {
            ("Report generated",        DateTime.Now.ToString("yyyy-MM-dd HH:mm"), null),
            ("Search terms",            keywords.Count,                            null),
            ("Products scraped",        rows.Count,                                null),
            ("Succeeded",               succeeded,                                 null),
            ("Failed",                  rows.Count - succeeded,                    null),
            ("Seller listings",         listings.Count,                            null),
            ("Unique sellers",          CountUniqueSellers(listings),              null),
            ("Unique marketplaces",     CountDistinct(listings.Select(l => l.Seller.Marketplace)), null),
            ("Unique brands",           CountDistinct(rows.Select(r => r.Brand)),  null),
            ("Lowest price seen",       allPrices.Count > 0 ? allPrices.Min() : 0, "#,##0.00"),
            ("Median price",            Median(allPrices),                         "#,##0.00"),
            ("Average price",           allPrices.Count > 0 ? allPrices.Average() : 0, "#,##0.00"),
            ("Highest price seen",      allPrices.Count > 0 ? allPrices.Max() : 0, "#,##0.00"),
            ("Avg sellers per product", rows.Count > 0 ? Math.Round(rows.Average(r => r.Sellers.Count), 2) : 0, "0.00"),
            ("Avg price spread",        productsWithPrice.Count > 0 ? productsWithPrice.Average(r => r.Spread) : 0, "0.0%")
        };

        int kpiRow = 4;
        foreach (var (label, value, format) in kpis)
        {
            ws.Cells[kpiRow, 1].Value = label;
            ws.Cells[kpiRow, 1].Style.Font.Bold = true;
            ws.Cells[kpiRow, 1].Style.Fill.PatternType = ExcelFillStyle.Solid;
            ws.Cells[kpiRow, 1].Style.Fill.BackgroundColor.SetColor(KpiLabelBg);
            ws.Cells[kpiRow, 2].Value = value;
            if (format != null)
                ws.Cells[kpiRow, 2].Style.Numberformat.Format = format;
            ws.Cells[kpiRow, 1, kpiRow, 2].Style.Border.BorderAround(ExcelBorderStyle.Thin);
            kpiRow++;
        }

        ws.Cells[kpiRow + 1, 1, kpiRow + 1, 8].Merge = true;
        ws.Cells[kpiRow + 1, 1].Value =
            "Tip: every data sheet is a filterable Excel table - click the 'Search Term' "
          + "dropdown to narrow any sheet to the keywords you care about.";
        ws.Cells[kpiRow + 1, 1].Style.Font.Italic = true;
        ws.Cells[kpiRow + 1, 1].Style.Font.Color.SetColor(HeaderBlue);

        // ── Three ranked tables side by side, each feeding a chart ────────────
        int tableRow = 21;

        var topSellers = listings
            .GroupBy(l => GetSellerIdentityKey(l.Seller), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: SellerDisplayName(g.First().Seller), Wins: g.Count(l => l.Seller.Rank == 1)))
            .OrderByDescending(x => x.Wins)
            .ThenBy(x => x.Name)
            .Take(TOP_N)
            .ToList();

        var topBrands = rows
            .GroupBy(r => r.Brand, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name)
            .Take(TOP_N)
            .ToList();

        // Every search term, not a top-N slice - this is the run's coverage map
        var perKeyword = keywords
            .Select(k => (Name: k, Count: rows.Count(r => KeywordEquals(r.Keyword, k))))
            .ToList();

        int sellerRows = WriteMiniTable(ws, tableRow, 1, "Top seller", "Cheapest-price wins", topSellers.Select(x => (x.Name, (double)x.Wins)), HeaderGreen, "0");
        int brandRows = WriteMiniTable(ws, tableRow, 4, "Top brand", "Products", topBrands.Select(x => (x.Name, (double)x.Count)), HeaderOrange, "0");
        int keywordRows = WriteMiniTable(ws, tableRow, 7, "Search term", "Products", perKeyword.Select(x => (x.Name, (double)x.Count)), HeaderPurple, "0");

        int chartRow = tableRow + Math.Max(sellerRows, Math.Max(brandRows, keywordRows)) + 2;

        AddBarChart(ws, "SellerWins", "Top sellers by cheapest-price wins",
            tableRow + 1, 1, 2, sellerRows, chartRow, 0);
        AddBarChart(ws, "TopBrands", "Top brands by product count",
            tableRow + 1, 4, 5, brandRows, chartRow, 8);
        AddBarChart(ws, "PerKeyword", "Products per search term",
            tableRow + 1, 7, 8, keywordRows, chartRow, 16);

        ws.Column(1).Width = 32;
        ws.Column(2).Width = 22;
        ws.Column(4).Width = 28;
        ws.Column(5).Width = 12;
        ws.Column(7).Width = 28;
        ws.Column(8).Width = 12;
    }

    /// <summary>
    /// Write a two-column ranked table at the given anchor. Returns the number of data rows.
    /// </summary>
    private static int WriteMiniTable(
        ExcelWorksheet ws,
        int row,
        int col,
        string labelHeader,
        string valueHeader,
        IEnumerable<(string Name, double Value)> data,
        Color headerColor,
        string numberFormat)
    {
        ws.Cells[row, col].Value = labelHeader;
        ws.Cells[row, col + 1].Value = valueHeader;
        StyleHeader(ws.Cells[row, col, row, col + 1], headerColor);

        int written = 0;
        foreach (var (name, value) in data)
        {
            int r = row + 1 + written;
            ws.Cells[r, col].Value = name;
            ws.Cells[r, col + 1].Value = value;
            ws.Cells[r, col + 1].Style.Numberformat.Format = numberFormat;
            if (written % 2 == 1)
            {
                ws.Cells[r, col, r, col + 1].Style.Fill.PatternType = ExcelFillStyle.Solid;
                ws.Cells[r, col, r, col + 1].Style.Fill.BackgroundColor.SetColor(RowAlt);
            }
            written++;
        }

        return written;
    }

    /// <summary>
    /// Native clustered-column chart over a label column and a value column.
    /// This is the workbook's only chart helper; EPPlus 7 supports it under the
    /// NonCommercial license already configured in Program.cs.
    /// </summary>
    private static void AddBarChart(
        ExcelWorksheet ws,
        string name,
        string title,
        int firstDataRow,
        int labelCol,
        int valueCol,
        int dataRows,
        int positionRow,
        int positionCol)
    {
        if (dataRows <= 0)
            return;

        int lastRow = firstDataRow + dataRows - 1;

        var chart = ws.Drawings.AddBarChart(name, eBarChartType.ColumnClustered);
        chart.Series.Add(
            ws.Cells[firstDataRow, valueCol, lastRow, valueCol],
            ws.Cells[firstDataRow, labelCol, lastRow, labelCol]);
        chart.Title.Text = title;
        chart.Legend.Remove();
        chart.SetPosition(positionRow, 0, positionCol, 0);
        chart.SetSize(460, 300);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 2: All Products
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateAllProductsSheet(ExcelPackage package, List<ProductRow> rows)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F4E6 All Products");

        var headers = new[]
        {
            "Search Term", "Search Rank", "Product ID", "Product Name", "Brand", "Akakce Category",
            "Seller Count", "Cheapest Price", "Median Price", "Highest Price", "Spread %",
            "Cheapest Seller", "Cheapest Marketplace", "Free Shipping Sellers", "In Stock Sellers",
            "Variants", "Image URL", "Akakce URL", "Scraped At", "Status"
        };

        WriteHeaders(ws, headers, HeaderBlue);

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var p = row.Product;
            int r = i + 2;

            ws.Cells[r, 1].Value = row.Keyword;
            ws.Cells[r, 2].Value = row.SearchRank;
            ws.Cells[r, 3].Value = p.ProductId;
            ws.Cells[r, 4].Value = p.Name;
            ws.Cells[r, 5].Value = row.Brand;
            ws.Cells[r, 6].Value = p.Category;
            ws.Cells[r, 7].Value = row.Sellers.Count;
            SetPriceCell(ws.Cells[r, 8], row.Cheapest);
            SetPriceCell(ws.Cells[r, 9], row.MedianPrice);
            SetPriceCell(ws.Cells[r, 10], row.Highest);
            SetPctCell(ws.Cells[r, 11], row.Spread);
            ws.Cells[r, 12].Value = row.CheapestSeller?.SellerName;
            ws.Cells[r, 13].Value = row.CheapestSeller?.Marketplace;
            ws.Cells[r, 14].Value = row.FreeShippingCount;
            ws.Cells[r, 15].Value = row.InStockCount;
            ws.Cells[r, 16].Value = p.Variants.Count;
            ws.Cells[r, 17].Value = p.ImageUrl;
            SetLink(ws.Cells[r, 18], p.ProductUrl, p.ProductUrl);
            ws.Cells[r, 19].Value = p.ScrapedAt.ToString("yyyy-MM-dd HH:mm");

            ws.Cells[r, 20].Value = p.IsSuccess ? "Success" : $"Error: {p.ErrorMessage}";
            ws.Cells[r, 20].Style.Font.Color.SetColor(p.IsSuccess ? Color.Green : Color.Red);

            if (!p.IsSuccess)
            {
                ws.Cells[r, 1, r, headers.Length].Style.Fill.PatternType = ExcelFillStyle.Solid;
                ws.Cells[r, 1, r, headers.Length].Style.Fill.BackgroundColor.SetColor(BadBg);
            }
        }

        Finish(ws, headers.Length, rows.Count + 1, freezeCol: 2, tableName: "tblProducts");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 3: Keyword Comparison
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateKeywordComparisonSheet(
        ExcelPackage package,
        List<ProductRow> rows,
        List<Listing> listings,
        List<string> keywords)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F500 Keyword Comparison");

        var headers = new[]
        {
            "Search Term", "Products", "Succeeded", "Failed", "Seller Listings",
            "Unique Sellers", "Unique Marketplaces", "Unique Brands",
            "Top Brand", "Top Brand Share %", "Top Seller",
            "Min Price", "Median Price", "Avg Price", "Max Price",
            "Avg Sellers/Product", "Avg Spread %", "Search URL"
        };

        WriteHeaders(ws, headers, HeaderBlue);

        int medianCol = 13;
        var medians = new List<(int Row, decimal Median)>();

        for (int i = 0; i < keywords.Count; i++)
        {
            var keyword = keywords[i];
            int r = i + 2;

            var kwRows = rows.Where(x => KeywordEquals(x.Keyword, keyword)).ToList();
            var kwListings = listings.Where(l => KeywordEquals(l.Keyword, keyword)).ToList();
            var prices = kwListings.Where(l => l.Seller.Price > 0).Select(l => l.Seller.Price).ToList();
            var withPrice = kwRows.Where(x => x.Cheapest > 0).ToList();

            var topBrand = kwRows
                .GroupBy(x => x.Brand, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .FirstOrDefault();

            var topSeller = kwListings
                .GroupBy(l => GetSellerIdentityKey(l.Seller), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count(l => l.Seller.Rank == 1))
                .ThenByDescending(g => CountDistinct(g.Select(l => l.ProductId)))
                .FirstOrDefault();

            decimal median = Median(prices);
            medians.Add((r, median));

            ws.Cells[r, 1].Value = keyword;
            ws.Cells[r, 2].Value = kwRows.Count;
            ws.Cells[r, 3].Value = kwRows.Count(x => x.Product.IsSuccess);
            ws.Cells[r, 4].Value = kwRows.Count(x => !x.Product.IsSuccess);
            ws.Cells[r, 5].Value = kwListings.Count;
            ws.Cells[r, 6].Value = CountUniqueSellers(kwListings);
            ws.Cells[r, 7].Value = CountDistinct(kwListings.Select(l => l.Seller.Marketplace));
            ws.Cells[r, 8].Value = CountDistinct(kwRows.Select(x => x.Brand));
            ws.Cells[r, 9].Value = topBrand?.Key;
            SetPctCell(ws.Cells[r, 10], topBrand != null && kwRows.Count > 0
                ? (double)topBrand.Count() / kwRows.Count
                : 0);
            ws.Cells[r, 11].Value = topSeller != null ? SellerDisplayName(topSeller.First().Seller) : null;
            SetPriceCell(ws.Cells[r, 12], prices.Count > 0 ? prices.Min() : 0);
            SetPriceCell(ws.Cells[r, medianCol], median);
            SetPriceCell(ws.Cells[r, 14], prices.Count > 0 ? prices.Average() : 0);
            SetPriceCell(ws.Cells[r, 15], prices.Count > 0 ? prices.Max() : 0);
            ws.Cells[r, 16].Value = kwRows.Count > 0 ? Math.Round(kwRows.Average(x => x.Sellers.Count), 2) : 0;
            ws.Cells[r, 16].Style.Numberformat.Format = "0.00";
            SetPctCell(ws.Cells[r, 17], withPrice.Count > 0 ? withPrice.Average(x => x.Spread) : 0);
            SetLink(ws.Cells[r, 18], KeywordSearchUrl(kwRows, keyword), KeywordSearchUrl(kwRows, keyword));
        }

        // Flag the cheapest and most expensive search term by median price
        var ranked = medians.Where(m => m.Median > 0).OrderBy(m => m.Median).ToList();
        if (ranked.Count > 1)
        {
            FillCell(ws.Cells[ranked[0].Row, medianCol], GoodBg);
            FillCell(ws.Cells[ranked[^1].Row, medianCol], BadBg);
        }

        Finish(ws, headers.Length, keywords.Count + 1, tableName: "tblKeywords");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 4: Seller Intelligence
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateSellerIntelligenceSheet(
        ExcelPackage package,
        List<Listing> listings,
        List<string> keywords)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F3EA Seller Intelligence");

        ws.Cells[1, 1, 1, 10].Merge = true;
        ws.Cells[1, 1].Value = "Seller / merchant intelligence";
        ws.Cells[1, 1].Style.Font.Size = 14;
        ws.Cells[1, 1].Style.Font.Bold = true;
        ws.Cells[1, 1].Style.Font.Color.SetColor(Color.White);
        FillCell(ws.Cells[1, 1], HeaderGreen);

        ws.Cells[2, 1, 2, 10].Merge = true;
        ws.Cells[2, 1].Value = "Win = this seller held the cheapest offer on a listing. "
                             + "Avg Premium = how much above the cheapest offer this seller typically sits (0% = always cheapest).";
        ws.Cells[2, 1].Style.Font.Italic = true;

        var headers = new[]
        {
            "Marketplace", "Seller Name", "Keywords Present", "Keyword List",
            "Products Covered", "Listings", "Wins (Rank 1)", "Win Rate %",
            "Avg Rank", "Best Rank", "Avg Price", "Min Price", "Max Price",
            "Avg Premium vs Cheapest %", "Unique Brands", "Brand List",
            "Free Shipping %", "In Stock %"
        };

        const int headerRow = 4;
        WriteHeaders(ws, headers, HeaderGreen, headerRow);

        var groups = listings
            .GroupBy(l => GetSellerIdentityKey(l.Seller), StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Sample = g.First().Seller,
                Rows = g.ToList(),
                Wins = g.Count(l => l.Seller.Rank == 1),
                Products = CountDistinct(g.Select(l => l.ProductId))
            })
            .OrderByDescending(x => x.Wins)
            .ThenByDescending(x => x.Products)
            .ThenBy(x => SellerDisplayName(x.Sample))
            .ToList();

        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            int r = headerRow + 1 + i;

            var prices = g.Rows.Where(l => l.Seller.Price > 0).Select(l => l.Seller.Price).ToList();
            var premiums = g.Rows.Where(l => l.ProductCheapest > 0 && l.Seller.Price > 0).Select(l => l.Premium).ToList();
            var ranks = g.Rows.Select(l => l.Seller.Rank).Where(x => x > 0).ToList();
            var brands = g.Rows.Select(l => l.Brand).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(b => b).ToList();
            var kwList = keywords.Where(k => g.Rows.Any(l => KeywordEquals(l.Keyword, k))).ToList();

            double winRate = g.Rows.Count > 0 ? (double)g.Wins / g.Rows.Count : 0;
            double avgPremium = premiums.Count > 0 ? premiums.Average() : 0;

            ws.Cells[r, 1].Value = Clean(g.Sample.Marketplace);
            ws.Cells[r, 2].Value = Clean(g.Sample.SellerName);
            ws.Cells[r, 3].Value = kwList.Count;
            ws.Cells[r, 4].Value = Join(kwList);
            ws.Cells[r, 5].Value = g.Products;
            ws.Cells[r, 6].Value = g.Rows.Count;
            ws.Cells[r, 7].Value = g.Wins;
            SetPctCell(ws.Cells[r, 8], winRate);
            ws.Cells[r, 9].Value = GetAverageRank(ranks);
            ws.Cells[r, 9].Style.Numberformat.Format = "0.00";
            ws.Cells[r, 10].Value = ranks.Count > 0 ? ranks.Min() : 0;
            SetPriceCell(ws.Cells[r, 11], prices.Count > 0 ? prices.Average() : 0);
            SetPriceCell(ws.Cells[r, 12], prices.Count > 0 ? prices.Min() : 0);
            SetPriceCell(ws.Cells[r, 13], prices.Count > 0 ? prices.Max() : 0);
            SetPctCell(ws.Cells[r, 14], avgPremium);
            ws.Cells[r, 15].Value = brands.Count;
            ws.Cells[r, 16].Value = Join(brands);
            SetPctCell(ws.Cells[r, 17], g.Rows.Count > 0 ? (double)g.Rows.Count(l => l.Seller.FreeShipping) / g.Rows.Count : 0);
            SetPctCell(ws.Cells[r, 18], g.Rows.Count > 0 ? (double)g.Rows.Count(l => l.Seller.InStock) / g.Rows.Count : 0);

            if (i % 2 == 1)
                FillCell(ws.Cells[r, 1, r, headers.Length], RowAlt);

            if (winRate >= 0.25)
                FillCell(ws.Cells[r, 8], GoodBg);
            if (avgPremium >= 0.10)
                FillCell(ws.Cells[r, 14], WarnBg);
        }

        Finish(ws, headers.Length, headerRow + groups.Count, headerRow, freezeCol: 3,
            tableName: "tblSellers");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 5: Seller x Keyword cross-tab
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateSellerKeywordMatrixSheet(
        ExcelPackage package,
        List<Listing> listings,
        List<string> keywords)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F9E9 Seller x Keyword");

        const int fixedCols = 4;
        int totalCols = fixedCols + keywords.Count;

        ws.Cells[1, 1].Value = "Marketplace";
        ws.Cells[1, 2].Value = "Seller Name";
        ws.Cells[1, 3].Value = "Total Products";
        ws.Cells[1, 4].Value = "Keywords Present";
        for (int k = 0; k < keywords.Count; k++)
            ws.Cells[1, fixedCols + 1 + k].Value = keywords[k];

        StyleHeader(ws.Cells[1, 1, 1, fixedCols], HeaderGreen);
        StyleHeader(ws.Cells[1, fixedCols + 1, 1, totalCols], HeaderPurple);

        var groups = listings
            .GroupBy(l => GetSellerIdentityKey(l.Seller), StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Sample = g.First().Seller,
                Rows = g.ToList(),
                Products = CountDistinct(g.Select(l => l.ProductId))
            })
            .OrderByDescending(x => x.Products)
            .ThenBy(x => SellerDisplayName(x.Sample))
            .ToList();

        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            int r = i + 2;

            var perKeyword = keywords
                .Select(k => CountDistinct(g.Rows.Where(l => KeywordEquals(l.Keyword, k)).Select(l => l.ProductId)))
                .ToList();

            ws.Cells[r, 1].Value = Clean(g.Sample.Marketplace);
            ws.Cells[r, 2].Value = Clean(g.Sample.SellerName);
            ws.Cells[r, 3].Value = g.Products;
            ws.Cells[r, 4].Value = perKeyword.Count(c => c > 0);

            for (int k = 0; k < keywords.Count; k++)
            {
                if (perKeyword[k] > 0)
                    ws.Cells[r, fixedCols + 1 + k].Value = perKeyword[k];
            }

            if (i % 2 == 1)
                FillCell(ws.Cells[r, 1, r, totalCols], RowAlt);
        }

        Finish(ws, totalCols, groups.Count + 1, freezeCol: 3, maxWidth: 28);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 6: Brand Share
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateBrandShareSheet(
        ExcelPackage package,
        List<ProductRow> rows,
        List<string> keywords)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F3F7 Brand Share");

        var headers = new[]
        {
            "Brand", "Keywords Present", "Keyword List", "Products", "Share of Products %",
            "Listings", "Unique Sellers", "Avg Sellers/Product",
            "Min Price", "Median Price", "Avg Price", "Max Price",
            "Avg Spread %", "Top Seller for Brand"
        };

        WriteHeaders(ws, headers, HeaderOrange);

        var groups = rows
            .GroupBy(r => r.Brand, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Brand = g.Key, Rows = g.ToList() })
            .OrderByDescending(x => x.Rows.Count)
            .ThenBy(x => x.Brand)
            .ToList();

        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            int r = i + 2;

            var sellers = g.Rows.SelectMany(x => x.Sellers).ToList();
            var prices = sellers.Where(s => s.Price > 0).Select(s => s.Price).ToList();
            var withPrice = g.Rows.Where(x => x.Cheapest > 0).ToList();
            var kwList = keywords.Where(k => g.Rows.Any(x => KeywordEquals(x.Keyword, k))).ToList();

            var topSeller = sellers
                .GroupBy(GetSellerIdentityKey, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => SellerDisplayName(x.First()))
                .FirstOrDefault();

            ws.Cells[r, 1].Value = g.Brand;
            ws.Cells[r, 2].Value = kwList.Count;
            ws.Cells[r, 3].Value = Join(kwList);
            ws.Cells[r, 4].Value = g.Rows.Count;
            SetPctCell(ws.Cells[r, 5], rows.Count > 0 ? (double)g.Rows.Count / rows.Count : 0);
            ws.Cells[r, 6].Value = sellers.Count;
            ws.Cells[r, 7].Value = sellers.Select(GetSellerIdentityKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            ws.Cells[r, 8].Value = Math.Round((double)sellers.Count / g.Rows.Count, 2);
            ws.Cells[r, 8].Style.Numberformat.Format = "0.00";
            SetPriceCell(ws.Cells[r, 9], prices.Count > 0 ? prices.Min() : 0);
            SetPriceCell(ws.Cells[r, 10], Median(prices));
            SetPriceCell(ws.Cells[r, 11], prices.Count > 0 ? prices.Average() : 0);
            SetPriceCell(ws.Cells[r, 12], prices.Count > 0 ? prices.Max() : 0);
            SetPctCell(ws.Cells[r, 13], withPrice.Count > 0 ? withPrice.Average(x => x.Spread) : 0);
            ws.Cells[r, 14].Value = topSeller != null ? SellerDisplayName(topSeller.First()) : null;

            if (i % 2 == 1)
                FillCell(ws.Cells[r, 1, r, headers.Length], RowAlt);
        }

        Finish(ws, headers.Length, groups.Count + 1, freezeCol: 2, tableName: "tblBrands");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 7: Brand x Keyword cross-tab
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateBrandKeywordMatrixSheet(
        ExcelPackage package,
        List<ProductRow> rows,
        List<string> keywords)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F9F1 Brand x Keyword");

        const int fixedCols = 3;
        int totalCols = fixedCols + keywords.Count;

        ws.Cells[1, 1].Value = "Brand";
        ws.Cells[1, 2].Value = "Total Products";
        ws.Cells[1, 3].Value = "Keywords Present";
        for (int k = 0; k < keywords.Count; k++)
            ws.Cells[1, fixedCols + 1 + k].Value = keywords[k];

        StyleHeader(ws.Cells[1, 1, 1, fixedCols], HeaderOrange);
        StyleHeader(ws.Cells[1, fixedCols + 1, 1, totalCols], HeaderPurple);

        var groups = rows
            .GroupBy(r => r.Brand, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Brand = g.Key, Rows = g.ToList() })
            .OrderByDescending(x => x.Rows.Count)
            .ThenBy(x => x.Brand)
            .ToList();

        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            int r = i + 2;

            var perKeyword = keywords
                .Select(k => g.Rows.Count(x => KeywordEquals(x.Keyword, k)))
                .ToList();

            ws.Cells[r, 1].Value = g.Brand;
            ws.Cells[r, 2].Value = g.Rows.Count;
            ws.Cells[r, 3].Value = perKeyword.Count(c => c > 0);

            for (int k = 0; k < keywords.Count; k++)
            {
                if (perKeyword[k] > 0)
                    ws.Cells[r, fixedCols + 1 + k].Value = perKeyword[k];
            }

            if (i % 2 == 1)
                FillCell(ws.Cells[r, 1, r, totalCols], RowAlt);
        }

        Finish(ws, totalCols, groups.Count + 1, freezeCol: 2, maxWidth: 28);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Sheet 8: All Listings (raw grain)
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateAllListingsSheet(ExcelPackage package, List<Listing> listings)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F4B0 All Listings");

        var headers = new[]
        {
            "Search Term", "Search Rank", "Product ID", "Product Name", "Variant", "Brand",
            "Seller Rank", "Seller Name", "Marketplace", "Price", "Premium vs Cheapest %",
            "Shipping", "Free Shipping", "Stock", "Badges", "Seller Link"
        };

        WriteHeaders(ws, headers, HeaderGreen);

        for (int i = 0; i < listings.Count; i++)
        {
            var l = listings[i];
            var s = l.Seller;
            int r = i + 2;

            ws.Cells[r, 1].Value = l.Keyword;
            ws.Cells[r, 2].Value = l.SearchRank;
            ws.Cells[r, 3].Value = l.ProductId;
            ws.Cells[r, 4].Value = l.ProductName;
            ws.Cells[r, 5].Value = l.VariantName;
            ws.Cells[r, 6].Value = l.Brand;
            ws.Cells[r, 7].Value = s.Rank;
            ws.Cells[r, 8].Value = s.SellerName;
            ws.Cells[r, 9].Value = s.Marketplace;
            SetPriceCell(ws.Cells[r, 10], s.Price);
            SetPctCell(ws.Cells[r, 11], l.Premium);
            ws.Cells[r, 12].Value = s.ShippingCost;
            ws.Cells[r, 13].Value = s.FreeShipping ? "Yes" : "No";
            ws.Cells[r, 14].Value = string.IsNullOrWhiteSpace(s.StockStatus)
                ? (s.InStock ? "In stock" : "Out of stock")
                : s.StockStatus;
            ws.Cells[r, 15].Value = Join(s.Badges);
            SetLink(ws.Cells[r, 16], s.ProductLink, s.ProductLink);

            // Cheapest offer on this listing
            if (s.Rank == 1)
                FillCell(ws.Cells[r, 1, r, headers.Length], BestRowBg);
        }

        Finish(ws, headers.Length, listings.Count + 1, freezeCol: 2, maxWidth: 45,
            tableName: "tblListings");
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Last sheet: Variants
    // ──────────────────────────────────────────────────────────────────────────

    private void CreateVariantsSheet(ExcelPackage package, List<ProductRow> rows)
    {
        var ws = package.Workbook.Worksheets.Add("\U0001F3A8 Variants");

        var headers = new[]
        {
            "Search Term", "Search Rank", "Product Name", "Brand", "Variant",
            "Variant Sellers", "Cheapest", "Highest", "Spread %",
            "Cheapest Seller", "Cheapest Marketplace", "Variant URL"
        };

        WriteHeaders(ws, headers, HeaderPurple);

        int r = 2;
        foreach (var row in rows.Where(x => x.Product.HasVariants))
        {
            foreach (var variant in row.Product.Variants)
            {
                var prices = variant.Sellers.Where(s => s.Price > 0).Select(s => s.Price).ToList();
                decimal cheapest = prices.Count > 0 ? prices.Min() : 0;
                decimal highest = prices.Count > 0 ? prices.Max() : 0;
                var cheapestSeller = variant.Sellers.Where(s => s.Price > 0).OrderBy(s => s.Price).FirstOrDefault();

                ws.Cells[r, 1].Value = row.Keyword;
                ws.Cells[r, 2].Value = row.SearchRank;
                ws.Cells[r, 3].Value = row.Product.Name;
                ws.Cells[r, 4].Value = row.Brand;
                ws.Cells[r, 5].Value = variant.VariantName;
                ws.Cells[r, 6].Value = variant.SellerCount;
                SetPriceCell(ws.Cells[r, 7], cheapest);
                SetPriceCell(ws.Cells[r, 8], highest);
                SetPctCell(ws.Cells[r, 9], cheapest > 0 ? (double)((highest - cheapest) / cheapest) : 0);
                ws.Cells[r, 10].Value = cheapestSeller?.SellerName;
                ws.Cells[r, 11].Value = cheapestSeller?.Marketplace;
                SetLink(ws.Cells[r, 12], variant.VariantUrl, variant.VariantUrl);
                r++;
            }
        }

        Finish(ws, headers.Length, r - 1, freezeCol: 2);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Styling helpers
    // ──────────────────────────────────────────────────────────────────────────

    private static void WriteHeaders(ExcelWorksheet ws, string[] headers, Color bg, int headerRow = 1)
    {
        for (int i = 0; i < headers.Length; i++)
            ws.Cells[headerRow, i + 1].Value = headers[i];

        StyleHeader(ws.Cells[headerRow, 1, headerRow, headers.Length], bg);
    }

    private static void StyleHeader(ExcelRange range, Color bgColor)
    {
        range.Style.Font.Bold = true;
        range.Style.Font.Color.SetColor(Color.White);
        range.Style.Fill.PatternType = ExcelFillStyle.Solid;
        range.Style.Fill.BackgroundColor.SetColor(bgColor);
        range.Style.Border.BorderAround(ExcelBorderStyle.Thin);
        range.Style.HorizontalAlignment = ExcelHorizontalAlignment.Center;
        range.Style.WrapText = true;
    }

    private static void FillCell(ExcelRange range, Color color)
    {
        range.Style.Fill.PatternType = ExcelFillStyle.Solid;
        range.Style.Fill.BackgroundColor.SetColor(color);
    }

    private static void SetPriceCell(ExcelRange cell, decimal value)
    {
        cell.Value = value;
        cell.Style.Numberformat.Format = "#,##0.00";
    }

    private static void SetPctCell(ExcelRange cell, double fraction)
    {
        cell.Value = fraction;
        cell.Style.Numberformat.Format = "0.0%";
    }

    private static void SetLink(ExcelRange cell, string? url, string? text)
    {
        cell.Value = text;

        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return;

        cell.Hyperlink = uri;
        cell.Style.Font.UnderLine = true;
        cell.Style.Font.Color.SetColor(HeaderBlue);
    }

    /// <summary>
    /// Auto-fit with a width cap, freeze the header and turn on the autofilter -
    /// the block that is copy-pasted into every sheet of the older exporters.
    /// </summary>
    private static void Finish(
        ExcelWorksheet ws,
        int cols,
        int lastRow,
        int headerRow = 1,
        int freezeCol = 1,
        int maxWidth = 50,
        string? tableName = null)
    {
        if (ws.Dimension != null)
        {
            ws.Cells[ws.Dimension.Address].AutoFitColumns();
            for (int i = 1; i <= cols; i++)
            {
                if (ws.Column(i).Width > maxWidth) ws.Column(i).Width = maxWidth;
                if (ws.Column(i).Width < 10) ws.Column(i).Width = 10;
            }
        }

        ws.View.FreezePanes(headerRow + 1, freezeCol);

        if (lastRow <= headerRow)
            return;

        if (tableName != null)
        {
            // A real Excel table gives tick-box filter dropdowns and structured references.
            // TableStyles.None keeps the header colours and the semantic row fills (failed
            // products, cheapest offers, win rate, premium) instead of a banded style
            // fighting them. Never also set AutoFilter on a table range - Excel refuses to
            // open a file that has both over the same cells.
            var table = ws.Tables.Add(ws.Cells[headerRow, 1, lastRow, cols], tableName);
            table.ShowHeader = true;
            table.ShowFilter = true;
            table.TableStyle = OfficeOpenXml.Table.TableStyles.None;
        }
        else
        {
            ws.Cells[headerRow, 1, lastRow, cols].AutoFilter = true;
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Data helpers
    // ──────────────────────────────────────────────────────────────────────────

    private static string GetListingKey(string productId, string? variantName)
    {
        return string.IsNullOrWhiteSpace(variantName)
            ? productId.Trim()
            : $"{productId.Trim()}|{variantName.Trim()}";
    }

    private static string GetSellerIdentityKey(AkakceSellerInfo seller)
    {
        return $"{NormalizeSummaryKey(seller.Marketplace)}|{NormalizeSummaryKey(seller.SellerName)}";
    }

    private static string NormalizeSummaryKey(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();
    }

    private static string SellerDisplayName(AkakceSellerInfo seller)
    {
        bool hasName = !string.IsNullOrWhiteSpace(seller.SellerName);
        bool hasMarket = !string.IsNullOrWhiteSpace(seller.Marketplace);

        if (hasName && hasMarket && !seller.SellerName.Trim().Equals(seller.Marketplace.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"{seller.SellerName.Trim()} ({seller.Marketplace.Trim()})";

        if (hasName) return seller.SellerName.Trim();
        if (hasMarket) return seller.Marketplace.Trim();
        return UnknownLabel;
    }

    private static double GetAverageRank(IEnumerable<int> ranks)
    {
        var valid = ranks.Where(rank => rank > 0).ToList();
        return valid.Count == 0 ? 0 : Math.Round(valid.Average(), 2);
    }

    private static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.Where(v => v > 0).OrderBy(v => v).ToList();
        if (sorted.Count == 0)
            return 0;

        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2m;
    }

    private static int CountUniqueSellers(IEnumerable<Listing> listings)
    {
        return listings
            .Select(l => GetSellerIdentityKey(l.Seller))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    private static int CountDistinct(IEnumerable<string?> values)
    {
        return values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    private static bool KeywordEquals(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Search URL as recorded by the scraper, falling back to rebuilding it.</summary>
    private static string KeywordSearchUrl(List<ProductRow> keywordRows, string keyword)
    {
        var recorded = keywordRows
            .Select(r => r.Product.SourceCategoryUrl)
            .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));

        return recorded ?? AkakceScraper.BuildSearchUrl(keyword);
    }

    private static string Clean(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? UnknownLabel : value.Trim();
    }

    /// <summary>Comma-join a list, truncated so it stays inside Excel's cell limit.</summary>
    private static string Join(IEnumerable<string> values)
    {
        var joined = string.Join(", ", values.Where(v => !string.IsNullOrWhiteSpace(v)));
        return joined.Length > 500 ? joined[..497] + "..." : joined;
    }
}
