using SearXSharp.Models;
using System.Diagnostics;

namespace SearXSharp;

/// <summary>
/// Orchestrates multiple search engines, executes queries in parallel,
/// and merges/deduplicates results.
/// Based on SearXNG's Search and ResultContainer architecture.
/// </summary>
public class SearchEngineManager
{
    private static readonly TimeSpan _defaultEngineTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Dictionary<string, EngineSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance without logging.
    /// </summary>
    public SearchEngineManager() : this(EmptyLogger.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance with a logger.
    /// </summary>
    public SearchEngineManager(ILogger logger)
    {
        _logger = logger ?? EmptyLogger.Instance;
    }

    /// <summary>
    /// Gets a snapshot of the registered engines.
    /// </summary>
    public IReadOnlyList<ISearchEngine> Engines
    {
        get
        {
            lock (_gate)
            {
                return _slots.Values.Select(slot => slot.Engine).ToArray();
            }
        }
    }

    /// <summary>
    /// The suspension duration applied to an engine after a failure; doubles on every consecutive failure.
    /// </summary>
    public TimeSpan BanTimeOnFail { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The upper bound of the suspension duration for an engine that keeps failing.
    /// </summary>
    public TimeSpan MaxBanTimeOnFail { get; set; } = TimeSpan.FromSeconds(600);

    /// <summary>
    /// Registers a search engine for use.
    /// </summary>
    /// <param name="engine">The engine to register.</param>
    /// <param name="weight">Ranking weight of the engine's results; higher means more relevant.</param>
    public void RegisterEngine(ISearchEngine engine, double weight = 1.0)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (string.IsNullOrWhiteSpace(engine.Name))
        {
            throw new ArgumentException("Engine name cannot be empty.", nameof(engine));
        }
        if (weight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(weight), "Engine weight must be positive.");
        }

        lock (_gate)
        {
            if (_slots.ContainsKey(engine.Name))
            {
                throw new InvalidOperationException($"Search engine '{engine.Name}' is already registered.");
            }
            _slots.Add(engine.Name, new EngineSlot(engine, weight));
        }

        _logger.Information("Registered search engine: {Engine} (weight {Weight}, {Type})",
            engine.Name, weight, engine.GetType().Name);
    }

    /// <summary>
    /// Registers multiple search engines at once.
    /// </summary>
    public void RegisterEngines(IEnumerable<ISearchEngine> engines, double weight = 1.0)
    {
        ArgumentNullException.ThrowIfNull(engines);
        foreach (var engine in engines)
        {
            RegisterEngine(engine, weight);
        }
    }

    /// <summary>
    /// Unregisters an engine by its name.
    /// </summary>
    /// <returns>True when an engine with the given name was registered and removed.</returns>
    public bool UnregisterEngine(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        bool removed;
        lock (_gate)
        {
            removed = _slots.Remove(name);
        }
        if (removed)
        {
            _logger.Information("Unregistered search engine: {Engine}", name);
        }
        return removed;
    }

    /// <summary>
    /// Looks up a registered engine by its name.
    /// </summary>
    public ISearchEngine? GetEngine(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return _slots.TryGetValue(name, out var slot) ? slot.Engine : null;
        }
    }

    /// <summary>
    /// Gets whether the engine is currently suspended because of recent failures.
    /// </summary>
    public bool IsEngineSuspended(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return _slots.TryGetValue(name, out var slot) && slot.IsSuspended;
        }
    }

    /// <summary>
    /// Executes a search query across the matching registered engines in parallel,
    /// then merges and deduplicates the results.
    /// Based on SearXNG's <c>Search.search_standard()</c> and <c>ResultContainer</c>.
    /// </summary>
    /// <param name="query">The search query to execute.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A merged and deduplicated search result list.</returns>
    public async Task<SearchResultList> SearchAllAsync(SearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (string.IsNullOrWhiteSpace(query.Query))
        {
            _logger.Warning("Search query is empty.");
            return CreateEmptyResult();
        }

        var selected = SelectEngines(query);
        if (selected.Count == 0)
        {
            _logger.Warning("No search engines selected for query: {Query}", query.Query);
            return CreateEmptyResult();
        }

        _logger.Information("Searching across {Count} engines for: {Query}", selected.Count, query.Query);

        var sw = Stopwatch.StartNew();

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (query.TimeoutSeconds > 0)
        {
            totalCts.CancelAfter(TimeSpan.FromSeconds(query.TimeoutSeconds));
        }

        var tasks = selected
            .Select(slot => ExecuteEngineSearchAsync(slot, query, ct, totalCts.Token))
            .ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Only the caller can cancel the whole search; the query timeout is handled per engine.
            throw;
        }

        var outcomes = tasks.Select(task => task.Result).ToList();
        sw.Stop();

        var weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in selected)
        {
            weights[slot.Name] = slot.Weight;
        }

        var merged = MergeResults(outcomes, weights);
        var ordered = OrderResults(merged);

        if (query.MaxResultsTotal > 0 && ordered.Count > query.MaxResultsTotal)
        {
            ordered = ordered.Take(query.MaxResultsTotal).ToList();
        }

        long? reportedTotal = null;
        foreach (var outcome in outcomes)
        {
            if (outcome.Result?.TotalResults is long total)
            {
                reportedTotal = (reportedTotal ?? 0) + total;
            }
        }

        var suggestions = MergeStringLists(outcomes.SelectMany(o => o.Result?.Suggestions ?? Array.Empty<string>()));
        var corrections = MergeStringLists(outcomes.SelectMany(o => o.Result?.Corrections ?? Array.Empty<string>()));
        var infoboxes = MergeInfoboxes(outcomes.SelectMany(o => o.Result?.Infoboxes ?? Array.Empty<SearchResult>()));
        var answers = MergeAnswers(outcomes.SelectMany(o => o.Result?.Answers ?? Array.Empty<SearchAnswer>()));

        _logger.Information(
            "Search completed in {ElapsedMs}ms. Got {Count} results from {EngineCount} engines ({FailedCount} unresponsive).",
            sw.ElapsedMilliseconds, ordered.Count, selected.Count, outcomes.Count(o => !o.Succeeded));

        return new SearchResultList
        {
            Results = ordered,
            Suggestions = suggestions,
            Corrections = corrections,
            Infoboxes = infoboxes,
            Answers = answers,
            TotalResults = reportedTotal ?? merged.Count,
            SupportsPaging = outcomes.Any(o => o.Succeeded && o.Engine.SupportsPaging),
            EngineTimings = outcomes.Where(o => o.Timing.HasValue).Select(o => o.Timing!.Value).ToList(),
            UnresponsiveEngines = outcomes.SelectMany(o => o.Unresponsive).ToList(),
        };
    }

    /// <summary>
    /// Selects the registered engines that match the query categories and engine list
    /// and are able to handle the query parameters.
    /// </summary>
    private List<EngineSlot> SelectEngines(SearchQuery query)
    {
        IReadOnlyCollection<SearchCategory> categories = query.Categories is { Count: > 0 }
            ? query.Categories
            : [query.Category];

        // SearchCategory.All is a query-time selector, never a category an engine declares.
        var allCategories = categories.Contains(SearchCategory.All);

        HashSet<string>? names = null;
        if (query.Engines is not null)
        {
            names = new HashSet<string>(
                query.Engines.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }

        List<EngineSlot> slots;
        lock (_gate)
        {
            slots = _slots.Values.ToList();
        }

        var selected = new List<EngineSlot>(slots.Count);
        foreach (var slot in slots)
        {
            var engine = slot.Engine;
            if (!engine.Enabled)
            {
                continue;
            }
            if (names is not null && !names.Contains(engine.Name))
            {
                continue;
            }
            if (!engine.IsApiKeysProvided)
            {
                _logger.Debug("Engine {Engine} skipped: API keys are not configured.", engine.Name);
                continue;
            }
            if (!allCategories && !SupportsAnyCategory(engine, categories))
            {
                continue;
            }
            if (!CanHandle(engine, query))
            {
                _logger.Debug("Engine {Engine} skipped: query is not supported (page {Page}, time range {TimeRange}).",
                    engine.Name, query.Page, query.TimeRange);
                continue;
            }
            selected.Add(slot);
        }

        return selected;
    }

    /// <summary>
    /// Checks whether the engine declares at least one of the requested categories.
    /// </summary>
    private static bool SupportsAnyCategory(ISearchEngine engine, IEnumerable<SearchCategory> categories)
    {
        foreach (var category in categories)
        {
            if (engine.SupportedCategories.Contains(category))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks the query parameters an engine cannot be asked for: the engine would be skipped
    /// by SearXNG's <c>get_params()</c> instead of returning an error.
    /// </summary>
    private static bool CanHandle(ISearchEngine engine, SearchQuery query)
    {
        if (query.Page > 1 && !engine.SupportsPaging)
        {
            return false;
        }
        if (engine.MaxPages > 0 && query.Page > engine.MaxPages)
        {
            return false;
        }
        if (query.TimeRange.HasValue && !engine.SupportsTimeRange)
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Executes a search on a single engine with its own timeout, respecting the engine's
    /// suspension state and recording timings and errors.
    /// Based on SearXNG's <c>OnlineProcessor.search()</c> method.
    /// </summary>
    private async Task<EngineOutcome> ExecuteEngineSearchAsync(
        EngineSlot slot,
        SearchQuery query,
        CancellationToken outerCt,
        CancellationToken searchCt)
    {
        var engine = slot.Engine;

        if (slot.IsSuspended)
        {
            var reason = slot.SuspendReason;
            _logger.Debug("Engine {Engine} is suspended ({Reason}), skipping.", engine.Name, reason);
            return new EngineOutcome
            {
                Engine = engine,
                Unresponsive = [new UnresponsiveEngineInfo(engine.Name, reason, true)],
            };
        }

        var engineQuery = query.NormalizedFor(engine);
        var engineTimeout = engine.Timeout > 0 ? TimeSpan.FromSeconds(engine.Timeout) : _defaultEngineTimeout;
        var sw = Stopwatch.StartNew();

        // Cancel the real request on timeout; WaitAsync covers engines that ignore the token.
        using var engineCts = CancellationTokenSource.CreateLinkedTokenSource(searchCt);
        engineCts.CancelAfter(engineTimeout);

        Task<SearchResultList>? searchTask = null;
        try
        {
            searchTask = engine.SearchAsync(engineQuery, engineCts.Token);
            var result = await searchTask.WaitAsync(engineTimeout, engineCts.Token).ConfigureAwait(false);
            outerCt.ThrowIfCancellationRequested();
            sw.Stop();

            return CompleteOutcome(slot, result, query, sw.Elapsed);
        }
        catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
        {
            ObserveFaults(searchTask);
            throw;
        }
        catch (OperationCanceledException)
        {
            ObserveFaults(searchTask);
            sw.Stop();
            // The overall query timeout cancels the shared token; only an engine-local cancellation is the engine's fault.
            return TimeoutOutcome(slot, sw.Elapsed, perEngineTimeout: !searchCt.IsCancellationRequested);
        }
        catch (TimeoutException)
        {
            ObserveFaults(searchTask);
            sw.Stop();
            return TimeoutOutcome(slot, sw.Elapsed, perEngineTimeout: true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.Error(ex, "Engine {Engine} failed after {ElapsedMs}ms", engine.Name, sw.ElapsedMilliseconds);
            return new EngineOutcome
            {
                Engine = engine,
                Unresponsive = [new UnresponsiveEngineInfo(engine.Name, ex.GetType().Name, false)],
                Timing = new EngineTiming(engine.Name, sw.Elapsed.TotalMilliseconds, 0),
            };
        }
    }

    /// <summary>
    /// Turns a returned engine result into an outcome: keeps the engine's own error reports,
    /// suspends the engine when it asked for it and caps the results by <see cref="SearchQuery.MaxResults"/>.
    /// </summary>
    private EngineOutcome CompleteOutcome(EngineSlot slot, SearchResultList result, SearchQuery query, TimeSpan elapsed)
    {
        var engine = slot.Engine;
        var timing = new EngineTiming(engine.Name, elapsed.TotalMilliseconds, 0);

        // Engines report errors without their own name; the manager owns the identity.
        var unresponsive = result.UnresponsiveEngines
            .Select(info => new UnresponsiveEngineInfo(engine.Name, info.ErrorType, info.IsSuspended))
            .ToList();

        if (unresponsive.Count > 0)
        {
            foreach (var info in unresponsive)
            {
                if (info.IsSuspended)
                {
                    slot.Suspend(info.ErrorType, BanTimeOnFail, MaxBanTimeOnFail);
                    _logger.Warning("Engine {Engine} reported {Error} and is suspended.", engine.Name, info.ErrorType);
                }
                else
                {
                    _logger.Warning("Engine {Engine} reported {Error}.", engine.Name, info.ErrorType);
                }
            }
        }
        else
        {
            slot.Resume();
        }

        IReadOnlyList<SearchResult> results = result.Results;
        if (query.MaxResults > 0 && results.Count > query.MaxResults)
        {
            results = results.Take(query.MaxResults).ToArray();
        }

        _logger.Debug("Engine {Engine} returned {Count} results in {ElapsedMs}ms",
            engine.Name, results.Count, elapsed.TotalMilliseconds);

        return new EngineOutcome
        {
            Engine = engine,
            Result = result,
            Results = results,
            Unresponsive = unresponsive,
            Timing = timing,
        };
    }

    /// <summary>
    /// Creates an outcome for an engine that ran out of time and suspends it when the timeout was its own.
    /// </summary>
    private EngineOutcome TimeoutOutcome(EngineSlot slot, TimeSpan elapsed, bool perEngineTimeout)
    {
        var engine = slot.Engine;

        if (perEngineTimeout)
        {
            slot.Suspend("timeout", BanTimeOnFail, MaxBanTimeOnFail);
            _logger.Warning("Engine {Engine} timed out after {ElapsedMs}ms and is suspended.",
                engine.Name, elapsed.TotalMilliseconds);
        }
        else
        {
            _logger.Debug("Engine {Engine} did not finish before the query timeout ({ElapsedMs}ms).",
                engine.Name, elapsed.TotalMilliseconds);
        }

        return new EngineOutcome
        {
            Engine = engine,
            Unresponsive = [new UnresponsiveEngineInfo(engine.Name, "timeout", perEngineTimeout)],
            Timing = new EngineTiming(engine.Name, elapsed.TotalMilliseconds, 0),
        };
    }

    /// <summary>
    /// Marks the faulted task observed so a timed-out engine cannot raise an unobserved exception later.
    /// </summary>
    private static void ObserveFaults(Task? task)
    {
        task?.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Merges results from multiple engines, deduplicating by the result key and scoring
    /// every merged result the way SearXNG's <c>ResultContainer.close()</c> does.
    /// </summary>
    private static List<SearchResult> MergeResults(List<EngineOutcome> outcomes, Dictionary<string, double> weights)
    {
        var map = new Dictionary<string, MergedResult>(StringComparer.OrdinalIgnoreCase);

        foreach (var outcome in outcomes)
        {
            var results = outcome.Results;
            for (var i = 0; i < results.Count; i++)
            {
                var result = results[i];
                var position = result.Position > 0 ? result.Position : i + 1;
                var key = result.GetDeduplicationKey();

                if (map.TryGetValue(key, out var merged))
                {
                    MergeInto(merged.Result, result);
                    merged.Positions.Add((outcome.Engine.Name, position));
                    merged.Result.Engines.Add(outcome.Engine.Name);
                }
                else
                {
                    result.Engines.Add(outcome.Engine.Name);
                    merged = new MergedResult(result);
                    merged.Positions.Add((outcome.Engine.Name, position));
                    map[key] = merged;
                }
            }
        }

        foreach (var merged in map.Values)
        {
            merged.Result.Score = CalculateScore(merged, weights);
        }

        return map.Values
            .Select(merged => merged.Result)
            .OrderByDescending(result => result.Score)
            .ToList();
    }

    /// <summary>
    /// Merges the duplicate fields of <paramref name="other"/> into <paramref name="origin"/>:
    /// the longer text wins and https is preferred over http, the same as SearXNG's <c>merge_two_main_results()</c>.
    /// </summary>
    private static void MergeInto(SearchResult origin, SearchResult other)
    {
        if (other.Content.Length > origin.Content.Length)
        {
            origin.Content = other.Content;
        }
        if (other.Title.Length > origin.Title.Length)
        {
            origin.Title = other.Title;
        }

        if (Uri.TryCreate(origin.Url, UriKind.Absolute, out var originUri) &&
            Uri.TryCreate(other.Url, UriKind.Absolute, out var otherUri) &&
            !originUri.Scheme.EndsWith('s') && otherUri.Scheme.EndsWith('s'))
        {
            origin.Url = other.Url;
        }
    }

    /// <summary>
    /// Scores a merged result: the weight of its engines, the number of hits and the positions
    /// they were found on, so an early hit in a heavy engine ranks higher.
    /// Mirrors SearXNG's <c>calculate_score()</c>.
    /// </summary>
    private static double CalculateScore(MergedResult merged, Dictionary<string, double> weights)
    {
        var weight = 1.0;
        foreach (var (engine, _) in merged.Positions)
        {
            weight *= weights.TryGetValue(engine, out var engineWeight) ? engineWeight : 1.0;
        }

        var score = 0.0;
        foreach (var (_, position) in merged.Positions)
        {
            score += weight / Math.Max(1, position);
        }

        return score * merged.Positions.Count;
    }

    /// <summary>
    /// Groups scored results by category, template and media presence so one engine's block
    /// does not flood the top of the list. Mirrors SearXNG's <c>ResultContainer.get_ordered_results()</c>.
    /// </summary>
    private static List<SearchResult> OrderResults(List<SearchResult> scored)
    {
        const int maxGroupCount = 8;
        const int maxGroupDistance = 20;

        var grouped = new List<SearchResult>(scored.Count);
        var groups = new Dictionary<string, GroupState>();

        foreach (var result in scored)
        {
            var hasMedia = !string.IsNullOrEmpty(result.Thumbnail) || !string.IsNullOrEmpty(result.ImgSrc);
            var key = $"{result.Category}:{result.Template}:{(hasMedia ? "img" : string.Empty)}";

            if (groups.TryGetValue(key, out var group) &&
                group.Count > 0 &&
                grouped.Count - group.Index < maxGroupDistance)
            {
                var index = group.Index;
                grouped.Insert(index, result);
                foreach (var other in groups.Values)
                {
                    if (other.Index >= index)
                    {
                        other.Index++;
                    }
                }
                group.Count--;
            }
            else
            {
                grouped.Add(result);
                groups[key] = new GroupState { Index = grouped.Count, Count = maxGroupCount };
            }
        }

        return grouped;
    }

    /// <summary>
    /// Merges infoboxes by URL (or title when there is no URL), keeping the variants with media first.
    /// Mirrors SearXNG's <c>ResultContainer._merge_infobox()</c>.
    /// </summary>
    private static List<SearchResult> MergeInfoboxes(IEnumerable<SearchResult> infoboxes)
    {
        var ordered = infoboxes
            .OrderBy(infobox => string.IsNullOrEmpty(infobox.ImgSrc) && string.IsNullOrEmpty(infobox.Thumbnail))
            .ToList();

        var seen = new Dictionary<string, SearchResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var infobox in ordered)
        {
            var key = !string.IsNullOrEmpty(infobox.Url) ? infobox.Url : infobox.Title;
            if (seen.TryGetValue(key, out var existing))
            {
                MergeInto(existing, infobox);
            }
            else
            {
                seen[key] = infobox;
            }
        }

        return seen.Values.ToList();
    }

    /// <summary>
    /// Deduplicates answers by their text and URL.
    /// </summary>
    private static List<SearchAnswer> MergeAnswers(IEnumerable<SearchAnswer> answers)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SearchAnswer>();
        foreach (var answer in answers)
        {
            var key = string.IsNullOrEmpty(answer.Url) ? answer.Answer : $"{answer.Answer}|{answer.Url}";
            if (seen.Add(key))
            {
                result.Add(answer);
            }
        }
        return result;
    }

    /// <summary>
    /// Merges multiple string lists into one, removing duplicates while preserving order.
    /// </summary>
    private static List<string> MergeStringLists(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var item in items)
        {
            if (seen.Add(item))
            {
                result.Add(item);
            }
        }
        return result;
    }

    /// <summary>
    /// Creates an empty result list.
    /// </summary>
    private static SearchResultList CreateEmptyResult()
    {
        return new SearchResultList
        {
            Results = Array.Empty<SearchResult>(),
        };
    }

    /// <summary>
    /// The search result list returned by a single engine together with its errors and timing.
    /// </summary>
    private sealed class EngineOutcome
    {
        /// <summary>
        /// The engine that produced the outcome.
        /// </summary>
        public required ISearchEngine Engine { get; init; }

        /// <summary>
        /// The raw engine result; null when the engine failed or was skipped.
        /// </summary>
        public SearchResultList? Result { get; init; }

        /// <summary>
        /// The main results of the engine already capped by the per-engine limit.
        /// </summary>
        public IReadOnlyList<SearchResult> Results { get; init; } = [];

        /// <summary>
        /// Errors reported by the engine or detected by the manager.
        /// </summary>
        public IReadOnlyList<UnresponsiveEngineInfo> Unresponsive { get; init; } = [];

        /// <summary>
        /// How long the engine took to answer.
        /// </summary>
        public EngineTiming? Timing { get; init; }

        /// <summary>
        /// Whether the engine answered without reporting an error.
        /// </summary>
        public bool Succeeded => Unresponsive.Count == 0 && Result is not null;
    }

    /// <summary>
    /// A merged result together with every (engine, position) hit that produced it.
    /// </summary>
    private sealed class MergedResult(SearchResult result)
    {
        /// <summary>
        /// The first seen instance of the result, mutated during merging.
        /// </summary>
        public SearchResult Result { get; } = result;

        /// <summary>
        /// Every engine that returned the result and the position it was on.
        /// </summary>
        public List<(string Engine, int Position)> Positions { get; private set; } = [];
    }

    /// <summary>
    /// The insertion point and remaining capacity of a result group during ordering.
    /// </summary>
    private sealed class GroupState
    {
        /// <summary>
        /// The index in the ordered list where the next result of the group is inserted.
        /// </summary>
        public int Index { get; set; }

        /// <summary>
        /// How many more results the group may absorb.
        /// </summary>
        public int Count { get; set; }
    }
}
