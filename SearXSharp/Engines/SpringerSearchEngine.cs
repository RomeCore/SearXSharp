using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Springer Nature Meta API (https://dev.springernature.com).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class SpringerSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://api.springernature.com/meta/v2/json";
    private const int _pageSize = 10;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "springer";

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Springer Nature";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokenAccessor.GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Science };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => false;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => false;

    /// <inheritdoc />
    public override int MaxPages => 10;

    /// <inheritdoc />
    public override double Timeout => 15.0;

    /// <summary>
    /// Initializes a new instance of the Springer Nature search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Springer Nature API key.</param>
    public SpringerSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the Springer Nature search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the Springer Nature API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public SpringerSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
            var args = new Dictionary<string, string>
            {
                ["api_key"] = token,
                ["q"] = query.Query,
                ["s"] = ((query.Page - 1) * _pageSize).ToString(),
                ["p"] = _pageSize.ToString(),
            };

            var url = _baseUrl + "?" + string.Join("&", args.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            using var request = CreateGetRequest(url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            var response = await SendRequestAsync(request, ct);

            // A premium-only query answers 403 with a JSON body; that is an empty result, not a failure.
            var json = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                if (json.Contains("premium feature", StringComparison.OrdinalIgnoreCase))
                    return CreateResultList([]);
                response.EnsureSuccessStatusCode();
            }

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
            if (!doc.RootElement.TryGetProperty("records", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return CreateResultList(results);
            }

            var position = 1;
            foreach (var item in items.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
                if (string.IsNullOrEmpty(title))
                    continue;

                var htmlUrl = string.Empty;
                var pdfUrl = string.Empty;
                if (item.TryGetProperty("url", out var urlList) && urlList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in urlList.EnumerateArray())
                    {
                        var platform = entry.TryGetProperty("platform", out var platformEl) ? platformEl.GetString() : null;
                        if (!string.Equals(platform, "web", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var value = entry.TryGetProperty("value", out var valueEl) ? valueEl.GetString() : null;
                        if (string.IsNullOrEmpty(value))
                            continue;
                        value = value.Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);
                        var format = entry.TryGetProperty("format", out var formatEl) ? formatEl.GetString() : null;
                        if (string.Equals(format, "html", StringComparison.OrdinalIgnoreCase))
                            htmlUrl = value;
                        else if (string.Equals(format, "pdf", StringComparison.OrdinalIgnoreCase))
                            pdfUrl = value;
                    }
                }

                if (string.IsNullOrEmpty(htmlUrl) && string.IsNullOrEmpty(pdfUrl))
                    continue;

                DateTime? publishedDate = null;
                var dateStr = item.TryGetProperty("publicationDate", out var dateEl) ? dateEl.GetString() : null;
                if (!string.IsNullOrEmpty(dateStr) &&
                    DateTime.TryParse(dateStr, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedDate))
                {
                    publishedDate = parsedDate;
                }

                var authors = new List<string>();
                if (item.TryGetProperty("creators", out var creators) && creators.ValueKind == JsonValueKind.Array)
                {
                    foreach (var creator in creators.EnumerateArray())
                    {
                        var name = creator.TryGetProperty("creator", out var nameEl) ? nameEl.GetString() : null;
                        if (!string.IsNullOrEmpty(name))
                            authors.Add(name);
                    }
                }

                var tags = new List<string>();
                if (item.TryGetProperty("keyword", out var keywords) && keywords.ValueKind == JsonValueKind.Array)
                {
                    foreach (var keyword in keywords.EnumerateArray())
                    {
                        var tag = keyword.GetString();
                        if (!string.IsNullOrEmpty(tag))
                            tags.Add(tag);
                    }
                }

                results.Add(new SearchResult
                {
                    Url = string.IsNullOrEmpty(htmlUrl) ? pdfUrl : htmlUrl,
                    PdfUrl = string.IsNullOrEmpty(pdfUrl) ? null : pdfUrl,
                    Title = title,
                    Content = item.TryGetProperty("abstract", out var abstractEl) ? abstractEl.GetString() ?? string.Empty : string.Empty,
                    Authors = authors,
                    Tags = tags,
                    PublishedDate = publishedDate,
                    Journal = item.TryGetProperty("publicationName", out var journalEl) ? journalEl.GetString() : null,
                    Doi = item.TryGetProperty("doi", out var doiEl) ? doiEl.GetString() : null,
                    Volume = item.TryGetProperty("volume", out var volumeEl) ? volumeEl.GetString() : null,
                    Number = item.TryGetProperty("number", out var numberEl) ? numberEl.GetString() : null,
                    Engine = Name,
                    Type = SearchResultType.Paper,
                    Category = SearchCategory.Science,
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
