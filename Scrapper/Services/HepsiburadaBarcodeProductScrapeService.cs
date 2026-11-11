using OfficeOpenXml;
using Scrapper.Models;
using System.Collections.Concurrent;

namespace Scrapper.Services;

/// <summary>
/// Barcode in, full product record out.
///
/// The existing barcode module answers "does Hepsiburada carry this?" and stops
/// at the search results page. This one keeps going: it opens the matched
/// product page and scrapes it with the same <see cref="HepsiburadaScraper"/>
/// the category scraper uses, so the export carries the identical column set.
/// </summary>
public class HepsiburadaBarcodeProductScrapeService
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new();

    // Scrape.do's plan allows 10 concurrent requests.
    private const int ParallelRequestLimit = 10;
    private const int MaxRetries = 3;
    private const int BaseRetryDelayMs = 5000;
    private const int DelayBetweenRequestsMs = 500;

    private readonly ScrapeDoFetcher _fetcher;
    private readonly WsrvImageService _imageService;

    static HepsiburadaBarcodeProductScrapeService()
    {
        ExcelPackage.LicenseContext = LicenseContext.NonCommercial;
    }

    public HepsiburadaBarcodeProductScrapeService(ScrapeDoFetcher fetcher, WsrvImageService imageService)
    {
        _fetcher = fetcher;
        _imageService = imageService;
    }

    public static void StopSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var cts))
            cts.Cancel();
    }

    public async Task ScrapeBarcodeProductsFromExcelAsync(
        Stream excelStream,
        bool processImages,
        bool excludePrice,
        bool verifyBarcodeMatch,
        Func<int, string, string, Task> onProgress,
        string? sessionId = null,
        string? originalFileName = null)
    {
        ArgumentNullException.ThrowIfNull(excelStream);
        ArgumentNullException.ThrowIfNull(onProgress);

        var cts = new CancellationTokenSource();
        if (!string.IsNullOrEmpty(sessionId))
            _sessions[sessionId] = cts;

        var products = new ConcurrentBag<ProductInfo>();
        var misses = new ConcurrentBag<BarcodeMiss>();
        int completedCount = 0;
        int totalCount = 0;

        using var progressLock = new SemaphoreSlim(1, 1);

        async Task ReportProgressAsync(int progress, string message, string type)
        {
            await progressLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await onProgress(progress, message, type).ConfigureAwait(false);
            }
            finally
            {
                progressLock.Release();
            }
        }

        try
        {
            await ReportProgressAsync(1, "📂 Reading Excel file...", "info");

            // Duplicate barcodes would just burn Scrape.do requests on the same page.
            var barcodes = BarcodeExcelReader.ReadBarcodes(excelStream)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            totalCount = barcodes.Count;

            if (totalCount == 0)
            {
                await ReportProgressAsync(100, "⚠️ No barcodes found in the Excel file", "warning");
                await SendComplete(onProgress, null, 0, 0);
                return;
            }

            await ReportProgressAsync(5, $"✅ Found {totalCount:N0} barcodes — scraping with {ParallelRequestLimit} parallel requests", "success");

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = ParallelRequestLimit,
                CancellationToken = cts.Token
            };

            var items = barcodes.Select((barcode, index) => (Index: index, Barcode: barcode)).ToArray();

            await Parallel.ForEachAsync(items, options, async (item, ct) =>
            {
                var label = $"[{item.Index + 1:N0}/{totalCount:N0}]";

                await Task.Delay(Random.Shared.Next(DelayBetweenRequestsMs, DelayBetweenRequestsMs * 2), ct);

                try
                {
                    var searchUrl = $"https://www.hepsiburada.com/ara?q={Uri.EscapeDataString(item.Barcode)}";
                    var html = await SearchWithRetryAsync(searchUrl, ct).ConfigureAwait(false);

                    var productUrl = html == null ? null : HepsiburadaSearchResultParser.FindFirstProductUrl(html);
                    if (string.IsNullOrEmpty(productUrl))
                    {
                        var status = html == null ? "Error: search request failed" : "Not Found";
                        await RecordMissAsync(item.Barcode, status, label, ReportProgressAsync);
                        return;
                    }

                    await ReportProgressAsync(
                        CalculateProgress(Volatile.Read(ref completedCount), totalCount),
                        $"🔎 {label} {item.Barcode}: match found, scraping product page...",
                        "info");

                    using var scraper = new HepsiburadaScraper { Method = ScrapeMethod.ScrapeDo };
                    var product = await scraper.GetProductDetailsAsync(productUrl).ConfigureAwait(false);

                    if (product == null)
                    {
                        await RecordMissAsync(item.Barcode, "Scrape returned no product data", label, ReportProgressAsync);
                        return;
                    }

                    product.Source = "hepsiburada-barcode";
                    product.SourceCollectionKey = "hepsiburada-barcode";
                    product.SourceCollectionUrl = searchUrl;
                    product.Attributes["Searched Barcode"] = item.Barcode;

                    // The Hepsiburada scraper only fills the two hierarchy fields; without
                    // this the exporter's flat Category column comes out blank.
                    if (string.IsNullOrWhiteSpace(product.Category))
                        product.Category = product.CategoryNameHierarchy;

                    if (verifyBarcodeMatch)
                    {
                        var matched = BarcodeMatches(item.Barcode, product.Barcode);
                        product.Attributes["Barcode Match"] = matched ? "Yes" : "No";

                        if (!matched)
                        {
                            var pageBarcode = string.IsNullOrWhiteSpace(product.Barcode) ? "none on page" : product.Barcode;
                            await RecordMissAsync(
                                item.Barcode,
                                $"Barcode mismatch (page: {pageBarcode}) — {productUrl}",
                                label,
                                ReportProgressAsync);
                            return;
                        }
                    }

                    if (processImages)
                    {
                        try
                        {
                            var (mainImage, additionalImages) = await _imageService
                                .ProcessProductImagesAsync(product)
                                .ConfigureAwait(false);

                            if (!string.IsNullOrEmpty(mainImage))
                                product.CdnImageUrl = mainImage;
                            product.CdnAdditionalImages = additionalImages;
                        }
                        catch (Exception imgEx)
                        {
                            await ReportProgressAsync(
                                CalculateProgress(Volatile.Read(ref completedCount), totalCount),
                                $"⚠️ {label} Image error: {imgEx.Message}",
                                "warning");
                        }
                    }

                    products.Add(product);

                    var done = Interlocked.Increment(ref completedCount);
                    await ReportProgressAsync(
                        CalculateProgress(done, totalCount),
                        $"✅ {label} {item.Barcode}: Scraped — {Truncate(product.Name, 60)}",
                        "success");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await RecordMissAsync(item.Barcode, $"Error: {ex.Message}", label, ReportProgressAsync);
                }
            }).ConfigureAwait(false);

            await ExportResultsAsync(onProgress, products.ToList(), misses.ToList(), totalCount,
                processImages, excludePrice, originalFileName, isPartial: false);
        }
        catch (OperationCanceledException)
        {
            await ReportProgressAsync(90, "⛔ Scrape stopped by user", "warning");
            await ExportResultsAsync(onProgress, products.ToList(), misses.ToList(), totalCount,
                processImages, excludePrice, originalFileName, isPartial: true);
        }
        catch (Exception ex)
        {
            await ReportProgressAsync(95, $"❌ Error: {ex.Message}", "error");
            await ExportResultsAsync(onProgress, products.ToList(), misses.ToList(), totalCount,
                processImages, excludePrice, originalFileName, isPartial: true);
        }
        finally
        {
            if (!string.IsNullOrEmpty(sessionId))
                _sessions.TryRemove(sessionId, out _);

            cts.Dispose();
        }

        async Task RecordMissAsync(string barcode, string status, string label, Func<int, string, string, Task> report)
        {
            misses.Add(new BarcodeMiss(barcode, status));
            var done = Interlocked.Increment(ref completedCount);
            var type = status.StartsWith("Error", StringComparison.OrdinalIgnoreCase) ? "error" : "warning";
            await report(CalculateProgress(done, totalCount), $"❌ {label} {barcode}: {status}", type);
        }
    }

    /// <summary>
    /// Fetches the search page, backing off on rate limits and transient failures.
    /// Returns null when every attempt failed.
    /// </summary>
    private async Task<string?> SearchWithRetryAsync(string searchUrl, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                var (ok, status, html) = await _fetcher.GetHtmlAsync(searchUrl, cancellationToken).ConfigureAwait(false);
                if (ok)
                    return html;

                if (attempt == MaxRetries)
                    return null;

                // 429 gets the longer ladder; other failures are usually transient Scrape.do 5xx.
                var jitterCeiling = status == 429 ? 3000 : 2000;
                await Task.Delay(BaseRetryDelayMs * (attempt + 1) + Random.Shared.Next(1000, jitterCeiling), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < MaxRetries)
            {
                await Task.Delay(BaseRetryDelayMs * (attempt + 1) + Random.Shared.Next(1000, 2000), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < MaxRetries)
            {
                // HttpClient timeout rather than a user-requested stop.
                await Task.Delay(BaseRetryDelayMs * (attempt + 1) + Random.Shared.Next(1000, 2000), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return null;
    }

    /// <summary>
    /// Compares the searched barcode against the page's own barcode field, which
    /// can carry several values separated by '|' or ','.
    /// </summary>
    private static bool BarcodeMatches(string searchedBarcode, string? pageBarcode)
    {
        if (string.IsNullOrWhiteSpace(pageBarcode))
            return false;

        var searched = AkakceMatchingEngine.NormalizeGtin(searchedBarcode);
        if (string.IsNullOrEmpty(searched))
            return false;

        return pageBarcode
            .Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(AkakceMatchingEngine.NormalizeGtin)
            .Any(token => !string.IsNullOrEmpty(token) &&
                          token.Equals(searched, StringComparison.Ordinal));
    }

    private async Task ExportResultsAsync(
        Func<int, string, string, Task> onProgress,
        List<ProductInfo> products,
        List<BarcodeMiss> misses,
        int totalCount,
        bool processImages,
        bool excludePrice,
        string? originalFileName,
        bool isPartial)
    {
        if (products.Count == 0 && misses.Count == 0)
        {
            await onProgress(100, "No results", "warning");
            await SendComplete(onProgress, null, 0, totalCount);
            return;
        }

        await onProgress(95, $"📊 Creating Excel report for {products.Count:N0} products...", "info");

        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var prefix = string.IsNullOrEmpty(originalFileName)
            ? "HepsiburadaBarcodeProducts"
            : Path.GetFileNameWithoutExtension(originalFileName);
        var suffix = isPartial ? $"_BarcodeProducts_Partial_{timestamp}" : $"_BarcodeProducts_{timestamp}";
        var fileName = $"{prefix}{suffix}.xlsx";
        var filePath = Path.Combine(Directory.GetCurrentDirectory(), fileName);

        // The shared exporter owns the Products sheet so the columns stay identical
        // to the category scraper's output; the misses sheet is appended afterwards.
        if (products.Count > 0)
            new ExcelExporter().ExportToExcel(products, filePath, excludePrice, useCdnUrls: processImages);

        AppendNotFoundSheet(filePath, misses);

        var summary = isPartial
            ? $"⚠️ Partial export ready: {products.Count:N0}/{totalCount:N0} scraped"
            : $"✅ Done! {products.Count:N0}/{totalCount:N0} products scraped";
        await onProgress(100, summary, isPartial ? "warning" : "success");
        await SendComplete(onProgress, fileName, products.Count, totalCount);
    }

    /// <summary>
    /// Adds the "Not Found" sheet to the workbook the exporter just wrote, or
    /// creates the workbook outright when nothing was scraped at all.
    /// </summary>
    private static void AppendNotFoundSheet(string filePath, List<BarcodeMiss> misses)
    {
        var file = new FileInfo(filePath);
        using var package = file.Exists ? new ExcelPackage(file) : new ExcelPackage();

        var worksheet = package.Workbook.Worksheets.Add("Not Found");
        worksheet.Cells[1, 1].Value = "Searched Barcode";
        worksheet.Cells[1, 2].Value = "Status";

        using (var header = worksheet.Cells[1, 1, 1, 2])
        {
            header.Style.Font.Bold = true;
            header.Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
            header.Style.Fill.BackgroundColor.SetColor(System.Drawing.Color.LightBlue);
            header.Style.Border.BorderAround(OfficeOpenXml.Style.ExcelBorderStyle.Thin);
        }

        int row = 2;
        foreach (var miss in misses)
        {
            worksheet.Cells[row, 1].Value = miss.Barcode;
            worksheet.Cells[row, 2].Value = miss.Status;
            row++;
        }

        worksheet.Column(1).Width = 22;
        worksheet.Column(2).Width = 80;

        package.SaveAs(file);
    }

    private static int CalculateProgress(int completedCount, int totalCount)
    {
        if (totalCount <= 0)
            return 100;

        var progress = 10 + (int)((completedCount / (double)totalCount) * 80);
        return Math.Clamp(progress, 10, 90);
    }

    private static string Truncate(string? value, int maxLength) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Length > maxLength ? value[..maxLength] + "..." : value;

    private static async Task SendComplete(Func<int, string, string, Task> onProgress, string? fileName, int foundCount, int totalCount)
    {
        var data = new
        {
            complete = true,
            downloadUrl = fileName != null ? $"/api/download/{fileName}" : null,
            fileName,
            foundCount,
            totalCount
        };

        await onProgress(100, System.Text.Json.JsonSerializer.Serialize(data), "complete");
    }

    private readonly record struct BarcodeMiss(string Barcode, string Status);
}
