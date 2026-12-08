using OfficeOpenXml;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Scrapper.Services;

/// <summary>
/// For each seller name (Excel column A): search on hepsiburada.com, click the "Mağaza"
/// suggestion, open the "Tüm ürünler" tab and read "N ürün listeleniyor".
/// Phase 1: seller name -> /magaza/{slug}?tab=allproducts fetched through Scrape.do (fast, parallel).
/// Phase 2: sellers phase 1 could not resolve are retried with real Chrome via Selenium (search + click flow).
/// </summary>
public class HepsiburadaSellerProductCountService
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new();
    private static readonly Random _random = new();

    private const string HomeUrl = "https://www.hepsiburada.com";
    private const int ScrapeDoParallelism = 10;     // phase 1: parallel Scrape.do requests
    private const int SeleniumFallbackWindows = 2;  // phase 2: Chrome windows, only for sellers phase 1 could not resolve
    private const bool Headless = false;    // visible Chrome window so you can watch it (phase 2 only)
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly Scrapper.Models.ScrapeDoConfig _config = new();
    private const int MaxAttempts = 3;
    private const int CheckpointEvery = 25;

    static HepsiburadaSellerProductCountService()
    {
        ExcelPackage.LicenseContext = LicenseContext.NonCommercial;
    }

    public static void StopSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var cts))
            cts.Cancel();
    }

    public async Task SearchSellersFromExcelAsync(
        Stream excelStream,
        Func<int, string, string, Task> onProgress,
        string? sessionId = null,
        string? originalFileName = null,
        Stream? previousStream = null)
    {
        var cts = new CancellationTokenSource();
        if (!string.IsNullOrEmpty(sessionId))
            _sessions[sessionId] = cts;

        var results = new ConcurrentDictionary<string, SellerProductCountResult>();
        var driverPool = new ConcurrentQueue<IWebDriver>();
        var allDrivers = new ConcurrentBag<IWebDriver>();
        List<string> sellers = new();

        try
        {
            await onProgress(1, "📂 Reading Excel file...", "info");
            sellers = SellerExcelReader.ReadSellers(excelStream);

            if (sellers.Count == 0)
            {
                await onProgress(100, "⚠️ No seller names found in column A", "warning");
                await SendComplete(onProgress, null, 0, 0);
                return;
            }

            // Resume: sellers already "OK" in a previous result/checkpoint workbook are not processed again.
            if (previousStream != null)
            {
                var previous = SellerExcelReader.ReadPreviousResults(previousStream);
                var skipped = 0;
                foreach (var s in sellers)
                {
                    if (previous.TryGetValue(s, out var prev)) { results[s] = prev; skipped++; }
                }
                await onProgress(4, $"♻️ Previous results loaded: {skipped:N0} seller(s) already OK will be skipped", "info");
                if (skipped > 0) SaveCheckpoint(sellers, results, originalFileName);
            }
            var todo = sellers.Where(s => !results.ContainsKey(s)).ToList();
            using var progressLock = new SemaphoreSlim(1, 1);

            // Refresh: OK rows from older runs have no seller score yet (Source is empty). Their store URL is known,
            // so one profile request per seller fills the new columns; if it fails the old row is kept as is.
            var refresh = results.Where(kv => string.IsNullOrEmpty(kv.Value.Source) && SlugFromUrl(kv.Value.StoreUrl) != null)
                                 .Select(kv => kv.Key).ToList();
            if (refresh.Count > 0)
            {
                await onProgress(5, $"🔄 Fetching seller score for {refresh.Count:N0} already-found seller(s) (profile page, 1 request each)", "info");
                var refreshed = 0;
                await Parallel.ForEachAsync(
                    refresh,
                    new ParallelOptions { MaxDegreeOfParallelism = ScrapeDoParallelism, CancellationToken = cts.Token },
                    async (seller, ct) =>
                    {
                        var prev = results[seller];
                        try
                        {
                            var fresh = await FetchSlugViaScrapeDoAsync(seller, SlugFromUrl(prev.StoreUrl)!, exact: true, ct);
                            if (fresh.ProductCount.HasValue && fresh.Status.StartsWith("OK"))
                            {
                                fresh.OldProductCount = prev.ProductCount;
                                fresh.Source = "Önceki çalışma + profil";
                                results[seller] = fresh;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { /* keep previous row */ }

                        var n = Interlocked.Increment(ref refreshed);
                        if (n % 50 == 0 || n == refresh.Count)
                        {
                            await progressLock.WaitAsync(CancellationToken.None);
                            try
                            {
                                await onProgress(5, $"🔄 Profile refresh {n:N0}/{refresh.Count:N0}", "info");
                                SaveCheckpoint(sellers, results, originalFileName);
                            }
                            finally { progressLock.Release(); }
                        }
                    });
            }

            var completed = 0;

            async Task ReportAsync(string seller, SellerProductCountResult result, int current, int total, int progress, string via)
            {
                var isError = result.Status.StartsWith("Error", StringComparison.OrdinalIgnoreCase);
                var ok = result.ProductCount.HasValue && result.Status.StartsWith("OK");
                var msg = ok
                    ? $"✅ [{current:N0}/{total:N0}] {seller}: {result.ProductCount:N0} products ({via})"
                    : $"{(isError ? "⚠️" : "❌")} [{current:N0}/{total:N0}] {seller}: {result.Status} ({via})";

                await progressLock.WaitAsync(CancellationToken.None);
                try
                {
                    await onProgress(progress, msg, ok ? "success" : isError ? "error" : "warning");
                    if (current % CheckpointEvery == 0)
                        SaveCheckpoint(sellers, results, originalFileName);
                }
                finally
                {
                    progressLock.Release();
                }
            }

            // ---- Phase 1: Scrape.do (plain HTTP, parallel, no browser, your IP is never exposed)
            await onProgress(5, $"✅ {todo.Count:N0} of {sellers.Count:N0} sellers to process — phase 1: Scrape.do ({ScrapeDoParallelism} parallel requests)", "success");

            await Parallel.ForEachAsync(
                todo,
                new ParallelOptions { MaxDegreeOfParallelism = ScrapeDoParallelism, CancellationToken = cts.Token },
                async (seller, ct) =>
                {
                    SellerProductCountResult result;
                    try
                    {
                        result = await FetchViaScrapeDoWithRetryAsync(seller, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        result = new SellerProductCountResult { Seller = seller, Status = $"Error: {ex.Message}" };
                    }

                    results[seller] = result;
                    var current = Interlocked.Increment(ref completed);
                    await ReportAsync(seller, result, current, todo.Count, (int)(10.0 + current * 60.0 / todo.Count), "Scrape.do");
                });

            // ---- Phase 2: Chrome only for sellers Scrape.do could not resolve
            var retry = todo.Where(s => !results[s].Status.StartsWith("OK")).ToList();
            if (retry.Count > 0)
            {
                var workers = Math.Min(SeleniumFallbackWindows, retry.Count);
                await onProgress(70, $"🔁 Phase 2: {retry.Count:N0} seller(s) not resolved via Scrape.do — trying Chrome ({workers} window(s))", "info");

                var completed2 = 0;
                await Parallel.ForEachAsync(
                    retry,
                    new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cts.Token },
                    async (seller, ct) =>
                    {
                        SellerProductCountResult result;
                        IWebDriver? driver = null;
                        try
                        {
                            if (!driverPool.TryDequeue(out driver))
                            {
                                driver = CreateDriver();
                                allDrivers.Add(driver);
                            }

                            result = await ProcessSellerWithRetryAsync(driver, seller, ct);
                            if (result.Status.StartsWith("OK"))
                                await EnrichFromProfileAsync(result, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            result = new SellerProductCountResult { Seller = seller, Status = $"Error: {ex.Message}" };
                            driver = null; // possibly broken; drop it instead of reusing
                        }
                        finally
                        {
                            if (driver != null)
                                driverPool.Enqueue(driver);
                        }

                        results[seller] = result;
                        var current = Interlocked.Increment(ref completed2);
                        await ReportAsync(seller, result, current, retry.Count, (int)(70.0 + current * 25.0 / retry.Count), "Chrome");
                    });
            }

            await onProgress(95, $"📊 Creating Excel report for {results.Count:N0} sellers...", "info");
            var fileName = BuildFileName(originalFileName, partial: false);
            ExportToExcel(Ordered(sellers, results), Path.Combine(Directory.GetCurrentDirectory(), fileName));

            var okCount = results.Values.Count(r => r.ProductCount.HasValue);
            await onProgress(100, $"✅ Done! Count read for {okCount:N0}/{sellers.Count:N0} sellers", "success");
            await SendComplete(onProgress, fileName, okCount, sellers.Count);
        }
        catch (OperationCanceledException)
        {
            await onProgress(90, "⛔ Stopped by user", "warning");
            if (!results.IsEmpty)
            {
                var fileName = BuildFileName(originalFileName, partial: true);
                ExportToExcel(Ordered(sellers, results), Path.Combine(Directory.GetCurrentDirectory(), fileName));
                await SendComplete(onProgress, fileName, results.Values.Count(r => r.ProductCount.HasValue), results.Count);
            }
            else
            {
                await SendComplete(onProgress, null, 0, 0);
            }
        }
        catch (Exception ex)
        {
            await onProgress(100, $"❌ Error: {ex.Message}", "error");
            if (!results.IsEmpty)
            {
                var fileName = BuildFileName(originalFileName, partial: true);
                ExportToExcel(Ordered(sellers, results), Path.Combine(Directory.GetCurrentDirectory(), fileName));
                await SendComplete(onProgress, fileName, results.Values.Count(r => r.ProductCount.HasValue), results.Count);
            }
            else
            {
                await SendComplete(onProgress, null, 0, 0);
            }
        }
        finally
        {
            foreach (var d in allDrivers)
            {
                try { d.Quit(); d.Dispose(); } catch { }
            }
            if (!string.IsNullOrEmpty(sessionId))
                _sessions.TryRemove(sessionId, out _);
            cts.Dispose();
        }
    }


    // ---------------------------------------------------------------- background jobs (survive closing the page)

    private static readonly ConcurrentDictionary<string, SellerJob> _jobs = new();

    public static SellerJob? GetJob(string jobId) => _jobs.TryGetValue(jobId, out var j) ? j : null;

    public static string? ActiveJobId => _jobs.Values.Where(j => !j.Done).Select(j => j.Id).FirstOrDefault();

    /// <summary>
    /// Starts the run in the background so it keeps going when the browser page is closed.
    /// Only one run at a time: if one is active its id is returned with alreadyRunning = true.
    /// </summary>
    public (string JobId, bool AlreadyRunning) StartJob(MemoryStream excel, MemoryStream? previous, string? originalFileName)
    {
        var running = ActiveJobId;
        if (running != null) return (running, true);

        var job = new SellerJob { Id = Guid.NewGuid().ToString("N") };
        _jobs[job.Id] = job;

        _ = Task.Run(async () =>
        {
            try
            {
                await SearchSellersFromExcelAsync(
                    excel,
                    (p, m, t) => { job.Add(p, m, t); return Task.CompletedTask; },
                    job.Id,
                    originalFileName,
                    previous);
            }
            catch (Exception ex)
            {
                job.Add(100, $"❌ Error: {ex.Message}", "error");
            }
            finally
            {
                job.Done = true;
                excel.Dispose();
                previous?.Dispose();
            }
        });

        return (job.Id, false);
    }
    // ---------------------------------------------------------------- scrape.do flow

    /// <summary>
    /// Tries the store URL for each slug variant of the seller name (hyphenated, joined, camelCase-split...)
    /// until one resolves to a store whose name matches. A transport error (e.g. HTTP 502) stops the loop:
    /// the slug is not the problem there, so the seller goes to the Chrome phase instead.
    /// </summary>
    private async Task<SellerProductCountResult> FetchViaScrapeDoWithRetryAsync(string seller, CancellationToken ct)
    {
        SellerProductCountResult? best = null;
        SellerProductCountResult? lastError = null;
        var tried = new HashSet<string>();
        foreach (var (slug, exact) in SlugCandidates(seller))
        {
            tried.Add(slug);
            var r = await FetchSlugViaScrapeDoAsync(seller, slug, exact, ct);
            if (r.Status.StartsWith("OK")) return r;
            if (r.Status.Contains("erişimi engelledi")) return r; // blocked: more variants won't help
            // A persistent transport error (e.g. 502) on one slug says nothing about the other slugs / the search step.
            if (r.Status.StartsWith("Error")) { lastError ??= r; continue; }
            if (best == null || best.Status.StartsWith("Error")) best = r;
            if (r.Status.StartsWith("Ad eşleşmedi")) best = r; // a store exists but is another one; keep that info
        }

        // Nothing matched by name: ask a search engine for the store page.
        var found = await FindStoreViaSearchAsync(seller, tried, ct);
        if (found != null) return found;

        // Some slugs failed with transport errors: report that (not "not found") so the Chrome phase gets a chance.
        if (lastError != null && (best == null || best.Status == "Mağaza bulunamadı")) return lastError;
        return best ?? new SellerProductCountResult { Seller = seller, Status = "Mağaza bulunamadı" };
    }

    private static string? SlugFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = Regex.Match(url, @"/magaza/([^/?#]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>A store found through Chrome: add the seller score from its profile page and store the profile URL.</summary>
    private async Task EnrichFromProfileAsync(SellerProductCountResult r, CancellationToken ct)
    {
        r.Source = "Chrome";
        var slug = SlugFromUrl(r.StoreUrl);
        if (slug == null) return;
        try
        {
            var p = await FetchSlugViaScrapeDoAsync(r.Seller, slug, exact: true, ct);
            if (p.Status.StartsWith("Ad eşleşmedi"))
            {
                // Chrome landed on another store than the seller: don't report its numbers
                r.Status = p.Status;
                r.StoreName = p.StoreName;
                r.ProductCount = null;
                return;
            }
            if (p.ProductCount.HasValue)
            {
                r.StoreName = p.StoreName;
                r.ProductCount = p.ProductCount;
                r.SellerScore = p.SellerScore;
                r.RatingAverage = p.RatingAverage;
            }
            r.StoreUrl = $"{HomeUrl}/magaza/{slug}?tab=profile";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* keep the Chrome result as is */ }
    }

    private static readonly Regex SearchSlugRegex = new(
        @"hepsiburada\.com(?:%2F|/)magaza(?:%2F|/)([a-z0-9][a-z0-9\-]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Finds the store page through DuckDuckGo (then Google) via Scrape.do, e.g. "hepsiburada.com mağaza {seller}",
    /// and verifies each hepsiburada.com/magaza/{slug} hit. A hit whose store name only starts with the seller's first
    /// word is accepted too, flagged for manual checking.
    /// </summary>
    private async Task<SellerProductCountResult?> FindStoreViaSearchAsync(string seller, HashSet<string> alreadyTried, CancellationToken ct)
    {
        var q = Uri.EscapeDataString($"hepsiburada.com mağaza {Regex.Replace(seller, @"\(.*?\)", " ").Trim()}");
        var searchUrls = new[]
        {
            $"https://html.duckduckgo.com/html/?q={q}",
            $"https://www.google.com/search?q={q}&hl=tr&num=10"
        };

        var slugs = new List<string>();
        foreach (var searchUrl in searchUrls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var api = $"{_config.BaseUrl}?url={Uri.EscapeDataString(searchUrl)}&token={_config.ApiToken}";
                using var resp = await _http.GetAsync(api, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var html = await resp.Content.ReadAsStringAsync(ct);
                foreach (Match m in SearchSlugRegex.Matches(html))
                {
                    var s = m.Groups[1].Value.ToLowerInvariant().Trim('-');
                    if (s.Length > 0 && !alreadyTried.Contains(s) && !slugs.Contains(s)) slugs.Add(s);
                }
                if (slugs.Count > 0) break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* try the next engine */ }
        }

        foreach (var slug in slugs.Take(4))
        {
            var r = await FetchSlugViaScrapeDoAsync(seller, slug, exact: false, ct, relaxedSearchHit: true);
            if (r.Status.StartsWith("OK"))
            {
                r.Source = "Arama (DuckDuckGo/Google)";
                return r;
            }
        }
        return null;
    }

    private async Task<SellerProductCountResult> FetchSlugViaScrapeDoAsync(string seller, string slug, bool exact, CancellationToken ct, bool relaxedSearchHit = false)
    {
        var result = new SellerProductCountResult { Seller = seller };

        var storeUrl = $"{HomeUrl}/magaza/{slug}?tab=profile";
        result.StoreUrl = storeUrl;
        result.Slug = slug;
        Exception? last = null;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var api = $"{_config.BaseUrl}?url={Uri.EscapeDataString(storeUrl)}&token={_config.ApiToken}";
                if (attempt == MaxAttempts) api += "&super=true"; // last resort: residential/mobile proxies (costs more credits)
                using var resp = await _http.GetAsync(api, ct);

                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    result.Status = "Mağaza bulunamadı";
                    return result;
                }
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                if (!resp.IsSuccessStatusCode)
                {
                    result.Status = $"Error: HTTP {(int)resp.StatusCode}";
                    return result;
                }

                var html = await resp.Content.ReadAsStringAsync(ct);
                var parsed = ParseStorePage(seller, html, result, exact, relaxedSearchHit);
                if (parsed.Status.StartsWith("OK") && !string.IsNullOrEmpty(parsed.MerchantId))
                    parsed.RatingAverage = await FetchRatingAverageAsync(parsed.MerchantId, ct);
                return parsed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(2000 * attempt + _random.Next(500, 1500), ct);
            }
        }

        result.Status = $"Error: {last?.Message}";
        return result;
    }

    private static readonly Regex HtmlCountRegex = new(
        @"(\d[\d\.\,]*)\s*(\+?)\s*(?:</span>)?\s*(?:<!--\s*-->)?\s*ürün\s+listeleniyor",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Store profile page (?tab=profile) embeds the page state as JSON:
    //   "rating":{"rating":10,"feedbackCount":5}  -> seller score (+ number of ratings)
    //   "totalProductCount":"124"                 -> exact product count (the header shows a rounded "4B" style for followers)
    private static readonly Regex ProfileCountRegex = new(@"totalProductCount\\?"":\\?""?(\d+)", RegexOptions.Compiled);
    private static readonly Regex ProfileScoreRegex = new(@"rating\\?"":\{\\?""rating\\?"":(\d+(?:\.\d+)?),\\?""feedbackCount\\?"":(\d+)", RegexOptions.Compiled);

    // The "Ürün değerlendirmeleri" block of the profile page is a client-side fragment:
    //   https://usercontent.hepsiburada.com/productReviews?merchantId={id}  ->  JSON whose html/state holds "rateData":{"average":"4,6","totalVote":379,...}
    private static readonly Regex MerchantIdRegex = new(@"merchantId\\?"":\\?""([0-9a-fA-F\-]{36})", RegexOptions.Compiled);
    private static readonly Regex RateAverageRegex = new(@"rateData\\?"":\{\\?""average\\?"":\\?""(\d+(?:[.,]\d+)?)", RegexOptions.Compiled);

    /// <summary>Product rating average of the store (e.g. 4,6). Null when it cannot be read; never fails the seller.</summary>
    private async Task<decimal?> FetchRatingAverageAsync(string merchantId, CancellationToken ct)
    {
        var target = $"https://usercontent.hepsiburada.com/productReviews?merchantId={merchantId}";
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var api = $"{_config.BaseUrl}?url={Uri.EscapeDataString(target)}&token={_config.ApiToken}";
                if (attempt == MaxAttempts) api += "&super=true";
                using var resp = await _http.GetAsync(api, ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                if (!resp.IsSuccessStatusCode) return null;

                var body = await resp.Content.ReadAsStringAsync(ct);
                var m = RateAverageRegex.Match(body);
                if (!m.Success) return null; // store without ratings
                return decimal.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var avg) ? avg : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { await Task.Delay(1500 * attempt + _random.Next(300, 900), ct); }
        }
        return null;
    }

    private static SellerProductCountResult ParseStorePage(string seller, string html, SellerProductCountResult result, bool exact = true, bool relaxedSearchHit = false)
    {
        if (html.Contains("Bağlantınız güvensiz", StringComparison.OrdinalIgnoreCase))
        {
            result.Status = "Error: Hepsiburada erişimi engelledi";
            return result;
        }

        var m = ProfileCountRegex.Match(html);
        if (!m.Success)
        {
            result.Status = "Mağaza bulunamadı"; // generic page (h1 "Mağazalar") for a slug that is not a store
            return result;
        }

        if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            result.ProductCount = count;

        var mid = MerchantIdRegex.Match(html);
        if (mid.Success) result.MerchantId = mid.Groups[1].Value;

        var s = ProfileScoreRegex.Match(html);
        if (s.Success && decimal.TryParse(s.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score))
            result.SellerScore = score;

        var h1 = Regex.Match(html, @"<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var name = h1.Success ? System.Net.WebUtility.HtmlDecode(Regex.Replace(h1.Groups[1].Value, "<.*?>", "")).Trim() : "";
        result.StoreName = name;
        result.Source = exact ? "Tam ad" : "Varyant";

        if (!result.ProductCount.HasValue)
        {
            result.Status = "Sayı okunamadı";
            return result;
        }

        // Shortened / "1" / search-found slugs get the strict check (prefix, not "contains anywhere"):
        // "PRIME" must not be accepted for a store called "mağaza prime".
        var nameOk = name.Length == 0 || ((exact && !relaxedSearchHit) ? NamesMatch(seller, name) : NamesMatchStrict(seller, name));
        if (!nameOk)
        {
            // Store found by a web search: also accept when it starts with the seller's first word (e.g. "Teknocep Store" -> "TEKNOCEP PREMİUM"), flagged for a manual look.
            var firstWord = Normalize(Regex.Split(seller.Trim(), @"[\s&\-]+")[0]);
            if (relaxedSearchHit && firstWord.Length >= 4 && Normalize(name).StartsWith(firstWord))
            {
                result.Status = $"OK (arama, kontrol et: {name})";
                return result;
            }
            result.Status = $"Ad eşleşmedi: {name}";
            result.ProductCount = null; // wrong store: don't report its count for this seller
            result.SellerScore = null;
            return result;
        }

        if (name.Length == 0)
            result.Status = "OK (mağaza adı okunamadı)";
        else if (!exact || relaxedSearchHit)
            result.Status = $"OK (varyant: {result.Slug})";
        else
            result.Status = "OK";

        return result;
    }
    // ---------------------------------------------------------------- selenium flow

    private static IWebDriver CreateDriver()
    {
        var options = new ChromeOptions();
        if (Headless)
            options.AddArgument("--headless=new");
        options.AddArgument("--disable-gpu");
        options.AddArgument("--no-sandbox");
        options.AddArgument("--disable-dev-shm-usage");
        options.AddArgument("--window-size=1920,1080");
        options.AddArgument("--lang=tr-TR");
        options.AddArgument("--disable-blink-features=AutomationControlled");
        options.AddArgument("user-agent=Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        options.AddExcludedArgument("enable-automation");
        options.AddAdditionalOption("useAutomationExtension", false);
        options.AddUserProfilePreference("profile.managed_default_content_settings.images", 2); // no images = faster pages
        options.AddUserProfilePreference("profile.default_content_setting_values.notifications", 2); // block "Bildirimleri göstermek" popup
        options.PageLoadStrategy = PageLoadStrategy.Eager;

        var driver = new ChromeDriver(options);
        driver.Manage().Timeouts().PageLoad = TimeSpan.FromSeconds(45);
        ((IJavaScriptExecutor)driver).ExecuteScript("Object.defineProperty(navigator, 'webdriver', {get: () => undefined})");
        return driver;
    }

    private async Task<SellerProductCountResult> ProcessSellerWithRetryAsync(IWebDriver driver, string seller, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await Task.Delay(_random.Next(300, 900), ct);
                return ProcessSeller(driver, seller, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(2000 * attempt + _random.Next(500, 1500), ct);
            }
        }

        return new SellerProductCountResult { Seller = seller, Status = $"Error: {last?.Message}" };
    }

    private SellerProductCountResult ProcessSeller(IWebDriver driver, string seller, CancellationToken ct)
    {
        var result = new SellerProductCountResult { Seller = seller };
        var js = (IJavaScriptExecutor)driver;

        driver.Navigate().GoToUrl(HomeUrl);
        var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(15));
        TryDismissCookieBanner(driver);

        // 1) open the search overlay (JS click: a layer can cover the input) and type the name
        js.ExecuteScript("var i=document.querySelector(\"input[data-test-id='search-bar-input'], input[type='search']\"); if(i){i.click(); i.focus();}");
        Thread.Sleep(700);
        for (int t = 0; t < 3; t++)
        {
            try
            {
                // the overlay renders its own input, so always re-find right before typing
                var box = wait.Until(d => d.FindElements(By.CssSelector("input[type='search'], input[data-test-id='search-bar-input'], input[name='q']"))
                    .LastOrDefault(e => e.Displayed && e.Enabled));
                try
                {
                    box.SendKeys(Keys.Control + "a");
                    box.SendKeys(seller);
                }
                catch (ElementNotInteractableException)
                {
                    // covered / not yet interactable: set the value through the page and fire the input event
                    js.ExecuteScript(@"
                        var i=arguments[0]; i.focus();
                        var set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;
                        set.call(i,arguments[1]);
                        i.dispatchEvent(new Event('input',{bubbles:true}));", box, seller);
                }
                break;
            }
            catch (StaleElementReferenceException) when (t < 2) { Thread.Sleep(400); }
            catch (ElementNotInteractableException) when (t < 2) { Thread.Sleep(600); }
        }

        // 2+3) wait for the suggestion labelled "Mağaza" and click its row, all inside one JS call (no stale refs)
        // Picks the "Mağaza" suggestion whose store name matches the seller (arguments[0]); never the first one blindly.
        const string clickStoreJs = @"
            function norm(s){return (s||'').toLocaleLowerCase('tr').replace(/ı/g,'i').normalize('NFD').replace(/[\u0300-\u036f]/g,'').replace(/[^a-z0-9]/g,'');}
            var want=norm(arguments[0]);
            var els=[...document.querySelectorAll('body *')].filter(function(e){return e.children.length===0 && e.textContent.trim()==='Mağaza' && e.offsetParent!==null;});
            for (var k=0;k<els.length;k++){
                var el=els[k]; var a=el.closest('a');
                var row=a||(el.parentElement&&el.parentElement.parentElement)||el.parentElement;
                // first text line of the row that is not the 'Mağaza' label = the store name of THIS suggestion
                var lines=(row.innerText||'').split('\n').map(function(x){return x.trim();}).filter(function(x){return x && x!=='Mağaza';});
                var name=lines.length?lines[0]:'';
                var n=norm(name);
                if(n.length>=3 && want && (n===want || n.indexOf(want)===0 || want.indexOf(n)===0)){
                    return [el, name, a?a.href:null];
                }
            }
            return null;";

        System.Collections.IList? clicked = null;
        var storeDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < storeDeadline && clicked == null)
        {
            ct.ThrowIfCancellationRequested();
            clicked = js.ExecuteScript(clickStoreJs, seller) as System.Collections.IList;
            if (clicked == null) Thread.Sleep(500);
        }

        if (clicked == null)
        {
            // Fallback: no "Mağaza" suggestion (common for very short names). Try the store URL directly.
            if (!TryOpenStoreBySlug(driver, seller, result))
            {
                result.Status = "Mağaza bulunamadı";
                return result;
            }
        }
        else
        {
            result.StoreName = clicked[1]?.ToString() ?? "";
            var href = clicked[2]?.ToString();

            // real click on the "Mağaza" label (bubbles to the row); JS click as fallback
            if (clicked[0] is IWebElement labelEl)
            {
                try { labelEl.Click(); }
                catch (Exception) { js.ExecuteScript("arguments[0].click();", labelEl); }
            }

            // if the click didn't navigate, go to the href directly when we have one
            try { new WebDriverWait(driver, TimeSpan.FromSeconds(6)).Until(d => d.Url.Contains("/magaza/", StringComparison.OrdinalIgnoreCase)); }
            catch (WebDriverTimeoutException)
            {
                if (string.IsNullOrEmpty(href))
                {
                    result.Status = $"Mağaza tıklaması sayfa açmadı (URL: {driver.Url})";
                    return result;
                }
                driver.Navigate().GoToUrl(href);
            }
        }

        // 4+5) store page: dismiss banners, open "Tüm ürünler", read "N ürün listeleniyor".
        // Retried in a loop: the page may not be hydrated yet when the first click happens.
        var countRegex = new Regex(@"(\d[\d\.\,]*)\s*(\+?)\s*ürün\s+listeleniyor", RegexOptions.IgnoreCase);
        string? number = null;
        var isCapped = false; // Hepsiburada shows "10.000+" for very large stores
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var attempts = 0;
        while (DateTime.UtcNow < deadline && number == null)
        {
            ct.ThrowIfCancellationRequested();

            // cookie banner ("Kabul Et") covers the bottom of the page and can swallow clicks
            js.ExecuteScript(@"
                var b=[...document.querySelectorAll('button')].find(function(x){var t=x.textContent.trim();return (t==='Kabul Et'||t==='Tümünü Kabul Et') && x.offsetParent!==null;});
                if(b) b.click();
                var c=[...document.querySelectorAll('button,a')].find(function(x){return x.textContent.trim()==='Alışverişe devam et' && x.offsetParent!==null;});
                if(c) c.click();");

            var body = driver.FindElement(By.TagName("body")).Text;
            var m = countRegex.Match(body);
            if (m.Success) { number = m.Groups[1].Value; isCapped = m.Groups[2].Value == "+"; break; }

            // find the tab; prefer navigating to its href (most reliable), else real click, else JS click
            var tabInfo = js.ExecuteScript(@"
                var els=[...document.querySelectorAll('a,button,[role=tab],div,span')].filter(function(e){return e.children.length===0 && e.textContent.trim()==='Tüm ürünler' && e.offsetParent!==null;});
                if(!els.length) return null;
                var a=els[0].closest('a');
                return [els[0], a?a.href:null];") as System.Collections.IList;

            if (tabInfo != null && attempts < 4)
            {
                attempts++;
                var tabHref = tabInfo[1]?.ToString();
                if (!string.IsNullOrEmpty(tabHref) && !string.Equals(tabHref, driver.Url, StringComparison.OrdinalIgnoreCase))
                {
                    driver.Navigate().GoToUrl(tabHref);
                }
                else if (tabInfo[0] is IWebElement tabEl)
                {
                    try { tabEl.Click(); }
                    catch (Exception) { js.ExecuteScript("arguments[0].click();", tabEl); }
                }
            }

            Thread.Sleep(1500);
        }

        if (number == null)
        {
            result.StoreUrl = driver.Url;
            result.Status = $"Sayı okunamadı (URL: {driver.Url})";
            return result;
        }

        result.StoreUrl = driver.Url;
        if (number != null &&
            int.TryParse(number.Replace(".", "").Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
        {
            result.ProductCount = count;
        }

        if (!result.ProductCount.HasValue)
            result.Status = "Sayı okunamadı";
        else if (!NamesMatch(seller, result.StoreName))
            result.Status = $"Ad eşleşmedi: {result.StoreName}";
        else
            result.Status = isCapped ? "OK (10.000+ üst sınır, gerçek sayı daha fazla)" : "OK";

        return result;
    }

    /// <summary>
    /// Opens https://www.hepsiburada.com/magaza/{slug} for the seller name and checks the page is a real store
    /// (has a "Tüm ürünler" tab). Sets StoreName from the page heading.
    /// </summary>
    private static bool TryOpenStoreBySlug(IWebDriver driver, string seller, SellerProductCountResult result)
    {
        // Only name-derived slugs here: the shortened / "1" variants were already tried through Scrape.do.
        foreach (var slug in SlugCandidates(seller).Where(c => c.Exact).Select(c => c.Slug))
        {
            try
            {
                driver.Navigate().GoToUrl($"{HomeUrl}/magaza/{slug}");
                var found = new WebDriverWait(driver, TimeSpan.FromSeconds(8)).Until(d =>
                    (bool)((IJavaScriptExecutor)d).ExecuteScript(
                        "return [...document.querySelectorAll('a,button,[role=tab],div,span')].some(function(e){return e.children.length===0 && e.textContent.trim()==='Tüm ürünler' && e.offsetParent!==null;});"));
                if (!found) continue;
                var h1 = driver.FindElements(By.TagName("h1")).FirstOrDefault(e => e.Displayed);
                var name = h1?.Text?.Trim() ?? slug;
                if (!NamesMatch(seller, name)) continue;
                result.StoreName = name;
                return true;
            }
            catch (WebDriverTimeoutException) { /* try next variant */ }
        }
        return false;
    }

    /// <summary>
    /// Candidate store slugs for a seller name: "Tonerin Burada" -> tonerin-burada, tonerinburada;
    /// "OverGame" -> overgame, over-game. Distinct, in order of likelihood.
    /// </summary>
    private static List<string> SlugVariants(string seller) => SlugCandidates(seller).Select(c => c.Slug).ToList();

    private static readonly string[] GenericTrailingWords =
    {
        "turkiye", "store", "shop", "online", "market", "teknoloji", "bilisim", "iletisim", "elektronik", "ticaret",
        "sanayi", "ltd", "sti", "as", "magaza", "magazasi", "dagitim", "pazarlama", "hizmetleri", "tr", "com", "group"
    };

    /// <summary>
    /// Ordered store-slug candidates. Exact = derived from the full seller name (joined/hyphenated/camelCase split,
    /// "&amp;" as and / space / removed). Non-exact = shortened names (trailing words dropped) and "1" suffixed names,
    /// which need a manual look at the matched store name.
    /// </summary>
    private static List<(string Slug, bool Exact)> SlugCandidates(string seller)
    {
        var list = new List<(string Slug, bool Exact)>();
        var seen = new HashSet<string>();
        void Add(string s, bool exact)
        {
            if (s.Length >= 2 && seen.Add(s)) list.Add((s, exact));
        }

        var cleaned = Regex.Replace(seller.Trim(), @"\(.*?\)", " ");
        var forms = new List<string> { cleaned };
        if (cleaned.Contains('&'))
        {
            forms.Add(cleaned.Replace("&", " and "));
            forms.Add(cleaned.Replace("&", " "));
            forms.Add(cleaned.Replace("&", ""));
        }

        foreach (var form in forms)
        {
            var spaced = Regex.Replace(form.Trim(), @"(?<=[a-zçğıöşü0-9])(?=[A-ZÇĞİÖŞÜ])", " ");
            var plain = Slugify(form);
            Add(plain, true);
            Add(plain.Replace("-", ""), true);
            Add(Slugify(spaced), true);
            Add(Slugify(spaced).Replace("-", ""), true);
        }

        // Shortened names: drop trailing generic words first, then progressively the last word.
        var baseSpaced = Regex.Replace(cleaned.Replace("&", " "), @"(?<=[a-zçğıöşü0-9])(?=[A-ZÇĞİÖŞÜ])", " ");
        var tokens = Slugify(baseSpaced).Split('-', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (tokens.Count >= 2)
        {
            var stripped = new List<string>(tokens);
            while (stripped.Count > 1 && GenericTrailingWords.Contains(stripped[^1])) stripped.RemoveAt(stripped.Count - 1);
            var prefixes = new List<List<string>>();
            if (stripped.Count < tokens.Count) prefixes.Add(stripped);
            for (int k = tokens.Count - 1; k >= 1; k--) prefixes.Add(tokens.Take(k).ToList());
            foreach (var p in prefixes)
            {
                var hyphen = string.Join("-", p);
                var joined = string.Join("", p);
                if (joined.Length < 4) continue;
                Add(hyphen, false);
                Add(joined, false);
            }
        }

        // "1" suffix on the most likely bases.
        var fullPlain = Slugify(cleaned.Replace("&", " "));
        foreach (var b in new[] { fullPlain.Replace("-", ""), fullPlain, tokens.Count > 0 ? tokens[0] : "" })
        {
            if (b.Length < 3) continue;
            Add(b + "1", false);
            Add(b + "-1", false);
        }

        return list.Take(20).ToList();
    }

    private static string Slugify(string s)
    {
        var map = new Dictionary<char, string> { ['ı'] = "i", ['İ'] = "i", ['ş'] = "s", ['Ş'] = "s", ['ğ'] = "g", ['Ğ'] = "g", ['ü'] = "u", ['Ü'] = "u", ['ö'] = "o", ['Ö'] = "o", ['ç'] = "c", ['Ç'] = "c" };
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s.Trim())
        {
            if (map.TryGetValue(ch, out var r)) sb.Append(r);
            else if (char.IsLetterOrDigit(ch) && ch < 128) sb.Append(char.ToLowerInvariant(ch));
            else if (char.IsWhiteSpace(ch) || ch == '-' || ch == '_') sb.Append('-');
        }
        return Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
    }

    private static void TryDismissCookieBanner(IWebDriver driver)
    {
        try
        {
            var btn = driver.FindElements(By.XPath("//button[normalize-space(.)='Kabul Et' or normalize-space(.)='Tümünü Kabul Et' or @id='onetrust-accept-btn-handler']"))
                .FirstOrDefault(e => e.Displayed);
            btn?.Click();
        }
        catch { }
    }

    // ---------------------------------------------------------------- helpers

    private static string Normalize(string s)
    {
        var lowered = s.Trim().ToLower(new CultureInfo("tr-TR"));
        var sb = new System.Text.StringBuilder();
        foreach (var ch in lowered.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(ch == 'ı' ? 'i' : ch);
        }
        return sb.ToString();
    }

    private static bool NamesMatch(string seller, string store)
    {
        var a = Normalize(seller);
        var b = Normalize(store);
        if (a.Length == 0 || b.Length == 0) return false;
        return a == b || a.Contains(b) || b.Contains(a);
    }

    private static bool NamesMatchStrict(string seller, string store)
    {
        var a = Normalize(seller);
        var b = Normalize(store);
        if (a.Length == 0 || b.Length == 0) return false;
        return a == b || a.StartsWith(b) || b.StartsWith(a);
    }

    private static List<SellerProductCountResult> Ordered(List<string> sellers, ConcurrentDictionary<string, SellerProductCountResult> results) =>
        sellers.Where(results.ContainsKey).Select(s => results[s]).ToList();

    private static string BuildFileName(string? originalFileName, bool partial)
    {
        var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var baseName = string.IsNullOrEmpty(originalFileName) ? "HepsiburadaSellerCount" : Path.GetFileNameWithoutExtension(originalFileName);
        return partial ? $"{baseName}_Partial_{ts}.xlsx" : $"{baseName}_Results.xlsx";
    }

    private void SaveCheckpoint(List<string> sellers, ConcurrentDictionary<string, SellerProductCountResult> results, string? originalFileName)
    {
        try
        {
            var name = (string.IsNullOrEmpty(originalFileName) ? "HepsiburadaSellerCount" : Path.GetFileNameWithoutExtension(originalFileName)) + "_Checkpoint.xlsx";
            ExportToExcel(Ordered(sellers, results), Path.Combine(Directory.GetCurrentDirectory(), name));
        }
        catch { /* checkpoint is best-effort */ }
    }

    private static void ExportToExcel(List<SellerProductCountResult> results, string filePath)
    {
        using var package = new ExcelPackage();
        var ws = package.Workbook.Worksheets.Add("Seller Product Counts");

        string[] headers = { "Satıcı", "Mağaza Adı", "Ürün Sayısı", "Satıcı Puanı", "Ürün Puan Ort.", "Durum", "Mağaza URL", "Kaynak", "Eski Ürün Sayısı" };
        for (int i = 0; i < headers.Length; i++)
            ws.Cells[1, i + 1].Value = headers[i];

        using (var range = ws.Cells[1, 1, 1, headers.Length])
        {
            range.Style.Font.Bold = true;
            range.Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
            range.Style.Fill.BackgroundColor.SetColor(System.Drawing.Color.LightBlue);
        }

        int row = 2;
        foreach (var r in results)
        {
            ws.Cells[row, 1].Value = r.Seller;
            ws.Cells[row, 2].Value = r.StoreName ?? "";
            if (r.ProductCount.HasValue) ws.Cells[row, 3].Value = r.ProductCount.Value;
            if (r.SellerScore.HasValue) ws.Cells[row, 4].Value = r.SellerScore.Value;
            if (r.RatingAverage.HasValue) ws.Cells[row, 5].Value = r.RatingAverage.Value;
            ws.Cells[row, 6].Value = r.Status;
            ws.Cells[row, 7].Value = r.StoreUrl ?? "";
            ws.Cells[row, 8].Value = r.Source ?? "";
            if (r.OldProductCount.HasValue) ws.Cells[row, 9].Value = r.OldProductCount.Value;

            var color = r.Status.StartsWith("OK") ? System.Drawing.Color.LightGreen
                : r.ProductCount.HasValue ? System.Drawing.Color.LightYellow
                : System.Drawing.Color.LightCoral;
            ws.Cells[row, 6].Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
            ws.Cells[row, 6].Style.Fill.BackgroundColor.SetColor(color);
            row++;
        }

        ws.Column(1).Width = 36;
        ws.Column(2).Width = 36;
        ws.Column(3).Width = 14;
        ws.Column(4).Width = 13;
        ws.Column(5).Width = 15;
        ws.Column(6).Width = 38;
        ws.Column(7).Width = 70;
        ws.Column(8).Width = 24;
        ws.Column(9).Width = 17;
        package.SaveAs(new FileInfo(filePath));
    }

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
}

public class SellerProductCountResult
{
    public string Seller { get; set; } = "";
    public string? StoreName { get; set; }
    public string? StoreUrl { get; set; }
    public int? ProductCount { get; set; }
    public string Status { get; set; } = "";
    public decimal? SellerScore { get; set; }      // green badge on the store profile (e.g. 10)
    public decimal? RatingAverage { get; set; }    // product rating average (e.g. 4,6)
    public int? OldProductCount { get; set; }      // count from the earlier "Tüm ürünler" run, kept for comparison
    public string? Source { get; set; }            // Tam ad / Varyant / Arama / Chrome; empty in old files
    public string? Slug { get; set; }              // not exported
    public string? MerchantId { get; set; }        // not exported; used for the rating request
}

public record SellerJobEntry(int Progress, string Message, string Type);

public class SellerJob
{
    private readonly List<SellerJobEntry> _log = new();
    public string Id { get; init; } = "";
    public volatile bool Done;
    public int Progress { get; private set; }

    public void Add(int progress, string message, string type)
    {
        lock (_log)
        {
            _log.Add(new SellerJobEntry(progress, message, type));
            Progress = progress;
        }
    }

    public (List<SellerJobEntry> Entries, int Next) Since(int since)
    {
        lock (_log)
        {
            return (_log.Skip(Math.Max(0, since)).ToList(), _log.Count);
        }
    }
}