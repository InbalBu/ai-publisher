using System.Net;
using System.Text;
using MekomonPublisher.Api.Config;
using MekomonPublisher.Api.Models;

namespace MekomonPublisher.Api.Services;

/// <summary>
/// Assembles the final WordPress block markup. This exists as plain code, not
/// as something Gemini generates directly, because the &lt;figure&gt; blocks
/// need real WordPress attachment IDs baked into the class attribute
/// (<c>wp-image-{id}</c>), and those IDs do not exist until after upload.
/// Layout follows the site's own observed pattern: an opening empty paragraph,
/// a lead image, the deck as an H2, a second image, then body content with
/// remaining images placed where Gemini said to. Two images are never left
/// adjacent with nothing between them: roaming images are first spread across
/// distinct real body blocks (so genuine article text separates them), and a
/// normalization pass guarantees the invariant even if there are more images
/// than there is text to spread them across.
///
/// Every element is wrapped in the real &lt;!-- wp:... --&gt; block comments,
/// not just block-shaped HTML: the Gutenberg editor decides whether content
/// is "already blocks" by parsing those comments, not by recognizing the
/// wp-block-* classes. Markup without them loads as unconverted Classic
/// content (the "המרה לבלוקים" prompt), even though it renders identically
/// on the published page.
/// </summary>
public static class GutenbergBuilder
{
    public sealed record ImageInfo(int MediaId, string Url, int Width, int Height, string AltText, string? Caption);

    public sealed record VideoInfo(int MediaId, string Url, string? Caption);

    /// <summary>The Yoast-required internal link: a related article (same category) or, failing that, the category archive page.</summary>
    public sealed record RelatedLink(string Url, string AnchorText);

    private abstract record SequenceItem;
    private sealed record TextItem(string Html) : SequenceItem;
    private sealed record ImageItem(ImageInfo Image) : SequenceItem;

    /// <summary>
    /// Videos get no AI placement, unlike images: they are appended after the
    /// body, in upload order, right before the trailing blank spacer paragraphs.
    /// </summary>
    public static string Build(
        GeneratedArticle article,
        IReadOnlyList<ImageInfo> images,
        IReadOnlyList<VideoInfo>? videos = null,
        RelatedLink? relatedLink = null,
        ArticleFormat.OutboundReference? outboundLink = null)
    {
        List<SequenceItem> items = [new TextItem(ParagraphBlock(""))];

        if (images.Count > 0)
        {
            items.Add(new ImageItem(images[0]));
        }

        items.Add(new TextItem(HeadingBlock(HtmlSafety.Clean(article.Subtitle), 2)));

        if (images.Count > 1)
        {
            items.Add(new ImageItem(images[1]));
        }

        Dictionary<int, List<int>> imagesBySlot = AssignRoamingSlots(article, images.Count);

        for (var blockIndex = 0; blockIndex < article.Blocks.Count; blockIndex++)
        {
            items.Add(new TextItem(RenderBlock(article.Blocks[blockIndex])));

            if (imagesBySlot.TryGetValue(blockIndex, out List<int>? atThisSlot))
            {
                items.AddRange(atThisSlot.Select(imageIndex => new ImageItem(images[imageIndex])));
            }
        }

        if (imagesBySlot.TryGetValue(article.Blocks.Count, out List<int>? atEnd))
        {
            items.AddRange(atEnd.Select(imageIndex => new ImageItem(images[imageIndex])));
        }

        if (relatedLink is not null || outboundLink is not null)
        {
            items.Add(new TextItem(FurtherReadingBlock(relatedLink, outboundLink)));
        }

        foreach (VideoInfo video in videos ?? [])
        {
            items.Add(new TextItem(VideoBlock(video)));
        }

        items.Add(new TextItem(ParagraphBlock("")));
        items.Add(new TextItem(ParagraphBlock("")));

        return Render(NormalizeNoAdjacentImages(items));
    }

    /// <summary>
    /// Assigns each roaming image (index 2 or higher) its own slot among
    /// 0..Blocks.Count, so a real body block sits between any two of them
    /// instead of trusting Gemini's raw positions, which can collide. Starts
    /// from the slot Gemini requested and nudges forward to the next free one
    /// on collision. Only when there are more roaming images than slots does
    /// more than one image land in the same slot - the caller's normalization
    /// pass covers that remaining case.
    /// </summary>
    private static Dictionary<int, List<int>> AssignRoamingSlots(GeneratedArticle article, int imageCount)
    {
        Dictionary<int, int> requestedSlotByImageIndex = article.ImagePlacements
            .Where(p => p.ImageIndex >= 2 && p.ImageIndex < imageCount)
            .GroupBy(p => p.ImageIndex)
            .ToDictionary(g => g.Key, g => Math.Clamp(g.First().AfterBlockIndex, 0, article.Blocks.Count));

        var used = new HashSet<int>();
        var result = new Dictionary<int, List<int>>();

        foreach ((int imageIndex, int requestedSlot) in requestedSlotByImageIndex.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key))
        {
            int slot = requestedSlot;
            while (used.Contains(slot) && slot < article.Blocks.Count)
            {
                slot++;
            }
            used.Add(slot);

            if (!result.TryGetValue(slot, out List<int>? list))
            {
                list = [];
                result[slot] = list;
            }
            list.Add(imageIndex);
        }

        return result;
    }

    /// <summary>The one guaranteed backstop: whatever produced the sequence, no two ImageItems ever end up adjacent.</summary>
    private static List<SequenceItem> NormalizeNoAdjacentImages(List<SequenceItem> items)
    {
        var normalized = new List<SequenceItem>(items.Count);

        foreach (SequenceItem item in items)
        {
            if (item is ImageItem && normalized.Count > 0 && normalized[^1] is ImageItem)
            {
                normalized.Add(new TextItem(ParagraphBlock("")));
            }

            normalized.Add(item);
        }

        return normalized;
    }

    private static string Render(List<SequenceItem> items)
    {
        var sb = new StringBuilder();

        foreach (SequenceItem item in items)
        {
            switch (item)
            {
                case TextItem text:
                    sb.Append(text.Html);
                    break;
                case ImageItem image:
                    sb.Append(ImageBlock(image.Image));
                    break;
            }
        }

        return sb.ToString();
    }

    private static string RenderBlock(ArticleBlock block) => block.Type switch
    {
        "list" => ListBlock((block.Items ?? []).Select(item => HtmlSafety.AutoLinkUrls(HtmlSafety.Clean(item))), ordered: false),
        "orderedList" => ListBlock((block.Items ?? []).Select(item => HtmlSafety.AutoLinkUrls(HtmlSafety.Clean(item))), ordered: true),
        _ when TryGetHeadingLevel(block.Type, out int level) =>
            HeadingBlock(HtmlSafety.AutoLinkUrls(HtmlSafety.Clean(block.Html)), level),
        _ => ParagraphBlock(HtmlSafety.AutoLinkUrls(HtmlSafety.Clean(block.Html))),
    };

    /// <summary>
    /// "heading3" (the only level the AI path ever produces) through "heading6"
    /// (reachable only from the manual-mode rich-text editor's parsed blocks).
    /// </summary>
    private static bool TryGetHeadingLevel(string type, out int level)
    {
        level = 0;
        if (type.Length == 8 && type.StartsWith("heading", StringComparison.Ordinal) && type[7] is >= '1' and <= '6')
        {
            level = type[7] - '0';
            return true;
        }

        return false;
    }

    private static string ParagraphBlock(string? innerHtml) =>
        $"<!-- wp:paragraph -->\n<p class=\"wp-block-paragraph\">{innerHtml}</p>\n<!-- /wp:paragraph -->\n";

    private static string HeadingBlock(string? innerHtml, int level)
    {
        string attrs = level == 2 ? "" : $" {{\"level\":{level}}}";
        return $"<!-- wp:heading{attrs} -->\n<h{level} class=\"wp-block-heading\">{innerHtml}</h{level}>\n<!-- /wp:heading -->\n";
    }

    private static string ListBlock(IEnumerable<string> items, bool ordered)
    {
        string tag = ordered ? "ol" : "ul";
        string openAttrs = ordered ? " {\"ordered\":true}" : "";

        var sb = new StringBuilder();
        sb.Append("<!-- wp:list").Append(openAttrs).Append(" -->\n<").Append(tag).Append(" class=\"wp-block-list\">");

        foreach (string item in items)
        {
            sb.Append("<!-- wp:list-item -->\n<li>").Append(item).Append("</li>\n<!-- /wp:list-item -->");
        }

        sb.Append("</").Append(tag).Append(">\n<!-- /wp:list -->\n");
        return sb.ToString();
    }

    private static string ImageBlock(ImageInfo image)
    {
        var sb = new StringBuilder();
        sb.Append("<!-- wp:image {\"id\":").Append(image.MediaId)
          .Append(",\"width\":").Append(image.Width)
          .Append(",\"height\":").Append(image.Height)
          .Append(",\"sizeSlug\":\"large\",\"linkDestination\":\"none\"} -->\n");

        // Core's image block save() adds "is-resized" to the figure whenever
        // width/height are set (they're sourced straight from the <img>'s own
        // HTML attributes, not the JSON comment). Omitting it here made the
        // editor's re-render disagree with what was saved, which is exactly
        // what "Block contains unexpected or invalid content" checks for.
        sb.Append("<figure class=\"wp-block-image size-large is-resized\"><img src=\"")
          .Append(WebUtility.HtmlEncode(image.Url))
          .Append("\" alt=\"")
          .Append(WebUtility.HtmlEncode(image.AltText))
          .Append("\" class=\"wp-image-")
          .Append(image.MediaId)
          .Append("\" width=\"")
          .Append(image.Width)
          .Append("\" height=\"")
          .Append(image.Height)
          .Append("\" />");

        if (!string.IsNullOrWhiteSpace(image.Caption))
        {
            sb.Append("<figcaption class=\"wp-element-caption\">")
              .Append(WebUtility.HtmlEncode(image.Caption))
              .Append("</figcaption>");
        }

        sb.Append("</figure>\n<!-- /wp:image -->\n");
        return sb.ToString();
    }

    /// <summary>
    /// Yoast's internal and outbound link rules, satisfied together in one
    /// short paragraph: a related article (or the category archive) for the
    /// internal link, and an official body's site for the outbound link.
    /// Either half is omitted if its link wasn't supplied.
    /// </summary>
    private static string FurtherReadingBlock(RelatedLink? relatedLink, ArticleFormat.OutboundReference? outboundLink)
    {
        var sb = new StringBuilder();

        if (relatedLink is not null)
        {
            string href = WebUtility.HtmlEncode(relatedLink.Url);
            string anchorText = WebUtility.HtmlEncode(relatedLink.AnchorText);
            sb.Append($"לקריאה נוספת בנושא: <a href=\"{href}\" rel=\"noopener\">{anchorText}</a>.");
        }

        if (outboundLink is not null)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            string href = WebUtility.HtmlEncode(outboundLink.Url);
            string anchorText = WebUtility.HtmlEncode(outboundLink.Name);
            sb.Append($"למידע רשמי בנושא, ניתן לפנות ל<a href=\"{href}\" target=\"_blank\" rel=\"noopener noreferrer\">{anchorText}</a>.");
        }

        return ParagraphBlock(sb.ToString());
    }

    private static string VideoBlock(VideoInfo video)
    {
        var sb = new StringBuilder();
        sb.Append("<!-- wp:video {\"id\":").Append(video.MediaId).Append("} -->\n");
        sb.Append("<figure class=\"wp-block-video\"><video controls src=\"")
          .Append(WebUtility.HtmlEncode(video.Url))
          .Append("\"></video>");

        if (!string.IsNullOrWhiteSpace(video.Caption))
        {
            sb.Append("<figcaption class=\"wp-element-caption\">")
              .Append(WebUtility.HtmlEncode(video.Caption))
              .Append("</figcaption>");
        }

        sb.Append("</figure>\n<!-- /wp:video -->\n");
        return sb.ToString();
    }
}
