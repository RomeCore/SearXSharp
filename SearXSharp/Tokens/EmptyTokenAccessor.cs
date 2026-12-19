namespace SearXSharp;

/// <summary>
/// A token accessor that never has a token.
/// </summary>
public sealed class EmptyTokenAccessor : ITokenAccessor
{
    /// <summary>
    /// The shared instance; the accessor is stateless.
    /// </summary>
    public static EmptyTokenAccessor Instance { get; } = new();

    /// <inheritdoc />
    public string? GetToken() => null;
}
