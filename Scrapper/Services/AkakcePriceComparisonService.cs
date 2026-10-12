using Scrapper.Models;
using System.Collections.Concurrent;

namespace Scrapper.Services;

/// <summary>
/// Akakce price comparison using Selenium (real browser) for both search and detail-page
/// validation - no Scrape.do API key required. Matching logic itself lives in
/// <see cref="AkakceMatchingEngine"/> and is shared with <see cref="AkakcePriceComparisonV2Service"/>
/// so both pipelines have identical match quality; only the detail-fetch mechanism differs.
/// </summary>
public class AkakcePriceComparisonService
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new();

    private const int MAX_CONSECUTIVE_FAILURES = 3;

    // Selenium detail-page loads are slow (Cloudflare-safe delays baked into AkakceScraper),
    // so we validate fewer candidates per row than the Scrape.do pipeline does.
    private const int TOP_CANDIDATES_TO_VALIDATE = 2;
    private const int DETAIL_FETCH_DELAY_MS = 500;

    public static void StopSession(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var cts))
            cts.Cancel();
    }

    public async Task CompareFromExcelAsync(
        Stream excelStream,
        Func<int, string, string, Task> onProgress,
        string? sessionId = null)
    {
        var cts = new CancellationTokenSource();
        if (!string.IsNullOrEmpty(sessionId))
            _sessions[sessionId] = cts;

        var rows = new List<PriceComparisonRow>();

        try
        {
            await onProgress(1, "Reading Excel file...", "info");

            var readResult = AkakceMatchingEngine.ReadInputExcel(excelStream);
            var inputRows = readResult.Rows;
            int duplicatesSkipped = readResult.DuplicatesSkipped;

            if (inputRows.Count == 0)
            {
                await onProgress(100, "No products found in the Excel file", "warning");
                await SendComplete(onProgress, null, 0);
                return;
            }

            var dupMsg = duplicatesSkipped > 0 ? $" ({duplicatesSkipped} duplicate row(s) skipped)" : "";
            await onProgress(5, $"Found {inputRows.Count} unique products to compare{dupMsg}", "success");

            using var scraper = new AkakceScraper();

            await onProgress(6, "Connecting to your Edge browser...", "info");
            var warmupSuccess = await scraper.WarmupAsync(onProgress);

            if (!warmupSuccess)
            {
                await onProgress(100, "Could not connect to Edge. See console for setup instructions.", "error");
                await SendComplete(onProgress, null, 0);
                return;
            }

            var progressPerProduct = 82.0 / inputRows.Count;
            var currentProgress = 12.0;
            int matchedCount = 0;
            int unmatchedCount = 0;
            int searchFailureCount = 0;
            int detailFailureCount = 0;
            int consecutiveFailures = 0;

            for (int i = 0; i < inputRows.Count; i++)
            {
                if (cts.Token.IsCancellationRequested)
                {
                    await onProgress((int)currentProgress, "Comparison stopped by user", "warning");
                    break;
                }

                var row = inputRows[i];
                var priceDisplay = row.IsStockOut ? "stock out" : row.MyPrice.ToString("N0");

                await onProgress((int)currentProgress,
                    $"[{i + 1}/{inputRows.Count}] {AkakceMatchingEngine.Truncate(row.SearchName, 50)} | My price: {priceDisplay} (✓{matchedCount} ✗{unmatchedCount})",
                    "info");

                MatchOutcome outcome;
                try
                {
                    outcome = await MatchRowAsync(scraper, row, onProgress, (int)currentProgress, cts.Token);
                }
                catch (Exception ex)
                {
                    row.ErrorMessage = ex.Message;
                    outcome = new MatchOutcome(false, false, false);
                    Console.WriteLine($"[PriceCompare] Row failed for '{row.SearchName}': {ex.Message}");
                }

                rows.Add(row);

                if (outcome.Matched)
                {
                    matchedCount++;
                    consecutiveFailures = 0;
                    await onProgress((int)currentProgress,
                        $"Matched: {AkakceMatchingEngine.Truncate(row.AkakceName, 45)}", "success");
                }
                else
                {
                    unmatchedCount++;
                    if (outcome.SearchFailed) searchFailureCount++;
                    if (outcome.DetailFailed) detailFailureCount++;

                    await onProgress((int)currentProgress,
                        $"No confident match: {AkakceMatchingEngine.Truncate(row.SearchName, 45)}", "warning");

                    consecutiveFailures++;
                    if (consecutiveFailures >= MAX_CONSECUTIVE_FAILURES && !cts.Token.IsCancellationRequested)
                    {
                        await onProgress((int)currentProgress,
                            $"{consecutiveFailures} consecutive failures — pausing 20s and reconnecting browser...",
                            "warning");
                        await Task.Delay(20000);
                        var rewarm = await scraper.WarmupAsync(onProgress);
                        await onProgress((int)currentProgress,
                            rewarm ? "Browser reconnected, resuming..." : "Reconnect failed, continuing anyway...",
                            rewarm ? "success" : "warning");
                        if (rewarm) consecutiveFailures = 0;
                    }
                }

                currentProgress += progressPerProduct;
            }

            foreach (var row in inputRows)
            {
                if (!rows.Contains(row))
                {
                    row.ErrorMessage = "Cancelled";
                    rows.Add(row);
                }
            }

            if (rows.Count > 0)
            {
                await onProgress(95, "Creating comparison Excel report...", "info");

                var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var fileName = $"AkakcePriceComparison_{timestamp}.xlsx";
                var filePath = Path.Combine(Directory.GetCurrentDirectory(), fileName);

                var exporter = new AkakcePriceComparisonExcelExporter();
                exporter.Export(rows, filePath);

                var done = rows.Count(r => r.IsSuccess);
                var failed = rows.Count - done;
                await onProgress(100,
                    $"Done! {done} matched, {failed} unmatched/failed. SearchFailures={searchFailureCount}, DetailFailures={detailFailureCount}",
                    "success");
                await SendComplete(onProgress, fileName, done);
            }
            else
            {
                await onProgress(100, "No products processed", "warning");
                await SendComplete(onProgress, null, 0);
            }
        }
        catch (Exception ex)
        {
            await onProgress(100, $"Error: {ex.Message}", "error");
            await SendComplete(onProgress, null, 0);
        }
        finally
        {
            if (!string.IsNullOrEmpty(sessionId))
                _sessions.TryRemove(sessionId, out _);
            cts.Dispose();
        }
    }

    private readonly record struct MatchOutcome(bool Matched, bool SearchFailed, bool DetailFailed);

    /// <summary>
    /// Runs the shared search-and-score pipeline, then validates the top candidates by scraping
    /// their detail pages with Selenium (instead of Scrape.do) before accepting a match.
    /// </summary>
    private static async Task<MatchOutcome> MatchRowAsync(
        AkakceScraper scraper,
        PriceComparisonRow row,
        Func<int, string, string, Task> onProgress,
        int pct,
        CancellationToken cancellationToken)
    {
        var fingerprint = AkakceMatchingEngine.BuildFingerprint(row);
        var queries = AkakceMatchingEngine.BuildSearchQueries(row, fingerprint);

        if (queries.Count == 0)
        {
            row.ErrorMessage = "No usable search query could be built";
            return new MatchOutcome(false, false, false);
        }

        var listingCandidates = await AkakceMatchingEngine.SearchAndScoreCandidatesAsync(
            (q, max) => scraper.SearchProductCandidatesAsync(q, max), row, fingerprint, queries, onProgress, pct, cancellationToken);

        if (listingCandidates.Count == 0)
        {
            row.ErrorMessage = "No relevant search candidates found";
            return new MatchOutcome(false, true, false);
        }

        var shortlisted = listingCandidates
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.TokenOverlapCount)
            .Take(TOP_CANDIDATES_TO_VALIDATE)
            .ToList();

        var validated = new List<ValidatedCandidate>();
        bool detailFailed = false;

        foreach (var candidate in shortlisted)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                var product = await scraper.ScrapeProductAsync(candidate.Candidate.Url, false);

                if (product == null || !product.IsSuccess)
                {
                    validated.Add(new ValidatedCandidate(
                        candidate.Candidate,
                        candidate.Score - 6,
                        candidate.Reasons.Append($"Detail scrape failed: {product?.ErrorMessage ?? "null"}").ToList(),
                        product));

                    detailFailed = true;
                }
                else
                {
                    var finalScore = AkakceMatchingEngine.ScoreDetailCandidate(row, fingerprint, candidate, product, out var detailReasons);

                    validated.Add(new ValidatedCandidate(
                        candidate.Candidate,
                        finalScore,
                        candidate.Reasons.Concat(detailReasons).Distinct().ToList(),
                        product));
                }
            }
            catch (Exception ex)
            {
                validated.Add(new ValidatedCandidate(
                    candidate.Candidate,
                    candidate.Score - 6,
                    candidate.Reasons.Append($"Detail validation failed: {ex.Message}").ToList(),
                    null));

                detailFailed = true;
            }

            try
            {
                await Task.Delay(DETAIL_FETCH_DELAY_MS, cancellationToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            row.ErrorMessage = "Cancelled";
            return new MatchOutcome(false, false, detailFailed);
        }

        if (validated.Count == 0)
        {
            row.ErrorMessage = "No candidate detail pages could be validated";
            return new MatchOutcome(false, false, true);
        }

        var orderedValidated = validated
            .OrderByDescending(x => x.Score)
            .ToList();

        var best = orderedValidated[0];
        var second = orderedValidated.Count > 1 ? orderedValidated[1] : null;

        if (AkakceMatchingEngine.IsConfidentMatch(best, second))
        {
            AkakceMatchingEngine.ApplyAcceptedMatch(row, best);
            return new MatchOutcome(true, false, detailFailed);
        }

        row.ErrorMessage = AkakceMatchingEngine.BuildNoConfidenceMessage(orderedValidated);
        return new MatchOutcome(false, false, detailFailed);
    }

    private static async Task SendComplete(Func<int, string, string, Task> onProgress, string? fileName, int productCount)
    {
        var data = new
        {
            complete = true,
            downloadUrl = fileName != null ? $"/api/download/{fileName}" : null,
            fileName,
            productCount
        };
        await onProgress(100, System.Text.Json.JsonSerializer.Serialize(data), "complete");
    }
}
