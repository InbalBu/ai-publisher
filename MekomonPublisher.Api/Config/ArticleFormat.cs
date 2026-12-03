namespace MekomonPublisher.Api.Config;

/// <summary>
/// Fixed facts about mekomonrishon.co.il's article format, taken from the site
/// analysis. These are real site data, not tunables, so they are plain
/// constants rather than configuration.
/// </summary>
public static class ArticleFormat
{
    /// <summary>The site's 17 top-level categories: id -> Hebrew name.</summary>
    public static readonly IReadOnlyDictionary<int, string> Categories = new Dictionary<int, string>
    {
        [27] = "חדשות",
        [47] = "אנשים",
        [1] = "כתבות מקומון ראשון",
        [44] = "מבלים בראשון",
        [46] = "רכילות",
        [42] = "תרבות ובידור",
        [43] = "ספורט",
        [45] = "עסקים בראשון",
        [4264] = "כושר ובריאות",
        [5220] = "צרכנות",
        [49] = "נדלן",
        [48] = "מתכון מנצח",
        [5221] = "חינוך",
        [3896] = "טיפ שווה זהב",
        [4065] = "שפת המוזיקה",
        [8874] = "תחבורה",
        [8876] = "פלילים",
    };

    /// <summary>Tag IDs attached to every article: branding boilerplate.</summary>
    public static readonly int[] BoilerplateTagIds = [57, 73, 50, 62, 91, 88, 553];

    /// <summary>An official body or source site, for the Yoast-required outbound link on every article.</summary>
    public sealed record OutboundReference(string Name, string Url);

    /// <summary>
    /// Used for any category with no more specific entry below. The
    /// municipality is relevant to every article on a local news site, so it
    /// is always a legitimate official outbound link regardless of topic.
    /// </summary>
    public static readonly OutboundReference DefaultOutboundLink =
        new("עיריית ראשון לציון", "https://www.rishonlezion.muni.il/");

    /// <summary>
    /// Category id -> the official body most relevant to that category's
    /// topic. Verified live where the site allows automated fetches; the
    /// gov.il/chamber.org.il pages below block them (403), so their addresses
    /// come from the government portal's own search results rather than a
    /// direct fetch - worth a manual click-through before this ships.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, OutboundReference> OutboundLinksByCategory = new Dictionary<int, OutboundReference>
    {
        [8876] = new("משטרת ישראל", "https://www.gov.il/he/service/public-inquiries-police"), // פלילים
        [8874] = new("משרד התחבורה והבטיחות בדרכים", "https://www.gov.il/he/departments/units/ministry_of_transport_traffic_authority"), // תחבורה
        [45] = new("איגוד לשכות המסחר בישראל", "https://www.chamber.org.il/"), // עסקים בראשון
        [49] = new("רשות המסים - מיסוי מקרקעין", "https://www.gov.il/he/service/real_estate_information"), // נדלן
    };

    public const int SeoTitleMaxChars = 66;
    public const int MetaDescriptionMinChars = 120;
    public const int MetaDescriptionMaxChars = 155;
    public const int DeckMinChars = 106;
    public const int DeckMaxChars = 350;
    public const int SlugMaxEncodedChars = 200;

    public const int FeaturedWidth = 1200;
    public const int FeaturedHeight = 800;
    public const int FeaturedMaxBytes = 150_000;
    public const int BodyImageMaxWidth = 1200;
    public const int BodyImageMaxHeight = 900;
    public const int BodyImageMaxBytes = 500_000;
    public const int JpegQuality = 82;

    /// <summary>
    /// Videos are uploaded as-is, with no re-encoding, so the cap has to be
    /// generous enough for a real phone clip while still fitting comfortably
    /// under the request size limit (see Program.cs Kestrel/FormOptions setup).
    /// </summary>
    public const int VideoMaxBytes = 50_000_000;

    public const int MaxVideos = 3;

    /// <summary>File extension -> the content type WordPress's media endpoint expects.</summary>
    public static readonly IReadOnlyDictionary<string, string> VideoContentTypesByExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".mp4"] = "video/mp4",
            [".mov"] = "video/quicktime",
            [".webm"] = "video/webm",
        };
}
