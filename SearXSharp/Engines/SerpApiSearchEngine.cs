using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the SerpApi Search API (https://serpapi.com/search-api).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class SerpApiSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://serpapi.com/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "serpapi";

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
    public override string DisplayName => "SerpApi";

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
    /// Initializes a new instance of the SerpApi search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the SerpApi API key.</param>
    public SerpApiSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the SerpApi search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the SerpApi API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public SerpApiSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            // Google returns 10 results per page; pagination goes through the start offset.
            var args = new Dictionary<string, string>
            {
                ["engine"] = "google",
                ["q"] = query.Query,
                ["api_key"] = token,
                ["safe"] = query.SafeSearch == SafeSearchLevel.None ? "off" : "active",
            };

            if (query.Page > 1)
                args["start"] = ((query.Page - 1) * 10).ToString();

            if (!string.IsNullOrWhiteSpace(query.Language) && !string.Equals(query.Language, "auto", StringComparison.OrdinalIgnoreCase))
                args["hl"] = query.Language;

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var tbs))
                args["tbs"] = tbs;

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

            if (root.TryGetProperty("error", out var errorEl) && errorEl.ValueKind == JsonValueKind.String)
            {
                _logger.Warning("{Engine}: API returned error: {Error}", Name, errorEl.GetString());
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
                    Url = url,
                    Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty,
                    Content = item.TryGetProperty("snippet", out var snippetEl) ? snippetEl.GetString() ?? string.Empty : string.Empty,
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
