namespace SearXSharp;

/// <summary>
/// Convenience factory for every token accessor and token registry implementation.
/// </summary>
public static class TokenAccessor
{
    /// <summary>
    /// A shared accessor that never has a token.
    /// </summary>
    public static EmptyTokenAccessor EmptyAccessor { get; } = EmptyTokenAccessor.Instance;

    /// <summary>
    /// A shared registry with no tokens at all.
    /// </summary>
    public static EmptyTokenRegistry EmptyRegistry { get; } = EmptyTokenRegistry.Instance;

    /// <summary>
    /// Creates an accessor that reads the token from an environment variable.
    /// </summary>
    public static EnvironmentTokenAccessor CreateEnvironmentAccessor(string variableName)
        => new(variableName);

    /// <summary>
    /// Creates an accessor that always returns the same token.
    /// </summary>
    public static ConstantTokenAccessor CreateConstantAccessor(string token)
        => new(token);

    /// <summary>
    /// Creates an accessor that calls a delegate on every request for the token.
    /// </summary>
    public static DelegateTokenAccessor CreateDelegateAccessor(Func<string?> tokenProvider)
        => new(tokenProvider);

    /// <summary>
    /// Creates a registry backed by a dictionary of engine name to token.
    /// </summary>
    public static StringDictionaryTokenRegistry CreateStringDictionaryRegistry(IReadOnlyDictionary<string, string> tokens)
        => new(tokens);

    /// <summary>
    /// Creates a registry backed by a dictionary of engine name to token accessor.
    /// </summary>
    public static AccessorDictionaryTokenRegistry CreateAccessorDictionaryRegistry(IReadOnlyDictionary<string, ITokenAccessor> accessors)
        => new(accessors);

    /// <summary>
    /// Creates a registry backed by a dictionary of engine name to token-providing delegate.
    /// </summary>
    public static DelegateDictionaryTokenRegistry CreateDelegateDictionaryRegistry(IReadOnlyDictionary<string, Func<string?>> providers)
        => new(providers);

    /// <summary>
    /// Creates a registry backed by a single delegate returning the token of an engine name.
    /// </summary>
    public static DelegateTokenRegistry CreateDelegateRegistry(Func<string, string?> provider)
        => new(provider);

    /// <summary>
    /// Creates a registry backed by a delegate building the accessor of an engine.
    /// </summary>
    public static DirectDelegateTokenRegistry CreateDirectDelegateRegistry(Func<string, ITokenAccessor> provider)
        => new(provider);
}
