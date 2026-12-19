namespace SearXSharp;

/// <summary>
/// A token accessor that reads the token from an environment variable on every call,
/// so a variable set or changed while the process is running is picked up.
/// </summary>
public sealed class EnvironmentTokenAccessor : ITokenAccessor
{
    /// <summary>
    /// Initializes a new accessor for the given environment variable.
    /// </summary>
    /// <param name="variableName">The name of the environment variable holding the token.</param>
    public EnvironmentTokenAccessor(string variableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variableName);
        VariableName = variableName;
    }

    /// <summary>
    /// The name of the environment variable the token is read from.
    /// </summary>
    public string VariableName { get; }

    /// <inheritdoc />
    public string? GetToken() => Environment.GetEnvironmentVariable(VariableName);
}
