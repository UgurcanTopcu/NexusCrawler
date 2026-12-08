using System.Globalization;
using System.Text;

namespace Scrapper.Services;

public enum NameMatch
{
    /// <summary>Same name once case, Turkish letters, spaces and punctuation are ignored.</summary>
    Exact,
    /// <summary>Same name apart from generic words such as "Türkiye", "Store", "Resmi", "Ltd Şti".</summary>
    GenericSuffix,
    /// <summary>One name contains the other but the extra part is not generic ("Teknoen" vs "Teknoen Ai"): needs a check.</summary>
    Partial,
    Different
}

/// <summary>
/// Decides whether a seller name from the input list and a Hepsiburada store name are the same business.
/// Only <see cref="NameMatch.Exact"/> and <see cref="NameMatch.GenericSuffix"/> are trusted without a further check.
/// </summary>
public static class SellerNameMatcher
{
    // Kept short on purpose: words that never tell two businesses apart.
    private static readonly HashSet<string> GenericWords = new(StringComparer.Ordinal)
    {
        "turkiye", "turkey", "tr", "store", "magaza", "magazasi", "magazacilik", "resmi", "official", "shop", "online",
        "ltd", "sti", "limited", "sirketi", "as", "tic", "ticaret", "san", "sanayi", "ve"
    };

    public static bool IsTrusted(NameMatch m) => m is NameMatch.Exact or NameMatch.GenericSuffix;

    public static NameMatch Classify(string seller, string? store)
    {
        if (string.IsNullOrWhiteSpace(store) || store.Contains('\n') || store.Contains('\r'))
            return NameMatch.Different; // a multi-line "name" is a scraped container, never a store name

        var a = Normalize(seller);
        var b = Normalize(store);
        if (a.Length == 0 || b.Length == 0) return NameMatch.Different;
        if (a == b) return NameMatch.Exact;

        var coreA = string.Concat(Tokens(seller).Where(t => !GenericWords.Contains(t)));
        var coreB = string.Concat(Tokens(store).Where(t => !GenericWords.Contains(t)));
        if (coreA.Length > 0 && coreA == coreB) return NameMatch.GenericSuffix;

        if (a.Contains(b) || b.Contains(a) || (coreA.Length > 0 && coreB.Length > 0 && (coreA.Contains(coreB) || coreB.Contains(coreA))))
            return NameMatch.Partial;

        return NameMatch.Different;
    }

    public static string Label(NameMatch m) => m switch
    {
        NameMatch.Exact => "Tam",
        NameMatch.GenericSuffix => "Ek kelime farkı",
        NameMatch.Partial => "Kısmi",
        _ => "Farklı"
    };

    /// <summary>Lower-case, Turkish letters folded to ASCII, only letters and digits kept.</summary>
    public static string Normalize(string s) => string.Concat(Tokens(s));

    private static IEnumerable<string> Tokens(string s)
    {
        var lowered = s.Trim().ToLower(new CultureInfo("tr-TR")).Replace('ı', 'i');
        var sb = new StringBuilder();
        foreach (var ch in lowered.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
