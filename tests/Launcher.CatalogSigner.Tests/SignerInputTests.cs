using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Catalog;

namespace Launcher.CatalogSigner.Tests;

/// <summary>
/// q89 L3 and the q89 info finding: a --catalog that cannot be measured is refused without
/// signing, and --published may not name the catalog being signed or verified, by path or by file
/// identity.
/// </summary>
public sealed class SignerInputTests : IDisposable
{
    private const string KeyId = "signer-test-2";
    private const string Passphrase = "throwaway-test-passphrase";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cryostation-signer-input-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _keyPath;
    private readonly string _catalogPath;
    private readonly string _signaturePath;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private int _passphraseRequests;

    public SignerInputTests()
    {
        Directory.CreateDirectory(_directory);
        _keyPath = Path.Combine(_directory, "throwaway-key.pem");
        _catalogPath = Path.Combine(_directory, "catalog.json");
        _signaturePath = Path.Combine(_directory, "out.sig");
        File.WriteAllText(
            _keyPath,
            _key.ExportEncryptedPkcs8PrivateKeyPem(
                Passphrase,
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        File.WriteAllBytes(_catalogPath, Catalog(41));
    }

    [Fact]
    public async Task Sign_refuses_a_catalog_that_cannot_be_measured_and_writes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Named pipe paths are Windows-only.");
        var name = "cryostation-signer-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

        var exit = Program.Run(
            ["sign", "--catalog", @"\\.\pipe\" + name, "--key", _keyPath, "--key-id", KeyId, "--out", _signaturePath, "--no-published-check"],
            _output,
            _error,
            ReadPassphrase,
            TrustRoots);

        Assert.Equal(Program.Failure, exit);
        Assert.StartsWith("error: ", _error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
        // The signer connected to the pipe, so the refusal came from measuring it, not from opening it.
        await connected.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Verify_refuses_a_catalog_that_cannot_be_measured()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Named pipe paths are Windows-only.");
        var name = "cryostation-signer-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _ = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

        var exit = Program.Run(
            ["verify", "--catalog", @"\\.\pipe\" + name, "--key-id", KeyId, "--public-key", PublicKey, "--signature", _signaturePath],
            _output,
            _error,
            (_, _) => throw new InvalidOperationException("verify must not ask for a passphrase"),
            TrustRoots);

        Assert.Equal(Program.Failure, exit);
        Assert.StartsWith("error: ", _error.ToString(), StringComparison.Ordinal);
    }

    // Security review 2026-12-07 (M1): the launcher refuses a signature whose revision is above its
    // issue time in Unix seconds, so the signer refuses to make one, before asking for the passphrase.
    [Theory]
    [InlineData(9_007_199_254_740_991L)]
    [InlineData(-1L)]
    public void Sign_refuses_a_revision_above_the_current_unix_time_and_writes_nothing(long revision)
    {
        // -1 stands for "one hour from now in Unix seconds", which is above the issue time.
        var refused = revision > 0 ? revision : DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        File.WriteAllBytes(_catalogPath, Catalog(refused));

        var exit = RunSign();

        Assert.Equal(Program.Failure, exit);
        Assert.Contains("refusing to sign", _error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Unix seconds", _error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
    }

    [Fact]
    public void Sign_accepts_a_revision_of_the_current_unix_time_or_lower()
    {
        File.WriteAllBytes(_catalogPath, Catalog(DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()));

        Assert.Equal(0, RunSign());
        Assert.True(File.Exists(_signaturePath));
    }

    public static TheoryData<string> SamePathSpellings => new()
    {
        "same",
        "upper",
        "dotdot",
        "relative"
    };

    [Theory]
    [MemberData(nameof(SamePathSpellings))]
    public void Sign_refuses_published_naming_the_catalog_by_another_spelling(string spelling)
    {
        var published = Spell(spelling);

        var exit = RunSign("--published", published);

        AssertSameFileRefused(exit);
    }

    [Fact]
    public void Sign_refuses_published_that_is_a_hard_link_to_the_catalog()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var link = Path.Combine(_directory, "published-link.json");
        CreateHardLink(link, _catalogPath);
        Assert.NotEqual(Path.GetFullPath(link), Path.GetFullPath(_catalogPath), StringComparer.OrdinalIgnoreCase);

        var exit = RunSign("--published", link);

        AssertSameFileRefused(exit);
    }

    [Fact]
    public void Verify_refuses_published_that_is_a_hard_link_to_the_catalog()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        Assert.Equal(0, RunSign());
        _error.GetStringBuilder().Clear();
        var link = Path.Combine(_directory, "published-link.json");
        CreateHardLink(link, _catalogPath);

        var exit = Program.Run(
            ["verify", "--catalog", _catalogPath, "--key-id", KeyId, "--public-key", PublicKey, "--signature", _signaturePath, "--published", link],
            _output,
            _error,
            (_, _) => throw new InvalidOperationException("verify must not ask for a passphrase"),
            TrustRoots);

        Assert.Equal(Program.Failure, exit);
        Assert.Contains("--published names the same file as --catalog", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Published catalog check", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_accepts_a_separate_copy_with_the_same_bytes()
    {
        var copy = Path.Combine(_directory, "published-copy.json");
        File.Copy(_catalogPath, copy);

        var exit = RunSign("--published", copy);

        Assert.Equal(0, exit);
        Assert.Contains("unchanged published catalog", _output.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(_signaturePath));
    }

    // q99 Low 4: without a file ID for both files the check fails closed instead of calling them different.

    [Fact]
    public void Identity_check_refuses_when_neither_file_id_can_be_read()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var copy = Path.Combine(_directory, "published-copy.json");
        File.Copy(_catalogPath, copy);

        var exception = Assert.Throws<IOException>(
            () => CatalogFileIdentity.AreSameFile(_catalogPath, copy, _ => new CatalogFileIdentity.FileIdentity(null, null)));

        Assert.Contains("--catalog and --published cannot be told apart", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was written.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Identity_check_refuses_when_the_two_files_have_no_kind_of_id_in_common()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var copy = Path.Combine(_directory, "published-copy.json");
        File.Copy(_catalogPath, copy);
        var first = true;

        // The first file offers only the 128-bit ID, the second only the 64-bit index: the two cannot be compared.
        Assert.Throws<IOException>(() => CatalogFileIdentity.AreSameFile(_catalogPath, copy, handle =>
        {
            var identity = CatalogFileIdentity.ReadIdentity(handle);
            var result = first ? identity with { Legacy = null } : identity with { Extended = null };
            first = false;
            return result;
        }));
    }

    [Fact]
    public void Identity_check_falls_back_to_the_64_bit_file_index()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var link = Path.Combine(_directory, "published-link.json");
        CreateHardLink(link, _catalogPath);
        var copy = Path.Combine(_directory, "published-copy.json");
        File.Copy(_catalogPath, copy);
        static CatalogFileIdentity.FileIdentity LegacyOnly(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
        {
            var legacy = CatalogFileIdentity.ReadLegacy(handle);
            Assert.NotNull(legacy);
            return new CatalogFileIdentity.FileIdentity(null, legacy);
        }

        Assert.True(CatalogFileIdentity.AreSameFile(_catalogPath, link, LegacyOnly));
        Assert.False(CatalogFileIdentity.AreSameFile(_catalogPath, copy, LegacyOnly));
    }

    // q100 L5: when both paths exist but one cannot be opened, the check refuses instead of calling them different.

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Identity_check_refuses_when_one_of_two_hard_linked_paths_cannot_be_opened(bool failFirst)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var link = Path.Combine(_directory, "published-link.json");
        CreateHardLink(link, _catalogPath);
        var failing = failFirst ? _catalogPath : link;
        var opened = new List<string>();
        Microsoft.Win32.SafeHandles.SafeFileHandle? Open(string path, out string? reason)
        {
            opened.Add(path);
            if (path == failing)
            {
                reason = "injected open failure";
                return null;
            }

            return CatalogFileIdentity.TryOpen(path, out reason);
        }

        var exception = Assert.Throws<IOException>(
            () => CatalogFileIdentity.AreSameFile(_catalogPath, link, CatalogFileIdentity.ReadIdentity, Open));

        Assert.Equal([_catalogPath, link], opened);
        Assert.StartsWith(
            $"{(failFirst ? "--catalog" : "--published")} cannot be opened to check that --catalog and --published are different files (injected open failure)",
            exception.Message,
            StringComparison.Ordinal);
        Assert.EndsWith("Nothing was written.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Identity_check_leaves_a_missing_path_to_the_caller()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var missing = Path.Combine(_directory, "missing.json");

        Assert.False(CatalogFileIdentity.AreSameFile(_catalogPath, missing));
        Assert.False(CatalogFileIdentity.AreSameFile(missing, _catalogPath));
    }

    [Fact]
    public void Sign_refuses_before_the_passphrase_when_the_published_file_cannot_be_opened()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        var published = Path.Combine(_directory, "published-copy.json");
        File.Copy(_catalogPath, published);

        int exit;
        using (new FileStream(published, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // Held without any sharing, the file exists but cannot be opened for the identity check, so it could be
            // the catalog itself as far as the signer can tell.
            exit = RunSign("--published", published);
        }

        Assert.Equal(Program.Failure, exit);
        Assert.Contains(
            "error: --published cannot be opened to check that --catalog and --published are different files",
            _error.ToString(),
            StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
    }

    [Fact]
    public void Identity_check_reads_both_kinds_of_id_on_this_volume()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The file ID check is Windows-only.");
        using var handle = File.OpenHandle(_catalogPath);

        var identity = CatalogFileIdentity.ReadIdentity(handle);

        Assert.NotNull(identity.Extended);
        Assert.NotNull(identity.Legacy);
    }

    public void Dispose()
    {
        _key.Dispose();
        _output.Dispose();
        _error.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private string PublicKey => Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());

    /// <summary>The trust roots of a launcher built for these tests: only the throwaway key.</summary>
    private CatalogSigningKey[] TrustRoots => [new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo())];

    private string Spell(string spelling) => spelling switch
    {
        "same" => _catalogPath,
        "upper" => _catalogPath.ToUpperInvariant(),
        "dotdot" => Path.Combine(_directory, "sub", "..", "catalog.json"),
        _ => Path.GetRelativePath(Environment.CurrentDirectory, _catalogPath)
    };

    private void AssertSameFileRefused(int exit)
    {
        Assert.Equal(Program.Failure, exit);
        Assert.Contains("--published names the same file as --catalog", _error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
    }

    private string ReadPassphrase(string prompt, bool confirm)
    {
        _passphraseRequests++;
        return Passphrase;
    }

    private int RunSign(params string[] extra) =>
        Program.Run(
            // Without --published, the explicit waiver: these tests are about other input checks.
            ["sign", "--catalog", _catalogPath, "--key", _keyPath, "--key-id", KeyId, "--out", _signaturePath, .. extra,
                .. extra.Contains("--published") ? Array.Empty<string>() : ["--no-published-check"]],
            _output,
            _error,
            ReadPassphrase,
            TrustRoots);

    private static void CreateHardLink(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("fsutil.exe")
        {
            ArgumentList = { "hardlink", "create", link, target },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        process.WaitForExit();
        Assert.SkipUnless(process.ExitCode == 0 && File.Exists(link), "fsutil could not create a hard link here.");
    }

    private static byte[] Catalog(long revision)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "catalog.json")))!;
        root["revision"] = revision;
        var bytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        Assert.Equal(revision, CatalogDocumentReader.Read(bytes).Revision);
        return bytes;
    }
}
