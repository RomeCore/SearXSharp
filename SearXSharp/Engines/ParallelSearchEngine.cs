using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Parallel Search API (https://docs.parallel.ai/api-reference/search/search).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class ParallelSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.parallel.ai/v1/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "parallel";

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Parallel";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokenAccessor.GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web };

    /// <inheritdoc />
    public override bool SupportsPaging => false;

    /// <inheritdoc />
    public override bool SupportsTimeRange => false;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => false;

    /// <inheritdoc />
    public override int MaxPages => 1;

    /// <inheritdoc />
    public override double Timeout => 20.0;

    /// <summary>
    /// Initializes a new instance of the Parallel search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Parallel API key.</param>
    public ParallelSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Parallel search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Parallel API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public ParallelSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            // The objective is deliberately omitted: the docs discourage passing the same text as objective and as the only search query.
            var payload = new Dictionary<string, object>
            {
                ["search_queries"] = new[] { query.Query },
            };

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

                var excerpts = new List<string>();
                if (item.TryGetProperty("excerpts", out var excerptsEl) && excerptsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var excerpt in excerptsEl.EnumerateArray())
                    {
                        var text = excerpt.ValueKind == JsonValueKind.String ? excerpt.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(text))
                            excerpts.Add(text);
                    }
                }

                DateTime? publishedDate = null;
                var dateStr = item.TryGetProperty("publish_date", out var dateEl) && dateEl.ValueKind == JsonValueKind.String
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
                    Content = string.Join(" ", excerpts),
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
