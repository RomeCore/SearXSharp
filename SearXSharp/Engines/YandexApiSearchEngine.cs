using SearXSharp.Models;
using System.Text.Json;
using System.Xml.Linq;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the Yandex Search API v2 (https://aistudio.yandex.ru/docs/search-api).
/// Requires an API key and a Yandex Cloud folder id, resolved through the token registry.
/// </summary>
public class YandexApiSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://searchapi.api.cloud.yandex.net/v2/web/search";
    private const int _pageSize = 10;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "yandex_api";

    /// <summary>
    /// The registry key of the Yandex Cloud folder id.
    /// </summary>
    public const string FolderIdKey = EngineName + ".folderId";

    private static readonly Dictionary<string, (string SearchType, string Localization)> _languageMap = new()
    {
        ["ru"] = ("SEARCH_TYPE_RU", "LOCALIZATION_RU"),
        ["be"] = ("SEARCH_TYPE_BE", "LOCALIZATION_BE"),
        ["kk"] = ("SEARCH_TYPE_KK", "LOCALIZATION_KK"),
        ["uk"] = ("SEARCH_TYPE_RU", "LOCALIZATION_UK"),
        ["tr"] = ("SEARCH_TYPE_TR", "LOCALIZATION_TR"),
        ["en"] = ("SEARCH_TYPE_COM", "LOCALIZATION_EN"),
    };

    private static readonly Dictionary<SafeSearchLevel, string> _familyModeMap = new()
    {
        [SafeSearchLevel.None] = "FAMILY_MODE_NONE",
        [SafeSearchLevel.Moderate] = "FAMILY_MODE_MODERATE",
        [SafeSearchLevel.Strict] = "FAMILY_MODE_STRICT",
    };

    private readonly ITokenRegistry _tokens;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Yandex Search API";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokens.GetAccessorFor(EngineName).GetToken())
        && !string.IsNullOrWhiteSpace(_tokens.GetAccessorFor(FolderIdKey).GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => false;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 25;

    /// <inheritdoc />
    public override double Timeout => 15.0;

    /// <summary>
    /// Initializes a new instance of the Yandex Search API engine.
    /// </summary>
    /// <param name="tokens">The token registry providing the API key and the folder id.</param>
    public YandexApiSearchEngine(ITokenRegistry tokens) : base()
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <summary>
    /// Initializes a new instance of the Yandex Search API engine with a logger.
    /// </summary>
    /// <param name="tokens">The token registry providing the API key and the folder id.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public YandexApiSearchEngine(ITokenRegistry tokens, ILogger logger) : base(logger)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        var apiKey = _tokens.GetAccessorFor(EngineName).GetToken();
        var folderId = _tokens.GetAccessorFor(FolderIdKey).GetToken();
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(folderId))
            return CreateErrorResult("missing api key");

        // The API rejects a queryText longer than 400 characters.
        if (query.Query.Length > 400)
            return CreateResultList([]);

        try
        {
            var language = query.Language?.Split('-')[0].ToLowerInvariant() ?? string.Empty;
            var (searchType, localization) = _languageMap.TryGetValue(language, out var mapped)
                ? mapped
                : _languageMap["en"];

            var payload = new Dictionary<string, object>
            {
                ["query"] = new Dictionary<string, object>
                {
                    ["searchType"] = searchType,
                    ["queryText"] = query.Query,
                    ["familyMode"] = _familyModeMap[query.SafeSearch],
                    // The API uses a 0-based page index.
                    ["page"] = (query.Page - 1).ToString(),
                },
                ["groupSpec"] = new Dictionary<string, object>
                {
                    ["groupMode"] = "GROUP_MODE_FLAT",
                    ["groupsOnPage"] = _pageSize.ToString(),
                    ["docsInGroup"] = "1",
                },
                ["l10n"] = localization,
                ["folderId"] = folderId,
                ["responseFormat"] = "FORMAT_XML",
            };

            using var request = CreateJsonPostRequest(_endpoint, JsonSerializer.Serialize(payload));
            request.Headers.TryAddWithoutValidation("Authorization", $"Api-Key {apiKey}");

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
            using var envelope = JsonDocument.Parse(json);
            if (!envelope.RootElement.TryGetProperty("rawData", out var rawDataEl)
                || rawDataEl.ValueKind != JsonValueKind.String)
            {
                _logger.Warning("{Engine}: Response has no rawData", Name);
                return CreateResultList(results);
            }

            var xmlBytes = Convert.FromBase64String(rawDataEl.GetString() ?? string.Empty);
            var dom = XDocument.Parse(System.Text.Encoding.UTF8.GetString(xmlBytes));

            // An <error> inside <response> signals an application error; code 15 simply means nothing was found.
            var error = dom.Descendants("error").FirstOrDefault();
            if (error != null)
            {
                var code = error.Attribute("code")?.Value;
                if (code == "15")
                    return CreateResultList(results);
                _logger.Warning("{Engine}: API error {Code}: {Message}", Name, code, error.Value);
                return CreateResultList(results);
            }

            var position = 1;
            foreach (var doc in dom.Descendants("doc"))
            {
                var url = doc.Element("url")?.Value?.Trim();
                var title = doc.Element("title")?.Value?.Trim();
                if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(title))
                    continue;

                var content = doc.Element("headline")?.Value?.Trim();
                if (string.IsNullOrEmpty(content))
                {
                    var passages = doc.Element("passages");
                    if (passages != null)
                    {
                        content = string.Join(" ", passages.Elements("passage")
                            .Select(passage => passage.Value?.Trim())
                            .Where(text => !string.IsNullOrEmpty(text)));
                    }
                }

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = title,
                    Content = content ?? string.Empty,
                    Engine = Name,
                    Category = SearchCategory.Web,
                    Position = position++,
                });
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or System.Xml.XmlException)
        {
            _logger.Error(ex, "{Engine}: Failed to parse response", Name);
        }

        return CreateResultList(results);
    }
}
