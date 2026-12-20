using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Exa Search API (https://exa.ai).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class ExaApiSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.exa.ai/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "exaapi";

    private static readonly Dictionary<TimeRange, TimeSpan> _timeRangeMap = new()
    {
        [TimeRange.Day] = TimeSpan.FromDays(1),
        [TimeRange.Week] = TimeSpan.FromDays(7),
        [TimeRange.Month] = TimeSpan.FromDays(30),
        [TimeRange.Year] = TimeSpan.FromDays(365),
    };

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Exa";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokenAccessor.GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web };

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
    /// Initializes a new instance of the Exa search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Exa API key.</param>
    public ExaApiSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Exa search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Exa API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public ExaApiSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var maxResults = query.MaxResults > 0 ? Math.Min(query.MaxResults, 100) : 10;
            var payload = new Dictionary<string, object>
            {
                ["query"] = query.Query,
                ["type"] = "auto",
                ["numResults"] = maxResults,
                ["contents"] = new Dictionary<string, object>
                {
                    ["highlights"] = new Dictionary<string, object>
                    {
                        ["maxCharacters"] = 500,
                    },
                },
            };

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var age))
                payload["startPublishedDate"] = DateTime.UtcNow.Subtract(age).ToString("yyyy-MM-ddTHH:mm:ssZ");

            if (query.SafeSearch != SafeSearchLevel.None)
                payload["moderation"] = true;

            using var request = CreateJsonPostRequest(_endpoint, JsonSerializer.Serialize(payload));
            request.Headers.TryAddWithoutValidation("x-api-key", token);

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
            if (!doc.RootElement.TryGetProperty("results", out var items)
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

                var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;

                var highlights = new List<string>();
                if (item.TryGetProperty("highlights", out var highlightsEl) && highlightsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var highlight in highlightsEl.EnumerateArray())
                    {
                        var text = highlight.ValueKind == JsonValueKind.String ? highlight.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(text))
                            highlights.Add(text);
                    }
                }

                DateTime? publishedDate = null;
                var dateStr = item.TryGetProperty("publishedDate", out var dateEl) && dateEl.ValueKind == JsonValueKind.String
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
                    Title = string.IsNullOrEmpty(title) ? url : title,
                    Content = string.Join(" ", highlights),
                    Thumbnail = item.TryGetProperty("image", out var imageEl) ? imageEl.GetString() : null,
                    Author = item.TryGetProperty("author", out var authorEl) ? authorEl.GetString() : null,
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
