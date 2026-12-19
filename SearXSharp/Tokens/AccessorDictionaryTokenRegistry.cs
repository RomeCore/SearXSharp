namespace SearXSharp;

/// <summary>
/// A token registry backed by a dictionary of engine name to token accessor.
/// The dictionary is held by reference and read on every call, so entries added later are picked up.
/// </summary>
public sealed class AccessorDictionaryTokenRegistry(IReadOnlyDictionary<string, ITokenAccessor> accessors) : ITokenRegistry
{
    private readonly IReadOnlyDictionary<string, ITokenAccessor> _accessors = accessors ?? throw new ArgumentNullException(nameof(accessors));

    /// <inheritdoc />
    /// <remarks>
    /// The returned accessor looks the engine up in the dictionary on every <see cref="ITokenAccessor.GetToken"/> call
    /// and returns <c>null</c> while the engine has no entry.
    /// </remarks>
    public ITokenAccessor GetAccessorFor(string engineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineName);
        return new DelegateTokenAccessor(() =>
            _accessors.TryGetValue(engineName, out var accessor) ? accessor.GetToken() : null);
    }
}
