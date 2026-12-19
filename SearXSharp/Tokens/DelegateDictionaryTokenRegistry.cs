namespace SearXSharp;

/// <summary>
/// A token registry backed by a dictionary of engine name to token-providing delegate.
/// The dictionary is held by reference and read on every call, so entries added later are picked up.
/// </summary>
public sealed class DelegateDictionaryTokenRegistry(IReadOnlyDictionary<string, Func<string?>> providers) : ITokenRegistry
{
    private readonly IReadOnlyDictionary<string, Func<string?>> _providers = providers ?? throw new ArgumentNullException(nameof(providers));

    /// <inheritdoc />
    /// <remarks>
    /// The returned accessor looks the engine up in the dictionary and calls its delegate
    /// on every <see cref="ITokenAccessor.GetToken"/> call, returning <c>null</c> while the engine has no entry.
    /// </remarks>
    public ITokenAccessor GetAccessorFor(string engineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineName);
        return new DelegateTokenAccessor(() =>
            _providers.TryGetValue(engineName, out var provider) ? provider() : null);
    }
}
