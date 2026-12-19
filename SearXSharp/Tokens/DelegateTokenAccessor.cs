namespace SearXSharp;

/// <summary>
/// A token accessor that calls a delegate on every <see cref="GetToken"/> call.
/// </summary>
public sealed class DelegateTokenAccessor(Func<string?> tokenProvider) : ITokenAccessor
{
    private readonly Func<string?> _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));

    /// <inheritdoc />
    public string? GetToken() => _tokenProvider();
}
