namespace SearXSharp;

/// <summary>
/// A token accessor that always returns the same token.
/// </summary>
public sealed class ConstantTokenAccessor(string token) : ITokenAccessor
{
    /// <summary>
    /// The token returned on every call.
    /// </summary>
    public string Token { get; } = token;

    /// <inheritdoc />
    public string? GetToken() => Token;
}
