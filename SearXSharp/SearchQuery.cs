namespace SearXSharp;

/// <summary>
/// Represents a search query to be executed by one or more search engines.
/// Based on SearXNG's SearchQuery model with common filtering options.
/// </summary>
public class SearchQuery
{
    /// <summary>
    /// The search terms entered by the user.
    /// </summary>
    public required string Query { get; init; }

    /// <summary>
    /// The page number to retrieve (1-based indexing).
    /// </summary>
    public int Page { get; init; } = 1;

    /// <summary>
    /// The search category used to select engines.
    /// <see cref="SearchCategory.Web"/> searches the web engines; <see cref="SearchCategory.All"/>
    /// searches every registered engine.
    /// Ignored when <see cref="Categories"/> is set.
    /// </summary>
    public SearchCategory Category { get; init; } = SearchCategory.Web;

    /// <summary>
    /// Optional set of categories; an engine runs when it supports at least one of them.
    /// Including <see cref="SearchCategory.All"/> searches every registered engine regardless of its classification.
    /// </summary>
    public IReadOnlyCollection<SearchCategory>? Categories { get; init; }

    /// <summary>
    /// A list of specific search engines names (e.g. <see cref="ISearchEngine.Name"/>, "google", "bing" etc.) to use for the query. If null, all available engines will be used.
    /// </summary>
    public IEnumerable<string>? Engines { get; init; } = null;

    /// <summary>
    /// The safe search filtering level.
    /// Engines that do not support safe search ignore it instead of failing.
    /// </summary>
    public SafeSearchLevel SafeSearch { get; init; } = SafeSearchLevel.None;

    /// <summary>
    /// The language/locale for search results (e.g., "en", "ru", "fr").
    /// Use "auto" for automatic detection.
    /// </summary>
    public string? Language { get; init; }

    /// <summary>
    /// Optional time range filter for results. Engines without time range support are skipped.
    /// </summary>
    public TimeRange? TimeRange { get; init; }

    /// <summary>
    /// The maximum number of results taken from each single engine before merging.
    /// 0 or less means no per-engine limit.
    /// </summary>
    public int MaxResults { get; init; } = 10;

    /// <summary>
    /// The maximum number of results in the final merged list.
    /// 0 or less means no total limit.
    /// </summary>
    public int MaxResultsTotal { get; init; } = 0;

    /// <summary>
    /// The overall search timeout in seconds; 0 or less disables the overall deadline.
    /// The per-engine timeout is still taken from the engine itself.
    /// </summary>
    public double TimeoutSeconds { get; init; } = 30.0;

    /// <summary>
    /// Returns the query as this engine must see it: an engine without safe search support
    /// gets <see cref="SafeSearchLevel.None"/> instead of a validation error.
    /// </summary>
    internal SearchQuery NormalizedFor(ISearchEngine engine)
    {
        if (SafeSearch == SafeSearchLevel.None || engine.SupportsSafeSearch)
        {
            return this;
        }

        return new SearchQuery
        {
            Query = Query,
            Page = Page,
            Category = Category,
            Categories = Categories,
            Engines = Engines,
            SafeSearch = SafeSearchLevel.None,
            Language = Language,
            TimeRange = TimeRange,
            MaxResults = MaxResults,
            MaxResultsTotal = MaxResultsTotal,
            TimeoutSeconds = TimeoutSeconds,
        };
    }
}
