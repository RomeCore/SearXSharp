namespace SearXSharp;

/// <summary>
/// A token registry backed by a delegate that builds the accessor of an engine.
/// </summary>
public sealed class DirectDelegateTokenRegistry(Func<string, ITokenAccessor> provider) : ITokenRegistry
{
    private readonly Func<string, ITokenAccessor> _provider = provider ?? throw new ArgumentNullException(nameof(provider));

    /// <inheritdoc />
    /// <remarks>
    /// The delegate is called on every <see cref="GetAccessorFor"/> call; a <c>null</c> result
    /// falls back to <see cref="EmptyTokenAccessor"/>.
    /// </remarks>
    public ITokenAccessor GetAccessorFor(string engineName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineName);
        return _provider(engineName) ?? EmptyTokenAccessor.Instance;
    }
}
