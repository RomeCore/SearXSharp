using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the AnySearch API (https://anysearch.com/docs).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class AnySearchSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.anysearch.com/v1/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "anysearch";

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "AnySearch";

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
    public override double Timeout => 15.0;

    /// <summary>
    /// Initializes a new instance of the AnySearch search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the AnySearch API key.</param>
    public AnySearchSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the AnySearch search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the AnySearch API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public AnySearchSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var maxResults = query.MaxResults > 0 ? Math.Min(query.MaxResults, 50) : 10;
            var body = JsonSerializer.Serialize(new
            {
                query = query.Query,
                max_results = maxResults,
            });

            using var request = CreateJsonPostRequest(_endpoint, body);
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

            var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : -1;
            if (code != 0)
            {
                var message = root.TryGetProperty("message", out var messageEl) ? messageEl.GetString() : null;
                _logger.Warning("{Engine}: API returned code {Code}: {Message}", Name, code, message);
                return CreateResultList(results);
            }

            if (!root.TryGetProperty("data", out var data)
                || !data.TryGetProperty("results", out var items)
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
                var content = item.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
                    ? contentEl.GetString()
                    : null;
                if (string.IsNullOrEmpty(content))
                    content = item.TryGetProperty("description", out var descEl) ? descEl.GetString() : null;

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = title ?? string.Empty,
                    Content = content ?? string.Empty,
                    Source = "AnySearch",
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
