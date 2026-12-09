using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MekomonPublisher.Api.Config;
using MekomonPublisher.Api.Models;
using Microsoft.Extensions.Options;

namespace MekomonPublisher.Api.Services;

/// <summary>
/// Rewrites raw article text into the site's house style using Gemini's
/// structured output mode. Returns typed blocks, never HTML: see the
/// remarks on <see cref="GutenbergBuilder"/> for why.
/// </summary>
public sealed partial class GeminiService(HttpClient http, IOptions<GeminiOptions> options, WordPressClient wordPress)
{
    private readonly GeminiOptions _options = options.Value;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Yoast's limits for the SEO fields, in characters.</summary>
    private const int SeoTitleMaxLength = 66;
    private const int MetaDescriptionMinLength = 120;
    private const int MetaDescriptionMaxLength = 155;
    private const int AltTextMaxLength = 125;

    /// <summary>Yoast's readability thresholds, checked in AI mode only (manual mode's body is the operator's own text, never rewritten).</summary>
    private const int MinBodyWords = 300;
    private const int MaxParagraphWords = 150;

    public async Task<GeneratedArticle> GenerateAsync(
        string rawText, string categoryName, int imageCount, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new PublishFailure(PublishCodes.GeminiConfig,
                "Gemini:ApiKey is not configured. Set it via 'dotnet user-secrets set Gemini:ApiKey <key>'.");
        }

        if (string.IsNullOrWhiteSpace(_options.Model))
        {
            throw new PublishFailure(PublishCodes.GeminiConfig,
                "Gemini:Model is not configured. Set it in appsettings.Development.json to the current Gemini model id.");
        }

        string? lastError = null;
        GeneratedArticle? lastArticle = null;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            string prompt = BuildPrompt(rawText, categoryName, imageCount, lastError);
            string responseText = await CallGeminiAsync(prompt, ct);

            try
            {
                GeneratedArticle? article = JsonSerializer.Deserialize<GeneratedArticle>(responseText, JsonOptions);
                if (article is null || string.IsNullOrWhiteSpace(article.Title))
                {
                    lastError = "Response deserialized but Title was empty.";
                    continue;
                }

                // Checked before Clean() strips it, so the repair note below can quote
                // Gemini's own corrupted word back at it instead of a mutilated fragment.
                string? mixedScriptWord = TextSanitizer.FindMixedScriptWord(
                    [article.Title, article.Subtitle, article.FocusKeyword, article.SeoTitle, article.MetaDescription,
                     .. article.Blocks.Select(b => b.Html),
                     .. article.Blocks.SelectMany(b => b.Items ?? []),
                     .. article.Tags]);

                TextSanitizer.Clean(article);
                lastArticle = article;

                // Same Yoast rules as the manual path: an AI article whose SEO fields
                // would show red is retried first, to try for a better result.
                string firstSentenceSource = article.Blocks.Count > 0 ? (article.Blocks[0].Html ?? "") : rawText;
                string? seoProblem = SeoProblem(article.FocusKeyword, article.SeoTitle, article.MetaDescription, firstSentenceSource)
                    ?? ReadabilityProblem(article)
                    ?? MixedScriptProblem(mixedScriptWord)
                    ?? DuplicateSubtitleProblem(article.Subtitle, article.MetaDescription);

                if (seoProblem is null && await wordPress.FocusKeywordExistsAsync(article.FocusKeyword, ct))
                {
                    seoProblem = $"focusKeyword '{article.FocusKeyword}' is already the focus keyword of another article on the site. Choose a different, more specific version.";
                }

                if (seoProblem is not null)
                {
                    lastError = seoProblem;
                    continue;
                }

                return article;
            }
            catch (JsonException ex)
            {
                lastError = ex.Message;
            }
        }

        // Yoast's checklist is a quality bar, not a publish gate: a fully-formed
        // article that still wouldn't show all-green after a retry (keyword
        // reuse, readability, length) is published anyway with whatever SEO
        // fields the last attempt produced, rather than blocking the operator.
        if (lastArticle is not null)
        {
            return lastArticle;
        }

        throw new PublishFailure(PublishCodes.ArticleInvalid, $"Gemini returned an unusable response after 2 attempts: {lastError}");
    }

    /// <summary>
    /// Writes the Yoast fields for an article whose text the operator typed
    /// as-is (manual mode). A result that would show red on Yoast's keyphrase
    /// checks is retried once for a better result, but is still used, not
    /// thrown away, if the retry doesn't fully pass either - see GenerateAsync.
    /// </summary>
    public async Task<SeoFields> GenerateSeoAsync(
        string title,
        string subtitle,
        string rawText,
        IReadOnlyList<byte[]> images,
        string categoryName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.Model))
        {
            throw new PublishFailure(PublishCodes.GeminiConfig, "Gemini ApiKey or Model is not configured.");
        }

        string? lastError = null;
        SeoFields? lastSeo = null;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            string prompt = BuildSeoPrompt(title, subtitle, rawText, images.Count, categoryName, lastError);
            string responseText = await CallGeminiAsync(prompt, ct, BuildSeoSchema(), images);

            SeoFields? seo;
            try
            {
                seo = JsonSerializer.Deserialize<SeoFields>(responseText, JsonOptions);
            }
            catch (JsonException ex)
            {
                lastError = ex.Message;
                continue;
            }

            if (seo is null)
            {
                lastError = "Response was empty.";
                continue;
            }

            // Checked before Clean() strips it, so the repair note below can quote
            // Gemini's own corrupted word back at it instead of a mutilated fragment.
            string? mixedScriptWord = TextSanitizer.FindMixedScriptWord([seo.MetaDescription, .. seo.ImageAltTexts]);

            seo.FocusKeyword = (TextSanitizer.Clean(seo.FocusKeyword) ?? "").Trim();
            seo.MetaDescription = (TextSanitizer.Clean(seo.MetaDescription) ?? "").Trim();
            seo.ImageAltTexts = seo.ImageAltTexts
                .Select(alt => (TextSanitizer.Clean(alt) ?? "").Trim())
                .ToList();
            lastSeo = seo;

            // The title itself (and so the SEO title, which is just this same title) is never
            // rewritten in manual mode - checked here against the operator's own text, not
            // against anything Gemini wrote, and only required to contain the keyword
            // somewhere, not to start with it, since the title can't be adjusted to fit.
            lastError = SeoProblem(seo.FocusKeyword, title, seo.MetaDescription, rawText, titleIsEditable: false)
                ?? AltTextProblem(seo.ImageAltTexts, images.Count)
                ?? MixedScriptProblem(mixedScriptWord)
                // The operator's own subtitle is never touched here (see BuildManualArticle),
                // but metaDescription still must be its own sentence, not a near-copy of it.
                ?? DuplicateSubtitleProblem(subtitle, seo.MetaDescription);

            if (lastError is null && await wordPress.FocusKeywordExistsAsync(seo.FocusKeyword, ct))
            {
                lastError = $"focusKeyword '{seo.FocusKeyword}' is already the focus keyword of another article on the site. Choose a different, more specific version.";
            }

            if (lastError is null)
            {
                return seo;
            }
        }

        // Same rule as GenerateAsync: Yoast's checklist is a quality bar, not a
        // publish gate. Whatever SEO fields the last attempt produced are used
        // as-is rather than blocking the operator from publishing at all.
        if (lastSeo is not null)
        {
            return lastSeo;
        }

        throw new PublishFailure(PublishCodes.SeoFailed, lastError ?? "No usable SEO result.");
    }

    /// <summary>
    /// Returns why these SEO fields would show red in Yoast's keyphrase checks,
    /// or null when they pass.
    /// <paramref name="bodyOpening"/> is the raw/HTML text the article's body
    /// actually opens with (the first block in AI mode, the raw text itself in
    /// manual mode), since Yoast's keyphrase check is specifically about the
    /// very first sentence, not the article at large.
    /// <paramref name="titleIsEditable"/> is false in manual mode: the operator's
    /// title (and so the SEO title, which is just that same title) is never
    /// rewritten, so it can only be checked for containing the keyword somewhere,
    /// never adjusted to start with it or fit a length cap.
    /// </summary>
    private static string? SeoProblem(
        string focusKeyword, string seoTitle, string metaDescription, string bodyOpening, bool titleIsEditable = true)
    {
        if (focusKeyword.Length == 0)
        {
            return "focusKeyword is empty.";
        }

        string firstSentence = GetFirstSentence(bodyOpening);
        if (!firstSentence.Contains(focusKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return $"focusKeyword '{focusKeyword}' does not appear in the article's first sentence ('{firstSentence}').";
        }

        if (titleIsEditable)
        {
            if (seoTitle.Length == 0 || seoTitle.Length > SeoTitleMaxLength)
            {
                return $"seoTitle is {seoTitle.Length} characters, it must be between 1 and {SeoTitleMaxLength}.";
            }

            if (!seoTitle.StartsWith(focusKeyword, StringComparison.OrdinalIgnoreCase))
            {
                return "seoTitle does not start with focusKeyword.";
            }
        }
        else if (!seoTitle.Contains(focusKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return $"focusKeyword '{focusKeyword}' does not appear anywhere in the title, which is never rewritten in manual mode ('{seoTitle}').";
        }

        if (metaDescription.Length is < MetaDescriptionMinLength or > MetaDescriptionMaxLength)
        {
            return $"metaDescription is {metaDescription.Length} characters, it must be between {MetaDescriptionMinLength} and {MetaDescriptionMaxLength}.";
        }

        if (!metaDescription.Contains(focusKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return "metaDescription does not contain focusKeyword.";
        }

        return null;
    }

    private static string? MixedScriptProblem(string? mixedScriptWord) =>
        mixedScriptWord is null
            ? null
            : $"The text contains '{mixedScriptWord}', a word mixing Hebrew and Latin letters together - this never happens in genuine writing. Rewrite the sentence it's in cleanly, in Hebrew only (a standalone English brand name or term is fine as its own separate word).";

    /// <summary>
    /// subtitle (the on-page deck) and metaDescription (Google's search snippet)
    /// serve different purposes and must be written independently - Gemini has
    /// been observed writing the same sentence into both instead. Treated as a
    /// duplicate only when one fully contains the other after whitespace
    /// normalization, since the two are allowed, and expected, to cover the
    /// same basic facts in different words.
    /// </summary>
    private static string? DuplicateSubtitleProblem(string subtitle, string metaDescription)
    {
        string a = NormalizeForDuplicateCheck(subtitle);
        string b = NormalizeForDuplicateCheck(metaDescription);

        if (a.Length == 0 || b.Length == 0)
        {
            return null;
        }

        bool duplicated = a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase);
        return duplicated
            ? "subtitle and metaDescription are near-duplicates of each other. They must be two independently-written sentences, not the same text reused: subtitle is the on-page deck shown under the headline, metaDescription is Google's search-result snippet."
            : null;
    }

    private static string NormalizeForDuplicateCheck(string text) => WhitespaceRun().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    /// <summary>Plain text (HTML stripped) up to and including the first sentence-ending punctuation, or the whole text if there is none.</summary>
    private static string GetFirstSentence(string text)
    {
        string plain = StripHtml(text);
        int end = plain.IndexOfAny(['.', '!', '?']);
        return end >= 0 ? plain[..(end + 1)] : plain;
    }

    private static string StripHtml(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")).Trim();

    /// <summary>
    /// Yoast's readability checks that are mechanically verifiable: a minimum
    /// body length and a per-paragraph length cap. Sentence-length ratio,
    /// active voice, and transition words are asked for in the prompt instead -
    /// checking those reliably would need real NLP, not a cheap word count.
    /// </summary>
    private static string? ReadabilityProblem(GeneratedArticle article)
    {
        var wordCount = 0;

        foreach (ArticleBlock block in article.Blocks)
        {
            string text = StripHtml(block.Html ?? string.Join(" ", block.Items ?? []));
            int blockWords = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

            if (blockWords > MaxParagraphWords)
            {
                return $"A paragraph is {blockWords} words, Yoast's readability check wants paragraphs under {MaxParagraphWords} words.";
            }

            wordCount += blockWords;
        }

        if (wordCount < MinBodyWords)
        {
            return $"The article body is {wordCount} words, Yoast requires at least {MinBodyWords}.";
        }

        return null;
    }

    private static string BuildSeoPrompt(
        string title, string subtitle, string rawText, int imageCount, string categoryName, string? repairNote)
    {
        var sb = new StringBuilder();

        sb.AppendLine("You are the SEO editor for מקומון ראשון, a Hebrew local news site. Write the SEO fields for the article below and return ONLY the JSON described by the response schema, nothing else.");
        sb.AppendLine();
        sb.AppendLine("- The Title below is final and will be published exactly as given - it is not yours to rewrite, and there is no seoTitle field to write either; Google's SEO title will simply be this same Title, unchanged.");
        sb.AppendLine("- focusKeyword: the one or two words naming the central person, business, or topic. It MUST appear word for word both in the very first sentence of the article text below AND somewhere in the Title below (the text and the Title will not be rewritten, so pick a focusKeyword that genuinely appears in both). It also must not already be the focus keyword of another article already published on the site; if it plausibly could be, make it more specific (e.g. a full name instead of a role, or add the location/context) so it stays unique to this article.");
        sb.AppendLine($"- metaDescription: a genuine summary of {MetaDescriptionMinLength} to {MetaDescriptionMaxLength} characters, not the title repeated. It MUST contain focusKeyword.");
        sb.AppendLine($"- imageAltTexts: exactly {imageCount} entries, one per attached photo, in the order the photos are attached. Each is a short Hebrew description of what that photo actually shows, at most {AltTextMaxLength} characters. It is a neutral description, not a caption or a photo credit, and it never invents people or places that are not visible.");
        sb.AppendLine("- Hebrew, right-to-left. Use the Hebrew gershayim ״ and geresh ׳ characters, never straight ASCII quotes or apostrophes.");
        sb.AppendLine("- Never mix Hebrew and Latin letters within the same word (e.g. a Hebrew word with stray English letters glued into the middle of it) - that never happens in genuine writing. An English brand name, term, or number stands alone as its own separate word, surrounded by spaces, never fused onto a Hebrew word.");
        sb.AppendLine("- metaDescription must be written independently of the Subtitle given below, not the same sentence or a trivial rephrase of it: Subtitle is the on-page deck shown under the headline, metaDescription is Google's search-result snippet.");
        sb.AppendLine();
        sb.AppendLine($"Category: {categoryName}");
        sb.AppendLine($"Title: {title}");
        sb.AppendLine($"Subtitle: {subtitle}");
        sb.AppendLine();
        sb.AppendLine("Article text:");
        sb.AppendLine(rawText);

        if (repairNote is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"Your previous response was rejected: {repairNote}. Return valid JSON matching the schema exactly, and follow every rule above.");
        }

        return sb.ToString();
    }

    private static JsonObject BuildSeoSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["focusKeyword"] = new JsonObject { ["type"] = "string" },
            ["metaDescription"] = new JsonObject { ["type"] = "string" },
            ["imageAltTexts"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
            },
        },
        ["required"] = new JsonArray { "focusKeyword", "metaDescription", "imageAltTexts" },
    };

    /// <summary>Checks the per-photo alt texts: one per photo, none empty, none over the limit.</summary>
    private static string? AltTextProblem(IReadOnlyList<string> altTexts, int imageCount)
    {
        if (altTexts.Count != imageCount)
        {
            return $"imageAltTexts has {altTexts.Count} entries, expected {imageCount}.";
        }

        if (altTexts.Any(alt => alt.Length == 0))
        {
            return "an imageAltTexts entry is empty.";
        }

        if (altTexts.Any(alt => alt.Length > AltTextMaxLength))
        {
            return $"an imageAltTexts entry is longer than {AltTextMaxLength} characters.";
        }

        return null;
    }

    /// <summary>
    /// Finds the union bounding box of any human faces in the featured image,
    /// so <see cref="ImageProcessor.ProcessFeatured"/> can crop around them
    /// instead of blindly cropping to center. This is a nice-to-have on top
    /// of a normal publish, not a required step: any failure here (bad
    /// config, timeout, malformed response, no faces found) returns null and
    /// the caller falls back to its existing center-crop behavior rather than
    /// failing the whole publish over a face-framing detail.
    /// </summary>
    public async Task<FaceDetectionResult?> DetectFaceRegionAsync(byte[] imageBytes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.Model))
        {
            return null;
        }

        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["text"] = "Does this photo contain one or more human faces? If yes, return the " +
                                "smallest bounding box that fully contains every face, including hair and chin " +
                                "- add a small margin so a crop just outside the box still keeps every face " +
                                "whole. Coordinates are normalized 0 to 1, (0,0) is the top-left corner and " +
                                "(1,1) is the bottom-right corner. If there are no human faces, set hasFaces to " +
                                "false and leave the coordinates at 0.",
                        },
                        new JsonObject
                        {
                            ["inline_data"] = new JsonObject
                            {
                                ["mime_type"] = "image/jpeg",
                                ["data"] = Convert.ToBase64String(imageBytes),
                            },
                        },
                    },
                },
            },
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0,
                ["maxOutputTokens"] = 256,
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["hasFaces"] = new JsonObject { ["type"] = "boolean" },
                        ["xMin"] = new JsonObject { ["type"] = "number" },
                        ["yMin"] = new JsonObject { ["type"] = "number" },
                        ["xMax"] = new JsonObject { ["type"] = "number" },
                        ["yMax"] = new JsonObject { ["type"] = "number" },
                    },
                    ["required"] = new JsonArray { "hasFaces", "xMin", "yMin", "xMax", "yMax" },
                },
            },
        };

        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_options.Model}:generateContent?key={_options.ApiKey}";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };

            // Short and separate from the article-generation timeout: this is
            // a small, single-purpose call, and a slow response here should
            // never be allowed to eat into the budget of the actual article
            // generation running alongside it.
            using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(20));
            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            HttpResponseMessage response = await http.SendAsync(request, linkedCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            string responseBody = await response.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            string? text = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString();

            if (text is null)
            {
                return null;
            }

            FaceDetectionResult? result = JsonSerializer.Deserialize<FaceDetectionResult>(text, JsonOptions);
            return result is { HasFaces: true } ? result : null;
        }
        catch (Exception) when (ct.IsCancellationRequested is false)
        {
            // Covers HttpRequestException, JsonException, the operation-canceled
            // from this method's own timeout, and any schema-shape surprise -
            // all fall back to the existing center-crop behavior.
            return null;
        }
    }

    private async Task<string> CallGeminiAsync(
        string prompt, CancellationToken ct, JsonObject? schema = null, IReadOnlyList<byte[]>? images = null)
    {
        var parts = new JsonArray { new JsonObject { ["text"] = prompt } };
        foreach (byte[] image in images ?? [])
        {
            parts.Add(new JsonObject
            {
                ["inline_data"] = new JsonObject
                {
                    ["mime_type"] = "image/jpeg",
                    ["data"] = Convert.ToBase64String(image),
                },
            });
        }

        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = parts,
                },
            },
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = _options.Temperature,
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = schema ?? BuildResponseSchema(),
            },
        };

        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_options.Model}:generateContent?key={_options.ApiKey}";

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our own timeout fired, not the client leaving.
            throw new PublishFailure(PublishCodes.GeminiTimeout, $"Gemini did not answer within {_options.TimeoutSeconds}s.");
        }

        string responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new GeminiApiException(response.StatusCode, responseBody);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            return doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString()
                ?? throw new InvalidOperationException("Gemini response had no text content.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            // An empty or blocked answer comes back without the expected candidates, so the path is missing.
            throw new PublishFailure(PublishCodes.GeminiEmpty, $"Gemini response had no usable text: {ex.Message}");
        }
    }

    private static string BuildPrompt(string rawText, string categoryName, int imageCount, string? repairNote)
    {
        var sb = new StringBuilder();

        sb.AppendLine("You are the house editor for מקומון ראשון, a Hebrew local news site. Rewrite the raw text below into the site's article style and return ONLY the JSON described by the response schema, nothing else.");
        sb.AppendLine();
        sb.AppendLine("House style rules, derived from the site's own published articles:");
        sb.AppendLine("- Hebrew, right-to-left. Keep any proper nouns (brand names, English phrases) as given.");
        sb.AppendLine("- Never mix Hebrew and Latin letters within the same word (e.g. a Hebrew word with stray English letters glued into the middle of it) - that never happens in genuine writing. An English brand name, term, or number stands alone as its own separate word, surrounded by spaces, never fused onto a Hebrew word.");
        sb.AppendLine("- 'subtitle' and 'metaDescription' serve different purposes and must be written as two independent sentences, never the same sentence or a trivial rephrase of it: 'subtitle' is the on-page deck shown under the headline, 'metaDescription' is Google's search-result snippet.");
        sb.AppendLine("- Hebrew abbreviations that take a quotation mark (מנכ\"ל, בע\"מ, ח\"כ, and the like) MUST use the Hebrew gershayim character ״ (״), never a straight ASCII double quote (\"). Write מנכ״ל, not מנכ\"ל. This is also standard Hebrew typography, not just a formatting nicety.");
        sb.AppendLine("- Similarly, transliterated foreign sounds written with an apostrophe (ג׳, צ׳, ז׳, as in לנצ׳נר or ג׳ורג׳) MUST use the Hebrew geresh character ׳, never a straight ASCII apostrophe ('). Same reasoning as the gershayim rule above.");
        sb.AppendLine("- 'title' is a clickbait headline, at most 70 characters. It must create curiosity and make the reader want to click to find out more, mysterious in tone rather than a plain news headline.");
        sb.AppendLine("  - GROUNDING (critical): the curiosity gap must be built from a real fact, detail, or angle that actually appears in the raw text below. You may withhold the outcome, reaction, or specific detail to create suspense, but you may NOT invent a name, number, claim, or event that isn't in the text - the gap is in what/who/how, never in fabricated content. Prefer building the gap around the OUTCOME, REACTION, or a SPECIFIC DETAIL rather than around the basic subject itself: the subject (who/what the article is about) should be clear and accurate, the suspense should be in what happens or is revealed.");
        sb.AppendLine("    Bad (invents a subject not in the text): \"הפוליטיקאי שהדהים את כולם\" when no specific politician is named in the source. Good (grounded, withholds only the reaction): article is about a specific mayor's decision -> \"ראש העיר קיבל החלטה שהדליקה את התושבים - הפרטים בפנים\".");
        sb.AppendLine("  - Every proper noun, subject, and topic named in the title must match the article's actual subject - omitting a detail for curiosity is fine, implying a different topic is not.");
        sb.AppendLine("  - Before finalizing 'title', check it against the raw text: if the hook does not point to something actually in the text, replace it with one that does.");
        sb.AppendLine("  - Hebrew: use natural journalistic word order, not a literal translation of English sentence structure. Verify subject/verb agreement (זכר/נקבה, יחיד/רבים) explicitly. Use construct-state סמיכות where that is the natural Hebrew journalism form, don't default to 'של' out of habit (and don't force smichut where 'של' actually reads better). Avoid calque phrasing (unnatural preposition order, non-idiomatic verb placement) and avoid ambiguous pronouns (\"זה\" with no clear referent) - the reader must always know WHO/WHAT the title is about, even while the resolution is withheld.");
        sb.AppendLine("- 'subtitle' is the deck: one full lead sentence or two, 106 to 350 characters, not a short headline.");
        sb.AppendLine("- Body 'blocks': at most one 'heading3' block, used only as the lead paragraph immediately after the deck. Every other block is 'paragraph'. Do not use headings as a substitute for paragraphs.");
        sb.AppendLine("- Paragraphs that open with an attribution or a named source start with a bold lead, e.g. '<strong>שם, תפקיד, אמר</strong>: ...'.");
        sb.AppendLine("- Never use <blockquote>. Never use <h1> or <h4> or lower. Inline formatting is limited to <strong>, <em>, <a>, <br>.");
        sb.AppendLine("- If the raw text below contains a URL (http:// or https://), keep that exact URL verbatim in the rewritten body, in the same sentence/context it appeared in - never drop it, paraphrase it away, or shorten it. Do not wrap it in an <a> tag yourself; that is handled automatically afterward from the plain URL text.");
        sb.AppendLine("- 'metaDescription' is a genuine summary of 120 to 155 characters, not the title repeated.");
        sb.AppendLine("- 'seoTitle' is at most 66 characters and does not repeat the site name.");
        sb.AppendLine("- 'focusKeyword' is the one or two words naming the central person, business, or topic. It MUST appear, word for word, in the very first sentence of the first body block (the lead paragraph), not just somewhere in the article. It must also not already be the focus keyword of another article already published on the site; if it plausibly could be, make it more specific so it stays unique to this article.");
        sb.AppendLine("- Yoast readability, required on every article: the body is at least 300 words in total. No more than 1 in 4 sentences may be longer than 20 words - keep most sentences short and direct. Prefer active voice (e.g. 'העירייה פתחה...') over passive voice (e.g. 'נפתח על ידי העירייה...'). No single paragraph block exceeds 150 words. Use transition words between paragraphs where natural (e.g. בנוסף, עם זאת, לכן, יחד עם זאת, כתוצאה מכך).");
        sb.AppendLine("- 'tags' is 1 to 2 topical tags naming the central entity. Do not include generic site or location tags; those are added automatically.");
        sb.AppendLine($"- The article will include exactly {imageCount} image(s), indexed 0 to {imageCount - 1} in upload order. Provide one 'imagePlacements' entry per image with a descriptive Hebrew 'altText' (a neutral description of what the image shows, not a caption or credit). Images 0 and 1 are always placed automatically as the lead and second image, so their 'afterBlockIndex' is ignored, but still give them alt text. For images with index 2 or higher, set 'afterBlockIndex' to place them naturally within the body (0 means right after the deck, before any block).");
        sb.AppendLine("- Do not invent photo captions or photographer credits anywhere. You have no way of knowing who took a photo; any operator-supplied credit is added separately, outside this generation step.");
        sb.AppendLine();
        sb.AppendLine($"Category: {categoryName}");
        sb.AppendLine();
        sb.AppendLine("Raw text:");
        sb.AppendLine(rawText);

        if (repairNote is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"Your previous response was rejected: {repairNote}. Return valid JSON matching the schema exactly.");
        }

        return sb.ToString();
    }

    private static JsonObject BuildResponseSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string" },
            ["subtitle"] = new JsonObject { ["type"] = "string" },
            ["blocks"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["type"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray { "heading3", "paragraph", "list" } },
                        ["html"] = new JsonObject { ["type"] = "string" },
                        ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                    },
                    ["required"] = new JsonArray { "type" },
                },
            },
            ["imagePlacements"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["imageIndex"] = new JsonObject { ["type"] = "integer" },
                        ["afterBlockIndex"] = new JsonObject { ["type"] = "integer" },
                        ["altText"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray { "imageIndex", "altText" },
                },
            },
            ["focusKeyword"] = new JsonObject { ["type"] = "string" },
            ["seoTitle"] = new JsonObject { ["type"] = "string" },
            ["metaDescription"] = new JsonObject { ["type"] = "string" },
            ["tags"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        },
        ["required"] = new JsonArray { "title", "subtitle", "blocks", "imagePlacements", "focusKeyword", "seoTitle", "metaDescription", "tags" },
    };
}
