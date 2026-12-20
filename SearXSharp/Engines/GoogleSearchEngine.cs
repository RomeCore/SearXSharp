using AngleSharp;
using SearXSharp.Models;
using System.Collections.Specialized;
using System.Net;
using System.Web;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for Google (www.google.com).
/// Uses HTML scraping (non-API) to retrieve search results, similar to SearXNG's google.py.
/// Uses the adtest parameters to get direct links, and the Samsung user agent for image search.
/// </summary>
public class GoogleSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://www.google.com/search";
    private const string _samsungUserAgent = "SAMSUNG-GT-S5230";

    // Safe search filter mapping (SearXNG's filter_mapping)
    private static readonly Dictionary<SafeSearchLevel, string> _filterMapping = new()
    {
        [SafeSearchLevel.None] = "off",
        [SafeSearchLevel.Moderate] = "medium",
        [SafeSearchLevel.Strict] = "high",
    };

    // Google image search safe search mapping (SearXNG's google_images filter_mapping)
    private static readonly Dictionary<SafeSearchLevel, string> _imageFilterMapping = new()
    {
        [SafeSearchLevel.None] = "images",
        [SafeSearchLevel.Moderate] = "active",
        [SafeSearchLevel.Strict] = "active",
    };

    // Time range mapping (SearXNG-style -> Google tbs parameter)
    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "qdr:d",
        [TimeRange.Week] = "qdr:w",
        [TimeRange.Month] = "qdr:m",
        [TimeRange.Year] = "qdr:y",
    };

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "google";

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Google";

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web, SearchCategory.Images };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 50;

    /// <inheritdoc />
    public override double Timeout => 10.0;

    /// <summary>
    /// Initializes a new instance of the Google search engine.
    /// </summary>
    public GoogleSearchEngine() : base() { }

    /// <summary>
    /// Initializes a new instance with a logger.
    /// </summary>
    public GoogleSearchEngine(ILogger logger) : base(logger) { }

    /// <summary>
    /// Creates an HttpClient without auto-redirect so a 302 (sorry/captcha page) is visible,
    /// and without the Accept-Language header which SearXNG drops for Google.
    /// </summary>
    protected override HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip
                                     | DecompressionMethods.Deflate
                                     | DecompressionMethods.Brotli,
        };

        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("Accept", "*/*");
        client.DefaultRequestHeaders.Add("DNT", "1");
        client.DefaultRequestHeaders.Add("Connection", "keep-alive");
        client.Timeout = TimeSpan.FromSeconds(Timeout > 0 ? Timeout + 5 : 35);

        return client;
    }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
        {
            return CreateErrorResult(validationError);
        }

        try
        {
            if (query.Category == SearchCategory.Images)
            {
                return await SearchImagesAsync(query, ct);
            }
            return await SearchWebAsync(query, ct);
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("captcha") || ex.Message.Contains("sorry"))
        {
            return CreateErrorResult("captcha", suspended: true);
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
    /// Performs a general web search on Google.
    /// Based on SearXNG's <c>google_request()</c>: the adtest parameters make Google return direct links.
    /// </summary>
    private async Task<SearchResultList> SearchWebAsync(SearchQuery query, CancellationToken ct)
    {
        var args = BuildCommonArgs(query);
        var page = query.Page - 1;
        if (page > 0)
        {
            args["start"] = (page * 10).ToString();
        }
        if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var tbs))
        {
            args["tbs"] = tbs;
        }
        if (query.SafeSearch != SafeSearchLevel.None && _filterMapping.TryGetValue(query.SafeSearch, out var safe))
        {
            args["safe"] = safe;
        }

        var queryArgs = args.ToList();
        queryArgs.Add(new("adtest", "on"));
        queryArgs.Add(new("adtest-useragent", _samsungUserAgent));
        queryArgs.Add(new("adtest", "preview"));

        var url = _baseUrl + "?" + Encode(queryArgs);

        using var request = CreateGetRequest(url);
        request.Headers.TryAddWithoutValidation("Cookie", "CONSENT=YES+");

        using var response = await SendRequestAsync(request, ct);
        var html = await response.Content.ReadAsStringAsync(ct);
        EnsureNotSorry(response, html);
        response.EnsureSuccessStatusCode();

        var (results, suggestions) = ParseWebResults(html);

        _logger.Debug("{Engine}: Parsed {Count} web results, {Suggestions} suggestions", Name, results.Count, suggestions.Count);
        return new SearchResultList
        {
            Results = results,
            Suggestions = suggestions,
        };
    }

    /// <summary>
    /// Performs an image search on Google.
    /// Based on SearXNG's <c>google_images.py</c>: the same search page with <c>tbm=isch</c>,
    /// requested with the Samsung user agent.
    /// </summary>
    private async Task<SearchResultList> SearchImagesAsync(SearchQuery query, CancellationToken ct)
    {
        var args = BuildCommonArgs(query);
        args["tbm"] = "isch";

        var page = query.Page - 1;
        if (page > 0)
        {
            args["ijn"] = page.ToString();
        }
        if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var tbs))
        {
            args["tbs"] = tbs;
        }
        if (query.SafeSearch != SafeSearchLevel.None && _imageFilterMapping.TryGetValue(query.SafeSearch, out var safe))
        {
            args["safe"] = safe;
        }

        var url = _baseUrl + "?" + Encode(args.ToList());

        using var request = CreateGetRequest(url, useGsaAgent: true);
        // The adtest parameters block the image endpoint, so Google Images uses the Samsung user agent.
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.TryParseAdd(_samsungUserAgent);
        request.Headers.TryAddWithoutValidation("Cookie", "CONSENT=YES+");

        using var response = await SendRequestAsync(request, ct);
        var html = await response.Content.ReadAsStringAsync(ct);
        EnsureNotSorry(response, html);
        response.EnsureSuccessStatusCode();

        var results = ParseImageResults(html);
        _logger.Debug("{Engine}: Parsed {Count} image results", Name, results.Count);
        return CreateResultList(results);
    }

    /// <summary>
    /// Builds the request arguments shared by the web and image search (SearXNG's <c>get_google_info()</c>).
    /// </summary>
    private static Dictionary<string, string> BuildCommonArgs(SearchQuery query)
    {
        var hasLanguage = !string.IsNullOrEmpty(query.Language) && query.Language != "auto";
        var language = hasLanguage ? query.Language! : "en";
        var parts = language.Split('-');

        var args = new Dictionary<string, string>
        {
            ["q"] = query.Query,
            ["sca_esv"] = "1",
            ["hl"] = language,
            ["lr"] = hasLanguage ? $"lang_{language}" : "",
            ["ie"] = "utf8",
            ["oe"] = "utf8",
        };

        if (parts.Length > 1)
        {
            args["cr"] = "country" + parts[1].ToUpperInvariant();
        }

        return args;
    }

    /// <summary>
    /// Checks whether the response is Google's CAPTCHA/sorry page.
    /// Based on SearXNG's <c>detect_google_sorry()</c>: a sorry host/path, a 302 status
    /// or a short body containing the sorry path.
    /// </summary>
    private void EnsureNotSorry(HttpResponseMessage response, string html)
    {
        var location = response.Headers.Location?.ToString() ?? "";
        var isSorry = response.StatusCode == HttpStatusCode.Found
            || location.Contains("sorry.google.com", StringComparison.OrdinalIgnoreCase)
            || location.Contains("/sorry", StringComparison.OrdinalIgnoreCase)
            || (html.Length < 2000 && html.Contains("/sorry/", StringComparison.OrdinalIgnoreCase));

        if (isSorry)
        {
            _logger.Warning("{Engine}: CAPTCHA/sorry page detected: {Location}", Name, location);
            throw new HttpRequestException("captcha");
        }
    }

    /// <summary>
    /// Parses Google web search results from HTML.
    /// Based on SearXNG's <c>google.py response()</c> with XPath converted to CSS selectors.
    /// </summary>
    private (List<SearchResult> Results, List<string> Suggestions) ParseWebResults(string html)
    {
        var results = new List<SearchResult>();
        var suggestions = new List<string>();

        try
        {
            var document = BrowsingContext.New(Configuration.Default)
                .OpenAsync(req => req.Content(html)).GetAwaiter().GetResult();

            foreach (var card in document.QuerySelectorAll("div[class*='zMzFAb']"))
            {
                try
                {
                    var link = card.QuerySelector("a[class*='fuLhoc']");
                    if (link == null) continue;

                    var url = UnwrapGoogleUrl(link.GetAttribute("href") ?? "");
                    var title = card.QuerySelector("span[class*='CVA68e']")?.TextContent.Trim() ?? "";
                    if (string.IsNullOrEmpty(title)) continue;

                    var contentElement = card.QuerySelector(
                        "span[class*='FrIlee'] span[class*='fYyStc']:not([class*='YVIcad'])");
                    var content = contentElement?.TextContent.Trim() ?? "";

                    results.Add(new SearchResult
                    {
                        Url = url,
                        Title = title,
                        Content = content,
                        Engine = Name,
                        Type = SearchResultType.Default,
                        Category = SearchCategory.Web,
                        Position = results.Count + 1,
                    });
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "{Engine}: Failed to parse a result item", Name);
                }
            }

            foreach (var suggestion in document.QuerySelectorAll("table[class*='HExoMb'] a[class*='ZWRArf']"))
            {
                var text = suggestion.TextContent.Trim();
                if (!string.IsNullOrEmpty(text)) suggestions.Add(text);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse web results HTML", Name);
        }

        return (results, suggestions);
    }

    /// <summary>
    /// Parses Google image search results from the HTML page.
    /// Based on SearXNG's <c>google_images.py response()</c>: links to <c>/imgres?</c> carry
    /// the image URL, the page URL and the resolution.
    /// </summary>
    private List<SearchResult> ParseImageResults(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            var document = BrowsingContext.New(Configuration.Default)
                .OpenAsync(req => req.Content(html)).GetAwaiter().GetResult();

            foreach (var link in document.QuerySelectorAll("a[href*='/imgres?']"))
            {
                try
                {
                    var href = link.GetAttribute("href") ?? "";
                    var query = ParseRelativeQuery(href);
                    var pageUrl = query["imgrefurl"];
                    var imageUrl = query["imgurl"];
                    if (string.IsNullOrEmpty(pageUrl) || string.IsNullOrEmpty(imageUrl)) continue;

                    var image = link.QuerySelector("img");
                    if (image == null) continue;

                    var host = Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri) ? pageUri.Host : "";
                    var title = image.GetAttribute("alt")?.Trim();
                    if (string.IsNullOrEmpty(title))
                    {
                        title = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
                    }

                    string? resolution = null;
                    var width = query["w"];
                    var height = query["h"];
                    if (!string.IsNullOrEmpty(width) && !string.IsNullOrEmpty(height))
                    {
                        resolution = $"{width} x {height}";
                    }

                    results.Add(new SearchResult
                    {
                        Url = pageUrl,
                        Title = title,
                        Content = string.Empty,
                        Engine = Name,
                        Type = SearchResultType.Image,
                        Category = SearchCategory.Images,
                        ImgSrc = imageUrl,
                        Thumbnail = image.GetAttribute("src"),
                        Resolution = resolution,
                        Position = results.Count + 1,
                    });
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "{Engine}: Failed to parse an image result", Name);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse image results HTML", Name);
        }

        return results;
    }

    /// <summary>
    /// Unwraps Google's redirect URL and returns the target when it is an absolute link.
    /// Based on SearXNG's <c>unwrap_google_url()</c>.
    /// </summary>
    private static string UnwrapGoogleUrl(string rawUrl)
    {
        var query = ParseRelativeQuery(rawUrl);
        var target = query["q"];
        return !string.IsNullOrEmpty(target) && target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? target
            : rawUrl;
    }

    /// <summary>
    /// Parses the query string of an absolute or relative URL without validating the URL itself.
    /// </summary>
    private static NameValueCollection ParseRelativeQuery(string url)
    {
        var questionMark = url.IndexOf('?');
        return questionMark < 0
            ? new NameValueCollection()
            : HttpUtility.ParseQueryString(url[(questionMark + 1)..]);
    }

    /// <summary>
    /// Encodes the query arguments, keeping the order and duplicate keys.
    /// </summary>
    private static string Encode(List<KeyValuePair<string, string>> args)
    {
        return string.Join("&", args.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
    }
}
