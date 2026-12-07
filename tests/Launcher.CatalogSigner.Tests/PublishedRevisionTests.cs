using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Catalog;

namespace Launcher.CatalogSigner.Tests;

/// <summary>
/// Runs the signer's <c>sign</c> and <c>verify</c> commands in-process against a throwaway key
/// in a temporary directory, with and without <c>--published</c>.
/// </summary>
public sealed class PublishedRevisionTests : IDisposable
{
    private const string KeyId = "signer-test-1";
    private const string Passphrase = "throwaway-test-passphrase";
    private const long PublishedRevision = 40;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cryostation-signer-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _keyPath;
    private readonly string _publishedPath;
    private readonly string _catalogPath;
    private readonly string _signaturePath;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private int _passphraseRequests;

    public PublishedRevisionTests()
    {
        Directory.CreateDirectory(_directory);
        _keyPath = Path.Combine(_directory, "throwaway-key.pem");
        _publishedPath = Path.Combine(_directory, "published-catalog.json");
        _catalogPath = Path.Combine(_directory, "catalog.json");
        _signaturePath = _catalogPath + ".sig";

        // Few PBKDF2 iterations keep the test fast; the key exists only for this test.
        File.WriteAllText(
            _keyPath,
            _key.ExportEncryptedPkcs8PrivateKeyPem(
                Passphrase,
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        File.WriteAllBytes(_publishedPath, CatalogWith(PublishedRevision));
    }

    private string PublicKey => Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());

    /// <summary>The trust roots of a launcher built for these tests: only the throwaway key.</summary>
    private CatalogSigningKey[] TrustRoots => [new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo())];

    [Fact]
    public void Sign_refuses_an_equal_revision_with_changed_content()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision, publishedAt: "2026-12-07T00:00:00Z"));

        var exit = RunSign("--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains("equals the published revision", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_refuses_a_lower_revision()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision - 1));

        var exit = RunSign("--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains("lower than the published revision 40", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_signs_a_higher_revision_and_the_signature_verifies()
    {
        var catalog = CatalogWith(PublishedRevision + 1);
        File.WriteAllBytes(_catalogPath, catalog);

        var exit = RunSign("--published", _publishedPath);

        Assert.Equal(0, exit);
        Assert.Equal(1, _passphraseRequests);
        Assert.Contains("supersedes the published revision 40", _output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("warning", _error.ToString(), StringComparison.Ordinal);
        var status = CatalogSignatures.Verify(
            catalog,
            PublishedRevision + 1,
            File.ReadAllBytes(_signaturePath),
            [new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo())],
            DateTimeOffset.UtcNow).Status;
        Assert.Equal(CatalogSignatureStatus.Valid, status);
    }

    [Fact]
    public void Sign_re_signs_the_unchanged_published_catalog()
    {
        File.Copy(_publishedPath, _catalogPath);

        var exit = RunSign("--published", _publishedPath);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(_signaturePath));
        Assert.Contains("unchanged published catalog", _output.ToString(), StringComparison.Ordinal);
    }

    public static TheoryData<string> MalformedPublished => new()
    {
        "not json",
        "",
        "[]",
        """{"schemaVersion":1}""",
        "{\"schemaVersion\":1,\"revision\":40,",
    };

    [Theory]
    [MemberData(nameof(MalformedPublished))]
    public void Sign_refuses_a_malformed_published_catalog(string published)
    {
        File.WriteAllText(_publishedPath, published, new UTF8Encoding(false));
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));

        var exit = RunSign("--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains("the published catalog is not a valid catalog", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_refuses_a_missing_published_catalog()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));

        var exit = RunSign("--published", Path.Combine(_directory, "missing.json"));

        AssertRefused(exit);
        Assert.Contains("the published catalog could not be read", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_refuses_a_published_catalog_above_the_launcher_size_limit()
    {
        using (var stream = new FileStream(_publishedPath, FileMode.Create, FileAccess.Write))
        {
            stream.SetLength(CatalogLimits.MaxDocumentBytes + 1L);
        }

        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));

        var exit = RunSign("--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains("byte catalog document limit", _error.ToString(), StringComparison.Ordinal);
    }

    // Insecure-defaults L2: the published-revision check is opt-out, not opt-in.
    [Fact]
    public void Sign_without_published_or_an_explicit_waiver_is_refused()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision - 1));

        var exit = RunSign();

        Assert.Equal(Program.Usage, exit);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
        Assert.Contains("refusing to sign without comparing the revision", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_with_no_published_check_signs_and_warns()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision - 1));

        var exit = RunSign("--no-published-check");

        Assert.Equal(0, exit);
        Assert.True(File.Exists(_signaturePath));
        Assert.Contains("warning: --no-published-check was given", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_refuses_published_together_with_the_waiver_and_the_waiver_elsewhere()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));

        Assert.Equal(Program.Usage, RunSign("--published", _publishedPath, "--no-published-check"));
        Assert.Equal(Program.Usage, RunSign("--no-published-check", "--no-published-check"));
        Assert.Equal(Program.Usage, RunVerify("--no-published-check"));
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
    }

    // Sharp-edges M5: sign uses only a launcher trust root, matched by key ID before the key is decrypted
    // and by public key after.
    [Fact]
    public void Sign_refuses_a_key_id_that_is_not_a_trust_root()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));

        var builtIn = Program.Run(
            ["sign", "--catalog", _catalogPath, "--key", _keyPath, "--key-id", KeyId, "--published", _publishedPath],
            _output,
            _error,
            (_, _) =>
            {
                _passphraseRequests++;
                return Passphrase;
            });

        AssertRefused(builtIn);
        Assert.Contains($"key ID {KeyId} is not a trust root", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_refuses_a_private_key_that_does_not_belong_to_the_trust_root()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var exit = Program.Run(
            ["sign", "--catalog", _catalogPath, "--key", _keyPath, "--key-id", KeyId, "--published", _publishedPath],
            _output,
            _error,
            (_, _) =>
            {
                _passphraseRequests++;
                return Passphrase;
            },
            [new CatalogSigningKey(KeyId, other.ExportSubjectPublicKeyInfo())]);

        Assert.Equal(Program.Failure, exit);
        Assert.Contains("the private key does not belong to trust root", _error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
    }

    [Fact]
    public void Verify_uses_the_trust_roots_unless_a_public_key_overrides_them()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));
        Assert.Equal(0, RunSign("--published", _publishedPath));

        Assert.Equal(0, RunVerifyWith(["--key-id", KeyId], TrustRoots));
        Assert.Contains($"Checked against trust root {KeyId}.", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, RunVerifyWith([], TrustRoots));
        Assert.Contains("Checked against every trust root", _output.ToString(), StringComparison.Ordinal);

        // The built-in production roots do not include the throwaway key.
        Assert.Equal(Program.Failure, RunVerifyWith(["--key-id", KeyId], null));
        Assert.Contains("is not a trust root of this launcher build", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(Program.Failure, RunVerifyWith([], null));
        Assert.Contains("Signature status: UnknownKey", _output.ToString(), StringComparison.Ordinal);

        // An explicit public key overrides the roots, and says so when it is not the built-in one.
        Assert.Equal(0, RunVerifyWith(["--key-id", KeyId, "--public-key", PublicKey], null));
        Assert.Contains("NOT this launcher build's trust root", _output.ToString(), StringComparison.Ordinal);
        Assert.Equal(Program.Usage, RunVerifyWith(["--public-key", PublicKey], TrustRoots));
    }

    [Fact]
    public void Verify_with_published_fails_a_valid_signature_on_a_lower_revision()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision - 1));
        Assert.Equal(0, RunSign("--no-published-check"));

        var exit = RunVerify("--published", _publishedPath);

        Assert.Equal(Program.Failure, exit);
        Assert.Contains("Signature status: Valid", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("lower than the published revision 40", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_with_published_passes_a_valid_signature_on_a_higher_revision()
    {
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));
        Assert.Equal(0, RunSign("--published", _publishedPath));

        var exit = RunVerify("--published", _publishedPath);

        Assert.Equal(0, exit);
        Assert.Contains("supersedes the published revision 40", _output.ToString(), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _key.Dispose();
        _output.Dispose();
        _error.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private void AssertRefused(int exit)
    {
        Assert.Equal(Program.Failure, exit);
        Assert.Contains("error: refusing to sign", _error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
    }

    private int RunSign(params string[] extra) =>
        Program.Run(
            ["sign", "--catalog", _catalogPath, "--key", _keyPath, "--key-id", KeyId, .. extra],
            _output,
            _error,
            (_, _) =>
            {
                _passphraseRequests++;
                return Passphrase;
            },
            TrustRoots);

    private int RunVerify(params string[] extra) =>
        Program.Run(
            ["verify", "--catalog", _catalogPath, "--key-id", KeyId, "--public-key", PublicKey, .. extra],
            _output,
            _error,
            (_, _) => throw new InvalidOperationException("verify must not ask for a passphrase"),
            TrustRoots);

    /// <summary>Runs verify with <paramref name="roots"/>, or with the program's own roots when null.</summary>
    private int RunVerifyWith(string[] extra, CatalogSigningKey[]? roots)
    {
        string[] args = ["verify", "--catalog", _catalogPath, .. extra];
        Func<string, bool, string> noPassphrase = (_, _) => throw new InvalidOperationException("verify must not ask for a passphrase");
        return roots is null
            ? Program.Run(args, _output, _error, noPassphrase)
            : Program.Run(args, _output, _error, noPassphrase, roots);
    }

    private static byte[] CatalogWith(long revision, string? publishedAt = null)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "catalog.json")))!;
        root["revision"] = revision;
        if (publishedAt is not null)
        {
            root["publishedAt"] = publishedAt;
        }

        var bytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        Assert.Equal(revision, CatalogDocumentReader.Read(bytes).Revision);
        return bytes;
    }
}
