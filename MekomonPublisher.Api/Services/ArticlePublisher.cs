using System.Diagnostics;
using System.Net;
using MekomonPublisher.Api.Config;
using MekomonPublisher.Api.Data;
using MekomonPublisher.Api.Models;

namespace MekomonPublisher.Api.Services;

/// <summary>
/// Runs one publish attempt end to end, synchronously within a single request.
/// No job queue, no state machine: the whole point is that this finishes in
/// well under a minute, so a plain awaited pipeline with a loading spinner on
/// the frontend is simpler than a background worker and gives nothing up.
/// </summary>
public sealed class ArticlePublisher(
    GeminiService gemini,
    WordPressClient wordPress,
    ImageProcessor images,
    AppDbContext db,
    ILogger<ArticlePublisher> logger)
{
    /// <summary>
    /// Hard cap on raw article text, in plain-text characters (markup from the
    /// rich-text editor doesn't count against it). Generation time grows with
    /// the length of the text, and a long enough article runs past the Gemini
    /// timeout, so the cap is enforced here and mirrored in the frontend
    /// (web/src/App.tsx MAX_RAW_TEXT_LENGTH) - keep the two values equal.
    /// </summary>
    public const int MaxRawTextLength = 10_000;

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var uploadedMediaIds = new List<int>();

        try
        {
            // The rich-text editor's HTML is the source of truth for the published
            // body (manual mode) but Gemini - both here and in the SEO-only call
            // below - always reads the operator's plain words, never markup.
            string plainRawText = RichTextParser.ToPlainText(request.RawText);
            Validate(request, plainRawText);
            string categoryName = ArticleFormat.Categories[request.CategoryId];

            // Started together, not sequentially: image encoding and upload do not
            // need Gemini's output for bytes, only for alt text, which is patched
            // on afterwards. This overlap is most of where the speed comes from.
            // When UseAi is false there is nothing to await concurrently, but the
            // shape stays a Task so every line below - image alt text merging,
            // GutenbergBuilder.Build, tag resolution - is identical either way.
            Task<GeneratedArticle> generationTask = request.UseAi
                ? gemini.GenerateAsync(plainRawText, categoryName, request.Images.Count, ct)
                : Task.FromResult(BuildManualArticle(request));

            // Manual mode publishes the operator's text as typed, but the Yoast
            // fields are still written by AI from that text. Started here, with the
            // uploads, so it overlaps them. In AI mode they come with the article.
            Task<SeoFields>? manualSeoTask = null;
            if (!request.UseAi)
            {
                // Small copies, so Gemini can see each photo and describe it for alt text.
                IReadOnlyList<byte[]> altTextImages = request.Images
                    .Select(image => ReadImage(() => images.ProcessForAltText(image.Bytes), image.FileName).Bytes)
                    .ToArray();

                manualSeoTask = gemini.GenerateSeoAsync(
                    request.Title!, request.Subtitle!, plainRawText, altTextImages, categoryName, ct);
            }

            Task<GutenbergBuilder.ImageInfo>[] bodyUploadTasks = request.Images
                .Select(image => UploadBodyImageAsync(image, uploadedMediaIds, ct))
                .ToArray();

            Task<WpMedia> featuredUploadTask = UploadFeaturedImageAsync(
                request.Images[request.FeaturedImageIndex], uploadedMediaIds, ct);

            Task<GutenbergBuilder.VideoInfo>[] videoUploadTasks = request.Videos
                .Select(video => UploadVideoAsync(video, uploadedMediaIds, ct))
                .ToArray();

            // Yoast's internal-link rule: a related article in the same category, or the
            // category archive page when there isn't one yet. Started here so it overlaps
            // the uploads/generation above instead of adding its own latency afterward.
            Task<WpPostSummary?> relatedPostTask = wordPress.FindRelatedPostAsync(request.CategoryId, ct);

            await Task.WhenAll([.. bodyUploadTasks, featuredUploadTask, .. videoUploadTasks]);
            GeneratedArticle article = await generationTask;

            if (manualSeoTask is not null)
            {
                SeoFields seo = await manualSeoTask;
                article.FocusKeyword = seo.FocusKeyword;
                article.MetaDescription = seo.MetaDescription;
                // Title and SeoTitle are deliberately left untouched here: they're pinned to
                // the operator's own title in BuildManualArticle and never rewritten by AI.

                // Placements are one per upload, in upload order, so the index lines up with
                // the photo. Indexed defensively: a best-effort SEO result (one that still
                // published despite not passing every Yoast check) may have fewer entries
                // than photos, and a missing alt text should never crash the publish.
                foreach (ImagePlacement placement in article.ImagePlacements)
                {
                    placement.AltText = placement.ImageIndex < seo.ImageAltTexts.Count
                        ? seo.ImageAltTexts[placement.ImageIndex]
                        : "";
                }
            }

            GutenbergBuilder.ImageInfo[] bodyImages = bodyUploadTasks.Select(t => t.Result).ToArray();
            await ApplyAltTextAsync(bodyImages, article.ImagePlacements, ct);
            bodyImages = MergeAltText(bodyImages, article.ImagePlacements);

            GutenbergBuilder.VideoInfo[] videos = videoUploadTasks.Select(t => t.Result).ToArray();
            WpPostSummary? relatedPost = await relatedPostTask;
            string categoryArchiveUrl = wordPress.BuildCategoryArchiveUrl(request.CategoryId);
            GutenbergBuilder.RelatedLink relatedLink = BuildRelatedLink(relatedPost, categoryArchiveUrl, categoryName, article.FocusKeyword);
            // The default (municipality) link is only ever relevant when the article
            // actually concerns city hall - unlike the category-specific links above,
            // it is not implied by the category itself, so it's dropped rather than
            // forced onto every article that has no more specific outbound link.
            ArticleFormat.OutboundReference? outboundLink = ArticleFormat.OutboundLinksByCategory.TryGetValue(request.CategoryId, out ArticleFormat.OutboundReference? categoryLink)
                ? categoryLink
                : MentionsCityHall(article) ? ArticleFormat.DefaultOutboundLink : null;
            string content = GutenbergBuilder.Build(article, bodyImages, videos, relatedLink, outboundLink);

            IReadOnlyList<int> topicalTagIds = await wordPress.ResolveOrCreateTagIdsAsync(article.Tags, ct);
            int[] allTagIds = ArticleFormat.BoilerplateTagIds.Concat(topicalTagIds).Distinct().ToArray();

            WpMedia featuredMedia = await featuredUploadTask;

            // Yoast's image rule: the keyphrase must be in the main (featured) image's alt
            // text. The featured image is its own, separately-cropped media upload, distinct
            // from the same photo's body copy, so it needs its own alt text set here - it
            // otherwise gets none at all.
            string featuredBaseAlt = article.ImagePlacements
                .FirstOrDefault(p => p.ImageIndex == request.FeaturedImageIndex)?.AltText ?? "";
            string featuredAltText = string.IsNullOrWhiteSpace(featuredBaseAlt)
                ? article.FocusKeyword
                : $"{article.FocusKeyword} - {featuredBaseAlt}";
            await wordPress.SetMediaMetadataAsync(featuredMedia.Id, featuredAltText, null, ct);

            WpPost post = await wordPress.CreatePostAsync(new CreatePostBody
            {
                Title = HtmlSafety.Clean(article.Title),
                Content = content,
                Status = request.Status,
                Categories = [request.CategoryId],
                Tags = allTagIds,
                FeaturedMedia = featuredMedia.Id,
                Meta = new Dictionary<string, string>
                {
                    ["_yoast_wpseo_title"] = article.SeoTitle,
                    ["_yoast_wpseo_metadesc"] = article.MetaDescription,
                    ["_yoast_wpseo_focuskw"] = article.FocusKeyword,
                    // Pinned explicitly rather than left to Yoast's automatic
                    // featured-image fallback, so the Facebook/WhatsApp share
                    // preview always has an image regardless of that setting.
                    ["_yoast_wpseo_opengraph-image"] = featuredMedia.SourceUrl,
                    ["_yoast_wpseo_opengraph-image-id"] = featuredMedia.Id.ToString(),
                },
            }, ct);

            stopwatch.Stop();

            db.PublishHistory.Add(new PublishHistoryEntry
            {
                CreatedAtUtc = DateTime.UtcNow,
                Success = true,
                Title = article.Title,
                Url = post.Link,
                Status = post.Status,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            });
            await db.SaveChangesAsync(ct);

            return new PublishResult
            {
                Success = true,
                Title = article.Title,
                Url = post.Link,
                Status = post.Status,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            PublishFailure failure = PublishErrorMapper.Map(ex, ct);

            logger.LogError(ex, "Publish failed after {ElapsedMs}ms with {Code}", stopwatch.ElapsedMilliseconds, failure.Code);

            foreach (int mediaId in uploadedMediaIds)
            {
                await wordPress.DeleteMediaAsync(mediaId, CancellationToken.None);
            }

            db.PublishHistory.Add(new PublishHistoryEntry
            {
                CreatedAtUtc = DateTime.UtcNow,
                Success = false,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
                Error = $"{failure.Code}: {failure.Detail}",
            });
            await db.SaveChangesAsync(CancellationToken.None);

            return new PublishResult
            {
                Success = false,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
                Error = failure.Message,
                Code = failure.Code,
            };
        }
    }

    private static void Validate(PublishRequest request, string plainRawText)
    {
        if (plainRawText.Length < 50)
        {
            throw new PublishFailure(PublishCodes.TextShort, $"RawText length {plainRawText.Length}.");
        }

        if (plainRawText.Length > MaxRawTextLength)
        {
            throw new PublishFailure(
                PublishCodes.TextLong,
                $"RawText length {plainRawText.Length}, limit {MaxRawTextLength}.",
                $"הטקסט ארוך מדי: {plainRawText.Length} תווים, המקסימום הוא {MaxRawTextLength:N0}. קצרו את הטקסט ונסו שוב.");
        }

        if (!ArticleFormat.Categories.ContainsKey(request.CategoryId))
        {
            throw new PublishFailure(PublishCodes.CategoryInvalid, $"Unknown category id {request.CategoryId}.");
        }

        if (request.Status is not ("publish" or "draft"))
        {
            throw new PublishFailure(PublishCodes.StatusInvalid, $"Status '{request.Status}'.");
        }

        if (request.Images.Count == 0)
        {
            throw new PublishFailure(PublishCodes.NoImages, "No images in the request.");
        }

        if (request.FeaturedImageIndex < 0 || request.FeaturedImageIndex >= request.Images.Count)
        {
            throw new PublishFailure(PublishCodes.FeaturedInvalid, $"Featured index {request.FeaturedImageIndex} of {request.Images.Count}.");
        }

        if (!request.UseAi &&
            (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Subtitle)))
        {
            throw new PublishFailure(PublishCodes.ManualFieldsMissing, "Title or subtitle blank with AI generation off.");
        }

        if (request.Videos.Count > ArticleFormat.MaxVideos)
        {
            throw new PublishFailure(
                PublishCodes.TooManyVideos,
                $"{request.Videos.Count} videos, limit {ArticleFormat.MaxVideos}.",
                $"ניתן להעלות עד {ArticleFormat.MaxVideos} סרטונים לכתבה אחת. הקטינו את מספר הסרטונים ונסו שוב.");
        }

        foreach (UploadedVideo video in request.Videos)
        {
            if (video.Bytes.Length > ArticleFormat.VideoMaxBytes)
            {
                throw new PublishFailure(
                    PublishCodes.VideoTooLarge,
                    $"Video '{video.FileName}' is {video.Bytes.Length} bytes, limit {ArticleFormat.VideoMaxBytes}.",
                    $"קובץ הווידאו '{video.FileName}' גדול מדי (מקסימום {ArticleFormat.VideoMaxBytes / 1_000_000} מגה). הקטינו אותו ונסו שוב.");
            }

            if (GetVideoContentType(video.FileName) is null)
            {
                throw new PublishFailure(
                    PublishCodes.VideoFormatInvalid,
                    $"Video '{video.FileName}' has an unsupported extension.");
            }
        }
    }

    /// <summary>Null when the file's extension isn't one of the supported video formats.</summary>
    private static string? GetVideoContentType(string fileName) =>
        ArticleFormat.VideoContentTypesByExtension.TryGetValue(Path.GetExtension(fileName), out string? contentType)
            ? contentType
            : null;

    /// <summary>
    /// Yoast requires the internal link's anchor text not be the keyphrase
    /// itself, so a related post's own title is used (almost never equal to
    /// the one- or two-word focus keyword); the rare coincidence, and the
    /// category-archive fallback when the category has no other post yet,
    /// both fall back to a neutral phrase instead.
    /// </summary>
    private static GutenbergBuilder.RelatedLink BuildRelatedLink(
        WpPostSummary? relatedPost, string categoryArchiveUrl, string categoryName, string focusKeyword)
    {
        if (relatedPost is null)
        {
            return new GutenbergBuilder.RelatedLink(categoryArchiveUrl, $"כתבות נוספות ב{categoryName}");
        }

        string anchorText = WebUtility.HtmlDecode(relatedPost.Title.Rendered).Trim();
        if (anchorText.Length == 0 || string.Equals(anchorText, focusKeyword, StringComparison.OrdinalIgnoreCase))
        {
            anchorText = $"כתבות נוספות ב{categoryName}";
        }

        return new GutenbergBuilder.RelatedLink(relatedPost.Link, anchorText);
    }

    /// <summary>
    /// Whether the municipality is actually a relevant outbound link for this
    /// article, judged by whether its own body names it - not every local-news
    /// article is about city hall, so the link must not be forced onto ones that aren't.
    /// </summary>
    private static bool MentionsCityHall(GeneratedArticle article) =>
        article.Blocks.Any(b => b.Html?.Contains(ArticleFormat.DefaultOutboundLink.Name, StringComparison.Ordinal) == true)
        || article.Blocks.Any(b => b.Items?.Any(item => item.Contains(ArticleFormat.DefaultOutboundLink.Name, StringComparison.Ordinal)) == true);

    /// <summary>
    /// The no-AI equivalent of <see cref="GeminiService.GenerateAsync"/>: builds
    /// the same <see cref="GeneratedArticle"/> shape entirely mechanically, from
    /// what the operator actually typed, so nothing downstream needs to know
    /// which path produced it. Title/subtitle are the operator's own words;
    /// the body is RawText split into paragraphs as-is, with no rewriting; tags
    /// are left empty (nothing infers topical tags without AI - the boilerplate
    /// tags every article gets are added separately, unaffected by this).
    /// </summary>
    private static GeneratedArticle BuildManualArticle(PublishRequest request)
    {
        List<ArticleBlock> blocks = RichTextParser.ToBlocks(request.RawText);
        string title = request.Title!.Trim();

        var article = new GeneratedArticle
        {
            Title = title,
            Subtitle = request.Subtitle!.Trim(),
            Blocks = blocks,
            ImagePlacements = BuildEvenImagePlacements(request.Images.Count, blocks.Count),
            FocusKeyword = "",
            SeoTitle = title,
            MetaDescription = request.Subtitle.Trim(),
            Tags = [],
        };

        // Same Hebrew/ASCII sweep the AI path gets, for the subtitle and body - but
        // never for Title/SeoTitle: the operator's title is published exactly as
        // typed, with no sweep and no length cap, and the SEO title is simply that
        // same title, so both are restored verbatim right after the sweep below.
        TextSanitizer.Clean(article);
        article.Title = title;
        article.SeoTitle = title;
        return article;
    }

    /// <summary>
    /// Images 0 and 1 are placed automatically as the lead and second image by
    /// <see cref="GutenbergBuilder"/> regardless of AfterBlockIndex, exactly as
    /// in the AI path. Images 2 and up (roaming) are spread evenly across the
    /// body blocks instead of an AI judgment call on where they fit best.
    /// </summary>
    private static List<ImagePlacement> BuildEvenImagePlacements(int imageCount, int blockCount)
    {
        var placements = new List<ImagePlacement>();
        int roamingCount = Math.Max(0, imageCount - 2);

        for (var i = 0; i < imageCount; i++)
        {
            int afterBlockIndex = 0;
            if (i >= 2 && blockCount > 0)
            {
                int roamingIndex = i - 2;
                afterBlockIndex = (int)Math.Round((roamingIndex + 1) * (double)blockCount / (roamingCount + 1));
                afterBlockIndex = Math.Clamp(afterBlockIndex, 0, blockCount);
            }

            placements.Add(new ImagePlacement { ImageIndex = i, AfterBlockIndex = afterBlockIndex, AltText = "" });
        }

        return placements;
    }

    /// <summary>
    /// Uploads with an empty alt text placeholder; the real alt text is patched
    /// in once Gemini's response is available. The caption, in contrast, is
    /// known immediately: it comes only from what the operator typed, never
    /// from Gemini, so it is set here and never touched again. Array order is
    /// preserved by the caller (LINQ Select over an ordered source), so no
    /// explicit index needs to travel through this method.
    /// </summary>
    /// <summary>Runs one image conversion, turning any decode or resize failure into a readable image error.</summary>
    private static ProcessedImage ReadImage(Func<ProcessedImage> process, string fileName)
    {
        try
        {
            return process();
        }
        catch (Exception ex)
        {
            throw new PublishFailure(PublishCodes.ImageUnreadable, $"Could not process '{fileName}': {ex.Message}");
        }
    }

    private async Task<GutenbergBuilder.ImageInfo> UploadBodyImageAsync(
        UploadedImage image, List<int> uploadedMediaIds, CancellationToken ct)
    {
        ProcessedImage processed = ReadImage(() => images.ProcessBody(image.Bytes), image.FileName);
        WpMedia media = await wordPress.UploadMediaAsync(processed.Bytes, $"img-{Guid.NewGuid():N}.jpg", ct);

        lock (uploadedMediaIds)
        {
            uploadedMediaIds.Add(media.Id);
        }

        string? caption = string.IsNullOrWhiteSpace(image.Caption) ? null : image.Caption.Trim();
        return new GutenbergBuilder.ImageInfo(media.Id, media.SourceUrl, processed.Width, processed.Height, "", caption);
    }

    private async Task<GutenbergBuilder.VideoInfo> UploadVideoAsync(
        UploadedVideo video, List<int> uploadedMediaIds, CancellationToken ct)
    {
        // Validated in Validate(), so the content type is always known here.
        string contentType = GetVideoContentType(video.FileName)!;
        string extension = Path.GetExtension(video.FileName);
        WpMedia media = await wordPress.UploadMediaAsync(video.Bytes, $"video-{Guid.NewGuid():N}{extension}", contentType, ct);

        lock (uploadedMediaIds)
        {
            uploadedMediaIds.Add(media.Id);
        }

        string? caption = string.IsNullOrWhiteSpace(video.Caption) ? null : video.Caption.Trim();
        return new GutenbergBuilder.VideoInfo(media.Id, media.SourceUrl, caption);
    }

    private async Task<WpMedia> UploadFeaturedImageAsync(
        UploadedImage image, List<int> uploadedMediaIds, CancellationToken ct)
    {
        FaceDetectionResult? faceRegion = await gemini.DetectFaceRegionAsync(image.Bytes, ct);
        ProcessedImage processed = ReadImage(() => images.ProcessFeatured(image.Bytes, faceRegion), image.FileName);
        WpMedia media = await wordPress.UploadMediaAsync(processed.Bytes, $"featured-{Guid.NewGuid():N}.jpg", ct);

        lock (uploadedMediaIds)
        {
            uploadedMediaIds.Add(media.Id);
        }

        return media;
    }

    /// <summary>
    /// Patches WordPress media metadata with Gemini's alt text and, if the
    /// operator supplied one, the caption set at upload time. Fires even when
    /// only a caption is present (no alt text from Gemini), so a real,
    /// operator-provided credit is never silently dropped.
    /// </summary>
    private async Task ApplyAltTextAsync(
        IReadOnlyList<GutenbergBuilder.ImageInfo> bodyImages,
        IReadOnlyList<ImagePlacement> placements,
        CancellationToken ct)
    {
        var tasks = new List<Task>();

        for (var i = 0; i < bodyImages.Count; i++)
        {
            string altText = placements.FirstOrDefault(p => p.ImageIndex == i)?.AltText ?? "";
            string? caption = bodyImages[i].Caption;

            if (string.IsNullOrWhiteSpace(altText) && string.IsNullOrWhiteSpace(caption))
            {
                continue;
            }

            tasks.Add(wordPress.SetMediaMetadataAsync(bodyImages[i].MediaId, altText, caption, ct));
        }

        await Task.WhenAll(tasks);
    }

    /// <summary>Merges in Gemini's alt text only. Caption was already set at upload time and is never overwritten here.</summary>
    private static GutenbergBuilder.ImageInfo[] MergeAltText(
        IReadOnlyList<GutenbergBuilder.ImageInfo> bodyImages, IReadOnlyList<ImagePlacement> placements)
    {
        return bodyImages
            .Select((image, i) =>
            {
                ImagePlacement? placement = placements.FirstOrDefault(p => p.ImageIndex == i);
                return placement is null ? image : image with { AltText = placement.AltText };
            })
            .ToArray();
    }
}
