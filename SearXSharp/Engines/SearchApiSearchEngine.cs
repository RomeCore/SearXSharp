using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the SearchApi.io Search API (https://www.searchapi.io/docs/google).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class SearchApiSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://www.searchapi.io/api/v1/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "searchapi";

    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "last_day",
        [TimeRange.Week] = "last_week",
        [TimeRange.Month] = "last_month",
        [TimeRange.Year] = "last_year",
    };

    private static readonly Dictionary<SafeSearchLevel, string> _safeSearchMap = new()
    {
        [SafeSearchLevel.None] = "off",
        [SafeSearchLevel.Moderate] = "blur",
        [SafeSearchLevel.Strict] = "active",
    };

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "SearchApi.io";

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
    /// Initializes a new instance of the SearchApi.io search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the SearchApi.io API key.</param>
    public SearchApiSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the SearchApi.io search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the SearchApi.io API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public SearchApiSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            // Google returns at most 10 results per page, pagination goes through the page parameter.
            var args = new Dictionary<string, string>
            {
                ["engine"] = "google",
                ["q"] = query.Query,
                ["api_key"] = token,
                ["page"] = query.Page.ToString(),
                ["safe"] = _safeSearchMap[query.SafeSearch],
            };

            if (!string.IsNullOrWhiteSpace(query.Language) && !string.Equals(query.Language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                var language = query.Language.Split('-')[0];
                args["hl"] = language;
                args["lr"] = $"lang_{language}";
            }

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var timePeriod))
                args["time_period"] = timePeriod;

            var url = _baseUrl + "?" + string.Join("&", args.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            using var request = CreateGetRequest(url);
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
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errorEl))
            {
                var message = errorEl.ValueKind == JsonValueKind.String
                    ? errorEl.GetString()
                    : errorEl.TryGetProperty("message", out var messageEl) ? messageEl.GetString() : null;
                _logger.Warning("{Engine}: API returned error: {Error}", Name, message);
                return CreateResultList(results);
            }

            if (!root.TryGetProperty("organic_results", out var items) || items.ValueKind != JsonValueKind.Array)
                return CreateResultList(results);

            var position = 1;
            foreach (var item in items.EnumerateArray())
            {
                var url = item.TryGetProperty("link", out var linkEl) ? linkEl.GetString() : null;
                if (string.IsNullOrEmpty(url))
                    continue;

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty,
                    Content = item.TryGetProperty("snippet", out var snippetEl) ? snippetEl.GetString() ?? string.Empty : string.Empty,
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
