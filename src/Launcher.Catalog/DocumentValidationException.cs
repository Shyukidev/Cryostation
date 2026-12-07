namespace Launcher.Catalog;

/// <summary>A catalog or manifest document that violates its v1 format.</summary>
public sealed class DocumentValidationException : Exception
{
    public DocumentValidationException(string location, string reason, Exception? innerException = null)
        : base($"{location} {reason}.", innerException)
    {
        Location = location;
        Reason = reason;
    }

    /// <summary>A JSON-path-like location such as <c>$.mods[0].releases[1].packageSha256</c>.</summary>
    public string Location { get; }

    public string Reason { get; }
}
