using Scrapper.Models;
using System.Collections.Concurrent;

namespace Scrapper.Services;

/// <summary>
/// Bulk keyword mode: for every pasted search term, take the top N products from the
/// Akakce search results and build a full seller report for each one of them.
/// This is the "search by name" flow widened from 1 product per term to many.
/// </summary>
public class AkakceKeywordSearchService
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new();
    private static readonly Random _random = new();

    private readonly AkakceScrapeDoService _scrapeDoService;

    private const int MIN_DELAY_BETWEEN_PRODUCTS_MS = 2000;
    private const int MAX_DELAY_BETWEEN_PRODUCTS_MS = 4000;
    private const int MAX_PRODUCT_RETRIES = 2;
    private const int CLOUDFLARE_COOLDOWN_MS = 30000;
    private const int MAX_PRODUCTS_PER_KEYWORD = 300;
    private const int CHECKPOINT_INTERVAL = 50; // products between checkpoint saves (combined mode)

    public AkakceKeywordSearchService(AkakceScrapeDoService scrapeDoService)
    {
        _scrapeDoService = scrapeDoService;
    }

    public static void StopSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var cts))
            cts.Cancel();
    }

    /// <summary>
    /// Search each keyword, scrape the top products of every result list, and export
    /// the seller report either as one combined Excel or one Excel per keyword.
    /// </summary>
    public async Task ProcessKeywordsAsync(
        string[] keywords,
        int maxProductsPerKeyword,
        Func<int, string, string, Task> onProgress,
        string? sessionId = null,
        bool scanVariants = false,
        int maxSellersPerProduct = 0,
        bool includePreferredMarketplaceMatches = false,
        string? preferredMarketplaces = null,
        bool useScrapeDoForProductPages = false,
        bool separateFilePerKeyword = false)
    {
        var cts = new CancellationTokenSource();
        if (!string.IsNullOrEmpty(sessionId))
            _sessions[sessionId] = cts;

        var runTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var allProducts = new List<AkakceProductInfo>();
        AkakceScraper? scraper = null;

        try
        {
            var searchTerms = NormalizeKeywords(keywords);

            if (searchTerms.Count == 0)
            {
                await onProgress(100, "⚠️ No search terms provided", "warning");
                await SendComplete(onProgress, null, 0);
                return;
            }

            var productsPerKeyword = Math.Clamp(maxProductsPerKeyword, 1, MAX_PRODUCTS_PER_KEYWORD);

            var preferredMarketplaceList = AkakceScraperService.ParsePreferredMarketplaces(preferredMarketplaces);
            if (includePreferredMarketplaceMatches && preferredMarketplaceList.Count == 0)
                preferredMarketplaceList = AkakceScraperService.ParsePreferredMarketplaces("Trendyol, Hepsiburada, n11");

            await onProgress(1, $"🧲 Bulk keyword search: {searchTerms.Count} term(s) × top {productsPerKeyword} product(s)", "info");
            await onProgress(2, separateFilePerKeyword
                ? "📄 Output: one Excel per keyword"
                : "📦 Output: one combined Excel", "info");

            if (scanVariants)
                await onProgress(3, "⚠️ Variant scanning enabled - this will take significantly longer", "info");

            if (maxSellersPerProduct > 0)
                await onProgress(3, $"🏷️ Seller limit: first {maxSellersPerProduct} seller(s) per product", "info");

            if (includePreferredMarketplaceMatches && preferredMarketplaceList.Count > 0)
                await onProgress(3, $"🔎 Preferred marketplace match: {string.Join(", ", preferredMarketplaceList)}", "info");

            if (useScrapeDoForProductPages)
                await onProgress(3, "⚡ Scrape.do enabled for product pages — search still runs through Edge", "info");

            scraper = new AkakceScraper { Method = ScrapeMethod.Selenium };

            await onProgress(4, "🔗 Connecting to your Edge browser...", "info");
            var warmupSuccess = await scraper.WarmupAsync(onProgress);
            if (!warmupSuccess)
                await onProgress(5, "⚠️ Edge warmup did not confirm — continuing anyway, searches may hit Cloudflare", "warning");

            double progressPerKeyword = 88.0 / searchTerms.Count;
            double keywordProgressStart = 6.0;

            int totalSuccess = 0;
            int totalErrors = 0;
            int totalSkipped = 0;
            int totalFilesCreated = 0;
            int productsSinceCheckpoint = 0;

            for (int kIdx = 0; kIdx < searchTerms.Count; kIdx++)
            {
                if (cts.Token.IsCancellationRequested)
                {
                    await onProgress((int)keywordProgressStart, $"⏹️ Stopped after {kIdx}/{searchTerms.Count} keyword(s)", "warning");
                    break;
                }

                var keyword = searchTerms[kIdx];
                var searchUrl = AkakceScraper.BuildSearchUrl(keyword);
                var keywordProducts = new List<AkakceProductInfo>();

                await onProgress((int)keywordProgressStart,
                    $"━━━ Keyword {kIdx + 1}/{searchTerms.Count}: \"{keyword}\" ━━━", "info");

                try
                {
                    var productUrls = await scraper.GetProductUrlsFromSearchAsync(keyword, productsPerKeyword, onProgress);

                    if (productUrls.Count == 0)
                    {
                        await onProgress((int)keywordProgressStart, $"⚠️ No search results for \"{keyword}\"", "warning");
                        keywordProgressStart += progressPerKeyword;
                        continue;
                    }

                    double progressPerProduct = progressPerKeyword / productUrls.Count;
                    double currentProgress = keywordProgressStart;

                    for (int i = 0; i < productUrls.Count; i++)
                    {
                        if (cts.Token.IsCancellationRequested)
                        {
                            await onProgress((int)currentProgress,
                                $"⏹️ Stopped at product {i + 1}/{productUrls.Count} of \"{keyword}\"", "warning");
                            break;
                        }

                        if (!useScrapeDoForProductPages && i > 0)
                        {
                            var delayMs = _random.Next(MIN_DELAY_BETWEEN_PRODUCTS_MS, MAX_DELAY_BETWEEN_PRODUCTS_MS);
                            await Task.Delay(delayMs);
                        }

                        var url = productUrls[i];
                        await onProgress((int)currentProgress,
                            $"📦 [\"{keyword}\"] product {i + 1}/{productUrls.Count}...", "info");

                        var (product, outcome) = await ScrapeProductWithRetriesAsync(
                            scraper, url, scanVariants, useScrapeDoForProductPages, onProgress, (int)currentProgress);

                        switch (outcome)
                        {
                            case ScrapeOutcome.Success:
                                AkakceScraperService.ApplySellerSelectionOptions(
                                    product!, maxSellersPerProduct, includePreferredMarketplaceMatches, preferredMarketplaceList);
                                totalSuccess++;
                                var displayName = product!.Name is { Length: > 40 } n ? n[..40] + "..." : product.Name;
                                var sellerInfo = product.HasVariants
                                    ? $"{product.Variants.Count} variants, {product.SellerCount} sellers"
                                    : $"{product.SellerCount} sellers";
                                await onProgress((int)currentProgress, $"✅ {displayName} ({sellerInfo})", "success");
                                break;
                            case ScrapeOutcome.CloudflareSkipped:
                                totalSkipped++;
                                break;
                            default:
                                totalErrors++;
                                break;
                        }

                        if (product != null)
                        {
                            product.CategoryName = keyword;
                            product.SourceCategoryUrl = searchUrl;
                            product.Description = $"Search term: {keyword}";
                            AkakceScraperService.SetBrandFromName(product);
                            keywordProducts.Add(product);
                        }

                        currentProgress += progressPerProduct;

                        // Checkpoint the combined report so a long run is never lost entirely
                        if (!separateFilePerKeyword)
                        {
                            productsSinceCheckpoint++;
                            if (productsSinceCheckpoint >= CHECKPOINT_INTERVAL)
                            {
                                productsSinceCheckpoint = 0;
                                SaveCheckpoint(allProducts.Concat(keywordProducts).ToList(), runTimestamp);
                            }
                        }
                    }
                }
                catch (Exception keywordEx)
                {
                    totalErrors++;
                    await onProgress((int)keywordProgressStart, $"❌ Keyword \"{keyword}\" failed: {keywordEx.Message}", "error");
                }

                keywordProgressStart += progressPerKeyword;

                if (separateFilePerKeyword)
                {
                    if (keywordProducts.Count > 0)
                    {
                        var fileName = $"AkakceSearch_{SanitizeForFileName(keyword)}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
                        if (TryExport(keywordProducts, fileName, out var exportError))
                        {
                            totalFilesCreated++;
                            var sellers = keywordProducts.Sum(p => p.SellerCount);
                            await onProgress((int)keywordProgressStart,
                                $"📥 \"{keyword}\" done: {keywordProducts.Count} products, {sellers} sellers", "success");
                            await SendDownload(onProgress, (int)keywordProgressStart, fileName, kIdx + 1, keywordProducts.Count);
                        }
                        else
                        {
                            await onProgress((int)keywordProgressStart, $"❌ Excel error for \"{keyword}\": {exportError}", "error");
                        }
                    }
                    else
                    {
                        await onProgress((int)keywordProgressStart, $"⚠️ \"{keyword}\": no products scraped", "warning");
                    }
                }
                else
                {
                    allProducts.AddRange(keywordProducts);
                }
            }

            // Final export
            if (separateFilePerKeyword)
            {
                await onProgress(100,
                    $"🏁 {searchTerms.Count} keyword(s) processed — {totalFilesCreated} file(s), " +
                    $"{totalSuccess} products, {totalErrors} errors, {totalSkipped} skipped", "success");
                await SendComplete(onProgress, null, totalFilesCreated);
            }
            else if (allProducts.Count > 0)
            {
                var stoppedText = cts.Token.IsCancellationRequested ? " (stopped early)" : "";
                await onProgress(96, $"📊 Creating combined Excel report{stoppedText}...", "info");

                var fileName = $"AkakceKeywordSearch_{runTimestamp}.xlsx";
                if (TryExport(allProducts, fileName, out var exportError))
                {
                    var totalSellers = allProducts.Sum(p => p.SellerCount);
                    await onProgress(100,
                        $"✅ {totalSuccess} products from {searchTerms.Count} keyword(s), {totalSellers} sellers. " +
                        $"{totalErrors} errors, {totalSkipped} skipped.", "success");
                    await SendComplete(onProgress, fileName, totalSuccess);
                }
                else
                {
                    await onProgress(100, $"❌ Excel error: {exportError}", "error");
                    await SendComplete(onProgress, null, 0);
                }
            }
            else
            {
                await onProgress(100, "❌ No products scraped", "error");
                await SendComplete(onProgress, null, 0);
            }
        }
        catch (Exception ex)
        {
            // Try to keep whatever was collected before the failure
            if (allProducts.Count > 0)
            {
                var fileName = $"AkakceKeywordSearch_Partial_{runTimestamp}.xlsx";
                if (TryExport(allProducts, fileName, out _))
                {
                    await onProgress(100, $"⚠️ Error ({ex.Message}) but saved {allProducts.Count} product(s)", "warning");
                    await SendComplete(onProgress, fileName, allProducts.Count);
                    return;
                }
            }

            await onProgress(100, $"❌ Error: {ex.Message}", "error");
            await SendComplete(onProgress, null, 0);
        }
        finally
        {
            scraper?.Dispose();
            if (!string.IsNullOrEmpty(sessionId))
                _sessions.TryRemove(sessionId, out _);
            cts.Dispose();
        }
    }

    private enum ScrapeOutcome
    {
        Success,
        CloudflareSkipped,
        Failed
    }

    /// <summary>
    /// Scrape one product page, retrying Cloudflare blocks and transient errors.
    /// Returns a product even on failure so the row still shows up in the report.
    /// </summary>
    private async Task<(AkakceProductInfo? Product, ScrapeOutcome Outcome)> ScrapeProductWithRetriesAsync(
        AkakceScraper scraper,
        string url,
        bool scanVariants,
        bool useScrapeDoForProductPages,
        Func<int, string, string, Task> onProgress,
        int progress)
    {
        int retryCount = 0;

        while (true)
        {
            try
            {
                var product = useScrapeDoForProductPages
                    ? await _scrapeDoService.ScrapeProductAsync(url)
                    : await scraper.ScrapeProductAsync(url, scanVariants);

                if (product.IsSuccess)
                    return (product, ScrapeOutcome.Success);

                if (product.ErrorMessage?.Contains("Cloudflare") == true && retryCount < MAX_PRODUCT_RETRIES)
                {
                    retryCount++;
                    await onProgress(progress, $"🔄 Cloudflare block - retry {retryCount}/{MAX_PRODUCT_RETRIES} in 30s...", "warning");
                    await Task.Delay(CLOUDFLARE_COOLDOWN_MS);
                    continue;
                }

                if (product.ErrorMessage?.Contains("Cloudflare") == true)
                {
                    await onProgress(progress, $"⏭️ Skipped after {MAX_PRODUCT_RETRIES} Cloudflare blocks", "warning");
                    return (product, ScrapeOutcome.CloudflareSkipped);
                }

                await onProgress(progress, $"❌ {product.ErrorMessage}", "error");
                return (product, ScrapeOutcome.Failed);
            }
            catch (Exception ex)
            {
                retryCount++;

                if (retryCount <= MAX_PRODUCT_RETRIES)
                {
                    await onProgress(progress, $"🔄 Error: {ex.Message} - retry {retryCount}/{MAX_PRODUCT_RETRIES}...", "warning");
                    await Task.Delay(5000);
                    continue;
                }

                await onProgress(progress, $"⏭️ Skipping product after multiple errors", "warning");
                return (new AkakceProductInfo
                {
                    ProductUrl = url,
                    ErrorMessage = $"Skipped after {MAX_PRODUCT_RETRIES} retries: {ex.Message}",
                    ScrapedAt = DateTime.Now
                }, ScrapeOutcome.Failed);
            }
        }
    }

    /// <summary>
    /// Trim, drop empties and de-duplicate the pasted keyword list, keeping paste order.
    /// </summary>
    private static List<string> NormalizeKeywords(string[]? keywords)
    {
        if (keywords == null)
            return new List<string>();

        return keywords
            .Select(k => k?.Trim() ?? string.Empty)
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryExport(List<AkakceProductInfo> products, string fileName, out string? error)
    {
        try
        {
            var filePath = Path.Combine(Directory.GetCurrentDirectory(), fileName);
            new AkakceKeywordSearchExcelExporter().Export(products, filePath);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void SaveCheckpoint(List<AkakceProductInfo> products, string runTimestamp)
    {
        if (products.Count == 0)
            return;

        try
        {
            var filePath = Path.Combine(
                Directory.GetCurrentDirectory(),
                $"AkakceKeywordSearch_Checkpoint_{runTimestamp}.xlsx");
            new AkakceKeywordSearchExcelExporter().Export(products, filePath);
            Console.WriteLine($"[AkakceKeywordSearch] Checkpoint saved: {products.Count} products");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AkakceKeywordSearch] Checkpoint save failed: {ex.Message}");
        }
    }

    private static string SanitizeForFileName(string keyword)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(keyword.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        var label = string.Join('_', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return label.Length > 60 ? label[..60] : label;
    }

    private static async Task SendDownload(
        Func<int, string, string, Task> onProgress,
        int progress,
        string fileName,
        int keywordIndex,
        int productCount)
    {
        var data = System.Text.Json.JsonSerializer.Serialize(new
        {
            complete = false,
            downloadUrl = $"/api/download/{fileName}",
            fileName,
            keywordIndex,
            productCount
        });

        await onProgress(progress, data, "download");
    }

    private static async Task SendComplete(Func<int, string, string, Task> onProgress, string? fileName, int productCount)
    {
        var data = System.Text.Json.JsonSerializer.Serialize(new
        {
            complete = true,
            downloadUrl = fileName != null ? $"/api/download/{fileName}" : null,
            fileName,
            productCount
        });

        await onProgress(100, data, "complete");
    }
}
