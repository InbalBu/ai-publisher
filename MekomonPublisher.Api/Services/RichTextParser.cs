using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using MekomonPublisher.Api.Models;

namespace MekomonPublisher.Api.Services;

/// <summary>
/// Turns the manual-mode rich-text editor's HTML into either article blocks
/// (for the published body) or plain text (for length validation and for the
/// AI-mode rewriting prompt, which wants the operator's own words, not markup).
///
/// The editor's own schema only ever produces p/h1-h6/ul/ol/li, with inline
/// strong/em/a/br - so that is the only shape recognized here; anything else
/// (a direct API call bypassing the editor) falls back to plain paragraphs of
/// its text content rather than being trusted as structural HTML. Plain-text
/// input with no tags at all - the only shape this ever used to accept, still
/// used by anything that calls the API directly - is detected up front and
/// handled exactly as it always was, so nothing already depending on that
/// keeps working unchanged.
/// </summary>
public static partial class RichTextParser
{
    private static readonly HtmlParser Parser = new();

    private static readonly HashSet<string> InlineAllowList = new(StringComparer.OrdinalIgnoreCase)
    {
        "strong", "em", "a", "br",
    };

    public static List<ArticleBlock> ToBlocks(string? rawInput)
    {
        if (string.IsNullOrEmpty(rawInput))
        {
            return [];
        }

        if (!LooksLikeHtml(rawInput))
        {
            return LegacyPlainTextBlocks(rawInput);
        }

        IHtmlDocument document = Parser.ParseDocument(rawInput);
        var blocks = new List<ArticleBlock>();

        if (document.Body is not null)
        {
            foreach (IElement element in document.Body.Children)
            {
                AppendBlock(blocks, element);
            }
        }

        return blocks;
    }

    /// <summary>
    /// The operator's own words, with markup gone: block boundaries become
    /// blank lines and list items become "- " lines, matching how plain pasted
    /// text used to read. A link whose visible text differs from its href keeps
    /// the href in parentheses right after it, since both Gemini's rewriting
    /// prompt and the manual-mode SEO prompt are told to find a URL verbatim in
    /// this text.
    /// </summary>
    public static string ToPlainText(string? rawInput)
    {
        if (string.IsNullOrEmpty(rawInput))
        {
            return "";
        }

        if (!LooksLikeHtml(rawInput))
        {
            return rawInput;
        }

        IHtmlDocument document = Parser.ParseDocument(rawInput);
        var paragraphs = new List<string>();

        if (document.Body is not null)
        {
            foreach (IElement element in document.Body.Children)
            {
                foreach (string line in BlockPlainTextLines(element))
                {
                    if (line.Length > 0)
                    {
                        paragraphs.Add(line);
                    }
                }
            }
        }

        return string.Join("\n\n", paragraphs);
    }

    private static bool LooksLikeHtml(string input) => HtmlTagPattern().IsMatch(input);

    [GeneratedRegex(@"<(p|h[1-6]|ul|ol|li|br|div)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTagPattern();

    private static void AppendBlock(List<ArticleBlock> blocks, IElement element)
    {
        string tag = element.TagName;

        if (tag.Equals("UL", StringComparison.OrdinalIgnoreCase) || tag.Equals("OL", StringComparison.OrdinalIgnoreCase))
        {
            List<string> items = element.Children
                .Where(li => li.TagName.Equals("LI", StringComparison.OrdinalIgnoreCase))
                .Select(li => SanitizeInline(li.InnerHtml))
                .Where(html => html.Length > 0)
                .ToList();

            if (items.Count > 0)
            {
                blocks.Add(new ArticleBlock
                {
                    Type = tag.Equals("OL", StringComparison.OrdinalIgnoreCase) ? "orderedList" : "list",
                    Items = items,
                });
            }

            return;
        }

        if (TryGetHeadingLevel(tag, out int level))
        {
            string html = SanitizeInline(element.InnerHtml);
            if (html.Length > 0)
            {
                blocks.Add(new ArticleBlock { Type = $"heading{level}", Html = html });
            }

            return;
        }

        // "p" and anything unrecognized (a direct API call sending some other
        // wrapper tag) both become a plain paragraph of their own content -
        // never dropped, never trusted as a different structural element.
        string paragraphHtml = SanitizeInline(element.InnerHtml);
        if (paragraphHtml.Length > 0)
        {
            blocks.Add(new ArticleBlock { Type = "paragraph", Html = paragraphHtml });
        }
    }

    private static bool TryGetHeadingLevel(string tag, out int level)
    {
        level = 0;
        if (tag.Length == 2 && (tag[0] is 'h' or 'H') && tag[1] is >= '1' and <= '6')
        {
            level = tag[1] - '0';
            return true;
        }

        return false;
    }

    /// <summary>
    /// Strict allow-list sanitizer for the editor's inline markup: only
    /// strong/em/a/br survive, matching the same inline set the AI path has
    /// always been limited to. Anything else is unwrapped, not deleted - its
    /// own text content is kept, just without the tag around it, so pasted
    /// content never silently vanishes.
    /// </summary>
    private static string SanitizeInline(string html)
    {
        IHtmlDocument document = Parser.ParseDocument(html);
        var sb = new StringBuilder();
        AppendSanitizedInline(sb, document.Body!);
        return sb.ToString().Trim();
    }

    private static void AppendSanitizedInline(StringBuilder sb, INode node)
    {
        foreach (INode child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    sb.Append(System.Net.WebUtility.HtmlEncode(text.Data));
                    break;

                case IElement { TagName: "BR" }:
                    sb.Append("<br>");
                    break;

                case IElement { TagName: "STRONG" or "EM" } element:
                    string openTag = element.TagName.Equals("STRONG", StringComparison.OrdinalIgnoreCase) ? "strong" : "em";
                    sb.Append('<').Append(openTag).Append('>');
                    AppendSanitizedInline(sb, element);
                    sb.Append("</").Append(openTag).Append('>');
                    break;

                case IElement { TagName: "A" } anchor:
                    string? href = anchor.GetAttribute("href");
                    if (string.IsNullOrWhiteSpace(href))
                    {
                        AppendSanitizedInline(sb, anchor);
                        break;
                    }

                    sb.Append("<a href=\"").Append(System.Net.WebUtility.HtmlEncode(href)).Append("\">");
                    AppendSanitizedInline(sb, anchor);
                    sb.Append("</a>");
                    break;

                case IElement unrecognized:
                    // Unwrapped: keep the text inside, drop the tag itself.
                    AppendSanitizedInline(sb, unrecognized);
                    break;
            }
        }
    }

    private static IEnumerable<string> BlockPlainTextLines(IElement element)
    {
        if (element.TagName.Equals("UL", StringComparison.OrdinalIgnoreCase) ||
            element.TagName.Equals("OL", StringComparison.OrdinalIgnoreCase))
        {
            foreach (IElement li in element.Children.Where(c => c.TagName.Equals("LI", StringComparison.OrdinalIgnoreCase)))
            {
                string text = PlainTextOf(li).Trim();
                if (text.Length > 0)
                {
                    yield return $"- {text}";
                }
            }

            yield break;
        }

        string line = PlainTextOf(element).Trim();
        if (line.Length > 0)
        {
            yield return line;
        }
    }

    private static string PlainTextOf(INode node)
    {
        var sb = new StringBuilder();
        AppendPlainText(sb, node);
        return sb.ToString();
    }

    private static void AppendPlainText(StringBuilder sb, INode node)
    {
        foreach (INode child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    sb.Append(text.Data);
                    break;

                case IElement { TagName: "BR" }:
                    sb.Append(' ');
                    break;

                case IElement { TagName: "A" } anchor:
                    string visible = anchor.TextContent;
                    sb.Append(visible);
                    string? href = anchor.GetAttribute("href");
                    if (!string.IsNullOrWhiteSpace(href) &&
                        !href.Contains(visible.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append(" (").Append(href).Append(')');
                    }
                    break;

                case IElement element:
                    AppendPlainText(sb, element);
                    break;
            }
        }
    }

    /// <summary>
    /// The original splitting behavior, kept verbatim for input with no HTML
    /// tags at all: blank lines first, falling back to single line breaks when
    /// there are none, so a wall of single-newline-separated lines still
    /// becomes multiple blocks instead of one giant paragraph.
    /// </summary>
    private static List<ArticleBlock> LegacyPlainTextBlocks(string rawText)
    {
        string[] paragraphs = Regex.Split(rawText.Trim(), @"\r?\n\s*\r?\n")
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToArray();

        if (paragraphs.Length <= 1)
        {
            paragraphs = rawText.Split('\n')
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray();
        }

        return paragraphs.Select(p => new ArticleBlock { Type = "paragraph", Html = p }).ToList();
    }
}
