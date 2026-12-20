using SearXSharp.Models;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for Startpage (www.startpage.com).
/// Privacy-focused search engine that proxies Google results.
/// Uses POST requests with sc-code tokens and cookie-based preferences.
/// Based on SearXNG's startpage.py.
/// </summary>
public partial class StartpageSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://www.startpage.com";
    private const string _searchUrl = "https://www.startpage.com/sp/search";

    private static string? _scCode;
    private static DateTime _scCodeFetched = DateTime.MinValue;
    private static readonly SemaphoreSlim _scCodeLock = new(1, 1);
    private static readonly TimeSpan _scCodeCacheDuration = TimeSpan.FromHours(1);

    [GeneratedRegex(@"React\.createElement\(UIStartpage\.AppSerp(\w+),\s*\{", RegexOptions.Compiled)]
    private static partial Regex AppSerpRegex();

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "startpage";

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Startpage";

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web, SearchCategory.News, SearchCategory.Images };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => true;

    /// <inheritdoc />
    public override int MaxPages => 18;

    /// <inheritdoc />
    public override double Timeout => 15.0;

    /// <summary>
    /// Startpage category: "web", "news" or "images".
    /// </summary>
    public string StartpageCategory { get; set; } = "web";

    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "d",
        [TimeRange.Week] = "w",
        [TimeRange.Month] = "m",
        [TimeRange.Year] = "y",
    };

    // Maps SearXNG SafeSearchLevel -> Startpage's safesearch value (qadf form field and filter cookie).
    // Based on SearXNG's safesearch_dict = {0: "none", 1: "moderate", 2: "heavy"}.
    private static readonly Dictionary<SafeSearchLevel, string> _safeSearchMap = new()
    {
        [SafeSearchLevel.None] = "none",
        [SafeSearchLevel.Moderate] = "moderate",
        [SafeSearchLevel.Strict] = "heavy",
    };

    private static string? _spchalAuth;
    private static DateTime _spchalAuthFetched = DateTime.MinValue;
    private static readonly TimeSpan _spchalAuthCacheDuration = TimeSpan.FromMinutes(4);

    public StartpageSearchEngine() : base() { }
    public StartpageSearchEngine(ILogger logger) : base(logger) { }

    /// <summary>
    /// Creates an HttpClient without auto-redirect so we can detect CAPTCHA redirects.
    /// Based on SearXNG's CAPTCHA detection via redirect to /sp/captcha.
    /// </summary>
    protected override HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
                                     | System.Net.DecompressionMethods.Deflate
                                     | System.Net.DecompressionMethods.Brotli,
        };

        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "en,en-US;q=0.7,en;q=0.3");
        client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip, deflate, br");
        client.DefaultRequestHeaders.Add("Cache-Control", "no-cache");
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
            return CreateErrorResult(validationError);

        try
        {
            // Get or refresh sc-code
            var scCode = await GetScCodeAsync(ct);
            if (string.IsNullOrEmpty(scCode))
            {
                _logger.Warning("{Engine}: No sc-code available, CAPTCHA likely", Name);
                return CreateErrorResult("captcha_required");
            }

            // Use language from query or fallback to English
            var lang = string.IsNullOrEmpty(query.Language) || query.Language == "auto"
                ? "en"
                : query.Language;
            var region = GetRegion(query.Language);
            var safeSearch = _safeSearchMap.GetValueOrDefault(query.SafeSearch, "none");

            // Build form data (SearXNG's startpage.py request())
            var formData = new Dictionary<string, string>
            {
                ["query"] = query.Query,
                ["cat"] = StartpageCategory,
                ["t"] = "device",
                ["sc"] = scCode,
                ["abd"] = "1",
                ["abe"] = "1",
                ["qsr"] = "all",
                ["qadf"] = safeSearch,
                ["language"] = lang,
                ["lui"] = lang,
                ["segment"] = "startpage.udog",
            };

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var tr))
                formData["with_date"] = tr;

            if (query.Page > 1)
                formData["page"] = query.Page.ToString();

            // Build cookie with language/region support
            var cookieParts = new List<string>
            {
                "date_timeEEEworld",
                $"disable_family_filterEEE{safeSearch}",
                "disable_open_in_new_windowEEE0",
                "enable_post_methodEEE1",
                "enable_proxy_safety_suggestEEE1",
                "enable_stay_controlEEE1",
                "instant_answersEEE1",
                $"lang_homepageEEEs/device/{lang}/",
                "num_of_resultsEEE10",
                "suggestionsEEE1",
                "wt_unitEEEcelsius",
                $"languageEEE{lang}",
                $"language_uiEEE{lang}",
                $"search_results_regionEEE{region}",
            };
            var cookieValue = "N1N" + string.Join("N1N", cookieParts);

            using var request = CreatePostRequest(_searchUrl, formData);
            request.Headers.TryAddWithoutValidation("Origin", _baseUrl);
            request.Headers.TryAddWithoutValidation("Referer", _baseUrl + "/");
            request.Headers.TryAddWithoutValidation("Cookie", BuildCookieHeader(cookieValue));

            var response = await SendRequestAsync(request, ct);

            // Check for CAPTCHA redirect (SearXNG checks Location header for /sp/captcha)
            if (response.StatusCode == HttpStatusCode.Found
                || response.StatusCode == HttpStatusCode.Redirect
                || response.StatusCode == HttpStatusCode.RedirectMethod)
            {
                var location = response.Headers.Location?.ToString() ?? "";
                if (location.StartsWith("https://www.startpage.com/sp/captcha", StringComparison.OrdinalIgnoreCase)
                    || location.Contains("captcha", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Warning("{Engine}: CAPTCHA redirect detected: {Location}", Name, location);
                    return CreateErrorResult("captcha_required", suspended: true);
                }

                _logger.Debug("{Engine}: redirect to {Location}", Name, location);

                // Follow redirect manually for non-captcha redirects
                using var followRequest = CreateGetRequest(
                    location.StartsWith("http") ? location : _baseUrl + location);
                followRequest.Headers.TryAddWithoutValidation("Cookie", BuildCookieHeader(cookieValue));
                response = await _httpClient.SendAsync(followRequest, ct);
            }
            else
            {
                response.EnsureSuccessStatusCode();
            }

            var html = await response.Content.ReadAsStringAsync(ct);

            // Startpage uses the Anubis bot blocker: solve the PoW and retry the request
            if (html.Contains("id=\"anubis_challenge\"", StringComparison.Ordinal))
            {
                var auth = await SolveAnubisAsync(html, ct);
                if (auth == null)
                {
                    _logger.Warning("{Engine}: Anubis challenge could not be solved", Name);
                    return CreateErrorResult("captcha_required", suspended: true);
                }

                using var retryRequest = CreatePostRequest(_searchUrl, formData);
                retryRequest.Headers.TryAddWithoutValidation("Origin", _baseUrl);
                retryRequest.Headers.TryAddWithoutValidation("Referer", _baseUrl + "/");
                retryRequest.Headers.TryAddWithoutValidation("Cookie", BuildCookieHeader(cookieValue));
                response = await SendRequestAsync(retryRequest, ct);
                html = await response.Content.ReadAsStringAsync(ct);

                if (html.Contains("id=\"anubis_challenge\"", StringComparison.Ordinal))
                {
                    _logger.Warning("{Engine}: Anubis pass-challenge failed", Name);
                    return CreateErrorResult("captcha_required", suspended: true);
                }
            }

            return ParseResults(html);
        }
        catch (TaskCanceledException)
        {
            return CreateErrorResult("timeout", suspended: true);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Search failed", Name);
            return CreateErrorResult(ex.GetType().Name);
        }
    }

    private SearchResultList ParseResults(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            // Startpage embeds results in a React.createElement() call
            var match = AppSerpRegex().Match(html);
            if (!match.Success)
            {
                _logger.Warning("{Engine}: Could not find AppSerp data in response", Name);
                return CreateResultList(results);
            }

            var categ = match.Groups[1].Value;

            // Find the JSON object after the function call
            var startIdx = match.Index + match.Value.Length;
            var braceDepth = 0;
            var jsonStart = -1;
            var jsonEnd = -1;

            for (int i = startIdx; i < html.Length; i++)
            {
                if (html[i] == '{')
                {
                    if (braceDepth == 0) jsonStart = i;
                    braceDepth++;
                }
                else if (html[i] == '}')
                {
                    braceDepth--;
                    if (braceDepth == 0 && jsonStart >= 0)
                    {
                        jsonEnd = i + 1;
                        break;
                    }
                }
            }

            if (jsonStart < 0 || jsonEnd < 0)
                return CreateResultList(results);

            var json = html[jsonStart..jsonEnd];
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("render", out var render)
                || !render.TryGetProperty("presenter", out var presenter)
                || !presenter.TryGetProperty("regions", out var regions))
                return CreateResultList(results);

            if (!regions.TryGetProperty("mainline", out var mainline))
                return CreateResultList(results);

            foreach (var region in mainline.EnumerateArray())
            {
                if (!region.TryGetProperty("results", out var regionResults))
                    continue;

                var displayType = region.GetProperty("display_type").GetString() ?? "";

                foreach (var item in regionResults.EnumerateArray())
                {
                    try
                    {
                        SearchResult? result = null;

                        if (displayType.Contains("web"))
                            result = ParseWebItem(item);
                        else if (displayType.Contains("news"))
                            result = ParseNewsItem(item);
                        else if (displayType.Contains("image"))
                            result = ParseImageItem(item);

                        if (result != null)
                            results.Add(result);
                    }
                    catch { /* skip */ }
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse results JSON", Name);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse results", Name);
        }

        return CreateResultList(results);
    }

    private static SearchResult? ParseWebItem(JsonElement item)
    {
        var url = "";
        if (item.TryGetProperty("clickUrl", out var clickUrl))
            url = clickUrl.GetString() ?? "";

        var title = "";
        if (item.TryGetProperty("title", out var titleEl))
            title = StripHtml(titleEl.GetString() ?? "");

        var content = "";
        if (item.TryGetProperty("description", out var desc))
            content = StripHtml(desc.GetString() ?? "");

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
            return null;

        // Try to extract date from content
        DateTime? publishedDate = null;
        var dateMatch = Regex.Match(content, @"^(\d{1,2} \w{3} \d{4}) \.\.\. ");
        if (dateMatch.Success)
        {
            if (DateTime.TryParse(dateMatch.Groups[1].Value, out var dt))
                publishedDate = dt;
            content = content.Substring(dateMatch.Index + dateMatch.Value.Length);
        }

        return new SearchResult
        {
            Url = url,
            Title = title,
            Content = content,
            PublishedDate = publishedDate,
            Engine = "startpage",
            Category = SearchCategory.Web,
        };
    }

    private static SearchResult? ParseNewsItem(JsonElement item)
    {
        var url = "";
        if (item.TryGetProperty("clickUrl", out var clickUrl))
            url = clickUrl.GetString() ?? "";

        var title = "";
        if (item.TryGetProperty("title", out var titleEl))
            title = StripHtml(titleEl.GetString() ?? "");
        title = RemovePua(title);

        var content = "";
        if (item.TryGetProperty("description", out var desc))
            content = StripHtml(desc.GetString() ?? "");
        content = RemovePua(content);

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
            return null;

        DateTime? publishedDate = null;
        if (item.TryGetProperty("date", out var dateEl) && dateEl.ValueKind == JsonValueKind.Number)
            publishedDate = DateTimeOffset.FromUnixTimeMilliseconds(dateEl.GetInt64()).DateTime;

        string? thumbnail = null;
        if (item.TryGetProperty("thumbnailUrl", out var thumbEl))
            thumbnail = _baseUrl + thumbEl.GetString();

        return new SearchResult
        {
            Url = url,
            Title = title,
            Content = content,
            PublishedDate = publishedDate,
            Thumbnail = thumbnail,
            Engine = "startpage",
            Category = SearchCategory.News,
            Type = SearchResultType.News,
        };
    }

    private static SearchResult? ParseImageItem(JsonElement item)
    {
        var url = "";
        if (item.TryGetProperty("altClickUrl", out var altUrl))
            url = altUrl.GetString() ?? "";

        if (string.IsNullOrWhiteSpace(url))
            return null;

        var title = "";
        if (item.TryGetProperty("title", out var titleEl))
            title = StripHtml(titleEl.GetString() ?? "");

        var imgSrc = "";
        if (item.TryGetProperty("rawImageUrl", out var rawUrl))
            imgSrc = rawUrl.GetString() ?? "";

        string? thumbnail = null;
        if (item.TryGetProperty("thumbnailUrl", out var thumbEl))
            thumbnail = _baseUrl + thumbEl.GetString();

        var resolution = "";
        if (item.TryGetProperty("width", out var w) && item.TryGetProperty("height", out var h))
            resolution = $"{w.GetInt32()}x{h.GetInt32()}";

        return new SearchResult
        {
            Url = url,
            Title = title,
            ImgSrc = imgSrc,
            Thumbnail = thumbnail,
            Resolution = resolution,
            Engine = "startpage",
            Category = SearchCategory.Images,
            Type = SearchResultType.Image,
        };
    }

    private async Task<string?> GetScCodeAsync(CancellationToken ct)
    {
        // Check cache
        if (_scCode != null && DateTime.UtcNow - _scCodeFetched < _scCodeCacheDuration)
            return _scCode;

        await _scCodeLock.WaitAsync(ct);
        try
        {
            // Double-check after acquiring lock
            if (_scCode != null && DateTime.UtcNow - _scCodeFetched < _scCodeCacheDuration)
                return _scCode;

            var url = _baseUrl + "/";
            using var request = CreateGetRequest(url);
            var response = await _httpClient.SendAsync(request, ct);

            // Check for captcha redirect during sc-code fetch (SearXNG checks this)
            if (response.StatusCode == HttpStatusCode.Found
                || response.StatusCode == HttpStatusCode.Redirect)
            {
                var location = response.Headers.Location?.ToString() ?? "";
                if (location.Contains("captcha", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Warning("{Engine}: CAPTCHA during sc-code fetch", Name);
                    return null;
                }
                // Follow redirect
                using var followRequest = CreateGetRequest(
                    location.StartsWith("http") ? location : _baseUrl + location);
                response = await _httpClient.SendAsync(followRequest, ct);
            }

            if (!response.IsSuccessStatusCode)
                return null;

            var html = await response.Content.ReadAsStringAsync(ct);

            // Startpage's home page is protected by the Anubis bot blocker too
            if (html.Contains("id=\"anubis_challenge\"", StringComparison.Ordinal))
            {
                var auth = await SolveAnubisAsync(html, ct);
                if (auth == null)
                    return null;

                using var retryRequest = CreateGetRequest(url);
                retryRequest.Headers.TryAddWithoutValidation("Cookie", BuildCookieHeader(null));
                response = await _httpClient.SendAsync(retryRequest, ct);
                html = await response.Content.ReadAsStringAsync(ct);
            }

            // Parse sc-code from search form
            var formMatch = Regex.Match(html, @"<form[^>]*id=""search""[^>]*>");
            if (!formMatch.Success)
            {
                _logger.Warning("{Engine}: Could not find search form (CAPTCHA?)", Name);
                return null;
            }

            var scMatch = Regex.Match(html, @"<input[^>]*name=""sc""[^>]*value=""([^""]*)""");
            if (!scMatch.Success)
            {
                _logger.Warning("{Engine}: Could not find sc-code in search form", Name);
                return null;
            }

            _scCode = scMatch.Groups[1].Value;
            _scCodeFetched = DateTime.UtcNow;
            _logger.Debug("{Engine}: Got new sc-code: {ScCode}", Name, _scCode);
            return _scCode;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to fetch sc-code", Name);
            return null;
        }
        finally
        {
            _scCodeLock.Release();
        }
    }

    /// <summary>
    /// Builds the Cookie header: the preferences cookie and, when cached, the Anubis pass cookie.
    /// </summary>
    private static string BuildCookieHeader(string? preferencesValue)
    {
        var parts = new List<string>();
        if (preferencesValue != null)
            parts.Add($"preferences={Uri.EscapeDataString(preferencesValue)}");
        if (_spchalAuth != null && DateTime.UtcNow - _spchalAuthFetched < _spchalAuthCacheDuration)
            parts.Add($"spchal-auth={_spchalAuth}");
        return string.Join("; ", parts);
    }

    /// <summary>
    /// Maps a locale to Startpage's region tag (e.g. "en-US" -&gt; "en-US_US").
    /// </summary>
    private static string GetRegion(string? language)
    {
        if (!string.IsNullOrEmpty(language) && language != "auto")
        {
            var parts = language.Split('-');
            if (parts.Length > 1)
                return $"{parts[0]}-{parts[1].ToUpperInvariant()}_{parts[1].ToUpperInvariant()}";
        }
        return "en_US";
    }

    /// <summary>
    /// Solves the Anubis proof-of-work challenge embedded into the page and passes it.
    /// Based on SearXNG's <c>solve_anubis_pow()</c>: find a nonce whose SHA-256 over
    /// the challenge data starts with the difficulty zero prefix, then call the pass endpoint.
    /// Returns the <c>spchal-auth</c> cookie value, or null when the challenge cannot be solved.
    /// </summary>
    private async Task<string?> SolveAnubisAsync(string html, CancellationToken ct)
    {
        try
        {
            var match = Regex.Match(html,
                @"<script[^>]*id=[""']anubis_challenge[""'][^>]*>(.*?)</script>",
                RegexOptions.Singleline);
            if (!match.Success)
                return null;

            using var doc = JsonDocument.Parse(match.Groups[1].Value);
            var root = doc.RootElement;
            var challenge = root.GetProperty("challenge");
            var method = challenge.GetProperty("method").GetString() ?? "fast";
            if (method != "fast")
            {
                _logger.Warning("{Engine}: Unsupported Anubis method: {Method}", Name, method);
                return null;
            }

            var difficulty = root.GetProperty("rules").GetProperty("difficulty").GetInt32();
            if (difficulty > 4)
            {
                _logger.Warning("{Engine}: Anubis difficulty too high: {Difficulty}", Name, difficulty);
                return null;
            }

            var randomData = challenge.GetProperty("randomData").GetString() ?? "";
            var challengeId = challenge.GetProperty("id").GetString() ?? "";

            var blob = Encoding.UTF8.GetBytes(randomData);
            var prefix = new string('0', difficulty);
            var maxCounter = (long)Math.Pow(16, difficulty) * 8;
            long nonce = 0;
            var digest = "";
            for (; nonce < maxCounter; nonce++)
            {
                var nonceBytes = Encoding.UTF8.GetBytes(nonce.ToString(CultureInfo.InvariantCulture));
                var buffer = new byte[blob.Length + nonceBytes.Length];
                Buffer.BlockCopy(blob, 0, buffer, 0, blob.Length);
                Buffer.BlockCopy(nonceBytes, 0, buffer, blob.Length, nonceBytes.Length);
                digest = Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant();
                if (digest.StartsWith(prefix, StringComparison.Ordinal))
                    break;
            }

            if (nonce >= maxCounter)
            {
                _logger.Warning("{Engine}: Anubis PoW not solved", Name);
                return null;
            }

            var passUrl = $"{_baseUrl}/.within.website/x/cmd/anubis/api/pass-challenge" +
                $"?id={Uri.EscapeDataString(challengeId)}&response={digest}&nonce={nonce}" +
                $"&redir={Uri.EscapeDataString(_baseUrl + "/")}&elapsedTime=1";

            using var passRequest = CreateGetRequest(passUrl);
            var passResponse = await _httpClient.SendAsync(passRequest, ct);

            string? auth = null;
            if (passResponse.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var setCookie in setCookies)
                {
                    if (!setCookie.StartsWith("spchal-auth=", StringComparison.Ordinal))
                        continue;
                    auth = setCookie["spchal-auth=".Length..].Split(';')[0];
                }
            }

            if (auth == null)
                return null;

            _spchalAuth = auth;
            _spchalAuthFetched = DateTime.UtcNow;
            return auth;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to solve Anubis challenge", Name);
            return null;
        }
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        return Regex.Replace(html, "<[^>]*>", "").Trim();
    }

    private static string RemovePua(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return new string(text.Where(c => c < 0xF8FF || c > 0xFFFF).ToArray());
    }
}
