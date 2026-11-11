using HtmlAgilityPack;
using System.Text.RegularExpressions;

namespace Scrapper.Services;

/// <summary>
/// Reads a Hepsiburada /ara search results page: did it match anything, and
/// which product page does the first real hit point at.
/// </summary>
public static class HepsiburadaSearchResultParser
{
    private const string BaseUrl = "https://www.hepsiburada.com";

    private static readonly string[] NoResultMarkers =
    {
        "Aramana uygun ürün bulunamadı",
        "no-result-view",
        "Aradığın ürünü bulamadık"
    };

    /// <summary>
    /// True when the page is Hepsiburada's "nothing matched" view.
    /// </summary>
    public static bool IsNoResultPage(string html)
    {
        if (string.IsNullOrEmpty(html))
            return true;

        return NoResultMarkers.Any(marker => html.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// First non-sponsored product link on the page, as an absolute URL with the
    /// query string and fragment stripped. Null when the page matched nothing.
    /// </summary>
    public static string? FindFirstProductUrl(string html)
    {
        if (IsNoResultPage(html))
            return null;

        var htmlDoc = new HtmlDocument();
        htmlDoc.LoadHtml(html);

        var href = ExtractFirstProductHref(htmlDoc);
        if (string.IsNullOrEmpty(href))
            return null;

        if (href.StartsWith('/'))
            href = BaseUrl + href;

        return href.Split('?')[0].Split('#')[0];
    }

    private static string? ExtractFirstProductHref(HtmlDocument htmlDoc)
    {
        // Product cards first, then every remaining anchor as a fallback - the
        // search page markup changes often enough that the narrow selector misses.
        var productLinks = htmlDoc.DocumentNode.SelectNodes("//a[contains(@href, '-pm-') or contains(@href, '-p-')]");
        var match = FirstProductHref(productLinks);
        if (match != null)
            return match;

        return FirstProductHref(htmlDoc.DocumentNode.SelectNodes("//a[@href]"));
    }

    private static string? FirstProductHref(HtmlNodeCollection? links)
    {
        if (links == null)
            return null;

        foreach (var link in links)
        {
            var href = link.GetAttributeValue("href", "");
            if (!string.IsNullOrWhiteSpace(href) &&
                !href.Contains("adservice", StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(href, @"-pm?-[A-Z0-9]+", RegexOptions.IgnoreCase))
            {
                return href;
            }
        }

        return null;
    }
}
