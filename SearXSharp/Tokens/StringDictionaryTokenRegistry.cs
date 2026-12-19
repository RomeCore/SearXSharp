namespace SearXSharp;

/// <summary>
/// A token registry backed by a dictionary of engine name to token.
/// The dictionary is held by reference and read on every call, so entries added later are picked up.
/// </summary>
public sealed class StringDictionaryTokenRegistry(IReadOnlyDictionary<string, string> tokens) : ITokenRegistry
{
    private readonly IReadOnlyDictionary<string, string> _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));

    /// <inheritdoc />
    /// <remarks>
    /// The returned accessor reads the dictionary on every <see cref="ITokenAccessor.GetToken"/> call
    /// and returns <c>null</c> while the engine has no entry - it is not an <see cref="EmptyTokenAccessor"/>.
    /// </remarks>
    public ITokenAccessor GetAccessorFor(string engineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineName);
        return new DelegateTokenAccessor(() => _tokens.TryGetValue(engineName, out var token) ? token : null);
    }
}
