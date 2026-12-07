using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Launching;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// The real publisher check of <c>steam.exe</c> (ADR 0012, O7) against copies in a private scratch
/// folder: the unsigned test probe, a Microsoft-signed <c>dotnet.exe</c>, and a tampered copy of it.
/// Nothing is started. The check against the installed Steam client only opens and verifies it,
/// read-only, and is skipped when no Steam client is installed; it also shows that its chain root is
/// found in the machine-wide root store and that its real subject passes the publisher rule.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSteamClientPublisherVerifierTests : IDisposable
{
    private const string ProbeExecutable = "Launcher.TestProbe.exe";
    private readonly PrivateScratchDirectory _scratch = new();
    private readonly WindowsSteamClientPublisherVerifier _verifier = new();

    public void Dispose() => _scratch.Dispose();

    private static string SignedNonValveFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");

    private string CopyToScratch(string source, string name)
    {
        var target = Path.Combine(_scratch.Path, name);
        File.Copy(source, target);
        return target;
    }

    private SteamClientSignatureCheck Verify(string path, string? reportedPath = null)
    {
        // Opened like the planner holds steam.exe: read access, read sharing only.
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return _verifier.Verify(handle, reportedPath ?? path);
    }

    private string SignedCopy()
    {
        Assert.SkipUnless(File.Exists(SignedNonValveFile), "No dotnet.exe in Program Files to copy.");
        return CopyToScratch(SignedNonValveFile, "signed.exe");
    }

    [Fact]
    public void AnUnsignedExecutableIsReportedAsNotSigned()
    {
        var probe = CopyToScratch(Path.Combine(AppContext.BaseDirectory, ProbeExecutable), "steam.exe");

        Assert.Equal(SteamClientSignatureCheck.NotSigned, Verify(probe));
    }

    [Fact]
    public void AValidlySignedFileFromAnotherPublisherIsRefusedBecauseOfThePublisher()
    {
        var signed = SignedCopy();

        Assert.Equal(SteamClientSignatureCheck.OtherPublisher, Verify(signed));
    }

    [Fact]
    public void ATamperedCopyOfASignedFileIsNotTrusted()
    {
        var signed = SignedCopy();
        var bytes = File.ReadAllBytes(signed);
        // Past the PE headers and before the signature at the end: inside the signed image content.
        var offset = bytes.Length / 3;
        Assert.True(offset > 4096);
        bytes[offset] ^= 0xFF;
        File.WriteAllBytes(signed, bytes);

        Assert.Equal(SteamClientSignatureCheck.NotTrusted, Verify(signed));
    }

    [Fact]
    public void TheFileIsReadThroughTheHandleNotReopenedByPath()
    {
        var signed = SignedCopy();
        var unsigned = CopyToScratch(Path.Combine(AppContext.BaseDirectory, ProbeExecutable), "unsigned.exe");

        // The handle is the signed file, the path names the unsigned one: the result follows the handle.
        Assert.Equal(SteamClientSignatureCheck.OtherPublisher, Verify(signed, reportedPath: unsigned));
        // And the other way round.
        Assert.Equal(SteamClientSignatureCheck.NotSigned, Verify(unsigned, reportedPath: signed));
    }

    [Fact]
    public void AClosedHandleIsNotTrusted()
    {
        var signed = SignedCopy();
        var handle = File.OpenHandle(signed, FileMode.Open, FileAccess.Read, FileShare.Read);
        handle.Dispose();

        Assert.Equal(SteamClientSignatureCheck.NotTrusted, _verifier.Verify(handle, signed));
        Assert.Equal(SteamClientSignatureCheck.NotTrusted, _verifier.Verify(new SafeFileHandle(-1, ownsHandle: false), signed));
    }

    [Theory]
    [InlineData("CN=Valve Corp., O=Valve Corp., L=Bellevue, S=Washington, C=US", true)]
    [InlineData("CN=Valve Corp., OU=Steam, O=Valve Corp., L=Bellevue, S=Washington, C=US", true)]
    [InlineData("CN=Valve Corp., O=Valve Corp., S=Washington, C=US", true)]
    [InlineData("CN=Valve Corp., O=Valve Corp.", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., L=Bellevue, S=Washington, C=DE", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., L=Bellevue, C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., L=Bellevue, S=Washington", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., L=Bellevue, S=Oregon, C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., L=Bellevue, S=washington, C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., S=Washington, S=Washington, C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., S=Washington, C=US, C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., S=Washington + C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp. Evil, C=US", false)]
    [InlineData("CN=Valve Corp. Evil, O=Valve Corp., C=US", false)]
    [InlineData("CN=Valve Corp, O=Valve Corp., C=US", false)]
    [InlineData("CN=valve corp., O=valve corp., C=US", false)]
    [InlineData("CN=Valve Corp., C=US", false)]
    [InlineData("O=Valve Corp., C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., O=Other, C=US", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp., O=Valve Corp.", false)]
    [InlineData("CN=Valve Corp., O=Valve Corp. + OU=Steam, C=US", false)]
    [InlineData("CN=Evil, OU=Valve Corp., O=Evil, L=Valve Corp.", false)]
    [InlineData("CN=\"Valve Corp., O=Valve Corp.\", O=Evil", false)]
    [InlineData("CN=Microsoft Corporation, O=Microsoft Corporation, C=US", false)]
    public void ThePublisherRuleParsesTheSubjectInsteadOfMatchingText(string subject, bool expected)
    {
        Assert.Equal(expected, WindowsSteamClientPublisherVerifier.IsValvePublisher(new X500DistinguishedName(subject)));
    }

    [Fact]
    public void TheCheckRefusesMd2AndMd4AndNeverRevokesOrRetrievesOverTheNetwork()
    {
        const uint disableMd2Md4 = 0x2000;
        const uint revocationCheckNone = 0x10;
        const uint cacheOnlyUrlRetrieval = 0x1000;

        Assert.Equal(disableMd2Md4, WindowsSteamClientPublisherVerifier.VerificationProviderFlags & disableMd2Md4);
        Assert.Equal(revocationCheckNone, WindowsSteamClientPublisherVerifier.VerificationProviderFlags & revocationCheckNone);
        Assert.Equal(cacheOnlyUrlRetrieval, WindowsSteamClientPublisherVerifier.VerificationProviderFlags & cacheOnlyUrlRetrieval);
    }

    /// <summary>
    /// Read-only: the installed Steam client is located with the launcher's own locator and checked by
    /// the real planner (which opens it with read access and read sharing only and verifies the
    /// signature through that handle); the plan is disposed without starting anything.
    /// </summary>
    [Fact]
    public void TheInstalledSteamClientIsAcceptedWithoutBeingStarted()
    {
        var roots = new WindowsSteamRootLocator().FindRoots().Roots;
        Assert.SkipUnless(
            roots.Any(root => File.Exists(Path.Combine(root, WindowsSteamClientPlanner.ClientFileName))),
            "No Steam client is installed on this machine.");
        var planner = new WindowsSteamClientPlanner(new WindowsSteamRootLocator(), _verifier);

        GameLaunchPlan plan;
        try
        {
            plan = planner.Plan("1092790", []);
        }
        catch (GameLaunchException exception) when (exception.Error == GameLaunchError.SteamBusy)
        {
            Assert.Skip("The Steam client is being updated; try again.");
            throw;
        }

        using (plan)
        {
            Assert.Equal(WindowsSteamClientPlanner.ClientFileName, Path.GetFileName(plan.ResolvedExecutablePath), ignoreCase: true);
        }
    }
}
