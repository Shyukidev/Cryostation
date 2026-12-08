namespace Launcher.Infrastructure.Tests;

/// <summary>
/// Some tests check behaviour that exists only for a standard (non-administrator) user: the
/// launcher refuses to start a game while elevated, and folders an administrator creates are
/// owned by the Administrators group rather than the current user. Hosted Windows CI runners run
/// elevated, so those tests are skipped there and still run on a normal developer account. The
/// elevated refusal itself is covered by tests with a fake elevation source.
/// </summary>
internal static class NonElevated
{
    public static void Require(string reason) =>
        Assert.SkipWhen(Environment.IsPrivilegedProcess, $"Needs a non-administrator account: {reason}");
}
