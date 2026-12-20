using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Google Programmable Search (Custom Search API).
/// Requires both an API key and a search engine id (cx), resolved through the token registry.
/// </summary>
public class GoogleCseSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://customsearch.googleapis.com/customsearch/v1";
    private const int _pageSize = 10;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "googlecse";

    /// <summary>
    /// The registry key of the Programmable Search engine id (<c>cx</c>).
    /// </summary>
    public const string CxKey = EngineName + ".cx";

    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "d1",
        [TimeRange.Week] = "w1",
        [TimeRange.Month] = "m1",
        [TimeRange.Year] = "y1",
    };

    private readonly ITokenRegistry _tokens;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Google API";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokens.GetAccessorFor(EngineName).GetToken())
        && !string.IsNullOrWhiteSpace(_tokens.GetAccessorFor(CxKey).GetToken());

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
    /// Initializes a new instance of the Google Programmable Search engine.
    /// </summary>
    /// <param name="tokens">The token registry providing the API key and the search engine id.</param>
    public GoogleCseSearchEngine(ITokenRegistry tokens) : base()
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <summary>
    /// Initializes a new instance of the Google Programmable Search engine with a logger.
    /// </summary>
    /// <param name="tokens">The token registry providing the API key and the search engine id.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public GoogleCseSearchEngine(ITokenRegistry tokens, ILogger logger) : base(logger)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        var apiKey = _tokens.GetAccessorFor(EngineName).GetToken();
        var cx = _tokens.GetAccessorFor(CxKey).GetToken();
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(cx))
            return CreateErrorResult("missing api key");

        try
        {
            var args = new Dictionary<string, string>
            {
                ["key"] = apiKey,
                ["cx"] = cx,
                ["q"] = query.Query,
                ["num"] = _pageSize.ToString(),
                ["start"] = ((query.Page - 1) * _pageSize + 1).ToString(),
                ["safe"] = query.SafeSearch == SafeSearchLevel.None ? "off" : "active",
            };

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var dateRestrict))
                args["dateRestrict"] = dateRestrict;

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
            if (!doc.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return CreateResultList(results);
            }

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
