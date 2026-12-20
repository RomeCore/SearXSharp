using AngleSharp;
using SearXSharp.Models;
using System.Collections.Concurrent;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for DuckDuckGo (html.duckduckgo.com).
/// Uses the no-JS HTML endpoint with POST form data and vqd token handling.
/// Based on SearXNG's <c>duckduckgo.py</c> with its bot-detection workarounds.
/// </summary>
public class DuckDuckGoSearchEngine : SearchEngineBase
{
    private const string _ddgUrl = "https://html.duckduckgo.com/html/";

    // Static user-agent (vqd token is tied to the UA, so it must be stable per session)
    private static readonly string _httpUserAgent = _userAgents[new Random().Next(_userAgents.Length)];

    // Thread-safe cache for vqd tokens (key: query + user-agent)
    private static readonly ConcurrentDictionary<string, VqdEntry> _vqdCache = new();

    // Time range mapping (SearXNG style -> DDG style)
    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "d",
        [TimeRange.Week] = "w",
        [TimeRange.Month] = "m",
        [TimeRange.Year] = "y",
    };

    // Language-only locales mapped to DDG's <region>-<language> codes
    private static readonly Dictionary<string, string> _languageRegionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ru"] = "ru-ru",
        ["de"] = "de-de",
        ["fr"] = "fr-fr",
        ["es"] = "es-es",
        ["it"] = "it-it",
        ["nl"] = "nl-nl",
        ["pl"] = "pl-pl",
        ["pt"] = "pt-pt",
        ["uk"] = "uk-uk",
        ["tr"] = "tr-tr",
    };

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "duckduckgo";

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "DuckDuckGo";

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 10;

    /// <inheritdoc />
    public override double Timeout => 10.0;

    /// <summary>
    /// Initializes a new instance of the DuckDuckGo search engine.
    /// </summary>
    public DuckDuckGoSearchEngine() : base() { }

    /// <summary>
    /// Initializes a new instance with a logger.
    /// </summary>
    public DuckDuckGoSearchEngine(ILogger logger) : base(logger) { }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        try
        {
            if (query.Query.Length >= 500)
            {
                _logger.Warning("{Engine}: Query too long (>500 chars)", Name);
                return new SearchResultList { Results = Array.Empty<SearchResult>() };
            }

            return await SearchHtmlAsync(query, ct);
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

    /// <summary>
    /// Performs the search via DDG's no-JS HTML endpoint.
    /// Uses POST form data with the vqd token for pagination.
    /// Based on SearXNG's <c>duckduckgo.py request()</c>.
    /// </summary>
    private async Task<SearchResultList> SearchHtmlAsync(SearchQuery query, CancellationToken ct)
    {
        var formData = new Dictionary<string, string>
        {
            ["q"] = query.Query,
        };

        var kl = GetKl(query.Language);
        formData["kl"] = kl;

        string? df = null;
        if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var mappedDf))
        {
            df = mappedDf;
            formData["df"] = df;
        }

        if (query.Page == 1)
        {
            formData["b"] = "";
        }
        else
        {
            // vqd is required to request other pages after the first one;
            // calling follow-up pages without it is treated as a bot request.
            var vqd = GetVqd(query.Query);
            if (string.IsNullOrEmpty(vqd))
            {
                _logger.Warning("{Engine}: No vqd token available for pagination on query: {Query}", Name, query.Query);
                return CreateErrorResult("vqd_missing");
            }

            // Page 2 = 10, page 2+n = 10 + n * 15
            var offset = 10 + (query.Page - 2) * 15;
            formData["vqd"] = vqd;
            formData["nextParams"] = "";
            formData["api"] = "d.js";
            formData["o"] = "json";
            formData["v"] = "l";
            formData["dc"] = (offset + 1).ToString();
            formData["s"] = offset.ToString();
        }

        using var request = CreatePostRequest(_ddgUrl, formData);
        // Override UA with the stable one (vqd is tied to UA)
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.TryParseAdd(_httpUserAgent);

        // DDG expects the headers of a real navigation request (see SearXNG's duckduckgo.py)
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
        request.Headers.TryAddWithoutValidation("Referer", "https://html.duckduckgo.com/");
        request.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded");

        var cookieParts = new List<string>();
        if (kl != "wt-wt")
            cookieParts.Add($"kl={kl}");
        if (df != null)
            cookieParts.Add($"df={df}");
        if (cookieParts.Count > 0)
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookieParts));

        var response = await SendRequestAsync(request, ct);
        if ((int)response.StatusCode == 303)
        {
            return CreateResultList(new List<SearchResult>());
        }
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync(ct);
        return ParseHtml(query, html);
    }

    /// <summary>
    /// Parses DDG HTML search results, detects the CAPTCHA dialog and caches the vqd token.
    /// Based on SearXNG's <c>duckduckgo.py response()</c>.
    /// </summary>
    private SearchResultList ParseHtml(SearchQuery query, string html)
    {
        var results = new List<SearchResult>();
        var answers = new List<SearchAnswer>();
        if (string.IsNullOrEmpty(html)) return CreateResultList(results);

        try
        {
            var document = BrowsingContext.New(Configuration.Default)
                .OpenAsync(req => req.Content(html)).GetAwaiter().GetResult();

            // DDG answers its own CAPTCHA dialog instead of a redirect; no suspension - DDG does not block the IP.
            if (document.QuerySelector("form#challenge-form") != null)
            {
                _logger.Warning("{Engine}: CAPTCHA detected", Name);
                return CreateErrorResult("captcha");
            }

            var vqdInput = document.QuerySelector("input[name='vqd']");
            if (vqdInput != null)
            {
                var vqd = vqdInput.GetAttribute("value");
                if (!string.IsNullOrEmpty(vqd))
                    CacheVqd(query.Query, vqd);
            }

            // Only "web-result" divs; ads (result--ad) are ignored
            var items = document.QuerySelectorAll("div#links div.web-result");
            var position = (query.Page - 1) * 10 + 1;

            foreach (var item in items)
            {
                try
                {
                    var link = item.QuerySelector("h2 a");
                    if (link == null) continue;

                    var url = link.GetAttribute("href");
                    var title = link.TextContent.Trim();
                    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title)) continue;

                    var snippet = item.QuerySelector("a.result__snippet");
                    var content = snippet?.TextContent.Trim() ?? string.Empty;

                    results.Add(new SearchResult
                    {
                        Url = url,
                        Title = title,
                        Content = content,
                        Engine = Name,
                        Type = SearchResultType.Default,
                        Category = SearchCategory.Web,
                        Position = position++,
                    });
                }
                catch { /* skip */ }
            }

            var zeroClick = document.QuerySelector("div#zero_click_abstract");
            if (zeroClick != null)
            {
                var text = zeroClick.TextContent.Trim();
                if (!string.IsNullOrEmpty(text)
                    && !text.Contains("Your IP address is")
                    && !text.Contains("Your user agent:")
                    && !text.Contains("URL Decoded:"))
                {
                    answers.Add(new SearchAnswer
                    {
                        Answer = text,
                        Url = zeroClick.QuerySelector("a")?.GetAttribute("href"),
                        Engine = Name,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse HTML results", Name);
        }

        _logger.Debug("{Engine}: Parsed {Count} results for page {Page}", Name, results.Count, query.Page);
        return new SearchResultList
        {
            Results = results,
            Answers = answers,
        };
    }

    /// <summary>
    /// Maps a locale to DuckDuckGo's region code (<c>kl</c>), defaulting to "wt-wt" (all regions).
    /// </summary>
    private static string GetKl(string? language)
    {
        if (string.IsNullOrEmpty(language) || language == "auto")
            return "wt-wt";

        var parts = language.Split('-');
        var lang = parts[0].ToLowerInvariant();
        if (parts.Length == 2)
        {
            var region = parts[1].ToLowerInvariant();
            if (region == "gb")
                region = "uk";
            return $"{region}-{lang}";
        }

        return _languageRegionMap.GetValueOrDefault(lang, "wt-wt");
    }

    /// <summary>
    /// Retrieves the cached vqd token for a query.
    /// Based on SearXNG's <c>duckduckgo.py get_vqd()</c>.
    /// </summary>
    private static string? GetVqd(string query)
    {
        var key = GetVqdCacheKey(query);
        if (_vqdCache.TryGetValue(key, out var entry))
        {
            if (DateTime.UtcNow < entry.Expiry)
                return entry.Token;
            _vqdCache.TryRemove(key, out _);
        }
        return null;
    }

    /// <summary>
    /// Caches a vqd token for a query with 1-hour expiry.
    /// Based on SearXNG's <c>duckduckgo.py set_vqd()</c>.
    /// </summary>
    private static void CacheVqd(string query, string vqd)
    {
        var key = GetVqdCacheKey(query);
        _vqdCache[key] = new VqdEntry(vqd, DateTime.UtcNow.AddHours(1));
    }

    /// <summary>
    /// Generates a cache key for the vqd token (query + user-agent).
    /// </summary>
    private static string GetVqdCacheKey(string query)
    {
        // vqd is tied to both the query and the user-agent
        return $"{query}//{_httpUserAgent}";
    }

    /// <summary>
    /// Vqd cache entry with expiry.
    /// </summary>
    private readonly record struct VqdEntry(string Token, DateTime Expiry);
}
