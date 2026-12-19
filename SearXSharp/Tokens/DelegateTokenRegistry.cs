namespace SearXSharp;

/// <summary>
/// A token registry backed by a single delegate that returns the token of an engine name.
/// </summary>
public sealed class DelegateTokenRegistry(Func<string, string?> provider) : ITokenRegistry
{
    private readonly Func<string, string?> _provider = provider ?? throw new ArgumentNullException(nameof(provider));

    /// <inheritdoc />
    /// <remarks>
    /// The returned accessor calls the delegate on every <see cref="ITokenAccessor.GetToken"/> call.
    /// </remarks>
    public ITokenAccessor GetAccessorFor(string engineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineName);
        return new DelegateTokenAccessor(() => _provider(engineName));
    }
}
