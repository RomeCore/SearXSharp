using AngleSharp;
using AngleSharp.Dom;
using SearXSharp.Models;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for Yandex (web + images).
/// Uses HTML scraping with CAPTCHA detection.
/// Based on SearXNG's yandex.py.
/// </summary>
public class YandexSearchEngine : SearchEngineBase
{
    private const string _baseUrlWeb = "https://yandex.com/search/site/";
    private const string _baseUrlImages = "https://yandex.com/images/search";

    private static readonly string[] _supportedLangs = { "ru", "en", "be", "fr", "de", "id", "kk", "tt", "tr", "uk" };

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "yandex";

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "Yandex";

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web, SearchCategory.Images };

    /// <inheritdoc />
    public override bool SupportsPaging => true;

    /// <inheritdoc />
    public override bool SupportsTimeRange => true;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => false;

    /// <inheritdoc />
    public override int MaxPages => 10;

    /// <inheritdoc />
    public override double Timeout => 10.0;

    public YandexSearchEngine() : base() { }
    public YandexSearchEngine(ILogger logger) : base(logger) { }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        try
        {
            string? lang = null;
            if (query.Language != null)
            {
                var langCode = query.Language.Split('-')[0];
                if (_supportedLangs.Contains(langCode))
                    lang = langCode;
            }

            var url = query.Category == SearchCategory.Images
                ? BuildImagesUrl(query)
                : BuildWebUrl(query, lang);

            var request = CreateGetRequest(url);

            var response = await SendRequestAsync(request, ct);
            response.EnsureSuccessStatusCode();

            // Check for CAPTCHA
            if (response.Headers.TryGetValues("x-yandex-captcha", out var captcha)
                && captcha.Any(c => c.Contains("captcha", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.Warning("{Engine}: CAPTCHA detected", Name);
                return CreateErrorResult("captcha");
            }

            var html = await response.Content.ReadAsStringAsync(ct);

            return query.Category == SearchCategory.Images
                ? ParseImages(html)
                : ParseWeb(html);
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

    private string BuildWebUrl(SearchQuery query, string? lang)
    {
        var queryParams = new Dictionary<string, string>
        {
            ["text"] = query.Query,
        };

        if (query.Page > 1)
            queryParams["p"] = (query.Page - 1).ToString();

        if (!string.IsNullOrEmpty(lang))
            queryParams["lang"] = lang;

        if (query.TimeRange.HasValue)
        {
            var days = query.TimeRange.Value switch
            {
                TimeRange.Day => 1,
                TimeRange.Week => 7,
                TimeRange.Month => 30,
                _ => 365,
            };
            var startDate = DateTime.Now.AddDays(-days);
            var endDate = DateTime.Now;
            // "within" must be set for a time range search (meaning unclear, see SearXNG's yandex.py)
            queryParams["within"] = "777";
            queryParams["from_day"] = startDate.Day.ToString();
            queryParams["from_month"] = startDate.Month.ToString();
            queryParams["from_year"] = startDate.Year.ToString();
            queryParams["to_day"] = endDate.Day.ToString();
            queryParams["to_month"] = endDate.Month.ToString();
            queryParams["to_year"] = endDate.Year.ToString();
        }

        queryParams["tmpl_version"] = "releases";
        queryParams["web"] = "1";
        queryParams["frame"] = "1";
        queryParams["searchid"] = "3131712";

        return _baseUrlWeb + "?" + string.Join("&",
            queryParams.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
    }

    private string BuildImagesUrl(SearchQuery query)
    {
        var queryParams = new Dictionary<string, string>
        {
            ["text"] = query.Query,
        };

        if (query.Page > 1)
            queryParams["p"] = (query.Page - 1).ToString();

        return _baseUrlImages + "?" + string.Join("&",
            queryParams.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
    }

    private SearchResultList ParseWeb(string html)
    {
        var results = new List<SearchResult>();
        var context = BrowsingContext.New(Configuration.Default);
        var doc = context.OpenAsync(req => req.Content(html)).Result;

        var items = doc.QuerySelectorAll("li[class*='serp-item']");
        foreach (var item in items)
        {
            try
            {
                var link = item.QuerySelector("a[class*='b-serp-item__title-link']");
                if (link == null) continue;

                var url = link.GetAttribute("href") ?? "";

                // Yandex injects a placeholder answer item with a fake link; it is not a search result.
                if (url.Contains("genanswer", StringComparison.OrdinalIgnoreCase))
                    continue;

                var titleSpan = item.QuerySelector("h3[class*='b-serp-item__title'] a span");
                var title = titleSpan?.TextContent?.Trim()
                    ?? item.QuerySelector("h3[class*='b-serp-item__title']")?.TextContent?.Trim() ?? "";

                var contentDiv = item.QuerySelector("div[class*='b-serp-item__content'] div[class*='b-serp-item__text']");
                var content = contentDiv?.TextContent?.Trim() ?? "";

                DateTime? publishedDate = null;
                var mtime = item.QuerySelector("span[data-mtime]")?.GetAttribute("data-mtime");
                if (!string.IsNullOrEmpty(mtime) && long.TryParse(mtime, out var seconds))
                    publishedDate = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;

                results.Add(new SearchResult
                {
                    Url = url,
                    Title = title,
                    Content = content,
                    PublishedDate = publishedDate,
                    Engine = Name,
                    Category = SearchCategory.Web,
                    Position = results.Count + 1,
                });
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "{Engine}: Failed to parse web result", Name);
            }
        }

        return CreateResultList(results);
    }

    /// <summary>
    /// Parses Yandex image search results from the JSON embedded in the <c>data-state</c> attribute.
    /// Based on SearXNG's <c>yandex.py response()</c> for the images search type.
    /// </summary>
    private SearchResultList ParseImages(string html)
    {
        var results = new List<SearchResult>();

        try
        {
            var doc = BrowsingContext.New(Configuration.Default)
                .OpenAsync(req => req.Content(html)).GetAwaiter().GetResult();

            JsonDocument? serpData = null;
            foreach (var element in doc.QuerySelectorAll("[data-state]"))
            {
                var raw = element.GetAttribute("data-state");
                if (string.IsNullOrEmpty(raw)) continue;
                try
                {
                    var parsed = JsonDocument.Parse(raw);
                    if (parsed.RootElement.TryGetProperty("location", out var location)
                        && location.GetString() == "/images/search/")
                    {
                        serpData = parsed;
                        break;
                    }
                    parsed.Dispose();
                }
                catch (JsonException)
                {
                    // not a JSON data-state element
                }
            }

            if (serpData == null)
            {
                _logger.Debug("{Engine}: No images data-state JSON found", Name);
                return CreateResultList(results);
            }

            using (serpData)
            {
                var entities = serpData.RootElement
                    .GetProperty("initialState").GetProperty("serpList").GetProperty("items").GetProperty("entities");

                foreach (var entity in entities.EnumerateObject())
                {
                    try
                    {
                        var entityData = entity.Value;
                        var viewerData = entityData.GetProperty("viewerData");

                        string title = "", content = "", pageUrl = "";
                        if (viewerData.TryGetProperty("snippet", out var snippet))
                        {
                            title = snippet.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                            content = snippet.TryGetProperty("text", out var txt) ? txt.GetString() ?? "" : "";
                            pageUrl = snippet.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                        }

                        var thumbnail = entityData.TryGetProperty("image", out var img) ? img.GetString() : null;

                        // Pick the largest image from dups + preview (SearXNG picks max(w * h))
                        string? bestUrl = null;
                        var bestW = 0;
                        var bestH = 0;
                        foreach (var sourceName in new[] { "dups", "preview" })
                        {
                            if (!viewerData.TryGetProperty(sourceName, out var sources) || sources.ValueKind != JsonValueKind.Array)
                                continue;
                            foreach (var source in sources.EnumerateArray())
                            {
                                var w = source.TryGetProperty("w", out var wEl) && wEl.ValueKind == JsonValueKind.Number ? wEl.GetInt32() : 0;
                                var h = source.TryGetProperty("h", out var hEl) && hEl.ValueKind == JsonValueKind.Number ? hEl.GetInt32() : 0;
                                if (w * h <= bestW * bestH) continue;
                                bestUrl = source.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                                bestW = w;
                                bestH = h;
                            }
                        }

                        if (string.IsNullOrEmpty(pageUrl) || string.IsNullOrEmpty(bestUrl)) continue;

                        results.Add(new SearchResult
                        {
                            Url = pageUrl,
                            Title = title,
                            Content = content,
                            ImgSrc = bestUrl,
                            Thumbnail = thumbnail,
                            Resolution = $"{bestW} x {bestH}",
                            Engine = Name,
                            Category = SearchCategory.Images,
                            Type = SearchResultType.Image,
                            Position = results.Count + 1,
                        });
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug(ex, "{Engine}: Failed to parse image entity", Name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse images data-state JSON", Name);
        }

        return CreateResultList(results);
    }
}
