using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the CORE API v3 (https://core.ac.uk).
/// Requires an API key supplied through the token accessor.
/// </summary>
public class CoreSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://api.core.ac.uk/v3/search/works/";
    private const int _pageSize = 10;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "core";

    private readonly ITokenAccessor _tokenAccessor;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "CORE";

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
    /// Initializes a new instance of the CORE search engine.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the CORE API key.</param>
    public CoreSearchEngine(ITokenAccessor tokenAccessor) : base()
    {
        _tokenAccessor = tokenAccessor ?? throw new ArgumentNullException(nameof(tokenAccessor));
    }

    /// <summary>
    /// Initializes a new instance of the CORE search engine with a logger.
    /// </summary>
    /// <param name="tokenAccessor">The accessor providing the CORE API key.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public CoreSearchEngine(ITokenAccessor tokenAccessor, ILogger logger) : base(logger)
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
                ["q"] = query.Query,
                ["offset"] = ((query.Page - 1) * _pageSize).ToString(),
                ["limit"] = _pageSize.ToString(),
                ["sort"] = "relevance",
            };

            var url = _baseUrl + "?" + string.Join("&", args.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            using var request = CreateGetRequest(url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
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
            if (!doc.RootElement.TryGetProperty("results", out var items)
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

                var doi = item.TryGetProperty("doi", out var doiEl) ? doiEl.GetString() : null;
                var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;
                var downloadUrl = item.TryGetProperty("downloadUrl", out var downloadEl) ? downloadEl.GetString() : null;
                var fulltextUrls = item.TryGetProperty("sourceFulltextUrls", out var fulltextEl) ? fulltextEl.GetString() : null;

                string? url = null;
                if (!string.IsNullOrEmpty(doi))
                    url = "https://doi.org/" + doi;
                else if (id > 0)
                    url = "https://core.ac.uk/works/" + id;
                else if (!string.IsNullOrEmpty(downloadUrl))
                    url = downloadUrl;
                else if (!string.IsNullOrEmpty(fulltextUrls))
                    url = fulltextUrls;

                if (string.IsNullOrEmpty(url))
                    continue;

                DateTime? publishedDate = null;
                var dateStr = item.TryGetProperty("publishedDate", out var publishedEl) && publishedEl.ValueKind == JsonValueKind.String
                    ? publishedEl.GetString()
                    : null;
                if (string.IsNullOrEmpty(dateStr))
                    dateStr = item.TryGetProperty("depositedDate", out var depositedEl) && depositedEl.ValueKind == JsonValueKind.String
                        ? depositedEl.GetString()
                        : null;
                if (!string.IsNullOrEmpty(dateStr) &&
                    DateTime.TryParse(dateStr, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedDate))
                {
                    publishedDate = parsedDate;
                }

                var journals = new List<string>();
                if (item.TryGetProperty("journals", out var journalList) && journalList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var journal in journalList.EnumerateArray())
                    {
                        var journalTitle = journal.TryGetProperty("title", out var journalTitleEl) ? journalTitleEl.GetString() : null;
                        if (!string.IsNullOrEmpty(journalTitle))
                            journals.Add(journalTitle);
                    }
                }

                var authors = new List<string>();
                if (item.TryGetProperty("authors", out var authorList) && authorList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var author in authorList.EnumerateArray())
                    {
                        var authorName = author.TryGetProperty("name", out var authorNameEl) ? authorNameEl.GetString() : null;
                        if (!string.IsNullOrEmpty(authorName))
                            authors.Add(authorName);
                    }
                }

                var tags = new List<string>();
                var fieldOfStudy = item.TryGetProperty("fieldOfStudy", out var fieldEl) ? fieldEl.GetString() : null;
                if (!string.IsNullOrEmpty(fieldOfStudy))
                    tags.Add(fieldOfStudy);

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = title,
                    Content = item.TryGetProperty("fullText", out var fullTextEl) ? fullTextEl.GetString() ?? string.Empty : string.Empty,
                    PdfUrl = string.IsNullOrEmpty(downloadUrl) ? null : downloadUrl,
                    PublishedDate = publishedDate,
                    Authors = authors,
                    Tags = tags,
                    Journal = journals.Count > 0 ? string.Join(", ", journals) : null,
                    Doi = doi,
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
