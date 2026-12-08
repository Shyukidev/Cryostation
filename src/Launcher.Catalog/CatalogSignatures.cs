using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Launcher.Catalog;

/// <summary>
/// A trusted catalog signing key: an ECDSA P-256 public key in SubjectPublicKeyInfo form. The key bytes
/// are a private copy behind a read-only wrapper, so neither the caller's array nor a cast of
/// <see cref="SubjectPublicKeyInfo"/> can change a trust root after it was created (security review
/// 2026-12-07, sharp-edges L6).
/// </summary>
public sealed class CatalogSigningKey
{
    public CatalogSigningKey(string keyId, byte[] subjectPublicKeyInfo)
    {
        if (!CatalogSignatures.IsValidKeyId(keyId))
        {
            throw new ArgumentException("The key ID is not valid.", nameof(keyId));
        }

        ArgumentNullException.ThrowIfNull(subjectPublicKeyInfo);
        using var key = CatalogSignatures.ImportPublicKey(subjectPublicKeyInfo);
        KeyId = keyId;
        SubjectPublicKeyInfo = Array.AsReadOnly(subjectPublicKeyInfo.ToArray());
    }

    public string KeyId { get; }

    public IReadOnlyList<byte> SubjectPublicKeyInfo { get; }

    /// <summary>Reads a key from its ID and the base64 SubjectPublicKeyInfo printed by the signing tool.</summary>
    public static CatalogSigningKey FromBase64(string keyId, string subjectPublicKeyInfoBase64)
    {
        ArgumentNullException.ThrowIfNull(subjectPublicKeyInfoBase64);
        byte[] spki;
        try
        {
            spki = Convert.FromBase64String(subjectPublicKeyInfoBase64);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException("The public key is not valid base64.", nameof(subjectPublicKeyInfoBase64), exception);
        }

        return new CatalogSigningKey(keyId, spki);
    }
}

/// <summary>
/// The fields of a detached catalog signature document (<c>catalog.json.sig</c>). Parsing it proves
/// nothing: only <see cref="CatalogSignatures.Verify"/> returns a <see cref="VerifiedCatalogSignature"/>.
/// </summary>
public sealed record CatalogSignatureDocument(
    string KeyId,
    string CatalogSha256,
    long Revision,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<byte> Signature)
{
    private readonly IReadOnlyList<byte> _signature = Copy(Signature);

    /// <summary>The raw signature: a private read-only copy of the bytes given.</summary>
    public IReadOnlyList<byte> Signature
    {
        get => _signature;
        init => _signature = Copy(value);
    }

    private static IReadOnlyList<byte> Copy(IReadOnlyList<byte> bytes) =>
        Array.AsReadOnly((bytes ?? throw new ArgumentNullException(nameof(Signature))).ToArray());
}

/// <summary>
/// Proof that a detached signature was made with a trusted key over exactly one catalog document and
/// revision, with a well-formed validity period that has started and a revision no higher than its issue
/// time. Only <see cref="CatalogSignatures.Verify"/> creates one, and only when all of that holds
/// (security review 2026-12-07, sharp-edges M2): a status cannot be misread as a proof. The proof does
/// not say the signature is current: it may have expired, which still counts as a rollback limit but
/// grants no authority. Authority needs <see cref="IsCurrentAt"/>.
/// </summary>
public sealed class VerifiedCatalogSignature
{
    internal VerifiedCatalogSignature(string keyId, string catalogSha256, long revision, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        KeyId = keyId;
        CatalogSha256 = catalogSha256;
        Revision = revision;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    public string KeyId { get; }

    public string CatalogSha256 { get; }

    public long Revision { get; }

    public DateTimeOffset IssuedAt { get; }

    public DateTimeOffset ExpiresAt { get; }

    /// <summary>Whether this proven signature is within its validity period at <paramref name="now"/>.</summary>
    public bool IsCurrentAt(DateTimeOffset now) => StatusAt(now) == CatalogSignatureStatus.Valid;

    /// <summary>
    /// The time verdict at <paramref name="now"/>: <see cref="CatalogSignatureStatus.Valid"/>,
    /// <see cref="CatalogSignatureStatus.Expired"/> or <see cref="CatalogSignatureStatus.NotYetValid"/>
    /// (after the clock went back before the issue time). For logging and tests; decisions use
    /// <see cref="IsCurrentAt"/>.
    /// </summary>
    public CatalogSignatureStatus StatusAt(DateTimeOffset now) => CatalogSignatures.ValidityAt(IssuedAt, ExpiresAt, now);
}

/// <summary>
/// The outcome of <see cref="CatalogSignatures.Verify"/>. <see cref="Status"/> is a detail for logs and
/// messages; the only proof is <see cref="Signature"/>, which is present only when the cryptography, the
/// catalog hash and revision, the revision cap and the start of the validity period all checked out
/// (<see cref="CatalogSignatureStatus.Valid"/> or <see cref="CatalogSignatureStatus.Expired"/>).
/// </summary>
public sealed class CatalogSignatureVerification
{
    private CatalogSignatureVerification(CatalogSignatureStatus status, VerifiedCatalogSignature? signature)
    {
        Status = status;
        Signature = signature;
    }

    public CatalogSignatureStatus Status { get; }

    /// <summary>The proven signature, or <see langword="null"/> when nothing was proven.</summary>
    public VerifiedCatalogSignature? Signature { get; }

    /// <summary>True only for a proven signature that is current at the verification time.</summary>
    public bool IsValid => Signature is not null && Status == CatalogSignatureStatus.Valid;

    internal static CatalogSignatureVerification Failed(CatalogSignatureStatus status) =>
        status is CatalogSignatureStatus.Valid or CatalogSignatureStatus.Expired
            ? throw new ArgumentOutOfRangeException(nameof(status))
            : new(status, null);

    internal static CatalogSignatureVerification Proven(CatalogSignatureStatus status, VerifiedCatalogSignature signature) =>
        status is CatalogSignatureStatus.Valid or CatalogSignatureStatus.Expired
            ? new(status, signature ?? throw new ArgumentNullException(nameof(signature)))
            : throw new ArgumentOutOfRangeException(nameof(status));
}

public enum CatalogSignatureStatus
{
    Valid,
    Malformed,
    UnknownKey,
    BadSignature,
    CatalogMismatch,
    NotYetValid,
    Expired,

    /// <summary>
    /// The signed revision is higher than the signature's issue time in Unix seconds. Such a
    /// signature is refused outright, so a stolen key cannot sign a revision near the format's
    /// maximum and lock out every later genuine catalog (security review 2026-12-07, M1).
    /// </summary>
    RevisionAboveIssueTime,

    /// <summary>
    /// The signature was made with a trusted key that a launcher has retired, because it has already
    /// accepted a catalog signed with a key that retires it (<see cref="CatalogTrustRoots.Retirements"/>).
    /// <see cref="CatalogSignatures.Verify"/> never returns it: it is pure and knows no durable state. The
    /// catalog service reports it after a proven signature, from its signed-revision records.
    /// </summary>
    KeyRetired
}

/// <summary>
/// Detached ECDSA P-256 signatures for catalog documents. The signature covers a
/// domain-separated text that binds the key ID, the catalog's SHA-256 and revision, and the
/// validity period, so a signature cannot be moved to another catalog, revision, or period.
/// Pure: no file, network, or clock access; callers pass the current time.
/// </summary>
public static class CatalogSignatures
{
    public const string Format = "cryostation-catalog-signature";
    public const int FormatVersion = 1;
    public const string Algorithm = "ES256";
    public const int MaxDocumentBytes = 4 * 1024;
    public const int SignatureLength = 64;
    public const int MaxKeyIdLength = 32;

    /// <summary>The longest period one signature may cover.</summary>
    public static readonly TimeSpan MaxValidity = TimeSpan.FromDays(400);

    /// <summary>How far ahead of the local clock a signature's issue time may be.</summary>
    public static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(5);

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const string MessageHeader = "cryostation-catalog-signature-v1";

    private static readonly string[] Properties =
        ["format", "version", "algorithm", "keyId", "catalogSha256", "revision", "issuedAt", "expiresAt", "signature"];

    /// <summary>Lowercase ASCII letters, digits, and hyphens; starts with a letter or digit.</summary>
    public static bool IsValidKeyId(string? keyId) =>
        keyId is { Length: > 0 and <= MaxKeyIdLength }
        && (char.IsAsciiLetterLower(keyId[0]) || char.IsAsciiDigit(keyId[0]))
        && keyId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>Imports a P-256 public key; any other key type or curve is rejected.</summary>
    public static ECDsa ImportPublicKey(ReadOnlySpan<byte> subjectPublicKeyInfo)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out var read);
            if (read != subjectPublicKeyInfo.Length || key.ExportParameters(false).Curve.Oid.Value != P256Oid)
            {
                throw new ArgumentException("The public key is not a P-256 key.", nameof(subjectPublicKeyInfo));
            }

            return key;
        }
        catch (CryptographicException exception)
        {
            key.Dispose();
            throw new ArgumentException("The public key is not a valid SubjectPublicKeyInfo.", nameof(subjectPublicKeyInfo), exception);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>The exact bytes that are signed for these signature fields.</summary>
    public static byte[] CreateMessage(string keyId, string catalogSha256, long revision, DateTimeOffset issuedAt, DateTimeOffset expiresAt) =>
        Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"""
            {MessageHeader}
            algorithm={Algorithm}
            keyId={keyId}
            catalogSha256={catalogSha256}
            revision={revision}
            issuedAt={FormatTimestamp(issuedAt)}
            expiresAt={FormatTimestamp(expiresAt)}

            """).ReplaceLineEndings("\n"));

    /// <summary>
    /// Signs a valid catalog document with a P-256 private key and returns the signature
    /// document. Timestamps are truncated to whole seconds in UTC.
    /// </summary>
    public static byte[] Sign(byte[] catalogDocument, string keyId, ECDsa privateKey, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(catalogDocument);
        ArgumentNullException.ThrowIfNull(privateKey);
        if (!IsValidKeyId(keyId))
        {
            throw new ArgumentException("The key ID is not valid.", nameof(keyId));
        }

        if (privateKey.ExportParameters(false).Curve.Oid.Value != P256Oid)
        {
            throw new ArgumentException("The signing key is not a P-256 key.", nameof(privateKey));
        }

        if (!CatalogDocumentReader.TryRead(catalogDocument, out var snapshot, out var error))
        {
            throw new ArgumentException($"The catalog is not valid: {error!.Message}", nameof(catalogDocument));
        }

        issuedAt = Truncate(issuedAt);
        expiresAt = Truncate(expiresAt);
        if (expiresAt <= issuedAt || expiresAt - issuedAt > MaxValidity)
        {
            throw new ArgumentException("The validity period must be positive and at most 400 days.", nameof(expiresAt));
        }

        if (!RevisionFitsIssueTime(snapshot!.Revision, issuedAt))
        {
            throw new ArgumentException(
                "The catalog revision is higher than the signature's issue time in Unix seconds, so the launcher would refuse the signature.",
                nameof(catalogDocument));
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(catalogDocument));
        var message = CreateMessage(keyId, sha256, snapshot!.Revision, issuedAt, expiresAt);
        var signature = privateKey.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Serialize(new CatalogSignatureDocument(keyId, sha256, snapshot.Revision, issuedAt, expiresAt, signature));
    }

    public static byte[] Serialize(CatalogSignatureDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteNumber("version", FormatVersion);
            writer.WriteString("algorithm", Algorithm);
            writer.WriteString("keyId", document.KeyId);
            writer.WriteString("catalogSha256", document.CatalogSha256);
            writer.WriteNumber("revision", document.Revision);
            writer.WriteString("issuedAt", FormatTimestamp(document.IssuedAt));
            writer.WriteString("expiresAt", FormatTimestamp(document.ExpiresAt));
            writer.WriteString("signature", Convert.ToBase64String([.. document.Signature]));
            writer.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    /// <summary>Parses a signature document strictly; unknown, missing, or repeated properties fail.</summary>
    public static bool TryParse(byte[] utf8Json, out CatalogSignatureDocument? document)
    {
        ArgumentNullException.ThrowIfNull(utf8Json);
        document = null;
        if (utf8Json.Length > MaxDocumentBytes)
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!Properties.Contains(property.Name, StringComparer.Ordinal) || !values.TryAdd(property.Name, property.Value))
                {
                    return false;
                }
            }

            if (values.Count != Properties.Length
                || String(values["format"]) != Format
                || values["version"].ValueKind != JsonValueKind.Number
                || !values["version"].TryGetInt32(out var version)
                || version != FormatVersion
                || String(values["algorithm"]) != Algorithm
                || String(values["keyId"]) is not { } keyId
                || !IsValidKeyId(keyId)
                || String(values["catalogSha256"]) is not { Length: 64 } sha256
                || !sha256.All(char.IsAsciiHexDigitLower)
                || values["revision"].ValueKind != JsonValueKind.Number
                || !values["revision"].TryGetInt64(out var revision)
                || revision < 1
                || !TryParseTimestamp(String(values["issuedAt"]), out var issuedAt)
                || !TryParseTimestamp(String(values["expiresAt"]), out var expiresAt)
                || String(values["signature"]) is not { } signatureText)
            {
                return false;
            }

            var signature = new byte[SignatureLength];
            if (!Convert.TryFromBase64String(signatureText, signature, out var written)
                || written != SignatureLength
                || Convert.ToBase64String(signature) != signatureText)
            {
                return false;
            }

            document = new CatalogSignatureDocument(keyId, sha256, revision, issuedAt, expiresAt, signature);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // Strings are decoded only when read, so invalid UTF-8 or a lone surrogate fails here.
            return false;
        }
    }

    /// <summary>
    /// Checks a detached signature against a catalog document at <paramref name="now"/>. The
    /// catalog must already be valid; <paramref name="catalogRevision"/> is its revision. The result
    /// carries a <see cref="VerifiedCatalogSignature"/> only when the signature is proven; its status is
    /// a detail for logging.
    /// </summary>
    public static CatalogSignatureVerification Verify(
        byte[] catalogDocument,
        long catalogRevision,
        byte[] signatureDocument,
        IReadOnlyCollection<CatalogSigningKey> trustedKeys,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(catalogDocument);
        ArgumentNullException.ThrowIfNull(signatureDocument);
        ArgumentNullException.ThrowIfNull(trustedKeys);
        if (!TryParse(signatureDocument, out var signature))
        {
            return CatalogSignatureVerification.Failed(CatalogSignatureStatus.Malformed);
        }

        var trusted = trustedKeys.FirstOrDefault(key => string.Equals(key.KeyId, signature!.KeyId, StringComparison.Ordinal));
        if (trusted is null)
        {
            return CatalogSignatureVerification.Failed(CatalogSignatureStatus.UnknownKey);
        }

        var message = CreateMessage(signature!.KeyId, signature.CatalogSha256, signature.Revision, signature.IssuedAt, signature.ExpiresAt);
        using (var key = ImportPublicKey([.. trusted.SubjectPublicKeyInfo]))
        {
            if (!key.VerifyData(message, signature.Signature.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return CatalogSignatureVerification.Failed(CatalogSignatureStatus.BadSignature);
            }
        }

        if (signature.CatalogSha256 != Convert.ToHexStringLower(SHA256.HashData(catalogDocument))
            || signature.Revision != catalogRevision)
        {
            return CatalogSignatureVerification.Failed(CatalogSignatureStatus.CatalogMismatch);
        }

        if (!RevisionFitsIssueTime(signature.Revision, signature.IssuedAt))
        {
            return CatalogSignatureVerification.Failed(CatalogSignatureStatus.RevisionAboveIssueTime);
        }

        var status = ValidityAt(signature.IssuedAt, signature.ExpiresAt, now);
        return status == CatalogSignatureStatus.NotYetValid
            ? CatalogSignatureVerification.Failed(status)
            : CatalogSignatureVerification.Proven(
                status,
                new VerifiedCatalogSignature(signature.KeyId, signature.CatalogSha256, signature.Revision, signature.IssuedAt, signature.ExpiresAt));
    }

    /// <summary>
    /// Whether a signed <paramref name="revision"/> is at most the signature's issue time in Unix
    /// seconds. The issue time itself may be at most <see cref="AllowedClockSkew"/> ahead of the
    /// verifier's clock, so no valid signature can carry a revision far above the present time:
    /// a revision cannot be raised beyond what a genuine later catalog can still exceed.
    /// </summary>
    public static bool RevisionFitsIssueTime(long revision, DateTimeOffset issuedAt) =>
        revision <= issuedAt.ToUnixTimeSeconds();

    /// <summary>
    /// The time part of <see cref="Verify"/> alone: <see cref="CatalogSignatureStatus.Valid"/>,
    /// <see cref="CatalogSignatureStatus.NotYetValid"/> (also for a period that is empty or longer than
    /// <see cref="MaxValidity"/>) or <see cref="CatalogSignatureStatus.Expired"/> for a signature with this
    /// validity period at <paramref name="now"/>. It proves nothing by itself, so it is internal: outside
    /// this assembly the time verdict is read only from a <see cref="VerifiedCatalogSignature"/>
    /// (security review 2026-12-07, sharp-edges M2).
    /// </summary>
    internal static CatalogSignatureStatus ValidityAt(DateTimeOffset issuedAt, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (expiresAt <= issuedAt
            || expiresAt - issuedAt > MaxValidity
            || issuedAt > now + AllowedClockSkew)
        {
            return CatalogSignatureStatus.NotYetValid;
        }

        return now >= expiresAt ? CatalogSignatureStatus.Expired : CatalogSignatureStatus.Valid;
    }

    private static string? String(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset Truncate(DateTimeOffset value) =>
        new(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    private static bool TryParseTimestamp(string? text, out DateTimeOffset value)
    {
        value = default;
        if (text is null
            || !DateTime.TryParseExact(
                text,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return false;
        }

        value = new DateTimeOffset(parsed, TimeSpan.Zero);
        return true;
    }
}
