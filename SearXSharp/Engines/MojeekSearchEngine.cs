using AngleSharp;
using SearXSharp.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for Mojeek (www.mojeek.com).
/// Uses HTML scraping. Supports general web, images, and news search.
/// Based on SearXNG's mojeek.py.
/// </summary>
public class MojeekSearchEngine : SearchEngineBase
{
    private const string _baseUrl = "https://www.mojeek.com";

    private static string? _chllgToken;
    private static DateTime _chllgExpiry = DateTime.MinValue;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "mojeek";

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Mojeek";

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web, SearchCategory.Images, SearchCategory.News };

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
    /// Search type: "" (general), "images", or "news".
    /// </summary>
    public string SearchType { get; set; } = "";

    public MojeekSearchEngine() : base() { }
    public MojeekSearchEngine(ILogger logger) : base(logger) { }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        try
        {
            var args = new Dictionary<string, string>
            {
                ["q"] = query.Query,
                ["safe"] = Math.Min((int)query.SafeSearch, 1).ToString(),
            };

            if (!string.IsNullOrEmpty(SearchType))
                args["fmt"] = SearchType;

            // Paging (skip on first page to avoid rate limit)
            if (SearchType == "" && query.Page > 1)
                args["s"] = (10 * (query.Page - 1)).ToString();

            // Time range
            if (query.TimeRange.HasValue && SearchType != "images")
            {
                var days = query.TimeRange.Value switch
                {
                    TimeRange.Day => 1,
                    TimeRange.Week => 7,
                    TimeRange.Month => 30,
                    TimeRange.Year => 365,
                    _ => 0,
                };
                if (days > 0)
                    args["since"] = DateTime.UtcNow.AddDays(-days).ToString("yyyyMMdd");
            }

            var url = _baseUrl + "/search?" + string.Join("&", args.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            using var request = CreateGetRequest(url);

            // Mojeek takes the language and region from the lb / arc cookies and requires
            // the chllg cookie obtained by solving the Altcha challenge.
            var cookieParts = new List<string>();
            if (!string.IsNullOrEmpty(query.Language) && query.Language != "auto")
            {
                var parts = query.Language.Split('-');
                cookieParts.Add($"lb={parts[0].ToLowerInvariant()}");
                if (parts.Length > 1)
                    cookieParts.Add($"arc={parts[1].ToLowerInvariant()}");
            }

            var chllg = await GetCaptchaTokenAsync(ct);
            if (chllg != null)
                cookieParts.Add($"chllg={chllg}");

            if (cookieParts.Count > 0)
                request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookieParts));

            var response = await SendRequestAsync(request, ct);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(ct);
            return SearchType switch
            {
                "images" => ParseImageResults(html),
                "news" => ParseNewsResults(html),
                _ => ParseGeneralResults(html),
            };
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

    private SearchResultList ParseGeneralResults(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            var context = BrowsingContext.New(Configuration.Default);
            var document = context.OpenAsync(req => req.Content(html)).Result;

            var items = document.QuerySelectorAll("ul.results-standard > li > a.ob");
            foreach (var link in items)
            {
                try
                {
                    var url = link.GetAttribute("href") ?? "";
                    var titleEl = link.ParentElement?.QuerySelector("h2 a");
                    var contentEl = link.ParentElement?.QuerySelector("p.s");

                    var title = titleEl?.TextContent.Trim() ?? "";
                    var content = contentEl?.TextContent.Trim() ?? "";

                    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
                        continue;

                    results.Add(new SearchResult
                    {
                        Url = url,
                        Title = title,
                        Content = content,
                        Engine = Name,
                        Category = SearchCategory.Web,
                    });
                }
                catch { /* skip */ }
            }

            // Suggestions
            var suggestions = document.QuerySelectorAll("div.top-info p.top-info.spell em a");
            foreach (var sug in suggestions)
            {
                // suggestions are handled implicitly
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse general results", Name);
        }

        return CreateResultList(results);
    }

    private SearchResultList ParseImageResults(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            var context = BrowsingContext.New(Configuration.Default);
            var document = context.OpenAsync(req => req.Content(html)).Result;

            var items = document.QuerySelectorAll("div#results div[class*='image']");
            foreach (var item in items)
            {
                try
                {
                    var link = item.QuerySelector("a");
                    var url = link?.GetAttribute("href") ?? "";
                    var title = link?.GetAttribute("data-title") ?? "";
                    var imgSrc = link?.QuerySelector("img")?.GetAttribute("src") ?? "";

                    if (string.IsNullOrWhiteSpace(url)) continue;

                    if (!string.IsNullOrEmpty(imgSrc) && !imgSrc.StartsWith("http"))
                        imgSrc = _baseUrl + imgSrc;

                    results.Add(new SearchResult
                    {
                        Url = url,
                        Title = title,
                        ImgSrc = imgSrc,
                        Engine = Name,
                        Category = SearchCategory.Images,
                        Type = SearchResultType.Image,
                    });
                }
                catch { /* skip */ }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse image results", Name);
        }

        return CreateResultList(results);
    }

    private SearchResultList ParseNewsResults(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            var context = BrowsingContext.New(Configuration.Default);
            var document = context.OpenAsync(req => req.Content(html)).Result;

            var items = document.QuerySelectorAll("section.news-search-result article");
            foreach (var item in items)
            {
                try
                {
                    var link = item.QuerySelector("h2 a");
                    var url = link?.GetAttribute("href") ?? "";
                    var title = link?.TextContent.Trim() ?? "";
                    var contentEl = item.QuerySelector("p.s");
                    var content = contentEl?.TextContent.Trim() ?? "";

                    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
                        continue;

                    results.Add(new SearchResult
                    {
                        Url = url,
                        Title = title,
                        Content = content,
                        Engine = Name,
                        Category = SearchCategory.News,
                        Type = SearchResultType.News,
                    });
                }
                catch { /* skip */ }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse news results", Name);
        }

        return CreateResultList(results);
    }

    /// <summary>
    /// Obtains the Altcha CAPTCHA auth token (the chllg cookie): fetches the challenge,
    /// solves the PBKDF2 proof-of-work and passes the solution back.
    /// Based on SearXNG's <c>mojeek.py _captcha_token()</c> and <c>solve_altcha()</c>.
    /// </summary>
    private async Task<string?> GetCaptchaTokenAsync(CancellationToken ct)
    {
        if (_chllgToken != null && DateTime.UtcNow < _chllgExpiry)
            return _chllgToken;

        try
        {
            using var challengeRequest = CreateGetRequest(_baseUrl + "/captcha/challenge");
            challengeRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var challengeResponse = await SendRequestAsync(challengeRequest, ct);
            challengeResponse.EnsureSuccessStatusCode();
            var json = await challengeResponse.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var parameters = root.GetProperty("parameters");
            var algorithm = parameters.GetProperty("algorithm").GetString() ?? "";
            if (!algorithm.EndsWith("SHA-256", StringComparison.OrdinalIgnoreCase))
                return null;

            var cost = parameters.GetProperty("cost").GetInt32();
            var keyLength = parameters.GetProperty("keyLength").GetInt32();
            var keyPrefix = parameters.GetProperty("keyPrefix").GetString() ?? "";
            var nonce = Convert.FromHexString(parameters.GetProperty("nonce").GetString() ?? "");
            var salt = Convert.FromHexString(parameters.GetProperty("salt").GetString() ?? "");

            string? derivedKey = null;
            var counter = 0;
            for (; counter < 1000; counter++)
            {
                // nonce + counter as a big-endian 32-bit integer
                var secret = new byte[nonce.Length + 4];
                Buffer.BlockCopy(nonce, 0, secret, 0, nonce.Length);
                secret[^4] = (byte)(counter >> 24);
                secret[^3] = (byte)(counter >> 16);
                secret[^2] = (byte)(counter >> 8);
                secret[^1] = (byte)counter;

                var key = Rfc2898DeriveBytes.Pbkdf2(secret, salt, cost, HashAlgorithmName.SHA256, keyLength);
                var hex = Convert.ToHexString(key).ToLowerInvariant();
                if (hex.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    derivedKey = hex;
                    break;
                }
            }

            if (derivedKey == null)
                return null;

            var solution = JsonSerializer.Serialize(new
            {
                challenge = root,
                solution = new { counter, derivedKey, time = Random.Shared.Next(100, 200) },
            });
            var solutionEncoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(solution));

            using var verifyContent = new MultipartFormDataContent();
            verifyContent.Add(new StringContent(solutionEncoded), "altcha");
            using var verifyRequest = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/captcha/verify")
            {
                Content = verifyContent,
            };
            using var verifyResponse = await _httpClient.SendAsync(verifyRequest, ct);

            string? token = null;
            if (verifyResponse.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var setCookie in setCookies)
                {
                    if (!setCookie.StartsWith("chllg=", StringComparison.Ordinal))
                        continue;
                    token = setCookie["chllg=".Length..].Split(';')[0];
                }
            }

            if (token != null)
            {
                _chllgToken = token;
                _chllgExpiry = DateTime.UtcNow.AddHours(1);
            }

            return token;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "{Engine}: Failed to obtain the Altcha captcha token", Name);
            return null;
        }
    }
}
