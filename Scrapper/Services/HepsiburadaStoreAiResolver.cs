using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace Scrapper.Services;

/// <summary>
/// Asks Claude (with web search limited to hepsiburada.com) to find a seller's Hepsiburada store,
/// and to judge whether a seller name and a store name are the same business.
/// Credentials: ANTHROPIC_API_KEY, or a profile from "ant auth login". Without them the resolver is disabled
/// and the caller keeps its non-AI result.
/// </summary>
public sealed class HepsiburadaStoreAiResolver
{
    private const string Model = "claude-opus-5-5";
    private const string FallbackBeta = "server-side-fallback-2026-07-01";

    private readonly AnthropicClient? _client;
    private readonly ConcurrentDictionary<string, Task<AiStoreLookup>> _findCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<AiSameSeller>> _confirmCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile string? _disabledReason;

    public HepsiburadaStoreAiResolver()
    {
        if (!HasCredentials())
        {
            _disabledReason = "AI devre dışı (ANTHROPIC_API_KEY ya da 'ant auth login' yok)";
            return;
        }
        try { _client = new AnthropicClient(); }
        catch (Exception ex) { _disabledReason = $"AI devre dışı ({ex.Message})"; }
    }

    public bool Enabled => _client != null && _disabledReason == null;
    public string? DisabledReason => _disabledReason;

    private static bool HasCredentials()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))) return true;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN"))) return true;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_PROFILE"))) return true;
        // profile written by "ant auth login"
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Directory.Exists(Path.Combine(home, ".config", "anthropic"));
    }

    // ------------------------------------------------------------------ find

    private const string FindSystem = """
        You find seller storefronts on hepsiburada.com, a Turkish marketplace. A store page URL looks like
        https://www.hepsiburada.com/magaza/{slug}. You get a seller name from a retailer's list of competitor sellers;
        it can be a trade name, a brand or a company name.

        Search hepsiburada.com and decide whether this seller has a Hepsiburada store.
        - found=true only when a search result shows a hepsiburada.com/magaza/ page of the SAME business:
          the same name, or clearly the same company (legal name vs. trade name, same brand).
        - A store whose name only shares a word or looks similar (e.g. "Dream Telekomünikasyon" vs "Dreame Türkiye",
          "Karakaya Bilişim" vs "Adakale Bilişim") is a different business: found=false.
        - Product pages sold by the seller count as evidence only if they name the seller and link its /magaza/ page.
        - When unsure, answer found=false. A wrong store is worse than no store.

        storeSlug is the part after /magaza/ (no query string). evidence: one short Turkish sentence saying what you saw.
        """;

    private static readonly Dictionary<string, JsonElement> FindSchema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            found = new { type = "boolean" },
            storeSlug = new { type = "string" },
            storeName = new { type = "string" },
            evidence = new { type = "string" }
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "found", "storeSlug", "storeName", "evidence" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    public Task<AiStoreLookup> FindStoreAsync(string seller, IReadOnlyCollection<string> triedSlugs, CancellationToken ct) =>
        _findCache.GetOrAdd(seller, s => FindStoreCoreAsync(s, triedSlugs, ct));

    private async Task<AiStoreLookup> FindStoreCoreAsync(string seller, IReadOnlyCollection<string> triedSlugs, CancellationToken ct)
    {
        if (!Enabled) return AiStoreLookup.Failed(_disabledReason ?? "AI devre dışı");

        var prompt = $"Seller name: {seller}\n" +
                     (triedSlugs.Count > 0 ? $"These store URLs were already tried and are not this seller's store: {string.Join(", ", triedSlugs.Select(t => "/magaza/" + t))}\n" : "") +
                     "Find this seller's Hepsiburada store.";
        try
        {
            var json = await AskJsonAsync(FindSystem, prompt, FindSchema, webSearch: true, Effort.Medium, ct);
            if (json == null) return AiStoreLookup.Failed("AI yanıt vermedi");

            var found = json.Value.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.True;
            var slug = CleanSlug(json.Value.TryGetProperty("storeSlug", out var s) ? s.GetString() : null);
            var name = json.Value.TryGetProperty("storeName", out var n) ? n.GetString()?.Trim() : null;
            var evidence = json.Value.TryGetProperty("evidence", out var e) ? e.GetString()?.Trim() : null;

            if (found && string.IsNullOrEmpty(slug) && string.IsNullOrEmpty(name))
                found = false;
            return new AiStoreLookup(found, slug, name, evidence ?? "", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return AiStoreLookup.Failed(Describe(ex));
        }
    }

    // ------------------------------------------------------------------ confirm

    private const string ConfirmSystem = """
        You decide whether a seller name from a retailer's competitor list and a Hepsiburada store are the same business.
        Same business: identical name, legal name vs. trade name of the same company, or the same brand with a generic
        addition (Türkiye, Store, Resmi, Official, Ltd Şti...).
        Different business: the names only share a common word (Bilişim, Teknoloji, Müzik, Store, Home...) or are spelled
        similarly but refer to another company. When unsure, answer same=false.
        reason: one short Turkish sentence.
        """;

    private static readonly Dictionary<string, JsonElement> ConfirmSchema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            same = new { type = "boolean" },
            reason = new { type = "string" }
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "same", "reason" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    public Task<AiSameSeller> ConfirmSameSellerAsync(string seller, string storeName, string storeUrl, CancellationToken ct) =>
        _confirmCache.GetOrAdd($"{seller}\u0001{storeName}", _ => ConfirmCoreAsync(seller, storeName, storeUrl, ct));

    private async Task<AiSameSeller> ConfirmCoreAsync(string seller, string storeName, string storeUrl, CancellationToken ct)
    {
        if (!Enabled) return new AiSameSeller(false, "", _disabledReason ?? "AI devre dışı");
        try
        {
            var prompt = $"Seller name in the list: {seller}\nHepsiburada store name: {storeName}\nStore URL: {storeUrl}\nSame business?";
            var json = await AskJsonAsync(ConfirmSystem, prompt, ConfirmSchema, webSearch: false, Effort.Low, ct);
            if (json == null) return new AiSameSeller(false, "", "AI yanıt vermedi");
            var same = json.Value.TryGetProperty("same", out var s) && s.ValueKind == JsonValueKind.True;
            var reason = json.Value.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
            return new AiSameSeller(same, reason, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new AiSameSeller(false, "", Describe(ex));
        }
    }

    // ------------------------------------------------------------------ plumbing

    private async Task<JsonElement?> AskJsonAsync(
        string system, string prompt, Dictionary<string, JsonElement> schema, bool webSearch, Effort effort, CancellationToken ct)
    {
        var messages = new List<BetaMessageParam> { new BetaUserMessageParam { Content = prompt } };

        // a server-side web search can stop with pause_turn; send the turn back to let it continue
        for (int turn = 0; turn < 4; turn++)
        {
            var p = new MessageCreateParams
            {
                Model = Model,
                MaxTokens = 16000,
                Betas = [FallbackBeta],
                Fallbacks = new Default(),
                System = system,
                OutputConfig = new BetaOutputConfig
                {
                    Effort = effort,
                    Format = new BetaJsonOutputFormat { Schema = schema },
                },
                Messages = messages,
            };
            if (webSearch)
            {
                p = p with
                {
                    Tools = [new BetaToolUnion(new BetaWebSearchTool20260318 { AllowedDomains = ["hepsiburada.com"], MaxUses = 5 })]
                };
            }

            BetaMessage resp;
            try
            {
                resp = await _client!.Beta.Messages.Create(p, ct);
            }
            catch (AnthropicUnauthorizedException)
            {
                _disabledReason = "AI devre dışı (kimlik doğrulama başarısız: API anahtarını kontrol et)";
                throw;
            }

            var stop = resp.StopReason?.Raw();
            if (stop == "refusal") return null;
            if (stop == "pause_turn")
            {
                messages.Add(new BetaAssistantMessageParam { Content = resp.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList() });
                continue;
            }

            var text = string.Concat(resp.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start) return null;
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            return doc.RootElement.Clone();
        }
        return null;
    }

    private static string? CleanSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        var m = Regex.Match(s, @"/magaza/([^/?#\s]+)", RegexOptions.IgnoreCase);
        if (m.Success) s = m.Groups[1].Value;
        s = s.Split('?', '#')[0].Trim('/').ToLowerInvariant();
        return Regex.IsMatch(s, "^[a-z0-9][a-z0-9-]*$") ? s : null;
    }

    private static string Describe(Exception ex) => ex switch
    {
        AnthropicUnauthorizedException => "AI kimlik doğrulama başarısız",
        AnthropicRateLimitException => "AI hız sınırı (429)",
        _ => $"AI hatası: {ex.Message}"
    };
}

public record AiStoreLookup(bool Found, string? Slug, string? StoreName, string Evidence, string? Error)
{
    public static AiStoreLookup Failed(string error) => new(false, null, null, "", error);
}

public record AiSameSeller(bool Same, string Reason, string? Error);
