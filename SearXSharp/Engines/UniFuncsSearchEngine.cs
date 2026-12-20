using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the UniFuncs Web Search API (https://www.unifuncs.com).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class UniFuncsSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.unifuncs.com/api/web-search/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "unifuncs";

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "UniFuncs";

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
    /// Initializes a new instance of the UniFuncs search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the UniFuncs API key.</param>
    public UniFuncsSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the UniFuncs search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the UniFuncs API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public UniFuncsSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var maxResults = query.MaxResults > 0 ? Math.Clamp(query.MaxResults, 1, 50) : 10;
            var body = JsonSerializer.Serialize(new
            {
                query = query.Query,
                count = maxResults,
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
                || !data.TryGetProperty("webPages", out var items)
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

                var content = item.TryGetProperty("summary", out var summaryEl) && summaryEl.ValueKind == JsonValueKind.String
                    ? summaryEl.GetString()
                    : null;
                if (string.IsNullOrEmpty(content))
                    content = item.TryGetProperty("snippet", out var snippetEl) ? snippetEl.GetString() : null;

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty,
                    Content = content ?? string.Empty,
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
