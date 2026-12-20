using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Brave Search API (https://api.search.brave.com).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class BraveApiSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://api.search.brave.com/res/v1/web/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "braveapi";

    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "past_day",
        [TimeRange.Week] = "past_week",
        [TimeRange.Month] = "past_month",
        [TimeRange.Year] = "past_year",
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
    public override string DisplayName => "Brave API";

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
    public override double Timeout => 10.0;

    /// <summary>
    /// Initializes a new instance of the Brave Search API engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Brave Search API key.</param>
    public BraveApiSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Brave Search API engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Brave Search API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public BraveApiSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var args = new Dictionary<string, string>
            {
                ["q"] = query.Query,
                ["count"] = (query.MaxResults > 0 ? Math.Min(query.MaxResults, 20) : 20).ToString(),
                ["offset"] = (query.Page - 1).ToString(),
                ["text_decorations"] = "false",
                ["safesearch"] = _safeSearchMap[query.SafeSearch],
            };

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var timeRange))
                args["time_range"] = timeRange;

            var url = _baseUrl + "?" + string.Join("&", args.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            using var request = CreateGetRequest(url);
            request.Headers.TryAddWithoutValidation("X-Subscription-Token", token);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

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
            if (!doc.RootElement.TryGetProperty("web", out var web)
                || !web.TryGetProperty("results", out var items)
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
                var pageAge = item.TryGetProperty("page_age", out var ageEl) && ageEl.ValueKind == JsonValueKind.String
                    ? ageEl.GetString()
                    : null;
                if (!string.IsNullOrEmpty(pageAge) &&
                    DateTime.TryParse(pageAge, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedAge))
                {
                    publishedDate = parsedAge;
                }

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty,
                    Content = item.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? string.Empty : string.Empty,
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
