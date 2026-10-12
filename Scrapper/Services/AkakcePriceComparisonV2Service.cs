using OfficeOpenXml;
using Scrapper.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Scrapper.Services;

/// <summary>
/// Akakce price comparison using Scrape.do for both search and detail-page fetches - pure HTTP,
/// no Selenium/Edge browser required. Matching logic itself lives in
/// <see cref="AkakceMatchingEngine"/> and is shared with <see cref="AkakcePriceComparisonService"/>
/// so both pipelines have identical match quality - only the fetch mechanism differs.
/// </summary>
public class AkakcePriceComparisonV2Service
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new();

    private readonly AkakceScrapeDoService _scrapeDoService;

    private const int TOP_CANDIDATES_TO_VALIDATE = 4;
    private const int SCRAPEDO_DELAY_MS = 450;

    public AkakcePriceComparisonV2Service(AkakceScrapeDoService scrapeDoService)
    {
        _scrapeDoService = scrapeDoService;
    }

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
        if (!string.IsNullOrWhiteSpace(sessionId))
            _sessions[sessionId!] = cts;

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
            await onProgress(4, $"Found {inputRows.Count} unique products{dupMsg}", "success");

            await onProgress(8, "Starting product matching via Scrape.do...", "info");

            int matchedCount = 0;
            int unmatchedCount = 0;
            int searchFailureCount = 0;
            int detailFailureCount = 0;

            double progressBase = 10.0;
            double progressPerRow = 84.0 / inputRows.Count;

            for (int i = 0; i < inputRows.Count; i++)
            {
                if (cts.Token.IsCancellationRequested)
                    break;

                var row = inputRows[i];
                var pct = (int)Math.Min(94, progressBase + (i * progressPerRow));

                try
                {
                    await onProgress(
                        pct,
                        $"[{i + 1}/{inputRows.Count}] Matching: {AkakceMatchingEngine.Truncate(row.SearchName, 70)}",
                        "info");

                    var outcome = await MatchRowAsync(row, onProgress, pct, cts.Token);

                    rows.Add(row);

                    if (outcome.Matched)
                    {
                        matchedCount++;
                        await onProgress(
                            pct,
                            $"Matched: {AkakceMatchingEngine.Truncate(row.AkakceName, 70)}",
                            "success");
                    }
                    else
                    {
                        unmatchedCount++;
                        if (outcome.SearchFailed) searchFailureCount++;
                        if (outcome.DetailFailed) detailFailureCount++;

                        await onProgress(
                            pct,
                            $"No confident match: {AkakceMatchingEngine.Truncate(row.SearchName, 60)}",
                            "warning");
                    }
                }
                catch (Exception ex)
                {
                    row.ErrorMessage = ex.Message;
                    rows.Add(row);
                    unmatchedCount++;

                    Console.WriteLine($"[PriceCompV2] Row failed for '{row.SearchName}': {ex.Message}");
                }
            }

            foreach (var row in inputRows)
            {
                if (!rows.Contains(row))
                {
                    row.ErrorMessage = "Cancelled";
                    rows.Add(row);
                }
            }

            await onProgress(
                95,
                $"Creating comparison Excel report... Matched={matchedCount}, Unmatched={unmatchedCount}",
                "info");

            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var fileName = $"AkakcePriceComparison_{timestamp}.xlsx";
            var filePath = Path.Combine(Directory.GetCurrentDirectory(), fileName);

            var exporter = new AkakcePriceComparisonExcelExporter();
            exporter.Export(rows, filePath);

            var done = rows.Count(r => r.IsSuccess);
            var failed = rows.Count - done;

            await onProgress(
                100,
                $"Done! {done} matched, {failed} unmatched/failed. SearchFailures={searchFailureCount}, DetailFailures={detailFailureCount}",
                "success");

            await SendComplete(onProgress, fileName, done);
        }
        catch (Exception ex)
        {
            await onProgress(100, $"Error: {ex.Message}", "error");
            await SendComplete(onProgress, null, 0);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
                _sessions.TryRemove(sessionId!, out _);

            cts.Dispose();
        }
    }

    private readonly record struct MatchOutcome(bool Matched, bool SearchFailed, bool DetailFailed);

    private async Task<MatchOutcome> MatchRowAsync(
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
            (q, max) => _scrapeDoService.SearchProductCandidatesAsync(q, max), row, fingerprint, queries, onProgress, pct, cancellationToken);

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

        await onProgress(
            pct,
            $"Validating top {shortlisted.Count} candidate(s) via detail pages...",
            "info");

        var validated = new List<ValidatedCandidate>();
        bool detailFailed = false;

        foreach (var candidate in shortlisted)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                var product = await _scrapeDoService.ScrapeProductAsync(candidate.Candidate.Url);

                if (product == null)
                {
                    validated.Add(new ValidatedCandidate(
                        candidate.Candidate,
                        candidate.Score - 6,
                        candidate.Reasons.Append("Detail page returned null").ToList(),
                        null));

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
                await Task.Delay(SCRAPEDO_DELAY_MS, cancellationToken);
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
