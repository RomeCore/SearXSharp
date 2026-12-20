using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Firecrawl Search API (https://docs.firecrawl.dev/api-reference/endpoint/search).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class FirecrawlSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.firecrawl.dev/v2/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "firecrawl";

    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "qdr:d",
        [TimeRange.Week] = "qdr:w",
        [TimeRange.Month] = "qdr:m",
        [TimeRange.Year] = "qdr:y",
    };

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Firecrawl";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokenAccessor.GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web, SearchCategory.News, SearchCategory.Images };

    /// <inheritdoc />
    public override bool SupportsPaging => false;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 1;

    /// <inheritdoc />
    public override double Timeout => 20.0;

    /// <summary>
    /// Initializes a new instance of the Firecrawl search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Firecrawl API key.</param>
    public FirecrawlSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Firecrawl search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Firecrawl API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public FirecrawlSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        var token = _tokenAccessor.GetToken();
        if (string.IsNullOrWhiteSpace(token))
            return CreateErrorResult("missing api key");

        try
        {
            var source = query.Category switch
            {
                SearchCategory.News => "news",
                SearchCategory.Images => "images",
                _ => "web",
            };

            var payload = new Dictionary<string, object>
            {
                ["query"] = query.Query,
                ["limit"] = query.MaxResults > 0 ? Math.Clamp(query.MaxResults, 1, 100) : 10,
                ["sources"] = new[] { source },
                ["safe"] = query.SafeSearch != SafeSearchLevel.None,
            };

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var tbs))
                payload["tbs"] = tbs;

            using var request = CreateJsonPostRequest(_endpoint, JsonSerializer.Serialize(payload));
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");

            var response = await SendRequestAsync(request, ct);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct);
            return ParseResponse(json, query.Category);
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

    private SearchResultList ParseResponse(string json, SearchCategory queryCategory)
    {
        var results = new List<SearchResult>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("success", out var successEl) && successEl.ValueKind == JsonValueKind.False)
            {
                var warning = root.TryGetProperty("warning", out var warningEl) ? warningEl.GetString() : null;
                _logger.Warning("{Engine}: API returned failure: {Warning}", Name, warning);
                return CreateResultList(results);
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return CreateResultList(results);

            var source = queryCategory switch
            {
                SearchCategory.News => "news",
                SearchCategory.Images => "images",
                _ => "web",
            };

            if (!data.TryGetProperty(source, out var items) || items.ValueKind != JsonValueKind.Array)
                return CreateResultList(results);

            var isImage = source == "images";
            var isNews = source == "news";

            var position = 1;
            foreach (var item in items.EnumerateArray())
            {
                var url = item.TryGetProperty(isImage ? "imageUrl" : "url", out var urlEl) ? urlEl.GetString() : null;
                var pageUrl = item.TryGetProperty("url", out var pageUrlEl) ? pageUrlEl.GetString() : null;
                if (string.IsNullOrEmpty(url) && string.IsNullOrEmpty(pageUrl))
                    continue;

                DateTime? publishedDate = null;
                var dateStr = item.TryGetProperty("date", out var dateEl) && dateEl.ValueKind == JsonValueKind.String
                    ? dateEl.GetString()
                    : null;
                if (!string.IsNullOrEmpty(dateStr) &&
                    DateTime.TryParse(dateStr, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedDate))
                {
                    publishedDate = parsedDate;
                }

                results.Add(new SearchResult
                {
                    Url = pageUrl ?? url!,
                    Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty,
                    Content = !isImage && item.TryGetProperty(isNews ? "snippet" : "description", out var contentEl)
                        ? contentEl.GetString() ?? string.Empty
                        : string.Empty,
                    ImgSrc = isImage ? url : null,
                    Thumbnail = isNews && item.TryGetProperty("imageUrl", out var imageEl) ? imageEl.GetString() : null,
                    Resolution = isImage && item.TryGetProperty("imageWidth", out var widthEl) && item.TryGetProperty("imageHeight", out var heightEl)
                        ? $"{widthEl.GetInt32()} x {heightEl.GetInt32()}"
                        : null,
                    PublishedDate = publishedDate,
                    Engine = Name,
                    Category = queryCategory,
                    Type = isImage ? SearchResultType.Image
                        : isNews ? SearchResultType.News
                        : SearchResultType.Default,
                    Position = position++,
                });
            }
        }
        catch (JsonException ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse JSON response", Name);
        }

        return CreateResultList(results);
    }
}
