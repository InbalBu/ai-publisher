using System.Text;
using System.Text.RegularExpressions;
using MekomonPublisher.Api.Models;

namespace MekomonPublisher.Api.Services;

/// <summary>
/// The site's articles are strictly Hebrew or English. Gemini has been
/// observed slipping a single stray character from an unrelated script
/// (seen: one Arabic character) into otherwise clean output. Rather than
/// trust the prompt alone to prevent this, every string Gemini returns is
/// swept here before it reaches WordPress, dropping any character that
/// isn't ASCII (English letters, digits, punctuation, whitespace - also
/// needed for Hebrew text) or in the Hebrew Unicode block.
///
/// Separately, Gemini has also been observed gluing a few stray Latin
/// letters into the middle of an otherwise-Hebrew word (e.g. "ומעביraa") -
/// since both scripts are individually allowed above, the character sweep
/// alone never catches this. <see cref="FindMixedScriptWord"/> lets callers
/// detect it up front (so generation can be retried for a clean sentence
/// instead), and <see cref="Clean(string?)"/> also strips the Latin letters
/// out of any such word as a last-resort safety net.
/// </summary>
public static partial class TextSanitizer
{
    public static void Clean(GeneratedArticle article)
    {
        article.Title = Clean(article.Title);
        article.Subtitle = Clean(article.Subtitle);
        article.FocusKeyword = Clean(article.FocusKeyword);
        article.SeoTitle = Clean(article.SeoTitle);
        article.MetaDescription = Clean(article.MetaDescription);

        foreach (ArticleBlock block in article.Blocks)
        {
            block.Html = Clean(block.Html);
            if (block.Items is not null)
            {
                for (var i = 0; i < block.Items.Count; i++)
                {
                    block.Items[i] = Clean(block.Items[i]);
                }
            }
        }

        foreach (ImagePlacement placement in article.ImagePlacements)
        {
            placement.AltText = Clean(placement.AltText);
        }

        for (var i = 0; i < article.Tags.Count; i++)
        {
            article.Tags[i] = Clean(article.Tags[i]);
        }
    }

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(input))]
    public static string? Clean(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c <= 0x007F || (c >= 0x0590 && c <= 0x05FF))
            {
                sb.Append(c);
            }
        }

        return StripMixedScriptWords(sb.ToString());
    }

    /// <summary>
    /// Returns the first word mixing Hebrew and Latin letters with no
    /// separator between them, or null if none of the given fields have one.
    /// Meant to run on Gemini's raw output, before <see cref="Clean(string?)"/>
    /// strips it, so a caller can ask Gemini to retry with the actual
    /// offending word quoted back at it.
    /// </summary>
    public static string? FindMixedScriptWord(params string?[] fields)
    {
        foreach (string? field in fields)
        {
            if (string.IsNullOrEmpty(field))
            {
                continue;
            }

            foreach (Match match in MixedScriptToken().Matches(field))
            {
                if (IsMixedScript(match.Value))
                {
                    return match.Value;
                }
            }
        }

        return null;
    }

    private static string StripMixedScriptWords(string input) =>
        MixedScriptToken().Replace(input, match => IsMixedScript(match.Value)
            ? new string([.. match.Value.Where(IsHebrewLetter)])
            : match.Value);

    private static bool IsMixedScript(string token) =>
        token.Any(IsHebrewLetter) && token.Any(IsAsciiLetter);

    private static bool IsHebrewLetter(char c) => c is >= 'א' and <= 'ת';

    private static bool IsAsciiLetter(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    [GeneratedRegex(@"[A-Za-zא-ת]+")]
    private static partial Regex MixedScriptToken();
}
