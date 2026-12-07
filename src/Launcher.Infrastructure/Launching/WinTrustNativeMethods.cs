using System.Runtime.InteropServices;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// The Authenticode functions of <c>wintrust.dll</c> used to check the publisher signature of
/// <c>steam.exe</c> (ADR 0012, O7). The provider structures declare only their leading fields,
/// the ones the verifier reads; they are only read through pointers wintrust returns, never allocated.
/// </summary>
internal static unsafe partial class WinTrustNativeMethods
{
    /// <summary>WINTRUST_ACTION_GENERIC_VERIFY_V2: Authenticode policy.</summary>
    internal static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    internal const uint WtdUiNone = 2;
    internal const uint WtdRevokeNone = 0;
    internal const uint WtdChoiceFile = 1;
    internal const uint WtdStateActionVerify = 1;
    internal const uint WtdStateActionClose = 2;
    internal const uint WtdRevocationCheckNone = 0x10;
    internal const uint WtdCacheOnlyUrlRetrieval = 0x1000;

    /// <summary>WTD_DISABLE_MD2_MD4: refuse MD2 and MD4 hashes anywhere in the signature or the chain.</summary>
    internal const uint WtdDisableMd2Md4 = 0x2000;
    internal const uint WtdUiContextExecute = 0;

    /// <summary>INVALID_HANDLE_VALUE as the window: no interactive user, never any UI.</summary>
    internal static readonly nint NoWindow = -1;

    internal const int TrustENoSignature = unchecked((int)0x800B0100);
    internal const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    internal const int TrustEProviderUnknown = unchecked((int)0x800B0001);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinTrustFileInfo
    {
        public uint StructSize;
        public char* FilePath;
        public nint File;
        public Guid* KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinTrustData
    {
        public uint StructSize;
        public void* PolicyCallbackData;
        public void* SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public WinTrustFileInfo* File;
        public uint StateAction;
        public nint StateData;
        public char* UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public void* SignatureSettings;
    }

    /// <summary>
    /// The leading fields of CRYPT_PROVIDER_SGNR, up to the certificate chain: cbStruct at 0, the
    /// FILETIME sftVerifyAsOf at 4-11, csCertChain at 12 and pasCertChain at 16 (x86 and x64).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct CryptProviderSigner
    {
        public uint StructSize;
        public uint VerifyAsOfLow;
        public uint VerifyAsOfHigh;
        public uint CertChainCount;
        public CryptProviderCert* CertChain;
    }

    /// <summary>
    /// The leading fields of CRYPT_PROVIDER_CERT, up to the certificate: cbStruct at 0, pCert at the
    /// next pointer-aligned offset (8 on x64). The full structure is longer (88 bytes on x64), so
    /// elements of the chain are indexed with the cbStruct wintrust wrote into the first element, bounded.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct CryptProviderCert
    {
        public uint StructSize;
        public CertContext* Cert;
    }

    /// <summary>CERT_CONTEXT.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct CertContext
    {
        public uint EncodingType;
        public byte* Encoded;
        public uint EncodedLength;
        public void* CertInfo;
        public void* Store;
    }

    [LibraryImport("wintrust.dll", EntryPoint = "WinVerifyTrust")]
    internal static partial int WinVerifyTrust(nint window, Guid* action, WinTrustData* data);

    [LibraryImport("wintrust.dll", EntryPoint = "WTHelperProvDataFromStateData")]
    internal static partial nint WTHelperProvDataFromStateData(nint stateData);

    [LibraryImport("wintrust.dll", EntryPoint = "WTHelperGetProvSignerFromChain")]
    internal static partial CryptProviderSigner* WTHelperGetProvSignerFromChain(
        nint providerData,
        uint signerIndex,
        int counterSigner,
        uint counterSignerIndex);
}
