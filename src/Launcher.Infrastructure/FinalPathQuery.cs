namespace Launcher.Infrastructure;

/// <summary>
/// The buffer loop around <c>GetFinalPathNameByHandleW</c>, shared by the launch, disc image and
/// diagnostics code (q75). The query fills the buffer and returns the path length without the
/// terminator, or the size it needs (with the terminator) when the buffer is too small, or 0 on
/// failure. The buffer grows to the requested size, but a path that keeps growing between calls (a
/// rename race) is not chased forever: after <see cref="MaxPasses"/> passes the answer is null, and
/// every caller treats null as "cannot be resolved" and refuses.
/// </summary>
internal static class FinalPathQuery
{
    /// <summary>Passes before the loop gives up.</summary>
    internal const int MaxPasses = 3;

    /// <summary>The longest answer accepted, in UTF-16 code units (a 32,767-character path plus the terminator).</summary>
    internal const uint MaxLength = 32_768;

    private const uint InitialSize = 512;

    internal static string? Read(Func<char[], uint> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var size = InitialSize;
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            var buffer = new char[size];
            var length = query(buffer);
            if (length == 0 || length > MaxLength)
            {
                return null;
            }

            if (length < size)
            {
                return new string(buffer, 0, (int)length);
            }

            size = length + 1;
        }

        return null;
    }
}
