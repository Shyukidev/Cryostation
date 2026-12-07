using Launcher.Catalog;

namespace Launcher.CatalogSigner;

/// <summary>
/// Compares a catalog with the copy that is currently published, using the launcher's own
/// rollback rule (see <c>docs/CATALOG_FORMAT.md</c>, rollback protection): a launcher that
/// accepted the published revision refuses a lower revision, and refuses the same revision
/// unless the document is byte-for-byte identical (a re-sign of the unchanged catalog).
/// </summary>
internal static class PublishedRevisionCheck
{
    /// <summary>Reads a catalog file with the launcher's document size limit before parsing it.</summary>
    public static byte[] ReadCatalogFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > CatalogLimits.MaxDocumentBytes)
        {
            throw new InvalidDataException(
                $"{path} exceeds the {CatalogLimits.MaxDocumentBytes}-byte catalog document limit.");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// Returns true only when <paramref name="catalog"/> supersedes the published catalog at
    /// <paramref name="publishedPath"/>. A published file that cannot be read or is not a valid
    /// catalog v1 document is a failure, never a pass.
    /// </summary>
    public static bool Supersedes(byte[] catalog, long revision, string publishedPath, out string message)
    {
        byte[] published;
        try
        {
            published = ReadCatalogFile(publishedPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            message = $"the published catalog could not be read: {exception.Message}";
            return false;
        }

        if (!CatalogDocumentReader.TryRead(published, out var snapshot, out var error))
        {
            message = $"the published catalog is not a valid catalog: {error!.Message}";
            return false;
        }

        var publishedRevision = snapshot!.Revision;
        if (revision > publishedRevision)
        {
            message = $"revision {revision} supersedes the published revision {publishedRevision}.";
            return true;
        }

        if (revision == publishedRevision && catalog.AsSpan().SequenceEqual(published))
        {
            message = $"revision {revision} is the unchanged published catalog; it is re-signed.";
            return true;
        }

        message = revision == publishedRevision
            ? $"revision {revision} equals the published revision but the catalog changed; launchers that accepted the published catalog would refuse it. Raise the revision above {publishedRevision}."
            : $"revision {revision} is lower than the published revision {publishedRevision}; launchers that accepted the published catalog would refuse it. Raise the revision above {publishedRevision}.";
        return false;
    }
}
