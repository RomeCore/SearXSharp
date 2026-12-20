using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Serper.dev Google Search API (https://serper.dev).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class SerperSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://google.serper.dev/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "serper";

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
    public override string DisplayName => "Serper";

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
    public override bool SupportsSafeSearch => false;

    /// <inheritdoc />
    public override int MaxPages => 10;

    /// <inheritdoc />
    public override double Timeout => 10.0;

    /// <summary>
    /// Initializes a new instance of the Serper search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Serper API key.</param>
    public SerperSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Serper search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Serper API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public SerperSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
                ["q"] = query.Query,
                ["num"] = query.MaxResults > 0 ? Math.Min(query.MaxResults, 100) : 10,
                ["page"] = query.Page,
            };
            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var tbs))
                payload["tbs"] = tbs;

            using var request = CreateJsonPostRequest(_endpoint, JsonSerializer.Serialize(payload));
            request.Headers.TryAddWithoutValidation("X-API-KEY", token);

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
            if (!doc.RootElement.TryGetProperty("organic", out var items)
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
