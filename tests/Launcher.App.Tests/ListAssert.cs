using Launcher.App.Resources;

namespace Launcher.App.Tests;

/// <summary>
/// q97: a list inside a message (<see cref="AppStrings.Lines"/>) is always its last part, so no
/// sentence can end up on the last item's line.
/// </summary>
internal static class ListAssert
{
    /// <summary>
    /// Asserts that <paramref name="message"/> is one paragraph of sentences followed by exactly
    /// <paramref name="items"/> bullet lines, optionally closed by one "and n more" line, and
    /// nothing after them. Returns the sentences before the list.
    /// </summary>
    public static string ListIsLast(string message, int items, int? more = null)
    {
        var lines = message.Split('\n');
        Assert.Equal(items + (more is null ? 0 : 1), lines.Length - 1);
        var sentences = lines[0];
        Assert.DoesNotContain(AppStrings.ListBullet, sentences);

        var bulletPrefix = AppStrings.ListBulletText + " ";
        foreach (var line in lines.Skip(1).Take(items))
        {
            Assert.StartsWith(bulletPrefix, line, StringComparison.Ordinal);
            // An item never carries a sentence after it: it ends with the closing isolate of its path.
            Assert.EndsWith("\u2069", line, StringComparison.Ordinal);
        }

        if (more is { } count)
        {
            Assert.Equal(AppStrings.Format(AppStrings.ListMore, count), lines[^1]);
        }

        return sentences;
    }
}
