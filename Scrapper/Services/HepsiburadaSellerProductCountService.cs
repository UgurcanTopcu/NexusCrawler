using OfficeOpenXml;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Scrapper.Services;

/// <summary>
/// For each seller name (Excel column A) find the seller's Hepsiburada store and read its product count
/// ("N ürün listeleniyor" on the "Tüm ürünler" tab) and seller rating.
/// Phase 1: slug variants of the seller name -> /magaza/{slug}?tab=allproducts through Scrape.do (parallel).
/// Phase 2: sellers not resolved there -> Claude with web search finds the store; every candidate is opened and its
///          real store name is checked against the seller name (AI confirms partial matches).
/// Phase 3: only when the AI named a store whose page could not be opened -> Chrome types that name into the
///          Hepsiburada search box and takes the "Mağaza" suggestion; the opened store is checked the same way.
/// A row is "OK" only after its store name is verified.
/// </summary>
public class HepsiburadaSellerProductCountService
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new();
    private static readonly Random _random = new();

    private const string HomeUrl = "https://www.hepsiburada.com";
    private const int ScrapeDoParallelism = 10;     // phase 1
    private const int AiParallelism = 3;            // phase 2
    private const int CategoryParallelism = 4;      // phase 4 (each store does its category requests one by one)
    private const int SeleniumFallbackWindows = 2;  // phase 3
    private const bool Headless = false;            // visible Chrome window (phase 3 only)
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly Scrapper.Models.ScrapeDoConfig _config = new();
    private const int MaxAttempts = 3;
    private const int CheckpointEvery = 25;

    public const string MethodSlug = "URL varyantı";
    public const string MethodAi = "AI web arama";
    public const string MethodAiChrome = "AI + Hepsiburada arama (Chrome)";
    public const string MethodPrevious = "Önceki çalışma";
    public const string MatchAiConfirmed = "AI onaylı";

    static HepsiburadaSellerProductCountService()
    {
        ExcelPackage.LicenseContext = LicenseContext.NonCommercial;
    }

    public static void StopSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var cts))
            cts.Cancel();
    }

    /// <summary>Per-seller state carried between the phases; not exported.</summary>
    private sealed class SellerWork
    {
        public required SellerProductCountResult Result;
        public readonly List<string> TriedSlugs = new();
        public readonly List<string> Steps = new();
        public StorePage? PartialCandidate;   // store found by slug whose name only partially matches
        public string? ChromeSearchName;      // AI named a store but its page could not be opened
        public void Step(string s) => Steps.Add(s);
    }

    public async Task SearchSellersFromExcelAsync(
        Stream excelStream,
        Func<int, string, string, Task> onProgress,
        string? sessionId = null,
        string? originalFileName = null,
        Stream? previousStream = null,
        bool includeCategories = false)
    {
        var cts = new CancellationTokenSource();
        if (!string.IsNullOrEmpty(sessionId))
            _sessions[sessionId] = cts;

        var results = new ConcurrentDictionary<string, SellerProductCountResult>();
        var work = new ConcurrentDictionary<string, SellerWork>();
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

            // Resume: only verified OK rows of a previous result/checkpoint are skipped (see SellerExcelReader).
            if (previousStream != null)
            {
                var (previous, recheck) = SellerExcelReader.ReadPreviousResults(previousStream);
                var skipped = 0;
                foreach (var s in sellers)
                {
                    if (previous.TryGetValue(s, out var prev)) { results[s] = prev; skipped++; }
                }
                await onProgress(4, $"♻️ Previous results: {skipped:N0} verified OK seller(s) skipped, {recheck:N0} suspicious/incomplete OK row(s) will be re-checked", "info");
                if (skipped > 0) SaveCheckpoint(sellers, results, originalFileName);
            }
            var todo = sellers.Where(s => !results.ContainsKey(s)).ToList();
            foreach (var s in todo)
                work[s] = new SellerWork { Result = new SellerProductCountResult { Seller = s } };

            var ai = new HepsiburadaStoreAiResolver();
            await onProgress(4, ai.Enabled ? $"🤖 AI store lookup: enabled ({ai.ProviderName} + web search)" : $"🤖 {ai.DisabledReason}", ai.Enabled ? "info" : "warning");

            using var progressLock = new SemaphoreSlim(1, 1);
            var reported = 0;

            async Task ReportAsync(SellerWork w, int current, int total, int progress, string via)
            {
                var r = w.Result;
                r.Detail = string.Join(" → ", w.Steps);
                results[r.Seller] = r;
                var isError = r.Status.StartsWith("Error", StringComparison.OrdinalIgnoreCase);
                var ok = r.IsOk;
                var rating = r.SellerRating.HasValue ? $", puan {r.SellerRating:0.0}" : "";
                var msg = ok
                    ? $"✅ [{current:N0}/{total:N0}] {r.Seller}: {r.ProductCount:N0} products{rating} — {r.Method}, {r.MatchType} ({via})"
                    : $"{(isError ? "⚠️" : "❌")} [{current:N0}/{total:N0}] {r.Seller}: {r.Status} ({via})";

                await progressLock.WaitAsync(CancellationToken.None);
                try
                {
                    await onProgress(progress, msg, ok ? "success" : isError ? "error" : "warning");
                    if (Interlocked.Increment(ref reported) % CheckpointEvery == 0)
                        SaveCheckpoint(sellers, results, originalFileName);
                }
                finally
                {
                    progressLock.Release();
                }
            }

            // ---- Phase 1: slug variants via Scrape.do
            await onProgress(5, $"✅ {todo.Count:N0} of {sellers.Count:N0} sellers to process — phase 1: store URL variants via Scrape.do ({ScrapeDoParallelism} parallel)", "success");
            var completed = 0;
            await Parallel.ForEachAsync(
                todo,
                new ParallelOptions { MaxDegreeOfParallelism = ScrapeDoParallelism, CancellationToken = cts.Token },
                async (seller, ct) =>
                {
                    var w = work[seller];
                    try { await ResolveBySlugAsync(w, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        w.Result.Status = $"Error: {ex.Message}";
                    }
                    var current = Interlocked.Increment(ref completed);
                    await ReportAsync(w, current, todo.Count, (int)(5.0 + current * 50.0 / todo.Count), "Scrape.do");
                });

            // ---- Phase 2: AI lookup for everything phase 1 did not verify
            var aiTodo = todo.Where(s => !work[s].Result.IsOk).ToList();
            if (aiTodo.Count > 0)
            {
                await onProgress(55, ai.Enabled
                    ? $"🤖 Phase 2: {aiTodo.Count:N0} seller(s) not verified by URL — asking AI ({AiParallelism} parallel)"
                    : $"🤖 Phase 2 skipped for {aiTodo.Count:N0} seller(s): {ai.DisabledReason}", "info");

                var completed2 = 0;
                await Parallel.ForEachAsync(
                    aiTodo,
                    new ParallelOptions { MaxDegreeOfParallelism = ai.Enabled ? AiParallelism : 1, CancellationToken = cts.Token },
                    async (seller, ct) =>
                    {
                        var w = work[seller];
                        try { await ResolveWithAiAsync(w, ai, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            w.Result.Status = $"Error: {ex.Message}";
                        }
                        var current = Interlocked.Increment(ref completed2);
                        await ReportAsync(w, current, aiTodo.Count, (int)(55.0 + current * 30.0 / aiTodo.Count), "AI");
                    });
            }

            // ---- Phase 3: Chrome search with the store name the AI gave
            var chromeTodo = todo.Where(s => !work[s].Result.IsOk && work[s].ChromeSearchName != null).ToList();
            if (chromeTodo.Count > 0)
            {
                var workers = Math.Min(SeleniumFallbackWindows, chromeTodo.Count);
                await onProgress(85, $"🔁 Phase 3: {chromeTodo.Count:N0} seller(s) — AI named a store whose URL did not open; searching that name in Chrome ({workers} window(s))", "info");

                var completed3 = 0;
                await Parallel.ForEachAsync(
                    chromeTodo,
                    new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cts.Token },
                    async (seller, ct) =>
                    {
                        var w = work[seller];
                        IWebDriver? driver = null;
                        try
                        {
                            if (!driverPool.TryDequeue(out driver))
                            {
                                driver = CreateDriver();
                                allDrivers.Add(driver);
                            }
                            await ResolveWithChromeAsync(driver, w, ai, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            w.Step($"Chrome hatası: {ex.Message}");
                            driver = null; // possibly broken; drop it instead of reusing
                        }
                        finally
                        {
                            if (driver != null)
                                driverPool.Enqueue(driver);
                        }
                        var current = Interlocked.Increment(ref completed3);
                        await ReportAsync(w, current, chromeTodo.Count, (int)(85.0 + current * 10.0 / chromeTodo.Count), "Chrome");
                    });
            }

            MarkSharedStores(results.Values);

            // ---- Product rating average ("Ürün değerlendirmeleri") for every verified store
            await FetchProductRatingsAsync(results.Values.Where(r => r.IsOk && !r.ProductRatingAvg.HasValue).ToList(), onProgress, cts.Token);

            // ---- Phase 4 (optional): product count per store category via ?kategori=ID (plain Scrape.do requests)
            if (includeCategories)
                await FetchCategoryCountsAsync(results.Values.Where(r => r.IsOk).ToList(), onProgress, cts.Token);

            await onProgress(95, $"📊 Creating Excel report for {results.Count:N0} sellers...", "info");
            var fileName = BuildFileName(originalFileName, partial: false);
            ExportToExcel(Ordered(sellers, results), Path.Combine(Directory.GetCurrentDirectory(), fileName));

            var okCount = results.Values.Count(r => r.IsOk);
            await onProgress(100, $"✅ Done! Verified store for {okCount:N0}/{sellers.Count:N0} sellers", "success");
            await SendComplete(onProgress, fileName, okCount, sellers.Count);
        }
        catch (OperationCanceledException)
        {
            await onProgress(90, "⛔ Stopped by user", "warning");
            await ExportPartialAsync(onProgress, sellers, results, originalFileName);
        }
        catch (Exception ex)
        {
            await onProgress(100, $"❌ Error: {ex.Message}", "error");
            await ExportPartialAsync(onProgress, sellers, results, originalFileName);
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

    private async Task ExportPartialAsync(Func<int, string, string, Task> onProgress, List<string> sellers,
        ConcurrentDictionary<string, SellerProductCountResult> results, string? originalFileName)
    {
        if (results.IsEmpty)
        {
            await SendComplete(onProgress, null, 0, 0);
            return;
        }
        MarkSharedStores(results.Values);
        var fileName = BuildFileName(originalFileName, partial: true);
        ExportToExcel(Ordered(sellers, results), Path.Combine(Directory.GetCurrentDirectory(), fileName));
        await SendComplete(onProgress, fileName, results.Values.Count(r => r.IsOk), results.Count);
    }

    // ---------------------------------------------------------------- background jobs (survive closing the page)

    private static readonly ConcurrentDictionary<string, SellerJob> _jobs = new();

    public static SellerJob? GetJob(string jobId) => _jobs.TryGetValue(jobId, out var j) ? j : null;

    public static string? ActiveJobId => _jobs.Values.Where(j => !j.Done).Select(j => j.Id).FirstOrDefault();

    /// <summary>
    /// Starts the run in the background so it keeps going when the browser page is closed.
    /// Only one run at a time: if one is active its id is returned with alreadyRunning = true.
    /// </summary>
    public (string JobId, bool AlreadyRunning) StartJob(MemoryStream excel, MemoryStream? previous, string? originalFileName, bool includeCategories = false)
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
                    previous,
                    includeCategories);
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

    // ---------------------------------------------------------------- phase 1: slug variants

    /// <summary>
    /// Tries the store URL for each slug variant of the seller name. Exact / generic-word matches are accepted;
    /// a partial match is kept for the AI to confirm. A transport error stops the loop (the slug is not the problem).
    /// </summary>
    private async Task ResolveBySlugAsync(SellerWork w, CancellationToken ct)
    {
        var r = w.Result;
        var notFound = new List<string>();
        foreach (var slug in SlugVariants(r.Seller))
        {
            w.TriedSlugs.Add(slug);
            var page = await FetchStorePageAsync(slug, ct);

            if (page.Error != null)
            {
                FlushNotFound(w, notFound);
                w.Step($"/magaza/{slug}: {page.Error}");
                r.Status = $"Error: {page.Error}";
                return;
            }
            if (page.NotFound) { notFound.Add(slug); continue; }

            FlushNotFound(w, notFound);
            var match = SellerNameMatcher.Classify(r.Seller, page.Name);
            w.Step($"/magaza/{slug} → \"{page.Name}\" ({SellerNameMatcher.Label(match)})");

            if (SellerNameMatcher.IsTrusted(match))
            {
                Accept(r, page, MethodSlug, SellerNameMatcher.Label(match));
                return;
            }
            if (match == NameMatch.Partial && w.PartialCandidate == null)
                w.PartialCandidate = page;
        }
        FlushNotFound(w, notFound);

        if (w.PartialCandidate is { } cand)
            SetCheck(r, cand, MethodSlug, "isim kısmen tutuyor");
        else
            r.Status = "Mağaza bulunamadı";
    }

    private static void FlushNotFound(SellerWork w, List<string> slugs)
    {
        if (slugs.Count == 0) return;
        w.Step($"URL denendi, mağaza yok: {string.Join(", ", slugs)}");
        slugs.Clear();
    }

    // ---------------------------------------------------------------- phase 2: AI

    private async Task ResolveWithAiAsync(SellerWork w, HepsiburadaStoreAiResolver ai, CancellationToken ct)
    {
        var r = w.Result;
        if (!ai.Enabled)
        {
            w.Step(ai.DisabledReason ?? "AI devre dışı");
            return; // keep the phase 1 status ("Kontrol et" / "Mağaza bulunamadı" / Error)
        }

        // a) the slug phase found a store whose name only partially matches: ask whether it is the same seller
        if (w.PartialCandidate is { } cand)
        {
            if (await ConfirmAsync(w, ai, cand, MethodSlug, ct)) return;
        }

        // b) let the AI search for the store
        var lookup = await ai.FindStoreAsync(r.Seller, w.TriedSlugs, ct);
        if (lookup.Error != null)
        {
            w.Step(lookup.Error);
            if (KeepsStatus(r)) return;
            r.Status = "Mağaza bulunamadı (AI sorgulanamadı)";
            return;
        }
        if (!lookup.Found)
        {
            w.Step($"AI: Hepsiburada'da mağazası yok — {lookup.Evidence}");
            if (KeepsStatus(r)) return;
            r.Status = "Mağaza bulunamadı";
            return;
        }

        w.Step($"AI önerisi: \"{lookup.StoreName}\" (/magaza/{lookup.Slug}) — {lookup.Evidence}");

        if (!string.IsNullOrEmpty(lookup.Slug))
        {
            var page = await FetchStorePageAsync(lookup.Slug, ct);
            if (page.Error == null && !page.NotFound)
            {
                await VerifyCandidateAsync(w, ai, page, MethodAi, ct);
                return;
            }
            w.Step($"/magaza/{lookup.Slug} açılamadı ({page.Error ?? "mağaza yok"})");
        }

        if (!string.IsNullOrWhiteSpace(lookup.StoreName))
            w.ChromeSearchName = lookup.StoreName; // phase 3 types this name into the search box
        if (!KeepsStatus(r))
            r.Status = w.ChromeSearchName != null ? "Mağaza bulunamadı (AI adı Chrome ile aranacak)" : "Mağaza bulunamadı";
    }

    /// <summary>
    /// A "Kontrol et" row (store found, not verified) or a transport error (the slug may well exist) is more useful
    /// than "Mağaza bulunamadı", so an AI "not found" does not overwrite it.
    /// </summary>
    private static bool KeepsStatus(SellerProductCountResult r) =>
        r.Status.StartsWith("Kontrol et") || r.Status.StartsWith("Error");

    /// <summary>Checks a store page found by AI or Chrome: trusted name match -> OK, otherwise the AI must confirm.</summary>
    private async Task VerifyCandidateAsync(SellerWork w, HepsiburadaStoreAiResolver ai, StorePage page, string method, CancellationToken ct)
    {
        var match = SellerNameMatcher.Classify(w.Result.Seller, page.Name);
        w.Step($"/magaza/{page.Slug} → \"{page.Name}\" ({SellerNameMatcher.Label(match)})");
        if (SellerNameMatcher.IsTrusted(match))
        {
            Accept(w.Result, page, method, SellerNameMatcher.Label(match));
            return;
        }
        await ConfirmAsync(w, ai, page, method, ct);
    }

    private async Task<bool> ConfirmAsync(SellerWork w, HepsiburadaStoreAiResolver ai, StorePage page, string method, CancellationToken ct)
    {
        var r = w.Result;
        var verdict = await ai.ConfirmSameSellerAsync(r.Seller, page.Name ?? page.Slug, page.StoreUrl, ct);
        if (verdict.Error != null)
        {
            w.Step($"AI onayı alınamadı: {verdict.Error}");
            SetCheck(r, page, method, "AI onayı alınamadı");
            return false;
        }
        if (verdict.Same)
        {
            w.Step($"AI onayı: aynı satıcı — {verdict.Reason}");
            Accept(r, page, method, MatchAiConfirmed);
            return true;
        }
        w.Step($"AI: farklı satıcı — {verdict.Reason}");
        r.StoreName = page.Name;
        r.StoreUrl = page.StoreUrl;
        r.ProductCount = null; // another store: never report its numbers for this seller
        r.SellerRating = null;
        r.SellerRatingCount = null;
        r.MatchType = "Farklı";
        r.Method = method;
        r.Status = $"Ad eşleşmedi: {page.Name} (AI: farklı satıcı)";
        return false;
    }

    // ---------------------------------------------------------------- phase 3: Chrome search with the AI store name

    private async Task ResolveWithChromeAsync(IWebDriver driver, SellerWork w, HepsiburadaStoreAiResolver ai, CancellationToken ct)
    {
        var searchName = w.ChromeSearchName!;
        var hrefs = SearchStoreSuggestions(driver, searchName, ct);
        if (hrefs.Count == 0)
        {
            w.Step($"Chrome: \"{searchName}\" aramasında 'Mağaza' önerisi çıkmadı");
            if (!KeepsStatus(w.Result)) w.Result.Status = "Mağaza bulunamadı";
            return;
        }

        foreach (var href in hrefs.Take(3))
        {
            ct.ThrowIfCancellationRequested();
            var slug = SlugFromUrl(href);
            if (slug == null) continue;

            var page = await FetchStorePageAsync(slug, ct);
            if (page.Error != null)
            {
                // Scrape.do failed: read the same data from the page in Chrome
                driver.Navigate().GoToUrl($"{HomeUrl}/magaza/{slug}?tab=allproducts");
                Thread.Sleep(2500);
                page = ParseStorePage(slug, driver.PageSource);
            }
            if (page.NotFound || page.Error != null) continue;

            // the store must match the seller, not just the name we typed
            await VerifyCandidateAsync(w, ai, page, MethodAiChrome, ct);
            if (w.Result.IsOk) return;
        }
        if (!w.Result.IsOk && !w.Result.Status.StartsWith("Ad eşleşmedi") && !KeepsStatus(w.Result))
            w.Result.Status = "Mağaza bulunamadı";
    }

    /// <summary>
    /// Types <paramref name="name"/> into the Hepsiburada search box and returns the store links of the suggestions
    /// labelled "Mağaza". Only a link that points to /magaza/ is used; the store name is read later from the store
    /// page itself, never from the suggestion box (whose container also holds the keyword suggestions).
    /// </summary>
    private static List<string> SearchStoreSuggestions(IWebDriver driver, string name, CancellationToken ct)
    {
        var js = (IJavaScriptExecutor)driver;
        driver.Navigate().GoToUrl(HomeUrl);
        var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(15));
        TryDismissCookieBanner(driver);

        js.ExecuteScript("var i=document.querySelector(\"input[data-test-id='search-bar-input'], input[type='search']\"); if(i){i.click(); i.focus();}");
        Thread.Sleep(700);
        for (int t = 0; t < 3; t++)
        {
            try
            {
                var box = wait.Until(d => d.FindElements(By.CssSelector("input[type='search'], input[data-test-id='search-bar-input'], input[name='q']"))
                    .LastOrDefault(e => e.Displayed && e.Enabled));
                box.SendKeys(Keys.Control + "a");
                box.SendKeys(name);
                break;
            }
            catch (StaleElementReferenceException) when (t < 2) { Thread.Sleep(400); }
        }

        const string storeLinksJs = @"
            var out=[];
            var els=[...document.querySelectorAll('body *')].filter(function(e){return e.children.length===0 && e.textContent.trim()==='Mağaza' && e.offsetParent!==null;});
            for (var k=0;k<els.length;k++){
                var a=els[k].closest('a');
                if(a && a.href && a.href.indexOf('/magaza/')>=0 && out.indexOf(a.href)<0) out.push(a.href);
            }
            return out;";
        const string storeLabelsJs = @"
            return [...document.querySelectorAll('body *')].filter(function(e){return e.children.length===0 && e.textContent.trim()==='Mağaza' && e.offsetParent!==null && !e.closest('a');});";

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (js.ExecuteScript(storeLinksJs) is System.Collections.IList links && links.Count > 0)
                return links.Cast<object>().Select(o => o.ToString()!).ToList();

            // the suggestion row may be a clickable div instead of a link: click it and take the URL it opens
            if (js.ExecuteScript(storeLabelsJs) is System.Collections.IList labels && labels.Count > 0 && labels[0] is IWebElement label)
            {
                try { label.Click(); } catch { js.ExecuteScript("arguments[0].click();", label); }
                try
                {
                    new WebDriverWait(driver, TimeSpan.FromSeconds(6)).Until(d => d.Url.Contains("/magaza/", StringComparison.OrdinalIgnoreCase));
                    return new List<string> { driver.Url };
                }
                catch (WebDriverTimeoutException) { return new List<string>(); }
            }
            Thread.Sleep(500);
        }
        return new List<string>();
    }

    private static string? SlugFromUrl(string url)
    {
        var m = Regex.Match(url, @"/magaza/([^/?#]+)", RegexOptions.IgnoreCase);
        return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value).ToLowerInvariant() : null;
    }

    // ---------------------------------------------------------------- store page (Scrape.do) + parsing

    private sealed class StorePage
    {
        public required string Slug;
        public string? Name;
        public int? Count;
        public bool Capped;
        public double? SellerRating;
        public int? SellerRatingCount;
        public bool NotFound;
        public string? Error;
        public List<CategoryCount> Categories = new();
        public string? MerchantId;
        public string StoreUrl => $"{HomeUrl}/magaza/{Slug}?tab=allproducts";
    }

    private async Task<StorePage> FetchStorePageAsync(string slug, CancellationToken ct, string? categoryId = null)
    {
        var storeUrl = categoryId == null
            ? $"{HomeUrl}/magaza/{slug}?tab=allproducts"
            : $"{HomeUrl}/magaza/{slug}?kategori={categoryId}&tab=allproducts";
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
                    return new StorePage { Slug = slug, NotFound = true };
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                if (!resp.IsSuccessStatusCode)
                    return new StorePage { Slug = slug, Error = $"HTTP {(int)resp.StatusCode}" };

                var html = await resp.Content.ReadAsStringAsync(ct);
                return ParseStorePage(slug, html);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(2000 * attempt + _random.Next(500, 1500), ct);
            }
        }
        return new StorePage { Slug = slug, Error = last?.Message ?? "bilinmeyen hata" };
    }

    private static readonly Regex HtmlCountRegex = new(
        @"(\d[\d\.\,]*)\s*(\+?)\s*(?:</span>)?\s*(?:<!--\s*-->)?\s*ürün\s+listeleniyor",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RatingJsonRegex = new(
        @"""rating""\s*:\s*\{\s*""rating""\s*:\s*([\d.]+)\s*,\s*""feedbackCount""\s*:\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex DisplayedNameRegex = new(@"""displayedName""\s*:\s*""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled);
    private static readonly Regex MerchantIdRegex = new(
        @"""merchantDetail""\s*:\s*\{\s*""id""\s*:\s*""([0-9a-fA-F\-]{36})""", RegexOptions.Compiled);
    private static readonly Regex ProductRatingRegex = new(
        @"""rateData""\s*:\s*\{\s*""average""\s*:\s*""?([\d.,]+)""?\s*,\s*""totalVote""\s*:\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex UrlPostfixRegex = new(@"""urlPostfix""\s*:\s*""([^""]+)""", RegexOptions.Compiled);

    /// <summary>
    /// Reads count, store name and seller rating. Name and rating come from the MERCHANTINFO state JSON the page
    /// embeds (window.MCONTENT.MERCHANTINFO): full display name, unlike the visible header which can be truncated.
    /// </summary>
    private static StorePage ParseStorePage(string slug, string html)
    {
        var page = new StorePage { Slug = slug };
        if (html.Contains("Bağlantınız güvensiz", StringComparison.OrdinalIgnoreCase))
        {
            page.Error = "Hepsiburada erişimi engelledi";
            return page;
        }

        var infoAt = html.IndexOf("MCONTENT.MERCHANTINFO", StringComparison.Ordinal);
        var info = infoAt >= 0 ? html.Substring(infoAt, Math.Min(6000, html.Length - infoAt)) : "";

        var m = HtmlCountRegex.Match(html);
        if (m.Success)
        {
            page.Capped = m.Groups[2].Value == "+";
            if (int.TryParse(m.Groups[1].Value.Replace(".", "").Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
                page.Count = count;
        }

        if (info.Length > 0)
        {
            var rm = RatingJsonRegex.Match(info);
            if (rm.Success)
            {
                if (double.TryParse(rm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating)) page.SellerRating = rating;
                if (int.TryParse(rm.Groups[2].Value, out var fc)) page.SellerRatingCount = fc;
            }
            var nm = DisplayedNameRegex.Match(info);
            if (nm.Success)
            {
                try { page.Name = JsonSerializer.Deserialize<string>($"\"{nm.Groups[1].Value}\"")?.Trim(); }
                catch { page.Name = nm.Groups[1].Value.Trim(); }
            }
            var mid = MerchantIdRegex.Match(info);
            if (mid.Success) page.MerchantId = mid.Groups[1].Value;
            var pm = UrlPostfixRegex.Match(info);
            if (pm.Success) page.Slug = pm.Groups[1].Value.ToLowerInvariant(); // canonical slug (store may have been renamed)
        }

        page.Categories = ParseCategories(html);

        if (string.IsNullOrWhiteSpace(page.Name))
        {
            var h1 = Regex.Match(html, @"<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (h1.Success)
                page.Name = System.Net.WebUtility.HtmlDecode(Regex.Replace(h1.Groups[1].Value, "<.*?>", "")).Trim();
        }

        if (!page.Count.HasValue && info.Length == 0)
            page.NotFound = true; // not a store page (e.g. search/landing page returned with HTTP 200)
        return page;
    }

    // ---------------------------------------------------------------- product rating average

    /// <summary>
    /// The "Ürün değerlendirmeleri" average (e.g. 4,5) is not in the store page; the page loads it from
    /// usercontent.hepsiburada.com/productReviews?merchantId=GUID (JSON with "rateData":{"average":"4,5","totalVote":...}).
    /// The merchant GUID comes from the store page's MERCHANTINFO. Failures leave the cell empty, status is untouched.
    /// </summary>
    private async Task FetchProductRatingsAsync(List<SellerProductCountResult> oks,
        Func<int, string, string, Task> onProgress, CancellationToken ct)
    {
        if (oks.Count == 0) return;
        await onProgress(88, $"⭐ Product rating average for {oks.Count:N0} store(s)", "info");
        var done = 0;
        await Parallel.ForEachAsync(oks,
            new ParallelOptions { MaxDegreeOfParallelism = ScrapeDoParallelism, CancellationToken = ct },
            async (r, token) =>
            {
                try
                {
                    var merchantId = r.MerchantId;
                    if (merchantId == null)
                    {
                        var slug = SlugFromUrl(r.StoreUrl ?? "");
                        if (slug != null) merchantId = (await FetchStorePageAsync(slug, token)).MerchantId;
                    }
                    if (merchantId != null)
                    {
                        r.MerchantId = merchantId;
                        r.ProductRatingAvg = await FetchProductRatingAsync(merchantId, token);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* best-effort */ }
                var n = Interlocked.Increment(ref done);
                if (n % 25 == 0 || n == oks.Count)
                    await onProgress(88 + (int)(2.0 * n / oks.Count), $"⭐ Product ratings: {n:N0}/{oks.Count:N0}", "info");
            });
    }

    private async Task<double?> FetchProductRatingAsync(string merchantId, CancellationToken ct)
    {
        var url = $"https://usercontent.hepsiburada.com/productReviews?merchantId={merchantId}";
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var api = $"{_config.BaseUrl}?url={Uri.EscapeDataString(url)}&token={_config.ApiToken}";
                if (attempt == MaxAttempts) api += "&super=true";
                using var resp = await _http.GetAsync(api, ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
                if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                if (!resp.IsSuccessStatusCode) return null;
                var body = await resp.Content.ReadAsStringAsync(ct);
                // the JSON embeds the state as escaped text in "html": undo one level of escaping before matching
                var m = ProductRatingRegex.Match(body);
                if (!m.Success) m = ProductRatingRegex.Match(body.Replace("\\\"", "\""));
                if (!m.Success) return null; // store without reviews
                return double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var avg) ? avg : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt < MaxAttempts)
            {
                await Task.Delay(2000 * attempt + _random.Next(500, 1500), ct);
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- store categories

    private static readonly Regex CategoryRegex = new(
        @"""categoryId""\s*:\s*""(\d+)""\s*,\s*""urlValue""\s*:\s*""[^""]*""\s*,\s*""categoryName""\s*:\s*""((?:[^""\\]|\\.)*)""",
        RegexOptions.Compiled);

    /// <summary>Category filter list the store page embeds ("allCategories" in the page state), "Tüm kategoriler" excluded.</summary>
    private static List<CategoryCount> ParseCategories(string html)
    {
        var list = new List<CategoryCount>();
        var at = html.IndexOf("\"allCategories\":[", StringComparison.Ordinal);
        if (at < 0) return list;
        var end = html.IndexOf("\"totalProductCount\"", at, StringComparison.Ordinal);
        var block = html.Substring(at, (end > at ? end - at : Math.Min(8000, html.Length - at)));
        foreach (Match m in CategoryRegex.Matches(block))
        {
            var id = m.Groups[1].Value;
            if (id == "999999999" || list.Any(c => c.Id == id)) continue;
            string name;
            try { name = JsonSerializer.Deserialize<string>($"\"{m.Groups[2].Value}\"") ?? m.Groups[2].Value; }
            catch { name = m.Groups[2].Value; }
            list.Add(new CategoryCount { Id = id, Name = name.Trim() });
        }
        return list;
    }

    /// <summary>
    /// For every verified store: reads the category list (from the store page when not known yet) and then the
    /// "N ürün listeleniyor" count of ?kategori=ID. Clicking a category only adds that parameter to the URL,
    /// so no browser automation is needed. Failures leave the count empty; they never change the row status.
    /// </summary>
    private async Task FetchCategoryCountsAsync(List<SellerProductCountResult> oks,
        Func<int, string, string, Task> onProgress, CancellationToken ct)
    {
        if (oks.Count == 0) return;
        await onProgress(90, $"🗂️ Phase 4: category counts for {oks.Count:N0} store(s)", "info");
        var done = 0;
        await Parallel.ForEachAsync(oks,
            new ParallelOptions { MaxDegreeOfParallelism = CategoryParallelism, CancellationToken = ct },
            async (r, token) =>
            {
                try
                {
                    var slug = SlugFromUrl(r.StoreUrl ?? "");
                    if (slug == null) return;
                    if (r.Categories.Count == 0)
                    {
                        var main = await FetchStorePageAsync(slug, token);
                        r.Categories = main.Categories;
                    }
                    foreach (var c in r.Categories.Where(c => !c.Count.HasValue))
                    {
                        await Task.Delay(_random.Next(150, 500), token);
                        var page = await FetchStorePageAsync(slug, token, c.Id);
                        c.Count = page.Count;
                        c.Capped = page.Capped;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* best-effort */ }
                var n = Interlocked.Increment(ref done);
                if (n % 10 == 0 || n == oks.Count)
                    await onProgress(90 + (int)(4.0 * n / oks.Count), $"🗂️ Categories: {n:N0}/{oks.Count:N0} store(s)", "info");
            });
    }

    // ---------------------------------------------------------------- result helpers

    private static void Accept(SellerProductCountResult r, StorePage page, string method, string matchType)
    {
        r.StoreName = page.Name;
        r.StoreUrl = page.StoreUrl;
        r.ProductCount = page.Count;
        r.SellerRating = page.SellerRating;
        r.SellerRatingCount = page.SellerRatingCount;
        r.Categories = page.Categories;
        r.MerchantId = page.MerchantId;
        r.Method = method;
        r.MatchType = matchType;
        r.Status = !page.Count.HasValue ? "Kontrol et: mağaza doğrulandı ama ürün sayısı okunamadı"
            : page.Capped ? "OK (10.000+ üst sınır, gerçek sayı daha fazla)"
            : "OK";
    }

    /// <summary>Store found but not verified: numbers are kept (yellow row) so a person can decide.</summary>
    private static void SetCheck(SellerProductCountResult r, StorePage page, string method, string why)
    {
        r.StoreName = page.Name;
        r.StoreUrl = page.StoreUrl;
        r.ProductCount = page.Count;
        r.SellerRating = page.SellerRating;
        r.SellerRatingCount = page.SellerRatingCount;
        r.Categories = page.Categories;
        r.MerchantId = page.MerchantId;
        r.Method = method;
        r.MatchType = "Kontrol et";
        r.Status = $"Kontrol et: {page.Name} ({why})";
    }

    /// <summary>Several sellers verified to the same store: only exact name matches stay OK.</summary>
    private static void MarkSharedStores(IEnumerable<SellerProductCountResult> all)
    {
        var groups = all.Where(r => r.IsOk && !string.IsNullOrEmpty(r.StoreUrl))
            .GroupBy(r => r.StoreUrl!.Split('?')[0], StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);
        foreach (var g in groups)
        {
            foreach (var r in g.Where(r => r.MatchType != "Tam"))
            {
                r.Status = $"Kontrol et: aynı mağaza {g.Count()} satıcıya eşleşti ({string.Join(", ", g.Select(x => x.Seller))})";
                r.MatchType = "Kontrol et";
            }
        }
    }

    // ---------------------------------------------------------------- selenium setup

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

    // ---------------------------------------------------------------- slugs

    /// <summary>
    /// Candidate store slugs for a seller name: "Tonerin Burada" -> tonerin-burada, tonerinburada;
    /// "OverGame" -> overgame, over-game. Distinct, in order of likelihood.
    /// </summary>
    private static List<string> SlugVariants(string seller)
    {
        var list = new List<string>();
        void Add(string s) { if (s.Length > 0 && !list.Contains(s)) list.Add(s); }

        var spaced = Regex.Replace(seller.Trim(), @"(?<=[a-zçğıöşü0-9])(?=[A-ZÇĞİÖŞÜ])", " ");
        var plain = Slugify(seller);
        Add(plain);
        Add(plain.Replace("-", ""));
        Add(Slugify(spaced));
        Add(Slugify(spaced).Replace("-", ""));
        return list;
    }

    private static string Slugify(string s)
    {
        var map = new Dictionary<char, string> { ['ı'] = "i", ['İ'] = "i", ['ş'] = "s", ['Ş'] = "s", ['ğ'] = "g", ['Ğ'] = "g", ['ü'] = "u", ['Ü'] = "u", ['ö'] = "o", ['Ö'] = "o", ['ç'] = "c", ['Ç'] = "c", ['&'] = "-and-" };
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s.Trim())
        {
            if (map.TryGetValue(ch, out var r)) sb.Append(r);
            else if (char.IsLetterOrDigit(ch) && ch < 128) sb.Append(char.ToLowerInvariant(ch));
            else if (char.IsWhiteSpace(ch) || ch == '-' || ch == '_') sb.Append('-');
        }
        return Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
    }

    // ---------------------------------------------------------------- export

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

    /// <summary>Column titles; SellerExcelReader finds columns by these names when resuming.</summary>
    public static class Columns
    {
        public const string Seller = "Satıcı";
        public const string StoreName = "Mağaza Adı";
        public const string ProductCount = "Ürün Sayısı";
        public const string SellerRating = "Satıcı Puanı";
        public const string SellerRatingCount = "Satıcı Puanı Değ. Sayısı";
        public const string ProductRatingAvg = "Ürün Puan Ort.";
        public const string Status = "Durum";
        public const string Method = "Yöntem";
        public const string MatchType = "Eşleşme";
        public const string Detail = "Detay (uygulanan adımlar)";
        public const string StoreUrl = "Mağaza URL";
    }

    private static void ExportToExcel(List<SellerProductCountResult> results, string filePath)
    {
        using var package = new ExcelPackage();
        var ws = package.Workbook.Worksheets.Add("Seller Product Counts");

        string[] headers =
        {
            Columns.Seller, Columns.StoreName, Columns.ProductCount, Columns.SellerRating, Columns.SellerRatingCount,
            Columns.ProductRatingAvg, Columns.Status, Columns.Method, Columns.MatchType, Columns.Detail, Columns.StoreUrl
        };
        WriteHeader(ws, headers);

        int row = 2;
        foreach (var r in results)
        {
            ws.Cells[row, 1].Value = r.Seller;
            ws.Cells[row, 2].Value = r.StoreName ?? "";
            if (r.ProductCount.HasValue) ws.Cells[row, 3].Value = r.ProductCount.Value;
            if (r.SellerRating.HasValue) ws.Cells[row, 4].Value = r.SellerRating.Value;
            if (r.SellerRatingCount.HasValue) ws.Cells[row, 5].Value = r.SellerRatingCount.Value;
            if (r.ProductRatingAvg.HasValue) ws.Cells[row, 6].Value = r.ProductRatingAvg.Value;
            ws.Cells[row, 7].Value = r.Status;
            ws.Cells[row, 8].Value = r.Method ?? "";
            ws.Cells[row, 9].Value = r.MatchType ?? "";
            ws.Cells[row, 10].Value = r.Detail ?? "";
            ws.Cells[row, 11].Value = r.StoreUrl ?? "";

            var color = r.IsOk ? System.Drawing.Color.LightGreen
                : r.Status.StartsWith("Kontrol et") ? System.Drawing.Color.LightYellow
                : System.Drawing.Color.LightCoral;
            ws.Cells[row, 7].Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
            ws.Cells[row, 7].Style.Fill.BackgroundColor.SetColor(color);
            row++;
        }

        int[] widths = { 34, 34, 12, 12, 14, 14, 40, 26, 16, 90, 60 };
        for (int i = 0; i < widths.Length; i++) ws.Column(i + 1).Width = widths[i];
        ws.Column(10).Style.WrapText = false;
        ws.View.FreezePanes(2, 2);

        // second sheet: everything that is not verified, for a quick manual pass
        var miss = package.Workbook.Worksheets.Add("Bulunamayanlar");
        WriteHeader(miss, new[] { Columns.Seller, Columns.Status, Columns.Detail, "Bulunan Mağaza URL" });
        int mrow = 2;
        foreach (var r in results.Where(r => !r.IsOk))
        {
            miss.Cells[mrow, 1].Value = r.Seller;
            miss.Cells[mrow, 2].Value = r.Status;
            miss.Cells[mrow, 3].Value = r.Detail ?? "";
            miss.Cells[mrow, 4].Value = r.StoreUrl ?? "";
            mrow++;
        }
        miss.Column(1).Width = 34; miss.Column(2).Width = 50; miss.Column(3).Width = 100; miss.Column(4).Width = 60;

        // third sheet: product count per store category (only when the category phase ran)
        if (results.Any(r => r.Categories.Any(c => c.Count.HasValue)))
        {
            var cat = package.Workbook.Worksheets.Add("Kategoriler");
            WriteHeader(cat, new[] { Columns.Seller, Columns.StoreName, "Kategori", "Kategori ID", "Kategori Ürün Sayısı", Columns.ProductCount });
            int crow = 2;
            foreach (var r in results.Where(r => r.IsOk))
            {
                foreach (var c in r.Categories)
                {
                    cat.Cells[crow, 1].Value = r.Seller;
                    cat.Cells[crow, 2].Value = r.StoreName ?? "";
                    cat.Cells[crow, 3].Value = c.Name;
                    cat.Cells[crow, 4].Value = c.Id;
                    if (c.Count.HasValue) cat.Cells[crow, 5].Value = c.Count.Value;
                    if (r.ProductCount.HasValue) cat.Cells[crow, 6].Value = r.ProductCount.Value;
                    crow++;
                }
            }
            cat.Column(1).Width = 34; cat.Column(2).Width = 34; cat.Column(3).Width = 40; cat.Column(4).Width = 14; cat.Column(5).Width = 20; cat.Column(6).Width = 14;
            cat.View.FreezePanes(2, 1);
        }

        package.SaveAs(new FileInfo(filePath));
    }

    private static void WriteHeader(ExcelWorksheet ws, string[] headers)
    {
        for (int i = 0; i < headers.Length; i++)
            ws.Cells[1, i + 1].Value = headers[i];
        using var range = ws.Cells[1, 1, 1, headers.Length];
        range.Style.Font.Bold = true;
        range.Style.Fill.PatternType = OfficeOpenXml.Style.ExcelFillStyle.Solid;
        range.Style.Fill.BackgroundColor.SetColor(System.Drawing.Color.LightBlue);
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
        await onProgress(100, JsonSerializer.Serialize(data), "complete");
    }
}

public class SellerProductCountResult
{
    public string Seller { get; set; } = "";
    public string? StoreName { get; set; }
    public string? StoreUrl { get; set; }
    public int? ProductCount { get; set; }
    public double? SellerRating { get; set; }
    public int? SellerRatingCount { get; set; }
    public double? ProductRatingAvg { get; set; }
    public string Status { get; set; } = "";
    /// <summary>How the store was found: URL varyantı / AI web arama / AI + Hepsiburada arama (Chrome) / Önceki çalışma.</summary>
    public string? Method { get; set; }
    /// <summary>Why the store is accepted: Tam / Ek kelime farkı / AI onaylı / Kontrol et / Farklı.</summary>
    public string? MatchType { get; set; }
    /// <summary>Every step applied, in order (slugs tried, AI answers, checks).</summary>
    public string? Detail { get; set; }
    /// <summary>Store categories with their product counts (only filled when the category option is on).</summary>
    public List<CategoryCount> Categories { get; set; } = new();
    /// <summary>Hepsiburada merchant GUID of the store (needed for the product review summary); not exported.</summary>
    public string? MerchantId { get; set; }

    public bool IsOk => Status.StartsWith("OK", StringComparison.Ordinal);
}

public class CategoryCount
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int? Count { get; set; }
    public bool Capped { get; set; }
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
