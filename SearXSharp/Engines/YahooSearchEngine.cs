using AngleSharp;
using SearXSharp.Models;
using System.Net;
using System.Text.RegularExpressions;
using System.Web;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for Yahoo search.
/// Uses HTML scraping of search.yahoo.com.
/// Based on SearXNG's yahoo.py.
/// </summary>
public class YahooSearchEngine : SearchEngineBase
{
    private const string _searchDomain = "search.yahoo.com";

    private static readonly Dictionary<TimeRange, string> _timeRangeMap = new()
    {
        [TimeRange.Day] = "d",
        [TimeRange.Week] = "w",
        [TimeRange.Month] = "m",
    };

    private static readonly Dictionary<SafeSearchLevel, string> _safeSearchMap = new()
    {
        [SafeSearchLevel.None] = "p",
        [SafeSearchLevel.Moderate] = "i",
        [SafeSearchLevel.Strict] = "r",
    };

    private static readonly Dictionary<string, string> _region2Domain = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CO"] = "co.search.yahoo.com",
        ["TH"] = "th.search.yahoo.com",
        ["VE"] = "ve.search.yahoo.com",
        ["CL"] = "cl.search.yahoo.com",
        ["PE"] = "pe.search.yahoo.com",
        ["CA"] = "ca.search.yahoo.com",
        ["DE"] = "de.search.yahoo.com",
        ["FR"] = "fr.search.yahoo.com",
        ["GB"] = "uk.search.yahoo.com",
        ["UK"] = "uk.search.yahoo.com",
        ["BR"] = "br.search.yahoo.com",
        ["IN"] = "in.search.yahoo.com",
        ["ES"] = "espanol.search.yahoo.com",
        ["PH"] = "ph.search.yahoo.com",
        ["AR"] = "ar.search.yahoo.com",
        ["MX"] = "mx.search.yahoo.com",
        ["SG"] = "sg.search.yahoo.com",
        ["AU"] = "au.search.yahoo.com",
        ["NZ"] = "nz.search.yahoo.com",
        ["IE"] = "ie.search.yahoo.com",
        ["ZA"] = "za.search.yahoo.com",
        ["US"] = "search.yahoo.com",
        ["IT"] = "it.search.yahoo.com",
        ["NL"] = "nl.search.yahoo.com",
        ["BE"] = "be.search.yahoo.com",
        ["CH"] = "ch.search.yahoo.com",
        ["AT"] = "at.search.yahoo.com",
        ["SE"] = "se.search.yahoo.com",
        ["NO"] = "no.search.yahoo.com",
        ["DK"] = "dk.search.yahoo.com",
        ["FI"] = "fi.search.yahoo.com",
        ["GR"] = "gr.search.yahoo.com",
        ["TR"] = "tr.search.yahoo.com",
        ["MY"] = "malaysia.search.yahoo.com",
        ["ID"] = "id.search.yahoo.com",
        ["VN"] = "vn.search.yahoo.com",
        ["PL"] = "pl.search.yahoo.com",
        ["RO"] = "ro.search.yahoo.com",
    };

    private static readonly Dictionary<string, string> _yahooLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["all"] = "any",
        ["ar"] = "ar",
        ["bg"] = "bg",
        ["cs"] = "cs",
        ["da"] = "da",
        ["de"] = "de",
        ["el"] = "el",
        ["en"] = "en",
        ["es"] = "es",
        ["et"] = "et",
        ["fi"] = "fi",
        ["fr"] = "fr",
        ["he"] = "he",
        ["hr"] = "hr",
        ["hu"] = "hu",
        ["it"] = "it",
        ["ja"] = "ja",
        ["ko"] = "ko",
        ["lt"] = "lt",
        ["lv"] = "lv",
        ["nl"] = "nl",
        ["no"] = "no",
        ["pl"] = "pl",
        ["pt"] = "pt",
        ["ro"] = "ro",
        ["ru"] = "ru",
        ["sk"] = "sk",
        ["sl"] = "sl",
        ["sv"] = "sv",
        ["th"] = "th",
        ["tr"] = "tr",
        ["zh"] = "zh_chs",
    };

    private static string? _ybvCookie;
    private static DateTime _ybvExpiry = DateTime.MinValue;

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "yahoo";

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Yahoo";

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
    /// Initializes a new instance of the Yahoo search engine.
    /// </summary>
    public YahooSearchEngine() : base() { }

    /// <summary>
    /// Initializes a new instance with a logger.
    /// </summary>
    public YahooSearchEngine(ILogger logger) : base(logger) { }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        try
        {
            var parts = (query.Language ?? string.Empty).Split('-');
            var lang = _yahooLanguages.GetValueOrDefault(parts[0], "any");

            var urlParams = new Dictionary<string, string>
            {
                ["p"] = query.Query,
            };

            if (query.TimeRange.HasValue && _timeRangeMap.TryGetValue(query.TimeRange.Value, out var btf))
            {
                urlParams["btf"] = btf;
            }

            if (query.Page == 1)
            {
                urlParams["iscqry"] = "";
            }
            else
            {
                urlParams["b"] = (query.Page * 7 + 1).ToString();
                urlParams["pz"] = "7";
                urlParams["bct"] = "0";
                urlParams["xargs"] = "0";
            }

            var domain = _searchDomain;
            if (parts.Length > 1 && _region2Domain.TryGetValue(parts[^1], out var regionalDomain))
            {
                domain = regionalDomain;
            }

            var url = $"https://{domain}/search?" + string.Join("&",
                urlParams.Select(kv => $"{HttpUtility.UrlEncode(kv.Key)}={HttpUtility.UrlEncode(kv.Value)}"));

            using var request = CreateGetRequest(url);

            // Yahoo stores the region, language and safe-search preferences in the sB cookie.
            var sb = string.Join("&", new Dictionary<string, string>
            {
                ["v"] = "1",
                ["vm"] = _safeSearchMap.GetValueOrDefault(query.SafeSearch, "p"),
                ["fl"] = "1",
                ["vl"] = $"lang_{lang}",
                ["pn"] = "10",
                ["rw"] = "new",
                ["userset"] = "1",
            }.Select(kv => $"{kv.Key}={kv.Value}"));

            var cookies = new List<string> { $"sB={sb}" };
            if (_ybvCookie != null && DateTime.UtcNow < _ybvExpiry)
            {
                cookies.Add($"YBV={_ybvCookie}");
            }
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));

            var response = await SendRequestAsync(request, ct);
            RememberYbvCookie(response);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(ct);
            return ParseHtml(html);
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
    /// Remembers the YBV bot-detection cookie from the response for 24 hours.
    /// </summary>
    private static void RememberYbvCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return;

        foreach (var setCookie in setCookies)
        {
            if (!setCookie.StartsWith("YBV=", StringComparison.Ordinal))
                continue;

            var value = setCookie["YBV=".Length..].Split(';')[0];
            if (value.StartsWith("v0.2", StringComparison.Ordinal))
            {
                _ybvCookie = value;
                _ybvExpiry = DateTime.UtcNow.AddHours(24);
            }
        }
    }

    /// <summary>
    /// Parses Yahoo HTML results.
    /// Based on SearXNG's <c>yahoo.py response()</c>.
    /// </summary>
    private SearchResultList ParseHtml(string html)
    {
        var results = new List<SearchResult>();
        var suggestions = new List<string>();

        try
        {
            var document = BrowsingContext.New(Configuration.Default)
                .OpenAsync(req => req.Content(html)).GetAwaiter().GetResult();

            foreach (var item in document.QuerySelectorAll("div[class*='algo-sr']"))
            {
                try
                {
                    var link = item.QuerySelector("div[class*='compTitle'] a");
                    var rawUrl = link?.GetAttribute("href");
                    if (string.IsNullOrEmpty(rawUrl)) continue;

                    var url = ParseYahooUrl(rawUrl);

                    var title = item.QuerySelector("h3 a[aria-label]")?.GetAttribute("aria-label");
                    if (string.IsNullOrEmpty(title))
                        title = item.QuerySelector("a h3")?.TextContent.Trim();
                    if (string.IsNullOrEmpty(title)) continue;

                    var content = item.QuerySelector("div[class*='compText']")?.TextContent.Trim() ?? "";

                    results.Add(new SearchResult
                    {
                        Url = url,
                        Title = CleanText(title),
                        Content = CleanText(content),
                        Engine = Name,
                        Type = SearchResultType.Default,
                        Category = SearchCategory.Web,
                        Position = results.Count + 1,
                    });
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "{Engine}: Failed to parse result", Name);
                }
            }

            foreach (var suggestion in document.QuerySelectorAll("div[class*='AlsoTry'] table a"))
            {
                var text = suggestion.TextContent.Trim();
                if (!string.IsNullOrEmpty(text)) suggestions.Add(text);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse HTML", Name);
        }

        return new SearchResultList
        {
            Results = results,
            Suggestions = suggestions,
        };
    }

    /// <summary>
    /// Removes Yahoo's tracking wrapper from a result URL.
    /// Based on SearXNG's <c>yahoo.py parse_url()</c>.
    /// </summary>
    private static string ParseYahooUrl(string urlString)
    {
        var start = urlString.IndexOf("http", Math.Max(0, urlString.IndexOf("/RU=", StringComparison.Ordinal) + 1),
            StringComparison.Ordinal);
        var rs = urlString.LastIndexOf("/RS", StringComparison.Ordinal);
        var rk = urlString.LastIndexOf("/RK", StringComparison.Ordinal);

        var end = int.MaxValue;
        if (rs > -1) end = Math.Min(end, rs);
        if (rk > -1) end = Math.Min(end, rk);

        if (start == 0 || end == int.MaxValue || start >= end)
            return urlString;

        return Uri.UnescapeDataString(urlString[start..end]);
    }

    /// <summary>
    /// Strips HTML tags and decodes entities from a text fragment.
    /// </summary>
    private static string CleanText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.Contains('<'))
            text = Regex.Replace(text, "<[^>]+>", "");
        return WebUtility.HtmlDecode(text).Trim();
    }
}
