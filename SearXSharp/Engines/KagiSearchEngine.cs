using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Kagi Search API (https://kagi.com).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class KagiSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://kagi.com/api/v1/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "kagi";

    private static readonly Dictionary<TimeRange, int> _timeRangeDays = new()
    {
        [TimeRange.Day] = 1,
        [TimeRange.Week] = 7,
        [TimeRange.Month] = 30,
        [TimeRange.Year] = 365,
    };

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Kagi";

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
    /// Initializes a new instance of the Kagi search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Kagi API key.</param>
    public KagiSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Kagi search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Kagi API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public KagiSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var filters = new Dictionary<string, object>
            {
                ["region"] = "no_region",
            };
            if (query.TimeRange.HasValue && _timeRangeDays.TryGetValue(query.TimeRange.Value, out var days))
                filters["after"] = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd");

            var payload = new Dictionary<string, object>
            {
                ["query"] = query.Query,
                ["page"] = query.Page,
                ["workflow"] = "search",
                ["safe_search"] = query.SafeSearch != SafeSearchLevel.None,
                ["filters"] = filters,
            };

            using var request = CreateJsonPostRequest(_endpoint, JsonSerializer.Serialize(payload));
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");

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
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("search", out var items)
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
                var timeStr = item.TryGetProperty("time", out var timeEl) && timeEl.ValueKind == JsonValueKind.String
                    ? timeEl.GetString()
                    : null;
                if (!string.IsNullOrEmpty(timeStr) &&
                    DateTime.TryParse(timeStr, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedTime))
                {
                    publishedDate = parsedTime;
                }

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? "no title available" : "no title available",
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
