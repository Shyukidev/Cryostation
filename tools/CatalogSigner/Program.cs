using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Launcher.Catalog;

namespace Launcher.CatalogSigner;

/// <summary>
/// Creates the owner's catalog signing key and signs or verifies a catalog. The private key is
/// only ever written as passphrase-encrypted PKCS#8; the passphrase is read without echo, or
/// from one line of redirected standard input. Security review 2026-12-07 (sharp-edges M5,
/// insecure-defaults L2): <c>sign</c> signs only with a key whose ID and public key are a launcher
/// trust root (<see cref="CatalogTrustRoots.Production"/>), and only after comparing the revision with
/// the published catalog (<c>--published</c>) unless that is explicitly waived with
/// <c>--no-published-check</c>; <c>verify</c> checks against the built-in trust roots unless
/// <c>--public-key</c> overrides them. Key retirement (owner decision 2026-12-08,
/// <see cref="CatalogTrustRoots.Retirements"/>): signing with a key that retires others warns that every
/// launcher accepting the catalog refuses the retired keys for good, and signing with a key that can be
/// retired is refused when the published catalog's signature (<c>--published-signature</c>, by default
/// the published catalog's path plus <c>.sig</c>) was made with a key that retires it. With
/// <c>--no-published-check</c> such a key still needs <c>--published-signature</c> and gets the same refusal
/// (security review 2026-12-08, L3); there is no flag that skips it.
/// </summary>
internal static class Program
{
    internal const int Usage = 2;
    internal const int Failure = 1;
    private const int MinPassphraseLength = 12;
    private const int Pbkdf2Iterations = 600_000;
    private const string NoPublishedCheckFlag = "no-published-check";
    private const string PublishedSignatureOption = "published-signature";

    /// <summary>Options that take no value.</summary>
    private static readonly string[] Flags = [NoPublishedCheckFlag];

    private static int Main(string[] args) => Run(args, Console.Out, Console.Error, ReadPassphrase);

    /// <summary>
    /// Runs one command against the launcher's built-in trust roots. <paramref name="readPassphrase"/>
    /// receives the prompt and whether the passphrase must be confirmed; tests pass a throwaway
    /// passphrase through it.
    /// </summary>
    internal static int Run(string[] args, TextWriter output, TextWriter error, Func<string, bool, string> readPassphrase) =>
        Run(args, output, error, readPassphrase, CatalogTrustRoots.Production);

    /// <summary>
    /// Runs one command against <paramref name="trustRoots"/>, the keys a launcher built from the same
    /// sources trusts. Only tests pass other roots (their throwaway keys); the program always uses
    /// <see cref="CatalogTrustRoots.Production"/>.
    /// </summary>
    internal static int Run(
        string[] args,
        TextWriter output,
        TextWriter error,
        Func<string, bool, string> readPassphrase,
        IReadOnlyList<CatalogSigningKey> trustRoots)
    {
        ArgumentNullException.ThrowIfNull(trustRoots);
        if (args.Length == 0 || !TryParseOptions(args[1..], out var options))
        {
            return PrintUsage(error);
        }

        if (args[0] != "sign" && (options.ContainsKey(NoPublishedCheckFlag) || options.ContainsKey(PublishedSignatureOption)))
        {
            return PrintUsage(error);
        }

        // The launcher's relation between these roots, matched by key ID exactly as a launcher matches it.
        var retirements = CatalogKeyRetirement.Among(trustRoots, CatalogTrustRoots.Retirements);

        try
        {
            return args[0] switch
            {
                "keygen" => KeyGen(options, output, error, readPassphrase),
                "sign" => Sign(options, output, error, readPassphrase, trustRoots, retirements),
                "verify" => Verify(options, output, error, trustRoots),
                _ => PrintUsage(error)
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or CryptographicException or ArgumentException or FormatException or InvalidDataException
            // A --catalog that cannot be measured (a pipe or device: FileStream.Length) is refused
            // before anything is signed or written (q89 L3).
            or NotSupportedException)
        {
            error.WriteLine($"error: {exception.Message}");
            return Failure;
        }
    }

    private static int KeyGen(
        Dictionary<string, string> options, TextWriter output, TextWriter error, Func<string, bool, string> readPassphrase)
    {
        if (!options.TryGetValue("key-id", out var keyId) || !options.TryGetValue("out", out var outputPath))
        {
            return PrintUsage(error);
        }

        if (!CatalogSignatures.IsValidKeyId(keyId))
        {
            error.WriteLine("error: the key ID must match [a-z0-9][a-z0-9-]{0,31}.");
            return Usage;
        }

        var passphrase = readPassphrase("New passphrase: ", true);
        if (passphrase.Length < MinPassphraseLength)
        {
            error.WriteLine($"error: the passphrase must have at least {MinPassphraseLength} characters.");
            return Failure;
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportEncryptedPkcs8PrivateKeyPem(
            passphrase,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Pbkdf2Iterations));
        using (var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            writer.Write(pem);
        }

        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        output.WriteLine($"Wrote the encrypted private key to {outputPath}. Keep it and its passphrase offline and backed up.");
        output.WriteLine($"Key ID:     {keyId}");
        output.WriteLine($"Public key: {publicKey}");
        output.WriteLine($"Trust root: CatalogSigningKey.FromBase64(\"{keyId}\", \"{publicKey}\")");
        return 0;
    }

    private static int Sign(
        Dictionary<string, string> options,
        TextWriter output,
        TextWriter error,
        Func<string, bool, string> readPassphrase,
        IReadOnlyList<CatalogSigningKey> trustRoots,
        IReadOnlyList<CatalogKeyRetirement> retirements)
    {
        if (!options.TryGetValue("catalog", out var catalogPath)
            || !options.TryGetValue("key", out var keyPath)
            || !options.TryGetValue("key-id", out var keyId))
        {
            return PrintUsage(error);
        }

        var hasPublished = options.TryGetValue("published", out var publishedPath);
        var waived = options.ContainsKey(NoPublishedCheckFlag);
        if (hasPublished == waived)
        {
            error.WriteLine(waived
                ? "error: give either --published <catalog.json> or --no-published-check, not both. Nothing was written."
                : "error: refusing to sign without comparing the revision with the published catalog. Pass --published "
                  + "<catalog.json> (a copy of the catalog that is live now), or --no-published-check only for the first "
                  + "catalog or a reset after a launcher update that removed the old key. Nothing was written.");
            return Usage;
        }

        // A key that can be retired reads the live signature even with --no-published-check (L3).
        if (!hasPublished && options.ContainsKey(PublishedSignatureOption) && RetiringKeysOf(keyId, retirements).Length == 0)
        {
            error.WriteLine("error: --published-signature needs --published. Nothing was written.");
            return Usage;
        }

        // Before anything is read or decrypted: only a launcher trust root can sign a catalog that launchers accept.
        var root = trustRoots.FirstOrDefault(candidate => string.Equals(candidate.KeyId, keyId, StringComparison.Ordinal));
        if (root is null)
        {
            error.WriteLine(
                $"error: refusing to sign: key ID {keyId} is not a trust root of this launcher build, so every launcher would "
                + "refuse the signature. Nothing was written.");
            return Failure;
        }

        var days = 90;
        if (options.TryGetValue("valid-days", out var text)
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out days) || days is < 1 or > 400))
        {
            error.WriteLine("error: --valid-days must be a whole number from 1 to 400.");
            return Usage;
        }

        var outputPath = options.TryGetValue("out", out var given) ? given : catalogPath + ".sig";
        var catalog = PublishedRevisionCheck.ReadCatalogFile(catalogPath);
        if (!CatalogDocumentReader.TryRead(catalog, out var snapshot, out var invalid))
        {
            error.WriteLine($"error: the catalog is not valid: {invalid!.Message}");
            return Failure;
        }

        var revision = snapshot!.Revision;

        // The revision is checked before the key is decrypted, so a refused catalog never
        // asks for the passphrase. The launcher refuses a signature whose revision is higher than
        // its issue time in Unix seconds (CatalogSignatureStatus.RevisionAboveIssueTime).
        var now = DateTimeOffset.UtcNow;
        if (!CatalogSignatures.RevisionFitsIssueTime(revision, now))
        {
            error.WriteLine(
                $"error: refusing to sign: revision {revision} is higher than the current time in Unix seconds "
                + $"({now.ToUnixTimeSeconds()}), so the launcher would refuse the signature. Use a lower revision. Nothing was written.");
            return Failure;
        }

        if (hasPublished)
        {
            if (RefuseSameFile(catalogPath, publishedPath!, error))
            {
                return Failure;
            }

            if (!PublishedRevisionCheck.Supersedes(catalog, revision, publishedPath!, out var message))
            {
                error.WriteLine($"error: refusing to sign: {message} Nothing was written.");
                return Failure;
            }

            output.WriteLine($"Published catalog check: {message}");
            if (RefuseRetiredByPublished(keyId, publishedPath!, options, trustRoots, retirements, error))
            {
                return Failure;
            }
        }
        else
        {
            error.WriteLine(
                "warning: --no-published-check was given, so the revision was not compared with the published one. "
                + "Use it only for the first catalog or a reset after a launcher update that removed the old key; "
                + "never to switch to the backup key while the old key is still trusted. A key that another trusted key "
                + "retires still needs --published-signature, and signing with it is refused when the live catalog is "
                + "signed with a key that retires it.");
            if (RefuseRetiredByLiveSignature(keyId, options, trustRoots, retirements, error))
            {
                return Failure;
            }
        }

        var retired = retirements
            .Where(retirement => string.Equals(retirement.RetiringKeyId, keyId, StringComparison.Ordinal))
            .Select(retirement => retirement.RetiredKeyId)
            .ToArray();
        if (retired.Length > 0)
        {
            error.WriteLine(
                $"warning: key {keyId} retires {string.Join(", ", retired)}. Every launcher that accepts this catalog will "
                + $"permanently refuse catalogs signed with {string.Join(", ", retired)}. Sign with {keyId} only when that key "
                + "is lost or stolen, and publish a security notice.");
        }

        using var key = ECDsa.Create();
        key.ImportFromEncryptedPem(File.ReadAllText(keyPath), readPassphrase("Passphrase: ", false));
        if (!key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual([.. root.SubjectPublicKeyInfo]))
        {
            error.WriteLine(
                $"error: refusing to sign: the private key does not belong to trust root {keyId}, so every launcher would "
                + "refuse the signature. Nothing was written.");
            return Failure;
        }

        var issuedAt = DateTimeOffset.UtcNow;
        var signature = CatalogSignatures.Sign(catalog, keyId, key, issuedAt, issuedAt.AddDays(days));

        // Checked against the trust root itself, exactly as a launcher checks it.
        var verification = CatalogSignatures.Verify(catalog, revision, signature, [root], issuedAt);
        if (!verification.IsValid)
        {
            error.WriteLine($"error: the new signature did not verify ({verification.Status}); nothing was written.");
            return Failure;
        }

        File.WriteAllBytes(outputPath, signature);
        output.WriteLine($"Signed catalog revision {revision} with key {keyId}, valid for {days} days. Wrote {outputPath}.");
        return 0;
    }

    private static int Verify(
        Dictionary<string, string> options, TextWriter output, TextWriter error, IReadOnlyList<CatalogSigningKey> trustRoots)
    {
        if (!options.TryGetValue("catalog", out var catalogPath))
        {
            return PrintUsage(error);
        }

        var hasKeyId = options.TryGetValue("key-id", out var keyId);
        IReadOnlyList<CatalogSigningKey> trusted;
        if (options.TryGetValue("public-key", out var publicKey))
        {
            // An explicit override, for example to check a catalog against a key that is not built in yet.
            if (!hasKeyId)
            {
                return PrintUsage(error);
            }

            trusted = [CatalogSigningKey.FromBase64(keyId!, publicKey)];
            var builtIn = trustRoots.FirstOrDefault(root => string.Equals(root.KeyId, keyId, StringComparison.Ordinal));
            output.WriteLine(builtIn is not null && builtIn.SubjectPublicKeyInfo.SequenceEqual(trusted[0].SubjectPublicKeyInfo)
                ? $"Checked against trust root {keyId} (the given public key matches the built-in one)."
                : $"Checked against the given public key for {keyId}, which is NOT this launcher build's trust root.");
        }
        else if (hasKeyId)
        {
            trusted = [.. trustRoots.Where(root => string.Equals(root.KeyId, keyId, StringComparison.Ordinal))];
            if (trusted.Count == 0)
            {
                error.WriteLine($"error: key ID {keyId} is not a trust root of this launcher build; pass --public-key to check against another key.");
                return Failure;
            }

            output.WriteLine($"Checked against trust root {keyId}.");
        }
        else
        {
            trusted = trustRoots;
            output.WriteLine("Checked against every trust root of this launcher build.");
        }

        var signaturePath = options.TryGetValue("signature", out var given) ? given : catalogPath + ".sig";
        var catalog = PublishedRevisionCheck.ReadCatalogFile(catalogPath);
        if (!CatalogDocumentReader.TryRead(catalog, out var snapshot, out var invalid))
        {
            error.WriteLine($"error: the catalog is not valid: {invalid!.Message}");
            return Failure;
        }

        var verification = CatalogSignatures.Verify(
            catalog,
            snapshot!.Revision,
            File.ReadAllBytes(signaturePath),
            trusted,
            DateTimeOffset.UtcNow);
        output.WriteLine($"Signature status: {verification.Status}");

        var supersedes = true;
        if (options.TryGetValue("published", out var publishedPath))
        {
            if (RefuseSameFile(catalogPath, publishedPath, error))
            {
                return Failure;
            }

            supersedes = PublishedRevisionCheck.Supersedes(catalog, snapshot.Revision, publishedPath, out var message);
            if (supersedes)
            {
                output.WriteLine($"Published catalog check: {message}");
            }
            else
            {
                error.WriteLine($"error: {message}");
            }
        }

        return verification.IsValid && supersedes ? 0 : Failure;
    }

    /// <summary>
    /// For a key that another trusted key retires: reads the published catalog's signature (by default
    /// <c>&lt;published&gt;.sig</c>, the same convention as the launcher's signature address) and refuses
    /// when it was made with a key that retires <paramref name="keyId"/>, because every launcher that
    /// accepted the published catalog refuses <paramref name="keyId"/> from then on. A published signature
    /// that is missing, unreadable or does not verify for the published catalog with a trust root is a
    /// refusal too: without it the signer cannot tell. Returns true when it refused.
    /// </summary>
    private static bool RefuseRetiredByPublished(
        string keyId,
        string publishedPath,
        Dictionary<string, string> options,
        IReadOnlyList<CatalogSigningKey> trustRoots,
        IReadOnlyList<CatalogKeyRetirement> retirements,
        TextWriter error)
    {
        var retiringKeyIds = RetiringKeysOf(keyId, retirements);
        if (retiringKeyIds.Length == 0)
        {
            return false;
        }

        var signaturePath = options.TryGetValue(PublishedSignatureOption, out var given) ? given : publishedPath + ".sig";
        byte[] published;
        byte[] signature;
        try
        {
            published = PublishedRevisionCheck.ReadCatalogFile(publishedPath);
            signature = ReadSignatureFile(signaturePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            error.WriteLine(
                $"error: refusing to sign: key {keyId} is retired by {string.Join(", ", retiringKeyIds)}, so the published "
                + $"catalog's signature must show which key signed it, but it could not be read: {exception.Message} Pass "
                + "--published-signature <published catalog.json.sig> (a copy of the signature that is live now). Nothing was written.");
            return true;
        }

        if (!CatalogDocumentReader.TryRead(published, out var snapshot, out var invalid))
        {
            error.WriteLine($"error: refusing to sign: the published catalog is not a valid catalog: {invalid!.Message} Nothing was written.");
            return true;
        }

        var verification = CatalogSignatures.Verify(published, snapshot!.Revision, signature, trustRoots, DateTimeOffset.UtcNow);
        if (verification.Signature is not { } proven)
        {
            error.WriteLine(
                $"error: refusing to sign: the published catalog's signature does not verify for the published catalog with a "
                + $"trust root of this launcher build ({verification.Status}), so it cannot show whether {keyId} is retired. "
                + "Pass the signature that is live now with --published-signature. Nothing was written.");
            return true;
        }

        if (retiringKeyIds.Contains(proven.KeyId, StringComparer.Ordinal))
        {
            error.WriteLine(
                $"error: refusing to sign: the published catalog is signed with {proven.KeyId}, which retires {keyId}. Every "
                + $"launcher that accepted it refuses {keyId} for good, so it would reject this signature. Sign with "
                + $"{proven.KeyId} instead. Nothing was written.");
            return true;
        }

        return false;
    }

    /// <summary>
    /// The <c>--no-published-check</c> variant of <see cref="RefuseRetiredByPublished"/> (security review
    /// 2026-12-08, L3): for a key that another trusted key retires, <c>--published-signature</c> (the live
    /// signature) is required. Without the published catalog it cannot be bound to a document, so it is checked
    /// as far as it can be: it must parse and its ECDSA signature must verify with the trust root it names.
    /// Signing is refused when that key retires <paramref name="keyId"/>, or when the signature is missing,
    /// unreadable or does not verify. Returns true when it refused.
    /// </summary>
    private static bool RefuseRetiredByLiveSignature(
        string keyId,
        Dictionary<string, string> options,
        IReadOnlyList<CatalogSigningKey> trustRoots,
        IReadOnlyList<CatalogKeyRetirement> retirements,
        TextWriter error)
    {
        var retiringKeyIds = RetiringKeysOf(keyId, retirements);
        if (retiringKeyIds.Length == 0)
        {
            return false;
        }

        if (!options.TryGetValue(PublishedSignatureOption, out var signaturePath))
        {
            error.WriteLine(
                $"error: refusing to sign: key {keyId} is retired by {string.Join(", ", retiringKeyIds)} on every launcher "
                + "that has accepted a catalog signed with that key, and --no-published-check skips the published catalog. "
                + "Pass --published-signature <published catalog.json.sig> (a copy of the signature that is live now), or "
                + "use --published. There is no option to skip this check. Nothing was written.");
            return true;
        }

        byte[] bytes;
        try
        {
            bytes = ReadSignatureFile(signaturePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            error.WriteLine(
                $"error: refusing to sign: the live signature given with --published-signature could not be read: "
                + $"{exception.Message} Nothing was written.");
            return true;
        }

        var root = CatalogSignatures.TryParse(bytes, out var live)
            ? trustRoots.FirstOrDefault(candidate => string.Equals(candidate.KeyId, live!.KeyId, StringComparison.Ordinal))
            : null;
        var verified = false;
        if (root is not null)
        {
            var message = CatalogSignatures.CreateMessage(live!.KeyId, live.CatalogSha256, live.Revision, live.IssuedAt, live.ExpiresAt);
            using var publicKey = CatalogSignatures.ImportPublicKey([.. root.SubjectPublicKeyInfo]);
            verified = publicKey.VerifyData(
                message, live.Signature.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        if (!verified)
        {
            error.WriteLine(
                "error: refusing to sign: the live signature given with --published-signature is not a signature made "
                + $"with a trust root of this launcher build, so it cannot show whether {keyId} is retired. Nothing was written.");
            return true;
        }

        if (retiringKeyIds.Contains(live!.KeyId, StringComparer.Ordinal))
        {
            error.WriteLine(
                $"error: refusing to sign: the published catalog is signed with {live.KeyId}, which retires {keyId}. Every "
                + $"launcher that accepted it refuses {keyId} for good, so it would reject this signature. Sign with "
                + $"{live.KeyId} instead. Nothing was written.");
            return true;
        }

        // Security review 2026-12-08 follow-up, L4: without the published catalog the signature is not bound to a
        // document, so any old genuine signature would otherwise pass as "live". The signature that is live now
        // is one the launcher accepts now: within its validity period, with a revision that fits its issue time.
        var liveness = LiveSignatureProblem(live, DateTimeOffset.UtcNow);
        if (liveness is not null)
        {
            error.WriteLine(
                $"error: refusing to sign: the signature given with --published-signature {liveness}, so it is not the "
                + "signature that is live now and cannot show whether "
                + $"{keyId} is retired (key {live.KeyId}, revision {live.Revision.ToString(CultureInfo.InvariantCulture)}, "
                + $"issued {live.IssuedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}). "
                + "Pass a copy of the signature that is published now. Nothing was written.");
            return true;
        }

        return false;
    }

    /// <summary>
    /// Why a live signature is not one a launcher accepts at <paramref name="now"/> (expired, not yet valid, an
    /// invalid validity period, or a revision above its issue time), or <see langword="null"/> when it is. Mirrors
    /// the time rules of <see cref="CatalogSignatures.Verify"/>.
    /// </summary>
    private static string? LiveSignatureProblem(CatalogSignatureDocument live, DateTimeOffset now)
    {
        if (live.ExpiresAt <= live.IssuedAt || live.ExpiresAt - live.IssuedAt > CatalogSignatures.MaxValidity)
        {
            return "has an invalid validity period";
        }

        if (live.IssuedAt > now + CatalogSignatures.AllowedClockSkew)
        {
            return "is not yet valid";
        }

        if (now >= live.ExpiresAt)
        {
            return "has expired";
        }

        return CatalogSignatures.RevisionFitsIssueTime(live.Revision, live.IssuedAt)
            ? null
            : "carries a revision above its issue time";
    }

    private static string[] RetiringKeysOf(string keyId, IReadOnlyList<CatalogKeyRetirement> retirements) =>
        [.. retirements
            .Where(retirement => string.Equals(retirement.RetiredKeyId, keyId, StringComparison.Ordinal))
            .Select(retirement => retirement.RetiringKeyId)];

    private static byte[] ReadSignatureFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > CatalogSignatures.MaxDocumentBytes)
        {
            throw new InvalidDataException($"{path} exceeds the {CatalogSignatures.MaxDocumentBytes}-byte signature document limit.");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// --published must name the copy that is live now, never the catalog being signed: the same
    /// file always "supersedes" itself (an unchanged re-sign), so the rollback check would pass
    /// without comparing anything (q89).
    /// </summary>
    private static bool RefuseSameFile(string catalogPath, string publishedPath, TextWriter error)
    {
        if (!CatalogFileIdentity.AreSameFile(catalogPath, publishedPath))
        {
            return false;
        }

        error.WriteLine(
            "error: --published names the same file as --catalog, so the revision cannot be compared with the published catalog. "
            + "Pass a copy of the catalog that is published now. Nothing was written.");
        return true;
    }

    private static bool TryParseOptions(string[] args, out Dictionary<string, string> options)
    {
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        while (index < args.Length)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal))
            {
                return false;
            }

            var name = args[index][2..];
            if (Flags.Contains(name, StringComparer.Ordinal))
            {
                if (!options.TryAdd(name, string.Empty))
                {
                    return false;
                }

                index++;
                continue;
            }

            if (index + 1 >= args.Length || !options.TryAdd(name, args[index + 1]))
            {
                return false;
            }

            index += 2;
        }

        return true;
    }

    private static string ReadPassphrase(string prompt, bool confirm)
    {
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine() ?? string.Empty;
        }

        var first = ReadHidden(prompt);
        if (confirm && ReadHidden("Repeat passphrase: ") != first)
        {
            throw new ArgumentException("The passphrases do not match.");
        }

        return first;
    }

    private static string ReadHidden(string prompt)
    {
        Console.Error.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }

    private static int PrintUsage(TextWriter error)
    {
        var retirements = string.Join(
            "; ",
            CatalogTrustRoots.Retirements.Select(retirement => $"{retirement.RetiringKeyId} retires {retirement.RetiredKeyId}"));
        error.WriteLine($"""
            Usage:
              cryostation-catalog-signer keygen --key-id <id> --out <private-key.pem>
              cryostation-catalog-signer sign --catalog <catalog.json> --key <private-key.pem> --key-id <id> (--published <published catalog.json> | --no-published-check) [--published-signature <published catalog.json.sig>] [--valid-days 1-400] [--out <catalog.json.sig>]
              cryostation-catalog-signer verify --catalog <catalog.json> [--key-id <id> [--public-key <base64>]] [--signature <catalog.json.sig>] [--published <published catalog.json>]

            sign signs only with a key whose ID and public key are a trust root of this launcher build.
            --published compares the catalog with the currently published one: a lower revision,
            or the same revision with changed content, is refused. sign needs --published, or
            --no-published-check for the first catalog or a reset after a launcher update that
            removed the old key. Never use --no-published-check to switch to the backup key while
            the old key is still trusted.
            Signing with a key that retires another ({retirements}) makes every
            launcher that accepts the catalog refuse the retired key for good. Signing with a key that can be retired also reads the published
            signature (--published-signature, default <published catalog.json>.sig; required
            with --no-published-check) and is refused when the published catalog is signed
            with a key that retires it.
            verify checks against this build's trust roots; --public-key overrides them.
            """);
        return Usage;
    }
}
