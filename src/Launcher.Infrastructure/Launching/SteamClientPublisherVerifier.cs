using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using static Launcher.Infrastructure.Launching.WinTrustNativeMethods;

namespace Launcher.Infrastructure.Launching;

/// <summary>The outcome of the publisher check of <c>steam.exe</c> (ADR 0012, O7). Only <see cref="SignedByValve"/> allows the start.</summary>
public enum SteamClientSignatureCheck
{
    /// <summary>A valid Authenticode signature whose signer is Valve Corp.</summary>
    SignedByValve,

    /// <summary>The file has no embedded Authenticode signature.</summary>
    NotSigned,

    /// <summary>
    /// A signature exists but does not verify: the file was changed after signing, the chain is not
    /// trusted, the signature is malformed, or the check itself failed.
    /// </summary>
    NotTrusted,

    /// <summary>A valid signature from a publisher other than Valve Corp.</summary>
    OtherPublisher
}

/// <summary>
/// Checks the publisher signature of the validated <c>steam.exe</c> through the handle the planner
/// already holds, so the file that is checked is the file that is started.
/// </summary>
public interface ISteamClientPublisherVerifier
{
    /// <param name="file">The held handle of <c>steam.exe</c>: read access, no write or delete sharing.</param>
    /// <param name="finalPath">The final path resolved through that handle.</param>
    /// <remarks>Must not open the file again by path, must not throw for an untrusted file, and must not use the network.</remarks>
    SteamClientSignatureCheck Verify(SafeFileHandle file, string finalPath);
}

/// <summary>
/// ADR 0012, O7: <c>WinVerifyTrust</c> with the Authenticode policy (WINTRUST_ACTION_GENERIC_VERIFY_V2)
/// on the held handle, without UI, without revocation checks, with cache-only URL retrieval (the
/// check is documented not to go to the network and works offline) and with MD2/MD4 refused. After a
/// successful verification the primary signer's chain is read from wintrust's own state (no second
/// open of the file): the root of that chain must be present, byte for byte, in the machine-wide
/// trusted root store (LocalMachine\Root, opened read-only), so a root that a user added only to their
/// own CurrentUser store is not enough; and the leaf's subject must carry exactly one O and exactly
/// one CN, both <c>Valve Corp.</c>, exactly one C = <c>US</c> and exactly one S = <c>Washington</c>.
/// The issuing CA is not pinned; an expired leaf with a valid timestamp passes because the
/// Authenticode policy accepts it. Never throws for an unusable handle or a missing wintrust: every
/// failure is <see cref="SteamClientSignatureCheck.NotTrusted"/>. Nothing is logged here; the caller
/// reports only the error kind.
/// </summary>
public sealed unsafe class WindowsSteamClientPublisherVerifier : ISteamClientPublisherVerifier
{
    /// <summary>The required organization and common name of the signer's subject.</summary>
    public const string ValvePublisher = "Valve Corp.";

    /// <summary>The required country (C) of the signer's subject.</summary>
    public const string ValveCountry = "US";

    /// <summary>The required state or province (S/ST) of the signer's subject.</summary>
    public const string ValveState = "Washington";

    /// <summary>The wintrust provider flags of the check: no revocation, cache-only retrieval, no MD2/MD4.</summary>
    internal const uint VerificationProviderFlags = WtdRevocationCheckNone | WtdCacheOnlyUrlRetrieval | WtdDisableMd2Md4;

    private const string OrganizationOid = "2.5.4.10";
    private const string CommonNameOid = "2.5.4.3";
    private const string CountryOid = "2.5.4.6";
    private const string StateOid = "2.5.4.8";
    private const int MaxCertificateLength = 64 * 1024;

    /// <summary>An upper bound on the signer's chain length; a real Authenticode chain has 2-5 elements.</summary>
    private const uint MaxChainLength = 16;

    /// <summary>The smallest CRYPT_PROVIDER_CERT that still contains pCert.</summary>
    private static readonly uint MinProviderCertSize = (uint)sizeof(CryptProviderCert);

    /// <summary>An upper bound on CRYPT_PROVIDER_CERT's cbStruct (88 bytes on x64 today).</summary>
    private const uint MaxProviderCertSize = 512;

    public SteamClientSignatureCheck Verify(SafeFileHandle file, string finalPath)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrEmpty(finalPath);
        if (!OperatingSystem.IsWindows() || file.IsInvalid || file.IsClosed)
        {
            return SteamClientSignatureCheck.NotTrusted;
        }

        SignerCertificates? signer;
        var addedReference = false;
        try
        {
            file.DangerousAddRef(ref addedReference);
            var status = VerifyHandle(file.DangerousGetHandle(), finalPath, out signer);
            if (status != SteamClientSignatureCheck.SignedByValve)
            {
                return status;
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // The handle was closed in the meantime, or wintrust cannot be used: fail closed.
            return SteamClientSignatureCheck.NotTrusted;
        }
        finally
        {
            if (addedReference)
            {
                file.DangerousRelease();
            }
        }

        if (signer is null || !IsMachineTrustedRoot(signer.Root))
        {
            return SteamClientSignatureCheck.NotTrusted;
        }

        return IsValvePublisher(signer.Subject) ? SteamClientSignatureCheck.SignedByValve : SteamClientSignatureCheck.OtherPublisher;
    }

    /// <summary>The leaf's subject and the chain root's encoded bytes, copied out of wintrust's state.</summary>
    private sealed record SignerCertificates(X500DistinguishedName Subject, byte[] Root);

    /// <summary>
    /// Runs WinVerifyTrust. Returns <see cref="SteamClientSignatureCheck.SignedByValve"/> only as
    /// "verified, look at <paramref name="signer"/>"; the publisher and root rules are applied by the caller.
    /// </summary>
    private static SteamClientSignatureCheck VerifyHandle(nint handle, string finalPath, out SignerCertificates? signer)
    {
        signer = null;
        var action = GenericVerifyV2;
        fixed (char* path = finalPath)
        {
            var fileInfo = new WinTrustFileInfo
            {
                StructSize = (uint)sizeof(WinTrustFileInfo),
                FilePath = path,
                File = handle,
                KnownSubject = null
            };
            var data = new WinTrustData
            {
                StructSize = (uint)sizeof(WinTrustData),
                UiChoice = WtdUiNone,
                RevocationChecks = WtdRevokeNone,
                UnionChoice = WtdChoiceFile,
                File = &fileInfo,
                StateAction = WtdStateActionVerify,
                ProviderFlags = VerificationProviderFlags,
                UiContext = WtdUiContextExecute
            };

            var opened = false;
            try
            {
                var status = WinVerifyTrust(NoWindow, &action, &data);
                opened = true;
                if (status != 0)
                {
                    return status is TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown
                        ? SteamClientSignatureCheck.NotSigned
                        : SteamClientSignatureCheck.NotTrusted;
                }

                // Copied before the state is closed below: nothing points into wintrust's state afterwards.
                signer = ReadSignerCertificates(data.StateData);
                return signer is null ? SteamClientSignatureCheck.NotTrusted : SteamClientSignatureCheck.SignedByValve;
            }
            finally
            {
                // Always release wintrust's state, also when the verification failed. Skipped only when
                // the first call never ran (wintrust could not be loaded), so there is nothing to release.
                if (opened)
                {
                    data.StateAction = WtdStateActionClose;
                    _ = WinVerifyTrust(NoWindow, &action, &data);
                }
            }
        }
    }

    /// <summary>
    /// The primary signer's leaf subject and chain root (<c>pasCertChain[csCertChain - 1]</c>), read
    /// from wintrust's state and copied; null when anything is missing, malformed or out of bounds.
    /// </summary>
    private static SignerCertificates? ReadSignerCertificates(nint stateData)
    {
        if (stateData == 0)
        {
            return null;
        }

        var providerData = WTHelperProvDataFromStateData(stateData);
        if (providerData == 0)
        {
            return null;
        }

        var signer = WTHelperGetProvSignerFromChain(providerData, 0, 0, 0);
        if (signer is null
            || signer->StructSize < (uint)sizeof(CryptProviderSigner)
            || signer->CertChainCount is 0 or > MaxChainLength
            || signer->CertChain is null)
        {
            return null;
        }

        var leaf = CopyCertificate(signer, 0);
        var root = CopyCertificate(signer, signer->CertChainCount - 1);
        if (leaf is null || root is null)
        {
            return null;
        }

        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(leaf);
            return new SignerCertificates(new X500DistinguishedName(certificate.SubjectName.RawData), root);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// The encoded bytes of the chain element at <paramref name="index"/>, copied. Elements are
    /// CRYPT_PROVIDER_CERT structures whose full size is longer than the fields declared here, so the
    /// array is indexed with the cbStruct wintrust wrote into the first element; that stride must cover
    /// pCert, must not exceed <see cref="MaxProviderCertSize"/>, and every element must carry the same
    /// cbStruct. The index is checked against csCertChain.
    /// </summary>
    private static byte[]? CopyCertificate(CryptProviderSigner* signer, uint index)
    {
        if (index >= signer->CertChainCount)
        {
            return null;
        }

        var stride = signer->CertChain->StructSize;
        if (stride < MinProviderCertSize || stride > MaxProviderCertSize)
        {
            return null;
        }

        var element = (CryptProviderCert*)((byte*)signer->CertChain + (nuint)index * stride);
        if (element->StructSize != stride || element->Cert is null)
        {
            return null;
        }

        var context = element->Cert;
        if (context->Encoded is null || context->EncodedLength == 0 || context->EncodedLength > MaxCertificateLength)
        {
            return null;
        }

        return new ReadOnlySpan<byte>(context->Encoded, (int)context->EncodedLength).ToArray();
    }

    /// <summary>
    /// True when a certificate with the same SHA-1 thumbprint and the same encoded bytes is in the
    /// machine-wide trusted root store, opened read-only and only if it exists. CurrentUser roots do not count.
    /// </summary>
    private static bool IsMachineTrustedRoot(byte[] encodedRoot)
    {
        try
        {
            string thumbprint;
            using (var root = X509CertificateLoader.LoadCertificate(encodedRoot))
            {
                thumbprint = root.Thumbprint;
            }

            using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var all = store.Certificates;
            X509Certificate2Collection? matches = null;
            try
            {
                matches = all.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
                foreach (var candidate in matches)
                {
                    if (candidate.RawDataMemory.Span.SequenceEqual(encodedRoot))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                DisposeAll(matches);
                DisposeAll(all);
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static void DisposeAll(X509Certificate2Collection? certificates)
    {
        if (certificates is null)
        {
            return;
        }

        foreach (var certificate in certificates)
        {
            certificate.Dispose();
        }
    }

    /// <summary>
    /// True when the parsed subject has no multi-valued RDN (which could hide an attribute) and has
    /// exactly one O and exactly one CN, each exactly <see cref="ValvePublisher"/>, exactly one C, exactly
    /// <see cref="ValveCountry"/>, and exactly one S, exactly <see cref="ValveState"/> (all ordinal).
    /// Other attributes (locality, organizational unit, ...) are not constrained.
    /// </summary>
    internal static bool IsValvePublisher(X500DistinguishedName subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var organizations = 0;
        var commonNames = 0;
        var countries = 0;
        var states = 0;
        try
        {
            foreach (var name in subject.EnumerateRelativeDistinguishedNames())
            {
                if (name.HasMultipleElements)
                {
                    return false;
                }

                var oid = name.GetSingleElementType().Value;
                var required = oid switch
                {
                    OrganizationOid or CommonNameOid => ValvePublisher,
                    CountryOid => ValveCountry,
                    StateOid => ValveState,
                    _ => null
                };
                if (required is null)
                {
                    continue;
                }

                if (!string.Equals(name.GetSingleElementValue(), required, StringComparison.Ordinal))
                {
                    return false;
                }

                switch (oid)
                {
                    case OrganizationOid:
                        organizations++;
                        break;
                    case CommonNameOid:
                        commonNames++;
                        break;
                    case CountryOid:
                        countries++;
                        break;
                    default:
                        states++;
                        break;
                }
            }
        }
        catch (CryptographicException)
        {
            return false;
        }

        return organizations == 1 && commonNames == 1 && countries == 1 && states == 1;
    }
}
