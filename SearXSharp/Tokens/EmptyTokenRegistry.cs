namespace SearXSharp;

/// <summary>
/// A token registry with no tokens at all.
/// </summary>
public sealed class EmptyTokenRegistry : ITokenRegistry
{
    /// <summary>
    /// The shared instance; the registry is stateless.
    /// </summary>
    public static EmptyTokenRegistry Instance { get; } = new();

    /// <inheritdoc />
    public ITokenAccessor GetAccessorFor(string engineName) => EmptyTokenAccessor.Instance;
}
