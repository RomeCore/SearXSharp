using System.Diagnostics;

namespace SearXSharp;

/// <summary>
/// Holds a registered engine together with its ranking weight and failure state.
/// Mirrors SearXNG's <c>SuspendedStatus</c> from <c>searx/search/processors/abstract.py</c>.
/// </summary>
internal sealed class EngineSlot
{
    private readonly object _gate = new();
    private readonly double _ownWeight;
    private int _continuousErrors;
    private long _suspendUntil;
    private string _suspendReason = string.Empty;

    /// <summary>
    /// Initializes a new slot for the engine.
    /// </summary>
    public EngineSlot(ISearchEngine engine, double weight)
    {
        Engine = engine;
        _ownWeight = weight;
    }

    /// <summary>
    /// The engine instance registered in the manager.
    /// </summary>
    public ISearchEngine Engine { get; }

    /// <summary>
    /// The ranking weight of the engine's results; higher means more relevant.
    /// This is input weight combined with the engine's own weight.
    /// </summary>
    public double Weight => _ownWeight * Engine.Weight;

    /// <summary>
    /// The name of the engine, used as the registry key.
    /// </summary>
    public string Name => Engine.Name;

    /// <summary>
    /// Whether the engine is currently suspended because of recent failures.
    /// </summary>
    public bool IsSuspended
    {
        get
        {
            lock (_gate)
            {
                return IsSuspendedLocked();
            }
        }
    }

    /// <summary>
    /// The reason recorded for the current suspension, or an empty string when the engine is not suspended.
    /// </summary>
    public string SuspendReason
    {
        get
        {
            lock (_gate)
            {
                return IsSuspendedLocked() ? _suspendReason : string.Empty;
            }
        }
    }

    /// <summary>
    /// Suspends the engine with exponential backoff: the first failure bans it for <paramref name="banTime"/>,
    /// each consecutive failure doubles the ban up to <paramref name="maxBanTime"/>.
    /// </summary>
    public void Suspend(string reason, TimeSpan banTime, TimeSpan maxBanTime)
    {
        lock (_gate)
        {
            _continuousErrors++;
            var seconds = banTime.TotalSeconds * Math.Pow(2, _continuousErrors - 1);
            var duration = TimeSpan.FromSeconds(Math.Min(seconds, maxBanTime.TotalSeconds));
            if (duration <= TimeSpan.Zero)
            {
                duration = TimeSpan.FromSeconds(1);
            }

            _suspendUntil = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
            _suspendReason = reason;
        }
    }

    /// <summary>
    /// Clears the failure counter and lifts the suspension after a successful search.
    /// </summary>
    public void Resume()
    {
        lock (_gate)
        {
            _continuousErrors = 0;
            _suspendUntil = 0;
            _suspendReason = string.Empty;
        }
    }

    /// <summary>
    /// The suspension check without taking the lock; the caller must hold <see cref="_gate"/>.
    /// </summary>
    private bool IsSuspendedLocked()
    {
        return _suspendUntil != 0 && Stopwatch.GetTimestamp() < _suspendUntil;
    }
}
