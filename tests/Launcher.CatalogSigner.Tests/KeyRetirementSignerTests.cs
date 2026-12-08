using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Catalog;

namespace Launcher.CatalogSigner.Tests;

/// <summary>
/// Owner decision 2026-12-08, "backup retires prod key": the signer warns when a key that retires others
/// signs, and refuses to sign with a key that can be retired when the published catalog is signed with a
/// key that retires it. Throwaway keys stand in for the production keys under their IDs.
/// </summary>
public sealed class KeyRetirementSignerTests : IDisposable
{
    private const string ProdId = "cryostation-prod-1";
    private const string BackupId = "cryostation-backup-1";
    private const string Passphrase = "throwaway-test-passphrase";
    private const long PublishedRevision = 40;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cryostation-signer-retire-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa _prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _backup = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _prodKeyPath;
    private readonly string _backupKeyPath;
    private readonly string _publishedPath;
    private readonly string _catalogPath;
    private readonly string _signaturePath;
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private int _passphraseRequests;

    public KeyRetirementSignerTests()
    {
        Directory.CreateDirectory(_directory);
        _prodKeyPath = WriteKey(_prod, "prod.pem");
        _backupKeyPath = WriteKey(_backup, "backup.pem");
        _publishedPath = Path.Combine(_directory, "published-catalog.json");
        _catalogPath = Path.Combine(_directory, "catalog.json");
        _signaturePath = _catalogPath + ".sig";
        File.WriteAllBytes(_publishedPath, CatalogWith(PublishedRevision));
        File.WriteAllBytes(_catalogPath, CatalogWith(PublishedRevision + 1));
    }

    private CatalogSigningKey[] TrustRoots =>
    [
        new CatalogSigningKey(ProdId, _prod.ExportSubjectPublicKeyInfo()),
        new CatalogSigningKey(BackupId, _backup.ExportSubjectPublicKeyInfo())
    ];

    public void Dispose()
    {
        _prod.Dispose();
        _backup.Dispose();
        _output.Dispose();
        _error.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Signing_with_the_backup_key_warns_that_it_retires_the_production_key()
    {
        PublishSignature(_prod, ProdId);

        var exit = RunSign(_backupKeyPath, BackupId, "--published", _publishedPath);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(_signaturePath));
        var error = _error.ToString();
        Assert.Contains($"warning: key {BackupId} retires {ProdId}", error, StringComparison.Ordinal);
        Assert.Contains($"permanently refuse catalogs signed with {ProdId}", error, StringComparison.Ordinal);
        Assert.Contains("security notice", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Signing_with_the_production_key_gives_no_retirement_warning()
    {
        PublishSignature(_prod, ProdId);

        var exit = RunSign(_prodKeyPath, ProdId, "--published", _publishedPath);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("warning", _error.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            CatalogSignatureStatus.Valid,
            CatalogSignatures.Verify(
                File.ReadAllBytes(_catalogPath), PublishedRevision + 1, File.ReadAllBytes(_signaturePath), TrustRoots, DateTimeOffset.UtcNow).Status);
    }

    [Fact]
    public void Signing_with_the_production_key_is_refused_when_the_published_catalog_is_signed_with_the_backup_key()
    {
        PublishSignature(_backup, BackupId);

        var exit = RunSign(_prodKeyPath, ProdId, "--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains($"the published catalog is signed with {BackupId}, which retires {ProdId}", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_explicit_published_signature_path_is_used()
    {
        var elsewhere = Path.Combine(_directory, "live.sig");
        File.WriteAllBytes(elsewhere, CatalogSignatures.Sign(
            File.ReadAllBytes(_publishedPath), BackupId, _backup, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(90)));
        PublishSignature(_prod, ProdId);

        AssertRefused(RunSign(_prodKeyPath, ProdId, "--published", _publishedPath, "--published-signature", elsewhere));
        Assert.Contains($"signed with {BackupId}", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Signing_with_the_production_key_is_refused_when_the_published_signature_is_missing()
    {
        var exit = RunSign(_prodKeyPath, ProdId, "--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains("--published-signature", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Signing_with_the_production_key_is_refused_when_the_published_signature_is_for_another_document()
    {
        File.WriteAllBytes(_publishedPath + ".sig", CatalogSignatures.Sign(
            CatalogWith(PublishedRevision - 1), ProdId, _prod, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(90)));

        var exit = RunSign(_prodKeyPath, ProdId, "--published", _publishedPath);

        AssertRefused(exit);
        Assert.Contains("does not verify for the published catalog", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_published_signature_option_needs_published_and_sign()
    {
        // A key that nothing retires has no use for the live signature without --published.
        Assert.Equal(Program.Usage, RunSign(_backupKeyPath, BackupId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        Assert.Equal(
            Program.Usage,
            Program.Run(
                ["verify", "--catalog", _catalogPath, "--published-signature", _publishedPath + ".sig"],
                _output,
                _error,
                (_, _) => throw new InvalidOperationException("verify must not ask for a passphrase"),
                TrustRoots));
        Assert.Equal(0, _passphraseRequests);
        Assert.False(File.Exists(_signaturePath));
    }

    [Fact]
    public void The_usage_text_describes_resets_and_the_backup_key_correctly()
    {
        Assert.Equal(Program.Usage, Program.Run([], _output, _error, (_, _) => Passphrase, TrustRoots));
        var usage = _error.ToString();

        Assert.DoesNotContain("after a key rotation", usage, StringComparison.Ordinal);
        Assert.Contains("a reset after a launcher update that", usage, StringComparison.Ordinal);
        Assert.Contains("removed the old key", usage, StringComparison.Ordinal);
        Assert.Contains("Never use --no-published-check to switch to the backup key while", usage, StringComparison.Ordinal);
        Assert.Contains($"{BackupId} retires {ProdId}", usage, StringComparison.Ordinal);

        _error.GetStringBuilder().Clear();
        PublishSignature(_prod, ProdId);
        Assert.Equal(0, RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        var warning = _error.ToString();
        Assert.Contains("still needs --published-signature", warning, StringComparison.Ordinal);
        Assert.Contains("a reset after a launcher update that removed the old key", warning, StringComparison.Ordinal);
        Assert.Contains("never to switch to the backup key while the old key is still trusted", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("after a key rotation", warning, StringComparison.Ordinal);
    }

    // Security review 2026-12-08, L3: --no-published-check does not skip the retirement refusal for a key that can
    // be retired. Without the live signature it is refused outright, and there is no flag to override that.
    [Fact]
    public void Skipping_the_published_check_with_the_production_key_still_needs_the_live_signature()
    {
        PublishSignature(_backup, BackupId);

        var exit = RunSign(_prodKeyPath, ProdId, "--no-published-check");

        AssertRefused(exit);
        Assert.Contains("--published-signature", _error.ToString(), StringComparison.Ordinal);
        Assert.Contains("no option to skip this check", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Skipping_the_published_check_with_the_production_key_is_refused_when_the_live_signature_is_by_the_backup_key()
    {
        PublishSignature(_backup, BackupId);

        AssertRefused(RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        Assert.Contains($"the published catalog is signed with {BackupId}, which retires {ProdId}", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Skipping_the_published_check_with_the_production_key_is_refused_when_the_live_signature_does_not_verify()
    {
        // A signature that names the production key but was made with another key, and one that is not a signature.
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllBytes(_publishedPath + ".sig", CatalogSignatures.Sign(
            File.ReadAllBytes(_publishedPath), ProdId, other, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(90)));
        AssertRefused(RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        Assert.Contains("not a signature made with a trust root", _error.ToString(), StringComparison.Ordinal);

        File.WriteAllText(_publishedPath + ".sig", "not a signature");
        AssertRefused(RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));

        AssertRefused(RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", Path.Combine(_directory, "missing.sig")));
        Assert.Contains("could not be read", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Skipping_the_published_check_with_the_production_key_signs_when_the_live_signature_is_by_the_production_key()
    {
        PublishSignature(_prod, ProdId);

        Assert.Equal(0, RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        Assert.True(File.Exists(_signaturePath));
    }

    // Security review 2026-12-08 follow-up, L4: without the published catalog, an old genuine prod-1 signature is not
    // the live one. An expired one (or one not yet valid) is refused, and the operator sees its key, revision and
    // issue time.
    [Fact]
    public void Skipping_the_published_check_with_the_production_key_is_refused_when_the_live_signature_has_expired()
    {
        var issued = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        File.WriteAllBytes(_publishedPath + ".sig", CatalogSignatures.Sign(
            File.ReadAllBytes(_publishedPath), ProdId, _prod, issued, issued.AddDays(90)));

        AssertRefused(RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        var error = _error.ToString();
        Assert.Contains("has expired", error, StringComparison.Ordinal);
        Assert.Contains($"key {ProdId}", error, StringComparison.Ordinal);
        Assert.Contains($"revision {PublishedRevision}", error, StringComparison.Ordinal);
        Assert.Contains("issued 2025-01-02T03:04:05Z", error, StringComparison.Ordinal);

        _error.GetStringBuilder().Clear();
        var future = DateTimeOffset.UtcNow.AddDays(2);
        File.WriteAllBytes(_publishedPath + ".sig", CatalogSignatures.Sign(
            File.ReadAllBytes(_publishedPath), ProdId, _prod, future, future.AddDays(90)));
        AssertRefused(RunSign(_prodKeyPath, ProdId, "--no-published-check", "--published-signature", _publishedPath + ".sig"));
        Assert.Contains("is not yet valid", _error.ToString(), StringComparison.Ordinal);
    }

    private void AssertRefused(int exit)
    {
        Assert.Equal(Program.Failure, exit);
        Assert.Contains("error: refusing to sign", _error.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(_signaturePath));
        Assert.Equal(0, _passphraseRequests);
    }

    /// <summary>Writes the live signature beside the published catalog, as the default --published-signature.</summary>
    private void PublishSignature(ECDsa key, string keyId) =>
        File.WriteAllBytes(_publishedPath + ".sig", CatalogSignatures.Sign(
            File.ReadAllBytes(_publishedPath), keyId, key, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(90)));

    private int RunSign(string keyPath, string keyId, params string[] extra) =>
        Program.Run(
            ["sign", "--catalog", _catalogPath, "--key", keyPath, "--key-id", keyId, .. extra],
            _output,
            _error,
            (_, _) =>
            {
                _passphraseRequests++;
                return Passphrase;
            },
            TrustRoots);

    private string WriteKey(ECDsa key, string name)
    {
        var path = Path.Combine(_directory, name);

        // Few PBKDF2 iterations keep the test fast; the key exists only for this test.
        File.WriteAllText(
            path,
            key.ExportEncryptedPkcs8PrivateKeyPem(
                Passphrase,
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        return path;
    }

    private static byte[] CatalogWith(long revision)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "catalog.json")))!;
        root["revision"] = revision;
        var bytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        Assert.Equal(revision, CatalogDocumentReader.Read(bytes).Revision);
        return bytes;
    }
}
