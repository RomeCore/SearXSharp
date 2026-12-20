using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the LangSearch Web Search API (https://docs.langsearch.com/api/web-search-api).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class LangSearchSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.langsearch.com/v1/web-search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "langsearch";

    private static readonly Dictionary<TimeRange, string> _freshnessMap = new()
    {
        [TimeRange.Day] = "oneDay",
        [TimeRange.Week] = "oneWeek",
        [TimeRange.Month] = "oneMonth",
        [TimeRange.Year] = "oneYear",
    };

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "LangSearch";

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
    public override bool SupportsSafeSearch => false;

    /// <inheritdoc />
    public override int MaxPages => 1;

    /// <inheritdoc />
    public override double Timeout => 15.0;

    /// <summary>
    /// Initializes a new instance of the LangSearch search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the LangSearch API key.</param>
    public LangSearchSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the LangSearch search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the LangSearch API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public LangSearchSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
                ["count"] = query.MaxResults > 0 ? Math.Clamp(query.MaxResults, 1, 50) : 10,
                ["freshness"] = query.TimeRange.HasValue && _freshnessMap.TryGetValue(query.TimeRange.Value, out var freshness)
                    ? freshness
                    : "noLimit",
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
            var root = doc.RootElement;

            if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number && codeEl.GetInt32() != 200)
            {
                var message = root.TryGetProperty("msg", out var msgEl) ? msgEl.GetString() : null;
                _logger.Warning("{Engine}: API returned code {Code}: {Message}", Name, codeEl.GetInt32(), message);
                return CreateResultList(results);
            }

            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("webPages", out var webPages)
                || !webPages.TryGetProperty("value", out var items)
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
                var dateStr = item.TryGetProperty("datePublished", out var dateEl) && dateEl.ValueKind == JsonValueKind.String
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
                    Title = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty,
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
