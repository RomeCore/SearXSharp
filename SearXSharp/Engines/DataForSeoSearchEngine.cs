using SearXSharp.Models;
using System.Text;
using System.Text.Json;

namespace SearXSharp.Engines;

/// <summary>
/// Search engine implementation for the DataForSEO SERP API (https://docs.dataforseo.com/v3/serp/google/organic/live/advanced/).
/// Requires a login and a password, both resolved through the token registry.
/// </summary>
public class DataForSeoSearchEngine : SearchEngineBase
{
    private const string _endpoint = "https://api.dataforseo.com/v3/serp/google/organic/live/advanced";

    /// <summary>
    /// The name that identifies the engine in the token registry and in search queries.
    /// </summary>
    public const string EngineName = "dataforseo";

    /// <summary>
    /// The registry key of the DataForSEO password; the login lives under <see cref="EngineName"/>.
    /// </summary>
    public const string PasswordKey = EngineName + ".password";

    /// <summary>
    /// The registry key of the DataForSEO location code (or location name); falls back to the United States.
    /// </summary>
    public const string LocationKey = EngineName + ".location";

    private const string _defaultLocation = "2840";

    private readonly ITokenRegistry _tokens;

    /// <inheritdoc />
    public override string Name => EngineName;

    /// <inheritdoc />
    public override string DisplayName => "DataForSEO";

    /// <inheritdoc />
    public override bool IsApiKeysProvided
        => !string.IsNullOrWhiteSpace(_tokens.GetAccessorFor(EngineName).GetToken())
        && !string.IsNullOrWhiteSpace(_tokens.GetAccessorFor(PasswordKey).GetToken());

    /// <inheritdoc />
    public override IReadOnlyList<SearchCategory> SupportedCategories { get; }
        = new[] { SearchCategory.Web };

    /// <inheritdoc />
    public override bool SupportsPaging => false;

    /// <inheritdoc />
    public override bool SupportsTimeRange => false;

    /// <inheritdoc />
    public override bool SupportsSafeSearch => false;

    /// <inheritdoc />
    public override int MaxPages => 1;

    /// <inheritdoc />
    public override double Timeout => 25.0;

    /// <summary>
    /// Initializes a new instance of the DataForSEO search engine.
    /// </summary>
    /// <param name="tokens">The token registry providing the login and the password.</param>
    public DataForSeoSearchEngine(ITokenRegistry tokens) : base()
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <summary>
    /// Initializes a new instance of the DataForSEO search engine with a logger.
    /// </summary>
    /// <param name="tokens">The token registry providing the login and the password.</param>
    /// <param name="logger">The logger instance for this engine.</param>
    public DataForSeoSearchEngine(ITokenRegistry tokens, ILogger logger) : base(logger)
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
    }

    /// <inheritdoc />
    public override async Task<SearchResultList> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var validationError = ValidateQuery(query);
        if (validationError != null)
            return CreateErrorResult(validationError);

        var login = _tokens.GetAccessorFor(EngineName).GetToken();
        var password = _tokens.GetAccessorFor(PasswordKey).GetToken();
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
            return CreateErrorResult("missing api key");

        try
        {
            var location = _tokens.GetAccessorFor(LocationKey).GetToken();
            if (string.IsNullOrWhiteSpace(location))
                location = _defaultLocation;

            var task = new Dictionary<string, object>
            {
                ["keyword"] = query.Query,
                ["depth"] = query.MaxResults > 0 ? Math.Clamp(query.MaxResults, 1, 100) : 10,
                // One of the location and one of the language fields are mandatory.
                ["language_code"] = !string.IsNullOrWhiteSpace(query.Language) && !string.Equals(query.Language, "auto", StringComparison.OrdinalIgnoreCase)
                    ? query.Language.Split('-')[0]
                    : "en",
            };
            if (int.TryParse(location, out var locationCode))
                task["location_code"] = locationCode;
            else
                task["location_name"] = location;

            // The endpoint takes an array of task objects.
            var body = JsonSerializer.Serialize(new[] { task });

            using var request = CreateJsonPostRequest(_endpoint, body);
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login}:{password}"));
            request.Headers.TryAddWithoutValidation("Authorization", $"Basic {credentials}");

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
            var root = doc.RootElement;

            if (root.TryGetProperty("status_code", out var statusEl)
                && statusEl.ValueKind == JsonValueKind.Number
                && statusEl.GetInt32() != 20000)
            {
                var message = root.TryGetProperty("status_message", out var messageEl) ? messageEl.GetString() : null;
                _logger.Warning("{Engine}: API returned {Code}: {Message}", Name, statusEl.GetInt32(), message);
                return CreateResultList(results);
            }

            if (!root.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
                return CreateResultList(results);

            var position = 1;
            foreach (var task in tasks.EnumerateArray())
            {
                if (!task.TryGetProperty("result", out var taskResults)
                    || taskResults.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var taskResult in taskResults.EnumerateArray())
                {
                    if (!taskResult.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var item in items.EnumerateArray())
                    {
                        var type = item.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                        if (!string.Equals(type, "organic", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var url = item.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                        if (string.IsNullOrEmpty(url))
                            continue;

                        results.Add(new SearchResult
                        {
                            Url = url,
                            Title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty,
                            Content = item.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? string.Empty : string.Empty,
                            Engine = Name,
                            Category = SearchCategory.Web,
                            Position = position++,
                        });
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.Error(ex, "{Engine}: Failed to parse JSON response", Name);
        }

        return CreateResultList(results);
    }
}
