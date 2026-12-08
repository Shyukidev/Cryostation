using System.Security.Cryptography;
using System.Text;

namespace Launcher.Catalog.Tests;

public sealed class CatalogSignatureTests : IDisposable
{
    private const string KeyId = "cryo-test-1";

    private static readonly DateTimeOffset Issued = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expires = Issued.AddDays(90);
    private static readonly DateTimeOffset Now = Issued.AddDays(1);

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _catalog = File.ReadAllBytes(TestFiles.FixtureCatalog);
    private readonly long _revision;
    private readonly CatalogSigningKey[] _trusted;

    public CatalogSignatureTests()
    {
        _revision = CatalogDocumentReader.Read(_catalog).Revision;
        _trusted = [new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo())];
    }

    public static TheoryData<string> MalformedDocuments => new()
    {
        "not json",
        "[]",
        """{"format":"cryostation-catalog-signature"}""",
        "extra-property",
        "repeated-property",
        "wrong-format",
        "wrong-version",
        "wrong-algorithm",
        "uppercase-key-id",
        "uppercase-sha",
        "zero-revision",
        "string-revision",
        "local-timestamp",
        "fractional-timestamp",
        "short-signature",
        "non-canonical-base64",
        "oversized"
    };

    public void Dispose() => _key.Dispose();

    [Fact]
    public void ASignedCatalogVerifiesAndRoundTrips()
    {
        var document = CatalogSignatures.Sign(_catalog, KeyId, _key, Issued.AddTicks(1234), Expires);

        Assert.Equal(CatalogSignatureStatus.Valid, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Now).Status);
        Assert.True(CatalogSignatures.TryParse(document, out var parsed));
        Assert.Equal(KeyId, parsed!.KeyId);
        Assert.Equal(_revision, parsed.Revision);
        Assert.Equal(Issued, parsed.IssuedAt);
        Assert.Equal(Expires, parsed.ExpiresAt);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(_catalog)), parsed.CatalogSha256);
        Assert.Equal(document, CatalogSignatures.Serialize(parsed));
    }

    [Fact]
    public void TheSignedMessageIsExactLfTextWithATrailingNewline()
    {
        var message = Encoding.UTF8.GetString(CatalogSignatures.CreateMessage(KeyId, new string('a', 64), 7, Issued, Expires));

        Assert.Equal(
            "cryostation-catalog-signature-v1\nalgorithm=ES256\nkeyId=cryo-test-1\ncatalogSha256="
            + new string('a', 64)
            + "\nrevision=7\nissuedAt=2026-11-01T12:00:00Z\nexpiresAt=2027-01-30T12:00:00Z\n",
            message);
    }

    [Fact]
    public void AChangedCatalogDoesNotMatch()
    {
        var document = Sign();
        var changed = (byte[])_catalog.Clone();
        changed[^2] ^= 0x20;

        Assert.Equal(CatalogSignatureStatus.CatalogMismatch, CatalogSignatures.Verify(changed, _revision, document, _trusted, Now).Status);
    }

    [Fact]
    public void ADifferentRevisionDoesNotMatch() =>
        Assert.Equal(CatalogSignatureStatus.CatalogMismatch, CatalogSignatures.Verify(_catalog, _revision + 1, Sign(), _trusted, Now).Status);

    [Fact]
    public void AnUnknownKeyIdIsReported()
    {
        var other = new[] { new CatalogSigningKey("cryo-other", _key.ExportSubjectPublicKeyInfo()) };

        Assert.Equal(CatalogSignatureStatus.UnknownKey, CatalogSignatures.Verify(_catalog, _revision, Sign(), other, Now).Status);
        Assert.Equal(CatalogSignatureStatus.UnknownKey, CatalogSignatures.Verify(_catalog, _revision, Sign(), [], Now).Status);
    }

    [Fact]
    public void ASignatureFromADifferentKeyWithTheSameIdFails()
    {
        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var document = CatalogSignatures.Sign(_catalog, KeyId, impostor, Issued, Expires);

        Assert.Equal(CatalogSignatureStatus.BadSignature, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Now).Status);
    }

    [Theory]
    [InlineData("expiresAt")]
    [InlineData("issuedAt")]
    [InlineData("revision")]
    [InlineData("catalogSha256")]
    [InlineData("signature")]
    public void ChangingAnySignedFieldBreaksTheSignature(string field)
    {
        var parsed = Parse(Sign());
        var signature = parsed.Signature.ToArray();
        signature[10] ^= 0x01;
        var tampered = field switch
        {
            "expiresAt" => parsed with { ExpiresAt = parsed.ExpiresAt.AddDays(30) },
            "issuedAt" => parsed with { IssuedAt = parsed.IssuedAt.AddSeconds(-1) },
            "revision" => parsed with { Revision = parsed.Revision + 1 },
            "catalogSha256" => parsed with { CatalogSha256 = new string('0', 64) },
            _ => parsed with { Signature = signature }
        };

        Assert.Equal(
            CatalogSignatureStatus.BadSignature,
            CatalogSignatures.Verify(_catalog, _revision, CatalogSignatures.Serialize(tampered), _trusted, Now).Status);
    }

    [Fact]
    public void ValidityIsCheckedAgainstNow()
    {
        var document = Sign();

        Assert.Equal(CatalogSignatureStatus.Valid, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Issued).Status);
        Assert.Equal(CatalogSignatureStatus.Valid, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Issued.AddMinutes(-5)).Status);
        Assert.Equal(CatalogSignatureStatus.NotYetValid, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Issued.AddMinutes(-5).AddSeconds(-1)).Status);
        Assert.Equal(CatalogSignatureStatus.Valid, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Expires.AddSeconds(-1)).Status);
        Assert.Equal(CatalogSignatureStatus.Expired, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Expires).Status);
    }

    // Sharp-edges M2: only a proven signature carries a VerifiedCatalogSignature; a status cannot be
    // mistaken for one. An expired signature is still proven (a rollback limit) but is not current.
    [Fact]
    public void OnlyAProvenSignatureCarriesAVerifiedSignature()
    {
        var document = Sign();

        var valid = CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Now);
        Assert.True(valid.IsValid);
        var proof = Assert.IsType<VerifiedCatalogSignature>(valid.Signature);
        Assert.Equal(KeyId, proof.KeyId);
        Assert.Equal(_revision, proof.Revision);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(_catalog)), proof.CatalogSha256);
        Assert.Equal(Issued, proof.IssuedAt);
        Assert.Equal(Expires, proof.ExpiresAt);
        Assert.True(proof.IsCurrentAt(Now));
        Assert.False(proof.IsCurrentAt(Expires));
        Assert.Equal(CatalogSignatureStatus.Expired, proof.StatusAt(Expires));
        Assert.Equal(CatalogSignatureStatus.NotYetValid, proof.StatusAt(Issued.AddMinutes(-6)));

        var expired = CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Expires);
        Assert.False(expired.IsValid);
        Assert.Equal(CatalogSignatureStatus.Expired, expired.Status);
        Assert.NotNull(expired.Signature);

        var notYet = CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Issued.AddMinutes(-6));
        Assert.False(notYet.IsValid);
        Assert.Null(notYet.Signature);

        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var forged = CatalogSignatures.Sign(_catalog, KeyId, impostor, Issued, Expires);
        foreach (var failed in new[]
        {
            CatalogSignatures.Verify(_catalog, _revision, forged, _trusted, Now),
            CatalogSignatures.Verify(_catalog, _revision, document, [], Now),
            CatalogSignatures.Verify(_catalog, _revision + 1, document, _trusted, Now),
            CatalogSignatures.Verify(_catalog, _revision, "{}"u8.ToArray(), _trusted, Now)
        })
        {
            Assert.False(failed.IsValid);
            Assert.Null(failed.Signature);
            Assert.NotEqual(CatalogSignatureStatus.Valid, failed.Status);
        }

        // A parsed signature document proves nothing, and the time check alone is not public.
        Assert.Null(typeof(CatalogSignatures).GetMethod("ValidityAt", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static));
        Assert.Empty(typeof(VerifiedCatalogSignature).GetConstructors());
    }

    // Sharp-edges L6: a trust root's key bytes are a private copy that no caller can change.
    [Fact]
    public void ATrustedKeysBytesCannotBeChangedAfterItWasCreated()
    {
        var spki = _key.ExportSubjectPublicKeyInfo();
        var key = new CatalogSigningKey(KeyId, spki);
        var document = Sign();

        spki[^1] ^= 0xFF;

        Assert.IsNotType<byte[]>(key.SubjectPublicKeyInfo);
        Assert.Throws<NotSupportedException>(() => ((IList<byte>)key.SubjectPublicKeyInfo)[0] = 0);
        Assert.IsNotType<byte[]>(CatalogTrustRoots.Production[0].SubjectPublicKeyInfo);
        Assert.True(CatalogSignatures.Verify(_catalog, _revision, document, [key], Now).IsValid);

        Assert.True(CatalogSignatures.TryParse(document, out var parsed));
        Assert.IsNotType<byte[]>(parsed!.Signature);
        var raw = parsed.Signature.ToArray();
        var copy = new CatalogSignatureDocument(parsed.KeyId, parsed.CatalogSha256, parsed.Revision, parsed.IssuedAt, parsed.ExpiresAt, raw);
        raw[0] ^= 0xFF;
        Assert.Equal(document, CatalogSignatures.Serialize(copy));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(401)]
    public void ASignedButImpossibleValidityPeriodIsNotValid(int days)
    {
        var expires = Issued.AddDays(days);
        var document = SignRaw(Issued, expires);

        Assert.Equal(CatalogSignatureStatus.NotYetValid, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Now).Status);
    }

    [Theory]
    [MemberData(nameof(MalformedDocuments))]
    public void MalformedSignatureDocumentsAreRejected(string variant)
    {
        var document = Malformed(variant);

        Assert.False(CatalogSignatures.TryParse(document, out var parsed));
        Assert.Null(parsed);
        Assert.Equal(CatalogSignatureStatus.Malformed, CatalogSignatures.Verify(_catalog, _revision, document, _trusted, Now).Status);
    }

    [Fact]
    public void ReserializingAValidDocumentKeepsItValid() =>
        Assert.Equal(
            CatalogSignatureStatus.Valid,
            CatalogSignatures.Verify(_catalog, _revision, Malformed("control-reserialized"), _trusted, Now).Status);

    [Fact]
    public void SigningRejectsInvalidInput()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Throws<ArgumentException>(() => CatalogSignatures.Sign("{}"u8.ToArray(), KeyId, _key, Issued, Expires));
        Assert.Throws<ArgumentException>(() => CatalogSignatures.Sign(_catalog, "Bad Id", _key, Issued, Expires));
        Assert.Throws<ArgumentException>(() => CatalogSignatures.Sign(_catalog, KeyId, p384, Issued, Expires));
        Assert.Throws<ArgumentException>(() => CatalogSignatures.Sign(_catalog, KeyId, _key, Issued, Issued));
        Assert.Throws<ArgumentException>(() => CatalogSignatures.Sign(_catalog, KeyId, _key, Issued, Issued.AddDays(401)));
    }

    [Fact]
    public void TrustedKeysMustBeP256PublicKeysWithValidIds()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);
        var spki = _key.ExportSubjectPublicKeyInfo();

        Assert.Equal(KeyId, CatalogSigningKey.FromBase64(KeyId, Convert.ToBase64String(spki)).KeyId);
        Assert.ThrowsAny<ArgumentException>(() => new CatalogSigningKey(KeyId, p384.ExportSubjectPublicKeyInfo()));
        Assert.ThrowsAny<ArgumentException>(() => new CatalogSigningKey(KeyId, rsa.ExportSubjectPublicKeyInfo()));
        Assert.ThrowsAny<ArgumentException>(() => new CatalogSigningKey(KeyId, [1, 2, 3]));
        Assert.ThrowsAny<ArgumentException>(() => new CatalogSigningKey("-starts-with-dash", spki));
        Assert.ThrowsAny<ArgumentException>(() => new CatalogSigningKey(new string('a', 33), spki));
        Assert.ThrowsAny<ArgumentException>(() => CatalogSigningKey.FromBase64(KeyId, "not base64!"));
    }

    [Fact]
    public void TheProductionTrustRootsAreValidAndUnique()
    {
        var ids = CatalogTrustRoots.Production.Select(key => key.KeyId).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ids, id => Assert.True(CatalogSignatures.IsValidKeyId(id)));
        Assert.Collection(
            ids,
            id => Assert.Equal("cryostation-prod-1", id),
            id => Assert.Equal("cryostation-backup-1", id));
        var keys = CatalogTrustRoots.Production.Select(key => Convert.ToBase64String(key.SubjectPublicKeyInfo.ToArray())).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
    }

    // Owner decision 2026-12-08: the backup key retires the production key, and the relation is between
    // built-in trust roots only (validated: no self-retirement, no cycle, no repeated pair).
    [Fact]
    public void TheBackupKeyRetiresTheProductionKey()
    {
        var retirement = Assert.Single(CatalogTrustRoots.Retirements);
        Assert.Equal("cryostation-backup-1", retirement.RetiringKeyId);
        Assert.Equal("cryostation-prod-1", retirement.RetiredKeyId);
        Assert.Single(CatalogKeyRetirement.Among(CatalogTrustRoots.Production, CatalogTrustRoots.Retirements));
        Assert.Empty(CatalogKeyRetirement.Among([CatalogTrustRoots.Production[1]], CatalogTrustRoots.Retirements));
        Assert.Throws<ArgumentException>(() => new CatalogKeyRetirement("cryostation-prod-1", "cryostation-prod-1"));
        Assert.Throws<ArgumentException>(() => CatalogKeyRetirement.Among(
            CatalogTrustRoots.Production,
            [.. CatalogTrustRoots.Retirements, new CatalogKeyRetirement("cryostation-prod-1", "cryostation-backup-1")]));
    }

    // Security review 2026-12-07 (M1): a signed revision may not exceed the signature's issue time in
    // Unix seconds, so a stolen key cannot sign revision 2^53-1 and lock out every later genuine catalog.
    [Theory]
    [InlineData(0, CatalogSignatureStatus.Valid)]
    [InlineData(1, CatalogSignatureStatus.RevisionAboveIssueTime)]
    public void ARevisionAboveTheIssueTimeIsRefused(long aboveIssueTime, CatalogSignatureStatus expected)
    {
        var revision = Issued.ToUnixTimeSeconds() + aboveIssueTime;
        var catalog = WithRevision(revision);

        var document = SignRaw(catalog, revision, Issued, Expires);

        Assert.Equal(expected, CatalogSignatures.Verify(catalog, revision, document, _trusted, Now).Status);
    }

    [Fact]
    public void TheHighestPossibleRevisionIsRefusedEvenWithinTheValidityPeriod()
    {
        var catalog = WithRevision(CatalogLimits.MaxRevision);

        var document = SignRaw(catalog, CatalogLimits.MaxRevision, Issued, Expires);

        Assert.Equal(
            CatalogSignatureStatus.RevisionAboveIssueTime,
            CatalogSignatures.Verify(catalog, CatalogLimits.MaxRevision, document, _trusted, Issued).Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(CatalogLimits.MaxRevision)]
    public void SignRefusesARevisionAboveTheIssueTime(long aboveIssueTime)
    {
        var revision = Math.Min(Issued.ToUnixTimeSeconds() + aboveIssueTime, CatalogLimits.MaxRevision);
        var catalog = WithRevision(revision);

        var error = Assert.Throws<ArgumentException>(() => CatalogSignatures.Sign(catalog, KeyId, _key, Issued, Expires));
        Assert.Contains("issue time", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASmallRevisionSuchAsTheLiveRevisionThreeStaysValid()
    {
        var catalog = WithRevision(3);

        var document = CatalogSignatures.Sign(catalog, KeyId, _key, Issued, Expires);

        Assert.Equal(CatalogSignatureStatus.Valid, CatalogSignatures.Verify(catalog, 3, document, _trusted, Now).Status);
        Assert.True(CatalogSignatures.RevisionFitsIssueTime(Issued.ToUnixTimeSeconds(), Issued));
        Assert.False(CatalogSignatures.RevisionFitsIssueTime(Issued.ToUnixTimeSeconds() + 1, Issued));
    }

    private byte[] Sign() => CatalogSignatures.Sign(_catalog, KeyId, _key, Issued, Expires);

    private byte[] SignRaw(DateTimeOffset issued, DateTimeOffset expires)
    {
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(_catalog));
        var message = CatalogSignatures.CreateMessage(KeyId, sha256, _revision, issued, expires);
        var signature = _key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return CatalogSignatures.Serialize(new CatalogSignatureDocument(KeyId, sha256, _revision, issued, expires, signature));
    }

    private byte[] SignRaw(byte[] catalog, long revision, DateTimeOffset issued, DateTimeOffset expires)
    {
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(catalog));
        var message = CatalogSignatures.CreateMessage(KeyId, sha256, revision, issued, expires);
        var signature = _key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return CatalogSignatures.Serialize(new CatalogSignatureDocument(KeyId, sha256, revision, issued, expires, signature));
    }

    private byte[] WithRevision(long revision)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(_catalog)!;
        root["revision"] = revision;
        var bytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        Assert.Equal(revision, CatalogDocumentReader.Read(bytes).Revision);
        return bytes;
    }

    private static CatalogSignatureDocument Parse(byte[] document)
    {
        Assert.True(CatalogSignatures.TryParse(document, out var parsed));
        return parsed!;
    }

    private byte[] Malformed(string variant)
    {
        var signed = Sign();
        var text = Encoding.UTF8.GetString(signed);
        var parsed = Parse(signed);
        var signature = Convert.ToBase64String(parsed.Signature.ToArray());
        string Swap(string from, string to)
        {
            Assert.Contains(from, text, StringComparison.Ordinal);
            return text.Replace(from, to, StringComparison.Ordinal);
        }

        string WithSignature(string value)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
            node["signature"] = value;
            return node.ToJsonString();
        }

        var result = variant switch
        {
            "extra-property" => Swap("\"format\"", "\"extra\": 1,\n  \"format\""),
            "repeated-property" => Swap("\"version\": 1,", "\"version\": 1,\n  \"version\": 1,"),
            "wrong-format" => Swap("cryostation-catalog-signature", "other-signature"),
            "wrong-version" => Swap("\"version\": 1", "\"version\": 2"),
            "wrong-algorithm" => Swap("ES256", "ES384"),
            "uppercase-key-id" => Swap(KeyId, "Cryo-test-1"),
            "uppercase-sha" => Swap(parsed.CatalogSha256, parsed.CatalogSha256.ToUpperInvariant()),
            "zero-revision" => Swap($"\"revision\": {_revision}", "\"revision\": 0"),
            "string-revision" => Swap($"\"revision\": {_revision}", $"\"revision\": \"{_revision}\""),
            "local-timestamp" => Swap("2026-11-01T12:00:00Z", "2026-11-01T12:00:00+01:00"),
            "fractional-timestamp" => Swap("2026-11-01T12:00:00Z", "2026-11-01T12:00:00.5Z"),
            "short-signature" => WithSignature(Convert.ToBase64String(parsed.Signature.Take(63).ToArray())),
            "non-canonical-base64" => WithSignature(signature.Insert(4, "\n")),
            "oversized" => text + new string(' ', CatalogSignatures.MaxDocumentBytes),
            "control-reserialized" => WithSignature(signature),
            _ => variant
        };
        return Encoding.UTF8.GetBytes(result);
    }
}
