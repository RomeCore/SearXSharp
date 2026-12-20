using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the You.com Search API (https://you.com/docs/api-reference/search/v1-search).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class YouSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://ydc-index.io/v1/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "you";

    private static readonly Dictionary<TimeRange, string> _freshnessMap = new()
    {
        [TimeRange.Day] = "day",
        [TimeRange.Week] = "week",
        [TimeRange.Month] = "month",
        [TimeRange.Year] = "year",
    };

    private static readonly Dictionary<SafeSearchLevel, string> _safeSearchMap = new()
    {
        [SafeSearchLevel.None] = "off",
        [SafeSearchLevel.Moderate] = "moderate",
        [SafeSearchLevel.Strict] = "strict",
    };

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "You.com";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokenAccessor.GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 10;

    /// <inheritdoc />
    public override double Timeout => 20.0;

    /// <summary>
    /// Initializes a new instance of the You.com search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the You.com API key.</param>
    public YouSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the You.com search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the You.com API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public YouSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var payload = new Dictionary<string, object>
            {
                ["query"] = query.Query,
                ["count"] = query.MaxResults > 0 ? Math.Clamp(query.MaxResults, 1, 100) : 10,
                ["safesearch"] = _safeSearchMap[query.SafeSearch],
            };

            if (query.Page > 1)
                payload["offset"] = Math.Min(query.Page - 1, 9);

            if (query.TimeRange.HasValue && _freshnessMap.TryGetValue(query.TimeRange.Value, out var freshness))
                payload["freshness"] = freshness;

            if (!string.IsNullOrWhiteSpace(query.Language) && !string.Equals(query.Language, "auto", StringComparison.OrdinalIgnoreCase))
                payload["language"] = query.Language;

            using var request = CreateJsonPostRequest(_endpoint, JsonSerializer.Serialize(payload));
            request.Headers.TryAddWithoutValidation("X-API-Key", token);

            var response = await SendRequestAsync(request, ct);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct);
            return ParseResponse(json);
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

    private SearchResultList ParseResponse(string json)
    {
        var results = new List<SearchResult>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsEl)
                || !resultsEl.TryGetProperty("web", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return CreateResultList(results);
            }

            var position = 1;
            foreach (var item in items.EnumerateArray())
            {
                var url = item.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                if (string.IsNullOrEmpty(url))
                    continue;

                DateTime? publishedDate = null;
                var ageStr = item.TryGetProperty("page_age", out var ageEl) && ageEl.ValueKind == JsonValueKind.String
                    ? ageEl.GetString()
                    : null;
                if (!string.IsNullOrEmpty(ageStr) &&
                    DateTime.TryParse(ageStr, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedAge))
                {
                    publishedDate = parsedAge;
                }

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty,
                    Content = item.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? string.Empty : string.Empty,
                    Thumbnail = item.TryGetProperty("thumbnail_url", out var thumbEl) ? thumbEl.GetString() : null,
                    PublishedDate = publishedDate,
                    Engine = Name,
                    Category = SearchCategory.Web,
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
