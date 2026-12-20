using AngleSharp;
using SearXSharp.Models;
using System.Globalization;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation that scrapes the HTML search page of a SearXNG instance.
/// Covers the public instances that do not enable the JSON output format.
/// </summary>
public class SearxScrapSearchEngine : SearchEngineBase
{
    /// <summary>
    /// List of SearXNG instance URLs to query (e.g., "https://searx.example.com/search").
    /// </summary>
    public static List<string> InstanceUrls { get; set; } = new()
    {
        "https://searx.be/search",
    };

    private static int _instanceIndex = 0;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "searxscrap";

    private readonly ITokenAccessor? _targetAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "SearXNG (scrape)";

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web, SearchCategory.Images,
                  SearchCategory.Videos, SearchCategory.News, SearchCategory.Science,
                  SearchCategory.IT, SearchCategory.SocialMedia };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 10;

    /// <inheritdoc />
    public override double Timeout => 15.0;

    /// <summary>
    /// Initializes a new instance of the SearXNG scraping engine.
    /// </summary>
    public SearxScrapSearchEngine() : base() { }

    /// <summary>
    /// Initializes a new instance of the SearXNG scraping engine with a logger.
    /// </summary>
    /// <param name="logger">The logger instance for this engine.</param>
    public SearxScrapSearchEngine(ILogger logger) : base(logger) { }

    /// <summary>
    /// Initializes a new instance of the SearXNG scraping engine that queries the URL returned by the given accessor.
    /// </summary>
    /// <param name="targetUrl">The accessor providing the SearXNG search endpoint URL; a null token falls back to <see cref="InstanceUrls"/>.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public SearxScrapSearchEngine(ITokenAccessor? targetUrl, ILogger? logger = null) : base(logger ?? EmptyLogger.Instance)
    {
        _targetAccessor = targetUrl;
    }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        try
        {
            var targetUrl = _targetAccessor?.GetToken();
            string instanceUrl;
            if (!string.IsNullOrWhiteSpace(targetUrl))
            {
                instanceUrl = targetUrl.Trim();
            }
            else
            {
                if (InstanceUrls.Count == 0)
                    return CreateErrorResult("no_instances");

                instanceUrl = InstanceUrls[_instanceIndex % InstanceUrls.Count];
                Interlocked.Increment(ref _instanceIndex);
            }

            var formData = new Dictionary<string, string>
            {
                ["q"] = query.Query,
                ["pageno"] = query.Page.ToString(),
                ["language"] = query.Language ?? "all",
                ["categories"] = query.Category switch
                {
                    SearchCategory.Images => "images",
                    SearchCategory.Videos => "videos",
                    SearchCategory.News => "news",
                    SearchCategory.Science => "science",
                    SearchCategory.IT => "it",
                    SearchCategory.SocialMedia => "social media",
                    _ => "general",
                },
                ["safesearch"] = ((int)query.SafeSearch).ToString(),
            };

            if (query.TimeRange.HasValue)
            {
                formData["time_range"] = query.TimeRange.Value switch
                {
                    TimeRange.Day => "day",
                    TimeRange.Week => "week",
                    TimeRange.Month => "month",
                    TimeRange.Year => "year",
                    _ => "",
                };
            }

            using var request = CreatePostRequest(instanceUrl, formData);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");

            var response = await SendRequestAsync(request, ct);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(ct);
            return ParseHtml(html);
        }
        catch (TaskCanceledException)
        {
            return CreateErrorResult("timeout", suspended: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Search failed for query: {Query}", Name, query.Query);
            return CreateErrorResult(ex.GetType().Name);
        }
    }

    /// <summary>
    /// Parses the <c>article.result</c> blocks of the SearXNG results page.
    /// </summary>
    private SearchResultList ParseHtml(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            var context = BrowsingContext.New(Configuration.Default);
            var document = context.OpenAsync(req => req.Content(html)).GetAwaiter().GetResult();

            var position = 1;
            foreach (var article in document.QuerySelectorAll("article.result"))
            {
                try
                {
                    var result = ParseArticle(article, position);
                    if (result == null)
                        continue;

                    results.Add(result);
                    position++;
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "{Engine}: Failed to parse a result block", Name);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse HTML", Name);
        }

        return CreateResultList(results);
    }

    private SearchResult? ParseArticle(AngleSharp.Dom.IElement article, int position)
    {
        var isImage = article.ClassList.Contains("result-images");

        string url;
        string title;
        string? imgSrc = null;
        string? thumbnail = null;
        string? resolution = null;

        var headerLink = article.QuerySelector("h3 a");
        if (headerLink != null)
        {
            url = headerLink.GetAttribute("href") ?? string.Empty;
            title = headerLink.TextContent?.Trim() ?? string.Empty;
        }
        else
        {
            // The image template has no h3: the link wraps the thumbnail and the page URL lives in the detail block.
            title = article.QuerySelector("span.title")?.TextContent?.Trim() ?? string.Empty;
            url = article.QuerySelector(".result-url a")?.GetAttribute("href") ?? string.Empty;
            imgSrc = article.QuerySelector("a img.image_thumbnail")?.ParentElement?.GetAttribute("href");
            thumbnail = article.QuerySelector("img.image_thumbnail")?.GetAttribute("src")?.Trim();
            resolution = article.QuerySelector(".image_resolution")?.TextContent?.Trim();
        }

        if (string.IsNullOrEmpty(url))
            return null;

        var contentEl = article.QuerySelector("p.content") ?? article.QuerySelector(".result-content");
        var content = contentEl != null && !contentEl.ClassList.Contains("empty_element")
            ? contentEl.TextContent?.Trim() ?? string.Empty
            : string.Empty;

        DateTime? publishedDate = null;
        var timeEl = article.QuerySelector("time.published_date");
        var datetime = timeEl?.GetAttribute("datetime");
        if (!string.IsNullOrEmpty(datetime) &&
            DateTime.TryParse(datetime, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedDate))
        {
            publishedDate = parsedDate;
        }

        var category = ParseCategory(article);

        return new SearchResult
        {
            Url = url,
            Title = title,
            Content = content,
            ImgSrc = imgSrc,
            Thumbnail = thumbnail,
            Resolution = resolution,
            PublishedDate = publishedDate,
            Engine = Name,
            Category = category,
            Type = isImage ? SearchResultType.Image
                : category == SearchCategory.Videos ? SearchResultType.Video
                : category == SearchCategory.News ? SearchResultType.News
                : SearchResultType.Default,
            Position = position,
        };
    }

    /// <summary>
    /// Reads the category out of the <c>category-*</c> class of a result block.
    /// </summary>
    private static SearchCategory ParseCategory(AngleSharp.Dom.IElement article)
    {
        var categoryClass = article.ClassList.FirstOrDefault(c => c.StartsWith("category-", StringComparison.OrdinalIgnoreCase));
        if (categoryClass == null)
            return SearchCategory.Web;

        return categoryClass["category-".Length..] switch
        {
            "images" => SearchCategory.Images,
            "videos" => SearchCategory.Videos,
            "news" => SearchCategory.News,
            "science" => SearchCategory.Science,
            "it" => SearchCategory.IT,
            "social media" => SearchCategory.SocialMedia,
            "files" => SearchCategory.Files,
            "music" => SearchCategory.Music,
            "map" => SearchCategory.Map,
            "packages" => SearchCategory.Packages,
            "repos" => SearchCategory.Repos,
            _ => SearchCategory.Web,
        };
    }
}
