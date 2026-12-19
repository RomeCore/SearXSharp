namespace SearXSharp;

/// <summary>
/// Provides the API token of a search engine that requires one.
/// Engines must treat a <c>null</c> token as "no key configured" and answer with an error or no results.
/// Based on SearXNG's engine <c>api_key</c> configuration.
/// </summary>
public interface ITokenAccessor
{
    /// <summary>
    /// Gets the current token, or <c>null</c> when the token is not configured.
    /// </summary>
    string? GetToken();
}
