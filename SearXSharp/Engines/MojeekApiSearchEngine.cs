using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Mojeek Search API (https://docs.mojeek.com/quickstart).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class MojeekApiSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://api.mojeek.com/search";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "mojeekapi";

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Mojeek API";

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
    public override double Timeout => 15.0;

    /// <summary>
    /// Initializes a new instance of the Mojeek API search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Mojeek API key.</param>
    public MojeekApiSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Mojeek API search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Mojeek API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public MojeekApiSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var pageSize = query.MaxResults > 0 ? Math.Clamp(query.MaxResults, 1, 40) : 10;
            var args = new Dictionary<string, string>
            {
                ["q"] = query.Query,
                ["api_key"] = token,
                // The API answers XML unless json is requested explicitly.
                ["fmt"] = "json",
                ["t"] = pageSize.ToString(),
                ["s"] = ((query.Page - 1) * pageSize + 1).ToString(),
                // The date field is only returned on request.
                ["date"] = "1",
            };

            if (query.TimeRange.HasValue)
            {
                args["since"] = query.TimeRange.Value switch
                {
                    TimeRange.Day => "day",
                    TimeRange.Week => DateTime.UtcNow.AddDays(-7).ToString("yyyyMMdd"),
                    TimeRange.Month => "month",
                    TimeRange.Year => "year",
                    _ => "day",
                };
            }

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
            if (!doc.RootElement.TryGetProperty("response", out var responseEl))
                return CreateResultList(results);

            // Errors are reported inside the response body, not through the HTTP status code.
            var status = responseEl.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Warning("{Engine}: API returned status: {Status}", Name, status);
                return CreateResultList(results);
            }

            if (!responseEl.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array)
                return CreateResultList(results);

            var position = 1;
            foreach (var item in items.EnumerateArray())
            {
                var url = item.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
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
                    Content = item.TryGetProperty("desc", out var descEl) ? descEl.GetString() ?? string.Empty : string.Empty,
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
