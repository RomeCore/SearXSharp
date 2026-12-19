namespace SearXSharp;

/// <summary>
/// Resolves the token accessor of an engine by its name.
/// Mirrors SearXNG's per-engine <c>api_key</c> lookup from settings.
/// </summary>
public interface ITokenRegistry
{
    /// <summary>
    /// Gets the token accessor for the named engine.
    /// Never returns <c>null</c>: an engine without a configured key gets an accessor
    /// whose <see cref="ITokenAccessor.GetToken"/> returns <c>null</c>.
    /// </summary>
    /// <param name="engineName">The engine name (<see cref="ISearchEngine.Name"/>).</param>
    ITokenAccessor GetAccessorFor(string engineName);
}
