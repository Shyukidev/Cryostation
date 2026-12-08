using Launcher.App.Resources;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;

namespace Launcher.App.ViewModels;

/// <summary>Maps catalog and download outcomes to user-facing text and status tones.</summary>
public static class CatalogTexts
{
    private const double Kilobyte = 1024;

    public static string CatalogFailureText(CatalogFailureKind failure) => failure switch
    {
        CatalogFailureKind.Network => AppStrings.CatalogFailedNetwork,
        CatalogFailureKind.Timeout => AppStrings.CatalogFailedTimeout,
        CatalogFailureKind.HttpStatus => AppStrings.CatalogFailedHttpStatus,
        CatalogFailureKind.RateLimited => AppStrings.CatalogFailedRateLimited,
        CatalogFailureKind.RedirectRejected => AppStrings.CatalogFailedRedirectRejected,
        CatalogFailureKind.TooLarge => AppStrings.CatalogFailedTooLarge,
        CatalogFailureKind.InvalidDocument => AppStrings.CatalogFailedInvalidDocument,
        CatalogFailureKind.Rollback => AppStrings.CatalogFailedRollback,
        CatalogFailureKind.SignatureInvalid => AppStrings.CatalogFailedSignatureInvalid,
        CatalogFailureKind.SignatureRequired => AppStrings.CatalogFailedSignatureRequired,
        CatalogFailureKind.Storage => AppStrings.CatalogFailedStorage,
        CatalogFailureKind.SigningKeyRetired => AppStrings.CatalogFailedSigningKeyRetired,
        _ => AppStrings.CatalogFailedUnexpected
    };

    public static string DownloadFailureText(DownloadFailureKind failure) => failure switch
    {
        DownloadFailureKind.Network => AppStrings.DownloadFailedNetwork,
        DownloadFailureKind.Timeout => AppStrings.DownloadFailedTimeout,
        DownloadFailureKind.HttpStatus => AppStrings.DownloadFailedHttpStatus,
        DownloadFailureKind.RateLimited => AppStrings.DownloadFailedRateLimited,
        DownloadFailureKind.RedirectRejected => AppStrings.DownloadFailedRedirectRejected,
        DownloadFailureKind.SizeMismatch => AppStrings.DownloadFailedSizeMismatch,
        DownloadFailureKind.TooLarge => AppStrings.DownloadFailedTooLarge,
        DownloadFailureKind.HashMismatch => AppStrings.DownloadFailedHashMismatch,
        DownloadFailureKind.InvalidPackage => AppStrings.DownloadFailedInvalidPackage,
        DownloadFailureKind.Storage => AppStrings.DownloadFailedStorage,
        _ => AppStrings.DownloadFailedUnexpected
    };

    public static string DownloadStateText(DownloadState state) => state switch
    {
        DownloadState.Queued => AppStrings.DownloadQueued,
        DownloadState.Downloading => AppStrings.DownloadDownloading,
        DownloadState.Verifying => AppStrings.DownloadVerifying,
        DownloadState.Completed => AppStrings.DownloadCompleted,
        DownloadState.Failed => AppStrings.DownloadFailed,
        DownloadState.Cancelled => AppStrings.DownloadCancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };

    public static StatusTone DownloadStateTone(DownloadState state) => state switch
    {
        DownloadState.Downloading or DownloadState.Verifying => StatusTone.Info,
        DownloadState.Completed => StatusTone.Success,
        DownloadState.Failed => StatusTone.Danger,
        _ => StatusTone.Neutral
    };

    public static string CompatibilityText(CompatibilityStatus status) => status switch
    {
        CompatibilityStatus.Verified => AppStrings.CompatibilityVerified,
        CompatibilityStatus.Incompatible => AppStrings.CompatibilityIncompatible,
        _ => AppStrings.CompatibilityUnknown
    };

    public static StatusTone CompatibilityTone(CompatibilityStatus status) => status switch
    {
        CompatibilityStatus.Verified => StatusTone.Success,
        CompatibilityStatus.Incompatible => StatusTone.Danger,
        _ => StatusTone.Neutral
    };

    /// <summary>Formats a byte count with binary (1024) units.</summary>
    public static string Size(long bytes)
    {
        if (bytes < Kilobyte)
        {
            return AppStrings.Format(AppStrings.SizeBytes, Math.Max(bytes, 0));
        }

        if (bytes < Kilobyte * Kilobyte)
        {
            return AppStrings.Format(AppStrings.SizeKilobytes, bytes / Kilobyte);
        }

        return bytes < Kilobyte * Kilobyte * Kilobyte
            ? AppStrings.Format(AppStrings.SizeMegabytes, bytes / (Kilobyte * Kilobyte))
            : AppStrings.Format(AppStrings.SizeGigabytes, bytes / (Kilobyte * Kilobyte * Kilobyte));
    }
}
