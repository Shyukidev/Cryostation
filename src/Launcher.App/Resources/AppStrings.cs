using System.Globalization;
using System.Resources;
using System.Text;

namespace Launcher.App.Resources;

/// <summary>Localizable UI strings from Strings.resx. Missing strings fail loudly instead of rendering blank.</summary>
public static class AppStrings
{
    private static readonly ResourceManager Resources =
        new("Launcher.App.Resources.Strings", typeof(AppStrings).Assembly);

    public static string AppName => Get(nameof(AppName));
    public static string AppSubtitle => Get(nameof(AppSubtitle));
    public static string BrandOverline => Get(nameof(BrandOverline));
    public static string BrandName => Get(nameof(BrandName));
    public static string BrandWordmark => Get(nameof(BrandWordmark));
    public static string NavigationHeading => Get(nameof(NavigationHeading));
    public static string GamesHeading => Get(nameof(GamesHeading));
    public static string ScopeNotice => Get(nameof(ScopeNotice));
    public static string ScopeNoticeShort => Get(nameof(ScopeNoticeShort));
    public static string LoggingWarning => Get(nameof(LoggingWarning));
    public static string Library => Get(nameof(Library));
    public static string LibraryHeading => Get(nameof(LibraryHeading));
    public static string LibraryDescription => Get(nameof(LibraryDescription));
    public static string LibraryNextStep => Get(nameof(LibraryNextStep));
    public static string Browse => Get(nameof(Browse));
    public static string BrowseHeading => Get(nameof(BrowseHeading));
    public static string BrowseDescription => Get(nameof(BrowseDescription));
    public static string BrowseNextStep => Get(nameof(BrowseNextStep));
    public static string Downloads => Get(nameof(Downloads));
    public static string DownloadsHeading => Get(nameof(DownloadsHeading));
    public static string DownloadsDescription => Get(nameof(DownloadsDescription));
    public static string DownloadsNextStep => Get(nameof(DownloadsNextStep));
    public static string Installed => Get(nameof(Installed));
    public static string InstalledHeading => Get(nameof(InstalledHeading));
    public static string InstalledDescription => Get(nameof(InstalledDescription));
    public static string InstalledNextStep => Get(nameof(InstalledNextStep));
    public static string Settings => Get(nameof(Settings));
    public static string SettingsHeading => Get(nameof(SettingsHeading));
    public static string SettingsDescription => Get(nameof(SettingsDescription));
    public static string SettingsNextStep => Get(nameof(SettingsNextStep));
    public static string GameCountOne => Get(nameof(GameCountOne));
    public static string GameCountMany => Get(nameof(GameCountMany));
    public static string ModCountZero => Get(nameof(ModCountZero));
    public static string ModCountUnknown => Get(nameof(ModCountUnknown));
    public static string ModCountOne => Get(nameof(ModCountOne));
    public static string ModCountMany => Get(nameof(ModCountMany));
    public static string UpdateCountZero => Get(nameof(UpdateCountZero));
    public static string UpdateCountOne => Get(nameof(UpdateCountOne));
    public static string UpdateCountMany => Get(nameof(UpdateCountMany));
    public static string LibraryAllGames => Get(nameof(LibraryAllGames));
    public static string LibraryInstalledModsLabel => Get(nameof(LibraryInstalledModsLabel));
    public static string LibraryUpdatesLabel => Get(nameof(LibraryUpdatesLabel));
    public static string LibraryDetectedLabel => Get(nameof(LibraryDetectedLabel));
    public static string LibraryInstalledModsLabelOne => Get(nameof(LibraryInstalledModsLabelOne));
    public static string LibraryUpdatesLabelOne => Get(nameof(LibraryUpdatesLabelOne));
    public static string LibraryDetectedLabelOne => Get(nameof(LibraryDetectedLabelOne));
    public static string LibraryUpdatesChecking => Get(nameof(LibraryUpdatesChecking));
    public static string LibraryUpdatesUnknown => Get(nameof(LibraryUpdatesUnknown));
    public static string LibraryInstalledModsUnknown => Get(nameof(LibraryInstalledModsUnknown));
    public static string InstallationNotDetectedShort => Get(nameof(InstallationNotDetectedShort));
    public static string InstallationNotDetected => Get(nameof(InstallationNotDetected));
    public static string InstallationNotDetectedExplanation => Get(nameof(InstallationNotDetectedExplanation));
    public static string InstallationSteamDetectedShort => Get(nameof(InstallationSteamDetectedShort));
    public static string InstallationSteamDetected => Get(nameof(InstallationSteamDetected));
    public static string InstallationSteamDetectedExplanation => Get(nameof(InstallationSteamDetectedExplanation));
    public static string InstallationManualPathShort => Get(nameof(InstallationManualPathShort));
    public static string InstallationManualPath => Get(nameof(InstallationManualPath));
    public static string InstallationManualPathExplanation => Get(nameof(InstallationManualPathExplanation));
    public static string InstallationManualPathUnavailableShort => Get(nameof(InstallationManualPathUnavailableShort));
    public static string InstallationManualPathUnavailable => Get(nameof(InstallationManualPathUnavailable));
    public static string InstallationManualPathUnavailableExplanation => Get(nameof(InstallationManualPathUnavailableExplanation));
    public static string LibrarySteamWarningTitle => Get(nameof(LibrarySteamWarningTitle));
    public static string LibrarySteamWarningMessage => Get(nameof(LibrarySteamWarningMessage));
    public static string GamePathErrorUnknownGame => Get(nameof(GamePathErrorUnknownGame));
    public static string GamePathErrorInvalid => Get(nameof(GamePathErrorInvalid));
    public static string GamePathErrorMissing => Get(nameof(GamePathErrorMissing));
    public static string GamePathErrorPersistence => Get(nameof(GamePathErrorPersistence));
    public static string GamePathErrorNoRegistration => Get(nameof(GamePathErrorNoRegistration));
    public static string GamePathErrorTitle => Get(nameof(GamePathErrorTitle));
    public static string GamePathErrorInvalidExecutable => Get(nameof(GamePathErrorInvalidExecutable));
    public static string GamePathErrorExecutableMissing => Get(nameof(GamePathErrorExecutableMissing));
    public static string GamePathErrorExecutableNotSupported => Get(nameof(GamePathErrorExecutableNotSupported));
    public static string GamePathErrorDiscImageNotSupported => Get(nameof(GamePathErrorDiscImageNotSupported));
    public static string GamePathErrorInvalidDiscImage => Get(nameof(GamePathErrorInvalidDiscImage));
    public static string GamePathErrorDiscImageMissing => Get(nameof(GamePathErrorDiscImageMissing));
    public static string GamePathErrorDiscImageNotOnFixedDrive => Get(nameof(GamePathErrorDiscImageNotOnFixedDrive));
    public static string GamePathErrorDiscImageInDriveRoot => Get(nameof(GamePathErrorDiscImageInDriveRoot));
    public static string GamePathPickerFailed => Get(nameof(GamePathPickerFailed));
    public static string GamePathPickerNoLocalPath => Get(nameof(GamePathPickerNoLocalPath));
    public static string GamePathPickerUnavailable => Get(nameof(GamePathPickerUnavailable));
    public static string SelectGameFolderTitle => Get(nameof(SelectGameFolderTitle));
    public static string SelectGameExecutable => Get(nameof(SelectGameExecutable));
    public static string SelectGameExecutableTitle => Get(nameof(SelectGameExecutableTitle));
    public static string SelectGameExecutableHelp => Get(nameof(SelectGameExecutableHelp));
    public static string WindowsExecutableFileType => Get(nameof(WindowsExecutableFileType));
    public static string RemoveGamePath => Get(nameof(RemoveGamePath));
    public static string RemoveGamePathName => Get(nameof(RemoveGamePathName));
    public static string ExecutableLocationLabel => Get(nameof(ExecutableLocationLabel));
    public static string ExecutableDetectedNote => Get(nameof(ExecutableDetectedNote));
    public static string BackToLibrary => Get(nameof(BackToLibrary));
    public static string BackToLibraryName => Get(nameof(BackToLibraryName));
    public static string LaunchGame => Get(nameof(LaunchGame));
    public static string LaunchUnavailable => Get(nameof(LaunchUnavailable));
    public static string LaunchGameHelp => Get(nameof(LaunchGameHelp));
    public static string LaunchGameStarting => Get(nameof(LaunchGameStarting));
    public static string LaunchUnavailableNotSupported => Get(nameof(LaunchUnavailableNotSupported));
    public static string LaunchUnavailableNoInstallation => Get(nameof(LaunchUnavailableNoInstallation));
    public static string LaunchUnavailableFolderUnavailable => Get(nameof(LaunchUnavailableFolderUnavailable));
    public static string LaunchUnavailableNoExecutable => Get(nameof(LaunchUnavailableNoExecutable));
    public static string LaunchUnavailableStarting => Get(nameof(LaunchUnavailableStarting));
    public static string LaunchUnavailableRunning => Get(nameof(LaunchUnavailableRunning));
    public static string RunStatusStopped => Get(nameof(RunStatusStopped));
    public static string RunStatusStarting => Get(nameof(RunStatusStarting));
    public static string RunStatusRunning => Get(nameof(RunStatusRunning));
    public static string RunStatusRunningInstances => Get(nameof(RunStatusRunningInstances));
    public static string RunStatusExited => Get(nameof(RunStatusExited));
    public static string RunStatusExitedUnknown => Get(nameof(RunStatusExitedUnknown));
    public static string RunStatusFailed => Get(nameof(RunStatusFailed));
    public static string RunStatusScope => Get(nameof(RunStatusScope));
    public static string QuickExitTitle => Get(nameof(QuickExitTitle));
    public static string QuickExitMessage => Get(nameof(QuickExitMessage));
    public static string LaunchErrorTitle => Get(nameof(LaunchErrorTitle));
    public static string LaunchErrorUnknownGame => Get(nameof(LaunchErrorUnknownGame));
    public static string LaunchErrorNotSupported => Get(nameof(LaunchErrorNotSupported));
    public static string LaunchErrorGameNotAvailable => Get(nameof(LaunchErrorGameNotAvailable));
    public static string LaunchErrorInvalidGameFolder => Get(nameof(LaunchErrorInvalidGameFolder));
    public static string LaunchErrorExecutableNotConfigured => Get(nameof(LaunchErrorExecutableNotConfigured));
    public static string LaunchErrorInvalidExecutablePath => Get(nameof(LaunchErrorInvalidExecutablePath));
    public static string LaunchErrorUnsupportedExecutableType => Get(nameof(LaunchErrorUnsupportedExecutableType));
    public static string LaunchErrorExecutableNotFound => Get(nameof(LaunchErrorExecutableNotFound));
    public static string LaunchErrorExecutableNotAllowed => Get(nameof(LaunchErrorExecutableNotAllowed));
    public static string LaunchErrorExecutableOutsideGameRoot => Get(nameof(LaunchErrorExecutableOutsideGameRoot));
    public static string LaunchErrorExecutableInUse => Get(nameof(LaunchErrorExecutableInUse));
    public static string LaunchErrorInvalidWorkingDirectory => Get(nameof(LaunchErrorInvalidWorkingDirectory));
    public static string LaunchErrorWorkingDirectoryNotFound => Get(nameof(LaunchErrorWorkingDirectoryNotFound));
    public static string LaunchErrorWorkingDirectoryOutsideGameRoot => Get(nameof(LaunchErrorWorkingDirectoryOutsideGameRoot));
    public static string LaunchErrorInvalidArguments => Get(nameof(LaunchErrorInvalidArguments));
    public static string LaunchErrorInvalidProfile => Get(nameof(LaunchErrorInvalidProfile));
    public static string LaunchErrorProfileUnavailable => Get(nameof(LaunchErrorProfileUnavailable));
    public static string LaunchErrorLauncherElevated => Get(nameof(LaunchErrorLauncherElevated));
    public static string LaunchErrorPrivilegeCheckFailed => Get(nameof(LaunchErrorPrivilegeCheckFailed));
    public static string LaunchErrorAlreadyRunning => Get(nameof(LaunchErrorAlreadyRunning));
    public static string LaunchErrorLaunchInProgress => Get(nameof(LaunchErrorLaunchInProgress));
    public static string LaunchErrorElevationRequired => Get(nameof(LaunchErrorElevationRequired));
    public static string LaunchErrorAccessDenied => Get(nameof(LaunchErrorAccessDenied));
    public static string LaunchErrorBlockedByPolicy => Get(nameof(LaunchErrorBlockedByPolicy));
    public static string LaunchErrorBadExecutableFormat => Get(nameof(LaunchErrorBadExecutableFormat));
    public static string LaunchErrorStartFailed => Get(nameof(LaunchErrorStartFailed));
    public static string LaunchErrorCancelled => Get(nameof(LaunchErrorCancelled));
    public static string LaunchOptionsSection => Get(nameof(LaunchOptionsSection));
    public static string LaunchArgumentsLabel => Get(nameof(LaunchArgumentsLabel));
    public static string LaunchArgumentsPlaceholder => Get(nameof(LaunchArgumentsPlaceholder));
    public static string LaunchArgumentsHelp => Get(nameof(LaunchArgumentsHelp));
    public static string WorkingDirectoryLabel => Get(nameof(WorkingDirectoryLabel));
    public static string WorkingDirectoryPlaceholder => Get(nameof(WorkingDirectoryPlaceholder));
    public static string WorkingDirectoryHelp => Get(nameof(WorkingDirectoryHelp));
    public static string BrowseWorkingDirectoryName => Get(nameof(BrowseWorkingDirectoryName));
    public static string SelectWorkingDirectoryTitle => Get(nameof(SelectWorkingDirectoryTitle));
    public static string AllowMultipleInstances => Get(nameof(AllowMultipleInstances));
    public static string AllowMultipleInstancesHelp => Get(nameof(AllowMultipleInstancesHelp));
    public static string SaveLaunchOptions => Get(nameof(SaveLaunchOptions));
    public static string SaveLaunchOptionsName => Get(nameof(SaveLaunchOptionsName));
    public static string ResetLaunchOptions => Get(nameof(ResetLaunchOptions));
    public static string ResetLaunchOptionsName => Get(nameof(ResetLaunchOptionsName));
    public static string LaunchOptionsSavedTitle => Get(nameof(LaunchOptionsSavedTitle));
    public static string LaunchOptionsSavedMessage => Get(nameof(LaunchOptionsSavedMessage));
    public static string LaunchOptionsResetTitle => Get(nameof(LaunchOptionsResetTitle));
    public static string LaunchOptionsResetMessage => Get(nameof(LaunchOptionsResetMessage));
    public static string LaunchOptionsNotSavedTitle => Get(nameof(LaunchOptionsNotSavedTitle));
    public static string LaunchOptionsNotResetTitle => Get(nameof(LaunchOptionsNotResetTitle));
    public static string LaunchOptionsDamagedTitle => Get(nameof(LaunchOptionsDamagedTitle));
    public static string LaunchOptionsUnavailableTitle => Get(nameof(LaunchOptionsUnavailableTitle));
    public static string LaunchOptionsPickerFailedTitle => Get(nameof(LaunchOptionsPickerFailedTitle));
    public static string BrowseModsAction => Get(nameof(BrowseModsAction));
    public static string CheckForUpdates => Get(nameof(CheckForUpdates));
    public static string CheckForUpdatesUnavailable => Get(nameof(CheckForUpdatesUnavailable));
    public static string LocateGame => Get(nameof(LocateGame));
    public static string LocateGameUnavailable => Get(nameof(LocateGameUnavailable));
    public static string OverviewNoticeTitle => Get(nameof(OverviewNoticeTitle));
    public static string OverviewNoticeMessage => Get(nameof(OverviewNoticeMessage));
    public static string InstalledModsSection => Get(nameof(InstalledModsSection));
    public static string InstalledModsEmptyTitle => Get(nameof(InstalledModsEmptyTitle));
    public static string InstalledModsEmptyDescription => Get(nameof(InstalledModsEmptyDescription));
    public static string InstalledModsUnavailableTitle => Get(nameof(InstalledModsUnavailableTitle));
    public static string InstalledModsUnavailableDescription => Get(nameof(InstalledModsUnavailableDescription));
    public static string InstallationActionsSection => Get(nameof(InstallationActionsSection));
    public static string InstallationActionsUnavailable => Get(nameof(InstallationActionsUnavailable));
    public static string InstallationRecordsUnavailable => Get(nameof(InstallationRecordsUnavailable));
    public static string InstallationPreviewReadOnly => Get(nameof(InstallationPreviewReadOnly));
    public static string InstallationUnsupportedGame => Get(nameof(InstallationUnsupportedGame));
    public static string InstallationGameUnavailable => Get(nameof(InstallationGameUnavailable));
    public static string InstallationGameAssessmentMismatch => Get(nameof(InstallationGameAssessmentMismatch));
    public static string InstallationSignedCatalogRequired => Get(nameof(InstallationSignedCatalogRequired));
    public static string InstallationDownloadRequired => Get(nameof(InstallationDownloadRequired));
    public static string InstallationAlreadyCurrent => Get(nameof(InstallationAlreadyCurrent));
    public static string InstallationInProgress => Get(nameof(InstallationInProgress));
    public static string InstallationOperationFailed => Get(nameof(InstallationOperationFailed));
    public static string LoaderSection => Get(nameof(LoaderSection));
    public static string LoaderStatusChecking => Get(nameof(LoaderStatusChecking));
    public static string LoaderStatusInstalling => Get(nameof(LoaderStatusInstalling));
    public static string LoaderStatusRemoving => Get(nameof(LoaderStatusRemoving));
    public static string LoaderStatusUnsupported => Get(nameof(LoaderStatusUnsupported));
    public static string LoaderStatusUnavailable => Get(nameof(LoaderStatusUnavailable));
    public static string LoaderStatusNotInstalled => Get(nameof(LoaderStatusNotInstalled));
    public static string LoaderStatusExternal => Get(nameof(LoaderStatusExternal));
    public static string LoaderStatusManaged => Get(nameof(LoaderStatusManaged));
    public static string LoaderStatusManagedIncompatible => Get(nameof(LoaderStatusManagedIncompatible));
    public static string LoaderStatusModified => Get(nameof(LoaderStatusModified));
    public static string LoaderStatusIncompatible => Get(nameof(LoaderStatusIncompatible));
    public static string LoaderStatusRecovery => Get(nameof(LoaderStatusRecovery));
    public static string LoaderDescription => Get(nameof(LoaderDescription));
    public static string LoaderExternalDescription => Get(nameof(LoaderExternalDescription));
    public static string LoaderManagedDescription => Get(nameof(LoaderManagedDescription));
    public static string LoaderManagedIncompatibleDescription => Get(nameof(LoaderManagedIncompatibleDescription));
    public static string LoaderModifiedDescription => Get(nameof(LoaderModifiedDescription));
    public static string LoaderIncompatibleDescription => Get(nameof(LoaderIncompatibleDescription));
    public static string LoaderRecoveryDescription => Get(nameof(LoaderRecoveryDescription));
    public static string LoaderUnavailableDescription => Get(nameof(LoaderUnavailableDescription));
    public static string LoaderGameUnavailable => Get(nameof(LoaderGameUnavailable));
    public static string LoaderInstall => Get(nameof(LoaderInstall));
    public static string LoaderUninstall => Get(nameof(LoaderUninstall));
    public static string LoaderInstallConfirmation => Get(nameof(LoaderInstallConfirmation));
    public static string LoaderUninstallConfirmation => Get(nameof(LoaderUninstallConfirmation));
    public static string LoaderConfirmInstall => Get(nameof(LoaderConfirmInstall));
    public static string LoaderConfirmUninstall => Get(nameof(LoaderConfirmUninstall));
    public static string LoaderCancel => Get(nameof(LoaderCancel));
    public static string LoaderOperationFailed => Get(nameof(LoaderOperationFailed));
    public static string UpdatesSection => Get(nameof(UpdatesSection));
    public static string UpdatesEmptyTitle => Get(nameof(UpdatesEmptyTitle));
    public static string UpdatesEmptyDescription => Get(nameof(UpdatesEmptyDescription));
    public static string InstallationSection => Get(nameof(InstallationSection));
    public static string StatusLabel => Get(nameof(StatusLabel));
    public static string LocationLabel => Get(nameof(LocationLabel));
    public static string LocationUnknown => Get(nameof(LocationUnknown));
    public static string AboutGameSection => Get(nameof(AboutGameSection));
    public static string DeveloperLabel => Get(nameof(DeveloperLabel));
    public static string ReleasedLabel => Get(nameof(ReleasedLabel));
    public static string ArtworkLabel => Get(nameof(ArtworkLabel));
    public static string ArtworkPlaceholderCredit => Get(nameof(ArtworkPlaceholderCredit));
    public static string BrowseEmptyTitle => Get(nameof(BrowseEmptyTitle));
    public static string BrowseSupportedGames => Get(nameof(BrowseSupportedGames));
    public static string DownloadsEmptyTitle => Get(nameof(DownloadsEmptyTitle));
    public static string DownloadsVerificationNote => Get(nameof(DownloadsVerificationNote));
    public static string InstalledByGame => Get(nameof(InstalledByGame));
    public static string SettingsDiagnostics => Get(nameof(SettingsDiagnostics));
    public static string SettingsLogging => Get(nameof(SettingsLogging));
    public static string SettingsLoggingDescription => Get(nameof(SettingsLoggingDescription));
    public static string SettingsLoggingActive => Get(nameof(SettingsLoggingActive));
    public static string SettingsLoggingUnavailable => Get(nameof(SettingsLoggingUnavailable));
    public static string SettingsCrashReports => Get(nameof(SettingsCrashReports));
    public static string SettingsCrashReportsLocal => Get(nameof(SettingsCrashReportsLocal));
    public static string SettingsCrashReportsNotConfigured => Get(nameof(SettingsCrashReportsNotConfigured));
    public static string SettingsCrashReportsDescription => Get(nameof(SettingsCrashReportsDescription));
    public static string SettingsCrashReportsUnavailable => Get(nameof(SettingsCrashReportsUnavailable));
    public static string CrashReportSaved => Get(nameof(CrashReportSaved));
    public static string CrashReportFailed => Get(nameof(CrashReportFailed));
    public static string CrashReportWarning => Get(nameof(CrashReportWarning));
    public static string SettingsPrivacy => Get(nameof(SettingsPrivacy));
    public static string SettingsTelemetry => Get(nameof(SettingsTelemetry));
    public static string SettingsTelemetryDescription => Get(nameof(SettingsTelemetryDescription));
    public static string SettingsTelemetryOff => Get(nameof(SettingsTelemetryOff));
    public static string SettingsGameFiles => Get(nameof(SettingsGameFiles));
    public static string SettingsGameFilesDescription => Get(nameof(SettingsGameFilesDescription));
    public static string SettingsGameFilesValue => Get(nameof(SettingsGameFilesValue));
    public static string SettingsPreferences => Get(nameof(SettingsPreferences));
    public static string SettingsPreferencesTitle => Get(nameof(SettingsPreferencesTitle));
    public static string SettingsPreferencesValue => Get(nameof(SettingsPreferencesValue));
    public static string SettingsAbout => Get(nameof(SettingsAbout));
    public static string SettingsBuild => Get(nameof(SettingsBuild));
    public static string SettingsArtwork => Get(nameof(SettingsArtwork));
    public static string SettingsArtworkDescription => Get(nameof(SettingsArtworkDescription));
    public static string BrowseLoadingTitle => Get(nameof(BrowseLoadingTitle));
    public static string BrowseLoadingDescription => Get(nameof(BrowseLoadingDescription));
    public static string BrowseFailedTitle => Get(nameof(BrowseFailedTitle));
    public static string BrowseTryAgain => Get(nameof(BrowseTryAgain));
    public static string BrowseRefresh => Get(nameof(BrowseRefresh));
    public static string BrowseRefreshName => Get(nameof(BrowseRefreshName));
    public static string BrowseCachedTitle => Get(nameof(BrowseCachedTitle));
    public static string BrowseCachedMessage => Get(nameof(BrowseCachedMessage));
    public static string BrowseAvailableMods => Get(nameof(BrowseAvailableMods));
    public static string BrowseCatalogEmptyTitle => Get(nameof(BrowseCatalogEmptyTitle));
    public static string BrowseCatalogEmptyDescription => Get(nameof(BrowseCatalogEmptyDescription));
    public static string BrowseFixtureTitle => Get(nameof(BrowseFixtureTitle));
    public static string BrowseFixtureMessage => Get(nameof(BrowseFixtureMessage));
    public static string BrowseUnsignedTitle => Get(nameof(BrowseUnsignedTitle));
    public static string BrowseUnsignedMessage => Get(nameof(BrowseUnsignedMessage));
    public static string ModVersion => Get(nameof(ModVersion));
    public static string ModNoRelease => Get(nameof(ModNoRelease));
    public static string ModDownload => Get(nameof(ModDownload));
    public static string ModRetryDownload => Get(nameof(ModRetryDownload));
    public static string ModDownloadName => Get(nameof(ModDownloadName));
    public static string ModDownloadHelp => Get(nameof(ModDownloadHelp));
    public static string ModDownloadActiveHelp => Get(nameof(ModDownloadActiveHelp));
    public static string ModDownloadedHelp => Get(nameof(ModDownloadedHelp));
    public static string CompatibilityVerified => Get(nameof(CompatibilityVerified));
    public static string CompatibilityIncompatible => Get(nameof(CompatibilityIncompatible));
    public static string CompatibilityUnknown => Get(nameof(CompatibilityUnknown));
    public static string MetadataSeparator => Get(nameof(MetadataSeparator));
    public static string DownloadQueued => Get(nameof(DownloadQueued));
    public static string DownloadDownloading => Get(nameof(DownloadDownloading));
    public static string DownloadVerifying => Get(nameof(DownloadVerifying));
    public static string DownloadCompleted => Get(nameof(DownloadCompleted));
    public static string DownloadFailed => Get(nameof(DownloadFailed));
    public static string DownloadCancelled => Get(nameof(DownloadCancelled));
    public static string DownloadCancel => Get(nameof(DownloadCancel));
    public static string DownloadCancelName => Get(nameof(DownloadCancelName));
    public static string DownloadRetry => Get(nameof(DownloadRetry));
    public static string DownloadRetryName => Get(nameof(DownloadRetryName));
    public static string DownloadRemove => Get(nameof(DownloadRemove));
    public static string DownloadRemoveName => Get(nameof(DownloadRemoveName));
    public static string DownloadRemoveHelp => Get(nameof(DownloadRemoveHelp));
    public static string DownloadProgress => Get(nameof(DownloadProgress));
    public static string DownloadFailedNetwork => Get(nameof(DownloadFailedNetwork));
    public static string DownloadFailedTimeout => Get(nameof(DownloadFailedTimeout));
    public static string DownloadFailedHttpStatus => Get(nameof(DownloadFailedHttpStatus));
    public static string DownloadFailedRateLimited => Get(nameof(DownloadFailedRateLimited));
    public static string DownloadFailedRedirectRejected => Get(nameof(DownloadFailedRedirectRejected));
    public static string DownloadFailedSizeMismatch => Get(nameof(DownloadFailedSizeMismatch));
    public static string DownloadFailedTooLarge => Get(nameof(DownloadFailedTooLarge));
    public static string DownloadFailedHashMismatch => Get(nameof(DownloadFailedHashMismatch));
    public static string DownloadFailedInvalidPackage => Get(nameof(DownloadFailedInvalidPackage));
    public static string DownloadFailedStorage => Get(nameof(DownloadFailedStorage));
    public static string DownloadFailedUnexpected => Get(nameof(DownloadFailedUnexpected));
    public static string SizeBytes => Get(nameof(SizeBytes));
    public static string SizeKilobytes => Get(nameof(SizeKilobytes));
    public static string SizeMegabytes => Get(nameof(SizeMegabytes));
    public static string SizeGigabytes => Get(nameof(SizeGigabytes));
    public static string CatalogFailedNetwork => Get(nameof(CatalogFailedNetwork));
    public static string CatalogFailedTimeout => Get(nameof(CatalogFailedTimeout));
    public static string CatalogFailedHttpStatus => Get(nameof(CatalogFailedHttpStatus));
    public static string CatalogFailedRateLimited => Get(nameof(CatalogFailedRateLimited));
    public static string CatalogFailedRedirectRejected => Get(nameof(CatalogFailedRedirectRejected));
    public static string CatalogFailedTooLarge => Get(nameof(CatalogFailedTooLarge));
    public static string CatalogFailedInvalidDocument => Get(nameof(CatalogFailedInvalidDocument));
    public static string CatalogFailedRollback => Get(nameof(CatalogFailedRollback));
    public static string CatalogFailedSignatureInvalid => Get(nameof(CatalogFailedSignatureInvalid));
    public static string CatalogFailedSignatureRequired => Get(nameof(CatalogFailedSignatureRequired));
    public static string CatalogFailedStorage => Get(nameof(CatalogFailedStorage));
    public static string CatalogFailedSigningKeyRetired => Get(nameof(CatalogFailedSigningKeyRetired));
    public static string CatalogFailedUnexpected => Get(nameof(CatalogFailedUnexpected));
    public static string ModBlockedTitle => Get(nameof(ModBlockedTitle));
    public static string ModBlockedUnchecked => Get(nameof(ModBlockedUnchecked));
    public static string ModBlockedRequiredMissing => Get(nameof(ModBlockedRequiredMissing));
    public static string ModBlockedRequiredUnverifiable => Get(nameof(ModBlockedRequiredUnverifiable));
    public static string ModBlockedGameNotSupported => Get(nameof(ModBlockedGameNotSupported));
    public static string ModBlockedIncompatible => Get(nameof(ModBlockedIncompatible));
    public static string ModBlockedDependencyMissing => Get(nameof(ModBlockedDependencyMissing));
    public static string ModBlockedDependencyUnsupported => Get(nameof(ModBlockedDependencyUnsupported));
    public static string ModBlockedDependencyNoRelease => Get(nameof(ModBlockedDependencyNoRelease));
    public static string ModBlockedDependencyConflict => Get(nameof(ModBlockedDependencyConflict));
    public static string ModBlockedDependencyCycle => Get(nameof(ModBlockedDependencyCycle));
    public static string ModBlockedDependencyLimit => Get(nameof(ModBlockedDependencyLimit));
    public static string ModAnyVersion => Get(nameof(ModAnyVersion));
    public static string RequiredGameFound => Get(nameof(RequiredGameFound));
    public static string RequiredGameNotFound => Get(nameof(RequiredGameNotFound));
    public static string RequiredGameCannotBeChecked => Get(nameof(RequiredGameCannotBeChecked));
    public static string ModUpdateAvailable => Get(nameof(ModUpdateAvailable));
    public static string ModUpToDate => Get(nameof(ModUpToDate));
    public static string ModNewerThanCatalog => Get(nameof(ModNewerThanCatalog));
    public static string ModUpdateUnknown => Get(nameof(ModUpdateUnknown));
    public static string DependencyIncluded => Get(nameof(DependencyIncluded));
    public static string DependencyNotInstalled => Get(nameof(DependencyNotInstalled));
    public static string DependencyInstalled => Get(nameof(DependencyInstalled));
    public static string DependencyUpdateRequired => Get(nameof(DependencyUpdateRequired));
    public static string ModVersionChange => Get(nameof(ModVersionChange));
    public static string ModDetails => Get(nameof(ModDetails));
    public static string ModDetailsName => Get(nameof(ModDetailsName));
    public static string ModInstalledVersion => Get(nameof(ModInstalledVersion));
    public static string UpdatesChecking => Get(nameof(UpdatesChecking));
    public static string UpdatesUnknown => Get(nameof(UpdatesUnknown));
    public static string GameUpdatesChecking => Get(nameof(GameUpdatesChecking));
    public static string GameUpdatesUnavailable => Get(nameof(GameUpdatesUnavailable));
    public static string GameUpdatesNone => Get(nameof(GameUpdatesNone));
    public static string CheckForUpdatesHelp => Get(nameof(CheckForUpdatesHelp));
    public static string CheckForUpdatesNeedsCatalog => Get(nameof(CheckForUpdatesNeedsCatalog));
    public static string InstalledPrerequisiteTitle => Get(nameof(InstalledPrerequisiteTitle));
    public static string InstalledPrerequisiteMissing => Get(nameof(InstalledPrerequisiteMissing));
    public static string InstalledPrerequisiteUnverifiable => Get(nameof(InstalledPrerequisiteUnverifiable));
    public static string DevelopmentPreviewTitle => Get(nameof(DevelopmentPreviewTitle));
    public static string DevelopmentPreviewMessage => Get(nameof(DevelopmentPreviewMessage));
    public static string SingleProfileNote => Get(nameof(SingleProfileNote));
    public static string ProfilesInUseTitle => Get(nameof(ProfilesInUseTitle));
    public static string ProfilesInUseMessage => Get(nameof(ProfilesInUseMessage));
    public static string ProfilesRefusedTitle => Get(nameof(ProfilesRefusedTitle));
    public static string ProfilesRefusedMessage => Get(nameof(ProfilesRefusedMessage));
    public static string ProfileKeepRefused => Get(nameof(ProfileKeepRefused));
    public static string ProfileNameNeedsLetterOrDigit => Get(nameof(ProfileNameNeedsLetterOrDigit));
    public static string ProfileSwitchLaunchBlockedElsewhere => Get(nameof(ProfileSwitchLaunchBlockedElsewhere));
    public static string GameOperationLaunchBlocked => Get(nameof(GameOperationLaunchBlocked));
    public static string ProfileProgressChangingOne => Get(nameof(ProfileProgressChangingOne));
    public static string ProfileProgressChangingMany => Get(nameof(ProfileProgressChangingMany));
    public static string ProfileResultNotAppliedTitle => Get(nameof(ProfileResultNotAppliedTitle));
    public static string ProfileResultRolledBack => Get(nameof(ProfileResultRolledBack));
    public static string ProfileResultRefused => Get(nameof(ProfileResultRefused));
    public static string ProfileResultRecoveryRequired => Get(nameof(ProfileResultRecoveryRequired));
    public static string ProfileResultFailedUnknown => Get(nameof(ProfileResultFailedUnknown));
    public static string ProfileResultChangedAfterTitle => Get(nameof(ProfileResultChangedAfterTitle));
    public static string ProfileResultChangedAfter => Get(nameof(ProfileResultChangedAfter));
    public static string ProfileResultAlsoInstalled => Get(nameof(ProfileResultAlsoInstalled));
    public static string ProfileBatchCheckFailed => Get(nameof(ProfileBatchCheckFailed));
    public static string ProfileOpenOneTransactionMessage => Get(nameof(ProfileOpenOneTransactionMessage));
    public static string ProfileDismiss => Get(nameof(ProfileDismiss));
    public static string ProfileDismissHelp => Get(nameof(ProfileDismissHelp));
    public static string ProfilesSection => Get(nameof(ProfilesSection));
    public static string ProfilesSaveAsNew => Get(nameof(ProfilesSaveAsNew));
    public static string ProfilesSaveAsNewHelp => Get(nameof(ProfilesSaveAsNewHelp));
    public static string ProfilesEmptyTitle => Get(nameof(ProfilesEmptyTitle));
    public static string ProfilesEmptyMessage => Get(nameof(ProfilesEmptyMessage));
    public static string ProfilesCurrentMatch => Get(nameof(ProfilesCurrentMatch));
    public static string ProfilesCurrentNoMatch => Get(nameof(ProfilesCurrentNoMatch));
    public static string ProfilesUnreadableTitle => Get(nameof(ProfilesUnreadableTitle));
    public static string ProfilesUnreadableMessage => Get(nameof(ProfilesUnreadableMessage));
    public static string ProfilesNewerTitle => Get(nameof(ProfilesNewerTitle));
    public static string ProfilesNewerMessage => Get(nameof(ProfilesNewerMessage));
    public static string ProfilesResetAction => Get(nameof(ProfilesResetAction));
    public static string ProfilesResetConfirmTitle => Get(nameof(ProfilesResetConfirmTitle));
    public static string ProfilesResetConfirmMessage => Get(nameof(ProfilesResetConfirmMessage));
    public static string ProfilesResetConfirm => Get(nameof(ProfilesResetConfirm));
    public static string ProfilesResetFailed => Get(nameof(ProfilesResetFailed));
    public static string ProfileCurrentBadge => Get(nameof(ProfileCurrentBadge));
    public static string ProfileDetail => Get(nameof(ProfileDetail));
    public static string ProfileModCountZero => Get(nameof(ProfileModCountZero));
    public static string ProfileModCountOne => Get(nameof(ProfileModCountOne));
    public static string ProfileModCountMany => Get(nameof(ProfileModCountMany));
    public static string ProfileDamagedName => Get(nameof(ProfileDamagedName));
    public static string ProfileDamagedDetail => Get(nameof(ProfileDamagedDetail));
    public static string ProfileSwitch => Get(nameof(ProfileSwitch));
    public static string ProfileSwitchName => Get(nameof(ProfileSwitchName));
    public static string ProfileSwitchHelp => Get(nameof(ProfileSwitchHelp));
    public static string ProfileRename => Get(nameof(ProfileRename));
    public static string ProfileSaveCurrent => Get(nameof(ProfileSaveCurrent));
    public static string ProfileSaveCurrentHelp => Get(nameof(ProfileSaveCurrentHelp));
    public static string ProfileDelete => Get(nameof(ProfileDelete));
    public static string ProfileDeleteName => Get(nameof(ProfileDeleteName));
    public static string ProfileDeleteConfirmTitle => Get(nameof(ProfileDeleteConfirmTitle));
    public static string ProfileDeleteConfirmMessage => Get(nameof(ProfileDeleteConfirmMessage));
    public static string ProfileDeleteConfirm => Get(nameof(ProfileDeleteConfirm));
    public static string ProfileEditHelp => Get(nameof(ProfileEditHelp));
    public static string ProfileBusyHelp => Get(nameof(ProfileBusyHelp));
    public static string ProfileNameLabel => Get(nameof(ProfileNameLabel));
    public static string ProfileNameHelp => Get(nameof(ProfileNameHelp));
    public static string ProfileNameEmpty => Get(nameof(ProfileNameEmpty));
    public static string ProfileNameTooLong => Get(nameof(ProfileNameTooLong));
    public static string ProfileNameInvalidCharacter => Get(nameof(ProfileNameInvalidCharacter));
    public static string ProfileNameDoubleSpace => Get(nameof(ProfileNameDoubleSpace));
    public static string ProfileNameTaken => Get(nameof(ProfileNameTaken));
    public static string ProfileSave => Get(nameof(ProfileSave));
    public static string ProfileCancel => Get(nameof(ProfileCancel));
    public static string ProfileClose => Get(nameof(ProfileClose));
    public static string ProfileLimitReached => Get(nameof(ProfileLimitReached));
    public static string ProfileConflict => Get(nameof(ProfileConflict));
    public static string ProfileNotFound => Get(nameof(ProfileNotFound));
    public static string ProfileStoreWriteFailed => Get(nameof(ProfileStoreWriteFailed));
    public static string ProfileRecordsUnavailableWrite => Get(nameof(ProfileRecordsUnavailableWrite));
    public static string ProfileInvalidEntries => Get(nameof(ProfileInvalidEntries));
    public static string ProfileSwitchBlocksActions => Get(nameof(ProfileSwitchBlocksActions));
    public static string ProfileSwitchRunningElsewhere => Get(nameof(ProfileSwitchRunningElsewhere));
    public static string ProfileSwitchLaunchBlocked => Get(nameof(ProfileSwitchLaunchBlocked));
    public static string ProfileSwitchGameRunning => Get(nameof(ProfileSwitchGameRunning));
    public static string ProfileSwitchBlockedByOperation => Get(nameof(ProfileSwitchBlockedByOperation));
    public static string ProfileConfirmTitle => Get(nameof(ProfileConfirmTitle));
    public static string ProfileFinishConfirmTitle => Get(nameof(ProfileFinishConfirmTitle));
    public static string ProfileUndoConfirmTitle => Get(nameof(ProfileUndoConfirmTitle));
    public static string ProfileConfirmMessage => Get(nameof(ProfileConfirmMessage));
    public static string ProfileAlreadyMatchesTitle => Get(nameof(ProfileAlreadyMatchesTitle));
    public static string ProfilePlanBlockedTitle => Get(nameof(ProfilePlanBlockedTitle));
    public static string ProfileNothingToChange => Get(nameof(ProfileNothingToChange));
    public static string ProfileInvalidTarget => Get(nameof(ProfileInvalidTarget));
    public static string ProfileGameUnavailable => Get(nameof(ProfileGameUnavailable));
    public static string ProfileSignedCatalogRequired => Get(nameof(ProfileSignedCatalogRequired));
    public static string ProfileCatalogLoadFailed => Get(nameof(ProfileCatalogLoadFailed));
    public static string ProfileProgressLoadingCatalog => Get(nameof(ProfileProgressLoadingCatalog));
    public static string ProfileNotVerified => Get(nameof(ProfileNotVerified));
    public static string ProfileBlockedByFiles => Get(nameof(ProfileBlockedByFiles));
    public static string ProfileBlockedLine => Get(nameof(ProfileBlockedLine));
    public static string ProfileBlockedFilesLine => Get(nameof(ProfileBlockedFilesLine));
    public static string ProfileBlockedNotCompared => Get(nameof(ProfileBlockedNotCompared));
    public static string ProfileReleasesUnavailable => Get(nameof(ProfileReleasesUnavailable));
    public static string ProfileUnavailableNotListed => Get(nameof(ProfileUnavailableNotListed));
    public static string ProfileUnavailablePackage => Get(nameof(ProfileUnavailablePackage));
    public static string ProfileUnavailableNotEligible => Get(nameof(ProfileUnavailableNotEligible));
    public static string ProfileInstallCheckFailed => Get(nameof(ProfileInstallCheckFailed));
    public static string ProfileChangeRemove => Get(nameof(ProfileChangeRemove));
    public static string ProfileChangeInstall => Get(nameof(ProfileChangeInstall));
    public static string ProfileChangeUpdate => Get(nameof(ProfileChangeUpdate));
    public static string ProfileChangeDowngrade => Get(nameof(ProfileChangeDowngrade));
    public static string ProfileChangeReplace => Get(nameof(ProfileChangeReplace));
    public static string ProfileChangeFromTo => Get(nameof(ProfileChangeFromTo));
    public static string ProfileUnchangedOne => Get(nameof(ProfileUnchangedOne));
    public static string ProfileUnchangedMany => Get(nameof(ProfileUnchangedMany));
    public static string ProfileDownloadOne => Get(nameof(ProfileDownloadOne));
    public static string ProfileDownloadMany => Get(nameof(ProfileDownloadMany));
    public static string ProfileSizeMegabytes => Get(nameof(ProfileSizeMegabytes));
    public static string ProfileSizeKilobytes => Get(nameof(ProfileSizeKilobytes));
    public static string ProfileNotRestorable => Get(nameof(ProfileNotRestorable));
    public static string ProfileEntryName => Get(nameof(ProfileEntryName));
    public static string ProfileModNameWithId => Get(nameof(ProfileModNameWithId));
    public static string ProfilePlanningCancelHelp => Get(nameof(ProfilePlanningCancelHelp));
    public static string ProfileSwitchNow => Get(nameof(ProfileSwitchNow));
    public static string ProfileProgressChecking => Get(nameof(ProfileProgressChecking));
    public static string ProfileProgressDownloading => Get(nameof(ProfileProgressDownloading));
    public static string ProfileProgressVerifying => Get(nameof(ProfileProgressVerifying));
    public static string ProfileProgressSummary => Get(nameof(ProfileProgressSummary));
    public static string ProfileNone => Get(nameof(ProfileNone));
    public static string ProfileEarlierMods => Get(nameof(ProfileEarlierMods));
    public static string ProfileNothingChanged => Get(nameof(ProfileNothingChanged));
    public static string ProfilePlanFailed => Get(nameof(ProfilePlanFailed));
    public static string ProfileSwitchFailedUnexpectedly => Get(nameof(ProfileSwitchFailedUnexpectedly));
    public static string ProfileResultSwitchedTitle => Get(nameof(ProfileResultSwitchedTitle));
    public static string ProfileResultSwitched => Get(nameof(ProfileResultSwitched));
    public static string ProfileResultUnconfirmed => Get(nameof(ProfileResultUnconfirmed));
    public static string ProfileResultFindingsTitle => Get(nameof(ProfileResultFindingsTitle));
    public static string ProfileResultFindings => Get(nameof(ProfileResultFindings));
    public static string ProfileResultCancelledTitle => Get(nameof(ProfileResultCancelledTitle));
    public static string ProfileResultNotStartedTitle => Get(nameof(ProfileResultNotStartedTitle));
    public static string ProfileResultNotFinishedTitle => Get(nameof(ProfileResultNotFinishedTitle));
    public static string ProfileResultPackages => Get(nameof(ProfileResultPackages));
    public static string ProfileResultRecordUnavailable => Get(nameof(ProfileResultRecordUnavailable));
    public static string ProfileResultPlanChanged => Get(nameof(ProfileResultPlanChanged));
    public static string ProfileRecordNotClosed => Get(nameof(ProfileRecordNotClosed));
    public static string ProfileStepConflicts => Get(nameof(ProfileStepConflicts));
    public static string ProfileOpenInterruptedTitle => Get(nameof(ProfileOpenInterruptedTitle));
    public static string ProfileOpenStoppedTitle => Get(nameof(ProfileOpenStoppedTitle));
    public static string ProfileOpenFailedTitle => Get(nameof(ProfileOpenFailedTitle));
    public static string ProfileOpenElsewhereTitle => Get(nameof(ProfileOpenElsewhereTitle));
    public static string ProfileOpenElsewhereMessage => Get(nameof(ProfileOpenElsewhereMessage));
    public static string ProfileOpenDamagedTitle => Get(nameof(ProfileOpenDamagedTitle));
    public static string ProfileOpenDamagedMessage => Get(nameof(ProfileOpenDamagedMessage));
    public static string ProfileFinish => Get(nameof(ProfileFinish));
    public static string ProfileUndo => Get(nameof(ProfileUndo));
    public static string ProfileKeep => Get(nameof(ProfileKeep));
    public static string BackToName => Get(nameof(BackToName));
    public static string ModSectionAbout => Get(nameof(ModSectionAbout));
    public static string ModSectionRequirements => Get(nameof(ModSectionRequirements));
    public static string ModSectionDependencies => Get(nameof(ModSectionDependencies));
    public static string ModSectionCompatibility => Get(nameof(ModSectionCompatibility));
    public static string ModSectionReleases => Get(nameof(ModSectionReleases));
    public static string ModNoRequiredGames => Get(nameof(ModNoRequiredGames));
    public static string ModNoDependencies => Get(nameof(ModNoDependencies));
    public static string DependencyBundledDetail => Get(nameof(DependencyBundledDetail));
    public static string DependencyUses => Get(nameof(DependencyUses));
    public static string DependencyRequiredBy => Get(nameof(DependencyRequiredBy));
    public static string DependencyUnresolved => Get(nameof(DependencyUnresolved));
    public static string ModGameVersion => Get(nameof(ModGameVersion));
    public static string ModGameVersionUnchecked => Get(nameof(ModGameVersionUnchecked));
    public static string ModInstalledBadge => Get(nameof(ModInstalledBadge));
    public static string ModLatestBadge => Get(nameof(ModLatestBadge));
    public static string ModPrereleaseBadge => Get(nameof(ModPrereleaseBadge));
    public static string ModReleasePublished => Get(nameof(ModReleasePublished));
    public static string ModChangelogNone => Get(nameof(ModChangelogNone));
    public static string ModOlderReleasesOne => Get(nameof(ModOlderReleasesOne));
    public static string ModOlderReleasesMany => Get(nameof(ModOlderReleasesMany));
    public static string ModDownloadOnlyNote => Get(nameof(ModDownloadOnlyNote));
    public static string ModInstall => Get(nameof(ModInstall));
    public static string ModUpdate => Get(nameof(ModUpdate));
    public static string ModConfirmInstall => Get(nameof(ModConfirmInstall));
    public static string ModConfirmUpdate => Get(nameof(ModConfirmUpdate));
    public static string ModCancelInstall => Get(nameof(ModCancelInstall));
    public static string ModInstallTarget => Get(nameof(ModInstallTarget));
    public static string ModInstallHelp => Get(nameof(ModInstallHelp));
    public static string InstallationCheckOutdated => Get(nameof(InstallationCheckOutdated));
    public static string InstallationChecking => Get(nameof(InstallationChecking));
    public static string PreloaderPatcherNoticeTitle => Get(nameof(PreloaderPatcherNoticeTitle));
    public static string PreloaderPatcherNotice => Get(nameof(PreloaderPatcherNotice));
    public static string PreloaderPatcherUnmanagedOne => Get(nameof(PreloaderPatcherUnmanagedOne));
    public static string PreloaderPatcherUnmanagedMany => Get(nameof(PreloaderPatcherUnmanagedMany));
    public static string PreloaderPatcherPath => Get(nameof(PreloaderPatcherPath));
    public static string PathRootPreloaderPatcher => Get(nameof(PathRootPreloaderPatcher));
    public static string PathRootPlugin => Get(nameof(PathRootPlugin));
    public static string InstallationUnmanagedPatcherReminderOne => Get(nameof(InstallationUnmanagedPatcherReminderOne));
    public static string InstallationUnmanagedPatcherReminderMany => Get(nameof(InstallationUnmanagedPatcherReminderMany));
    public static string ConflictUnmanagedPatcherFolder => Get(nameof(ConflictUnmanagedPatcherFolder));
    public static string ConflictDuplicatePatcherElsewhere => Get(nameof(ConflictDuplicatePatcherElsewhere));
    public static string ConflictKindUnmanagedFile => Get(nameof(ConflictKindUnmanagedFile));
    public static string ConflictKindOwnedByOtherMod => Get(nameof(ConflictKindOwnedByOtherMod));
    public static string ConflictKindModifiedOwnedFile => Get(nameof(ConflictKindModifiedOwnedFile));
    public static string ConflictKindMissingOwnedFile => Get(nameof(ConflictKindMissingOwnedFile));
    public static string ConflictKindReparsePoint => Get(nameof(ConflictKindReparsePoint));
    public static string ConflictKindUnexpectedDirectory => Get(nameof(ConflictKindUnexpectedDirectory));
    public static string ConflictKindUnexpectedFile => Get(nameof(ConflictKindUnexpectedFile));
    public static string ConflictKindHardLinkedFile => Get(nameof(ConflictKindHardLinkedFile));
    public static string ConflictKindInUse => Get(nameof(ConflictKindInUse));
    public static string ConflictKindDuplicateDestinationInBatch => Get(nameof(ConflictKindDuplicateDestinationInBatch));
    public static string ConflictKindPathKindChangeInBatch => Get(nameof(ConflictKindPathKindChangeInBatch));
    public static string ConflictKindUnmanagedPatcherFolder => Get(nameof(ConflictKindUnmanagedPatcherFolder));
    public static string ConflictKindDuplicatePatcherElsewhere => Get(nameof(ConflictKindDuplicatePatcherElsewhere));
    public static string InstallationConflictsMoreOne => Get(nameof(InstallationConflictsMoreOne));
    public static string InstallationConflictsMoreMany => Get(nameof(InstallationConflictsMoreMany));
    public static string ModUninstall => Get(nameof(ModUninstall));
    public static string ModConfirmUninstall => Get(nameof(ModConfirmUninstall));
    public static string ModUninstallConfirmation => Get(nameof(ModUninstallConfirmation));
    public static string ModUninstallHelp => Get(nameof(ModUninstallHelp));
    public static string InstalledRestoreSection => Get(nameof(InstalledRestoreSection));
    public static string RemoveAllTitle => Get(nameof(RemoveAllTitle));
    public static string RemoveAllDescription => Get(nameof(RemoveAllDescription));
    public static string RemoveAllButton => Get(nameof(RemoveAllButton));
    public static string RemoveAllChecking => Get(nameof(RemoveAllChecking));
    public static string RemoveAllRunning => Get(nameof(RemoveAllRunning));
    public static string RemoveAllConfirmTitle => Get(nameof(RemoveAllConfirmTitle));
    public static string RemoveAllConfirmMessage => Get(nameof(RemoveAllConfirmMessage));
    public static string RemoveAllConfirmButton => Get(nameof(RemoveAllConfirmButton));
    public static string RemoveAllCancel => Get(nameof(RemoveAllCancel));
    public static string RemoveAllGameModsAndLoader => Get(nameof(RemoveAllGameModsAndLoader));
    public static string RemoveAllGameLoaderOnly => Get(nameof(RemoveAllGameLoaderOnly));
    public static string RemoveAllGameNeedsRecovery => Get(nameof(RemoveAllGameNeedsRecovery));
    public static string RemoveAllGameLoaderUnknown => Get(nameof(RemoveAllGameLoaderUnknown));
    public static string RemoveAllBlocksActions => Get(nameof(RemoveAllBlocksActions));
    public static string RemoveAllBlockedByGameOperation => Get(nameof(RemoveAllBlockedByGameOperation));
    public static string RemoveAllProgressMod => Get(nameof(RemoveAllProgressMod));
    public static string RemoveAllProgressLoader => Get(nameof(RemoveAllProgressLoader));
    public static string RemoveAllStop => Get(nameof(RemoveAllStop));
    public static string RemoveAllStopping => Get(nameof(RemoveAllStopping));
    public static string RemoveAllRemovedCounts => Get(nameof(RemoveAllRemovedCounts));
    public static string LoaderCountZero => Get(nameof(LoaderCountZero));
    public static string LoaderCountOne => Get(nameof(LoaderCountOne));
    public static string LoaderCountMany => Get(nameof(LoaderCountMany));
    public static string RemoveAllCompletedTitle => Get(nameof(RemoveAllCompletedTitle));
    public static string RemoveAllCompletedMessage => Get(nameof(RemoveAllCompletedMessage));
    public static string RemoveAllNothingTitle => Get(nameof(RemoveAllNothingTitle));
    public static string RemoveAllNothingMessage => Get(nameof(RemoveAllNothingMessage));
    public static string RemoveAllCancelledTitle => Get(nameof(RemoveAllCancelledTitle));
    public static string RemoveAllCancelledMessage => Get(nameof(RemoveAllCancelledMessage));
    public static string RemoveAllCancelledUnknownMessage => Get(nameof(RemoveAllCancelledUnknownMessage));
    public static string RemoveAllChangedTitle => Get(nameof(RemoveAllChangedTitle));
    public static string RemoveAllChangedMessage => Get(nameof(RemoveAllChangedMessage));
    public static string RemoveAllChangedDuringRunMessage => Get(nameof(RemoveAllChangedDuringRunMessage));
    public static string RemoveAllChangedDuringRunUnknownMessage => Get(nameof(RemoveAllChangedDuringRunUnknownMessage));
    public static string RemoveAllUnavailableTitle => Get(nameof(RemoveAllUnavailableTitle));
    public static string RemoveAllFailedTitle => Get(nameof(RemoveAllFailedTitle));
    public static string RemoveAllFailedMod => Get(nameof(RemoveAllFailedMod));
    public static string RemoveAllFailedLoader => Get(nameof(RemoveAllFailedLoader));
    public static string RemoveAllFailedMessage => Get(nameof(RemoveAllFailedMessage));
    public static string RemoveAllFailedUnknownMessage => Get(nameof(RemoveAllFailedUnknownMessage));
    public static string RemoveAllFailedGenericTitle => Get(nameof(RemoveAllFailedGenericTitle));
    public static string RemoveAllFailedGenericMessage => Get(nameof(RemoveAllFailedGenericMessage));
    public static string RemoveAllRemainingHeading => Get(nameof(RemoveAllRemainingHeading));
    public static string SettingsExportDiagnostics => Get(nameof(SettingsExportDiagnostics));
    public static string SettingsExportDiagnosticsDescription => Get(nameof(SettingsExportDiagnosticsDescription));
    public static string SettingsExportButton => Get(nameof(SettingsExportButton));
    public static string SettingsExportBusy => Get(nameof(SettingsExportBusy));
    public static string SettingsExportUnavailable => Get(nameof(SettingsExportUnavailable));
    public static string SettingsExportSucceededTitle => Get(nameof(SettingsExportSucceededTitle));
    public static string SettingsExportSucceeded => Get(nameof(SettingsExportSucceeded));
    public static string SettingsExportSucceededOmitted => Get(nameof(SettingsExportSucceededOmitted));
    public static string DiagnosticsFileCountZero => Get(nameof(DiagnosticsFileCountZero));
    public static string DiagnosticsFileCountOne => Get(nameof(DiagnosticsFileCountOne));
    public static string DiagnosticsFileCountMany => Get(nameof(DiagnosticsFileCountMany));
    public static string DiagnosticsOmittedCountOne => Get(nameof(DiagnosticsOmittedCountOne));
    public static string DiagnosticsOmittedCountMany => Get(nameof(DiagnosticsOmittedCountMany));
    public static string SettingsExportFailedTitle => Get(nameof(SettingsExportFailedTitle));
    public static string SettingsExportExists => Get(nameof(SettingsExportExists));
    public static string SettingsExportDestinationUnavailable => Get(nameof(SettingsExportDestinationUnavailable));
    public static string SettingsExportFailed => Get(nameof(SettingsExportFailed));
    public static string SettingsExportPickerFailed => Get(nameof(SettingsExportPickerFailed));
    public static string SettingsExportPickerNoLocalPath => Get(nameof(SettingsExportPickerNoLocalPath));
    public static string SettingsExportPickerUnavailable => Get(nameof(SettingsExportPickerUnavailable));
    public static string SelectDiagnosticsFileTitle => Get(nameof(SelectDiagnosticsFileTitle));
    public static string DiagnosticsZipFileType => Get(nameof(DiagnosticsZipFileType));
    public static string ModVerifyFiles => Get(nameof(ModVerifyFiles));
    public static string ModVerifyFilesName => Get(nameof(ModVerifyFilesName));
    public static string ModVerifyFilesHelp => Get(nameof(ModVerifyFilesHelp));
    public static string LoaderVerifyFilesName => Get(nameof(LoaderVerifyFilesName));
    public static string LoaderVerifyFilesHelp => Get(nameof(LoaderVerifyFilesHelp));
    public static string VerifyUnavailable => Get(nameof(VerifyUnavailable));
    public static string VerifyBusyHelp => Get(nameof(VerifyBusyHelp));
    public static string VerifyChecking => Get(nameof(VerifyChecking));
    public static string IntegrityHeading => Get(nameof(IntegrityHeading));
    public static string IntegrityClose => Get(nameof(IntegrityClose));
    public static string IntegrityCloseName => Get(nameof(IntegrityCloseName));
    public static string RepairBlocksActions => Get(nameof(RepairBlocksActions));
    public static string RepairBlockedByGameOperation => Get(nameof(RepairBlockedByGameOperation));
    public static string VerifyIntactTitle => Get(nameof(VerifyIntactTitle));
    public static string VerifyIntactMessage => Get(nameof(VerifyIntactMessage));
    public static string VerifyIntactFoldersMessage => Get(nameof(VerifyIntactFoldersMessage));
    public static string VerifyIntactLoaderMessage => Get(nameof(VerifyIntactLoaderMessage));
    public static string VerifyFileCountOne => Get(nameof(VerifyFileCountOne));
    public static string VerifyFileCountMany => Get(nameof(VerifyFileCountMany));
    public static string VerifyFolderCountOne => Get(nameof(VerifyFolderCountOne));
    public static string VerifyFolderCountMany => Get(nameof(VerifyFolderCountMany));
    public static string VerifyBackupCountOne => Get(nameof(VerifyBackupCountOne));
    public static string VerifyBackupCountMany => Get(nameof(VerifyBackupCountMany));
    public static string VerifyDamagedTitle => Get(nameof(VerifyDamagedTitle));
    public static string VerifyDamagedMessage => Get(nameof(VerifyDamagedMessage));
    public static string VerifyNothingTitle => Get(nameof(VerifyNothingTitle));
    public static string VerifyNotInstalledMessage => Get(nameof(VerifyNotInstalledMessage));
    public static string VerifyLoaderNotManagedMessage => Get(nameof(VerifyLoaderNotManagedMessage));
    public static string VerifyBusyTitle => Get(nameof(VerifyBusyTitle));
    public static string VerifyBusyMessage => Get(nameof(VerifyBusyMessage));
    public static string VerifyRecoveryTitle => Get(nameof(VerifyRecoveryTitle));
    public static string VerifyRecoveryMessage => Get(nameof(VerifyRecoveryMessage));
    public static string VerifyRecoveryAfterRepairMessage => Get(nameof(VerifyRecoveryAfterRepairMessage));
    public static string VerifyTargetRejectedTitle => Get(nameof(VerifyTargetRejectedTitle));
    public static string VerifyTargetRejectedMessage => Get(nameof(VerifyTargetRejectedMessage));
    public static string VerifyCancelledTitle => Get(nameof(VerifyCancelledTitle));
    public static string VerifyNothingChangedMessage => Get(nameof(VerifyNothingChangedMessage));
    public static string VerifyUnavailableTitle => Get(nameof(VerifyUnavailableTitle));
    public static string VerifyUnavailableMessage => Get(nameof(VerifyUnavailableMessage));
    public static string VerifyCountIntact => Get(nameof(VerifyCountIntact));
    public static string VerifyCountModified => Get(nameof(VerifyCountModified));
    public static string VerifyCountMissing => Get(nameof(VerifyCountMissing));
    public static string VerifyCountUnexpected => Get(nameof(VerifyCountUnexpected));
    public static string VerifyCountFoldersMissing => Get(nameof(VerifyCountFoldersMissing));
    public static string VerifyCountFoldersUnexpected => Get(nameof(VerifyCountFoldersUnexpected));
    public static string VerifyCountBackupsNotIntact => Get(nameof(VerifyCountBackupsNotIntact));
    public static string VerifyStateMissing => Get(nameof(VerifyStateMissing));
    public static string VerifyStateFolderMissing => Get(nameof(VerifyStateFolderMissing));
    public static string VerifyStateChanged => Get(nameof(VerifyStateChanged));
    public static string VerifyStateReplaced => Get(nameof(VerifyStateReplaced));
    public static string VerifyStateLink => Get(nameof(VerifyStateLink));
    public static string VerifyStateHardLinked => Get(nameof(VerifyStateHardLinked));
    public static string VerifyStateInUse => Get(nameof(VerifyStateInUse));
    public static string VerifyStateFolderReplaced => Get(nameof(VerifyStateFolderReplaced));
    public static string VerifyStateFileInPlaceOfFolder => Get(nameof(VerifyStateFileInPlaceOfFolder));
    public static string VerifyStateFolderInPlaceOfFile => Get(nameof(VerifyStateFolderInPlaceOfFile));
    public static string VerifyStateUnreadable => Get(nameof(VerifyStateUnreadable));
    public static string VerifyStateSavedOriginal => Get(nameof(VerifyStateSavedOriginal));
    public static string VerifyMoreFindingsOne => Get(nameof(VerifyMoreFindingsOne));
    public static string VerifyMoreFindingsMany => Get(nameof(VerifyMoreFindingsMany));
    public static string ModRepair => Get(nameof(ModRepair));
    public static string ModRepairName => Get(nameof(ModRepairName));
    public static string ModRepairConfirm => Get(nameof(ModRepairConfirm));
    public static string ModRepairCancel => Get(nameof(ModRepairCancel));
    public static string RepairHelp => Get(nameof(RepairHelp));
    public static string RepairNotCheckedHelp => Get(nameof(RepairNotCheckedHelp));
    public static string RepairConfirmation => Get(nameof(RepairConfirmation));
    public static string RepairConfirmationDownload => Get(nameof(RepairConfirmationDownload));
    public static string RepairStepChecking => Get(nameof(RepairStepChecking));
    public static string RepairStepFetching => Get(nameof(RepairStepFetching));
    public static string RepairStepVerifying => Get(nameof(RepairStepVerifying));
    public static string RepairDoneTitle => Get(nameof(RepairDoneTitle));
    public static string RepairDoneMessage => Get(nameof(RepairDoneMessage));
    public static string RepairDoneWithFindingsTitle => Get(nameof(RepairDoneWithFindingsTitle));
    public static string RepairDoneWithFindingsMessage => Get(nameof(RepairDoneWithFindingsMessage));
    public static string RepairNotStartedTitle => Get(nameof(RepairNotStartedTitle));
    public static string RepairNothingChanged => Get(nameof(RepairNothingChanged));
    public static string RepairPackageUnavailable => Get(nameof(RepairPackageUnavailable));
    public static string RepairCancelledTitle => Get(nameof(RepairCancelledTitle));
    public static string RepairCancelledMessage => Get(nameof(RepairCancelledMessage));
    public static string RepairBlockedTitle => Get(nameof(RepairBlockedTitle));
    public static string RepairBlockedMessage => Get(nameof(RepairBlockedMessage));
    public static string RepairFailedTitle => Get(nameof(RepairFailedTitle));
    public static string RepairFailedMessage => Get(nameof(RepairFailedMessage));
    public static string RepairNothingToRepair => Get(nameof(RepairNothingToRepair));
    public static string RepairNotVerified => Get(nameof(RepairNotVerified));
    public static string RepairBlockedByChangedFiles => Get(nameof(RepairBlockedByChangedFiles));
    public static string RepairSignedCatalogRequired => Get(nameof(RepairSignedCatalogRequired));
    public static string RepairVersionNotInCatalog => Get(nameof(RepairVersionNotInCatalog));
    public static string RepairPackageDiffers => Get(nameof(RepairPackageDiffers));
    public static string RepairNotEligible => Get(nameof(RepairNotEligible));
    public static string RepairDoneUnconfirmedTitle => Get(nameof(RepairDoneUnconfirmedTitle));
    public static string RepairDoneUnconfirmedMessage => Get(nameof(RepairDoneUnconfirmedMessage));
    public static string RepairInTheWay => Get(nameof(RepairInTheWay));
    public static string RepairCleanupPending => Get(nameof(RepairCleanupPending));
    public static string RepairInstalledVersionChanged => Get(nameof(RepairInstalledVersionChanged));
    public static string RepairCatalogChanged => Get(nameof(RepairCatalogChanged));
    public static string RepairReinstallWouldFail => Get(nameof(RepairReinstallWouldFail));

    public static string InterruptedRepairTitle => Get(nameof(InterruptedRepairTitle));
    public static string InterruptedRepairMessage => Get(nameof(InterruptedRepairMessage));
    public static string InterruptedRepairDamagedMessage => Get(nameof(InterruptedRepairDamagedMessage));
    public static string InterruptedRepairVerifyHelp => Get(nameof(InterruptedRepairVerifyHelp));
    public static string InterruptedRepairDismiss => Get(nameof(InterruptedRepairDismiss));
    public static string InterruptedRepairDismissHelp => Get(nameof(InterruptedRepairDismissHelp));
    public static string InterruptedRepairDismissFailed => Get(nameof(InterruptedRepairDismissFailed));
    public static string RepairRecordUnavailable => Get(nameof(RepairRecordUnavailable));
    public static string RepairRunningElsewhere => Get(nameof(RepairRunningElsewhere));
    public static string RepairRecordLeft => Get(nameof(RepairRecordLeft));

    public static string LaunchGameSteamHelp => Get(nameof(LaunchGameSteamHelp));
    public static string RunStatusStartingSteam => Get(nameof(RunStatusStartingSteam));
    public static string RunStatusHandedOff => Get(nameof(RunStatusHandedOff));
    public static string LaunchThroughSteam => Get(nameof(LaunchThroughSteam));
    public static string LaunchThroughSteamHelp => Get(nameof(LaunchThroughSteamHelp));
    public static string LaunchThroughSteamNeedsSteamInstallation => Get(nameof(LaunchThroughSteamNeedsSteamInstallation));
    public static string WorkingDirectorySteamHelp => Get(nameof(WorkingDirectorySteamHelp));
    public static string LaunchArgumentsSteamHelp => Get(nameof(LaunchArgumentsSteamHelp));
    public static string LaunchErrorSteamNotSupported => Get(nameof(LaunchErrorSteamNotSupported));
    public static string LaunchErrorSteamNotFound => Get(nameof(LaunchErrorSteamNotFound));
    public static string LaunchErrorInvalidSteamArguments => Get(nameof(LaunchErrorInvalidSteamArguments));
    public static string SteamWaitingTitle => Get(nameof(SteamWaitingTitle));
    public static string SteamWaitingMessage => Get(nameof(SteamWaitingMessage));
    public static string HandedOffTitle => Get(nameof(HandedOffTitle));
    public static string HandedOffMessage => Get(nameof(HandedOffMessage));
    public static string RepairLaunchBlocked => Get(nameof(RepairLaunchBlocked));
    public static string RemoveAllLaunchBlocked => Get(nameof(RemoveAllLaunchBlocked));

    public static string RepairLaunchBlockedElsewhere => Get(nameof(RepairLaunchBlockedElsewhere));
    public static string RepairBlockedWhileGameRuns => Get(nameof(RepairBlockedWhileGameRuns));
    public static string InterruptedRepairUnexpectedEntryMessage => Get(nameof(InterruptedRepairUnexpectedEntryMessage));
    public static string LaunchErrorSteamBusy => Get(nameof(LaunchErrorSteamBusy));
    public static string LaunchErrorSteamClientNotAllowed => Get(nameof(LaunchErrorSteamClientNotAllowed));
    public static string LaunchErrorSteamClientNotVerified => Get(nameof(LaunchErrorSteamClientNotVerified));
    public static string LaunchErrorMethodNotSupported => Get(nameof(LaunchErrorMethodNotSupported));
    public static string LaunchErrorEmulatorNotConfigured => Get(nameof(LaunchErrorEmulatorNotConfigured));
    public static string LaunchErrorEmulatorNotFound => Get(nameof(LaunchErrorEmulatorNotFound));
    public static string LaunchErrorEmulatorNotAllowed => Get(nameof(LaunchErrorEmulatorNotAllowed));
    public static string LaunchErrorPcsx2Busy => Get(nameof(LaunchErrorPcsx2Busy));
    public static string LaunchErrorEmulatorAlreadyRunning => Get(nameof(LaunchErrorEmulatorAlreadyRunning));
    public static string LaunchErrorDiscImageNotConfigured => Get(nameof(LaunchErrorDiscImageNotConfigured));
    public static string LaunchErrorInvalidDiscImagePath => Get(nameof(LaunchErrorInvalidDiscImagePath));
    public static string LaunchErrorUnsupportedDiscImageType => Get(nameof(LaunchErrorUnsupportedDiscImageType));
    public static string LaunchErrorDiscImageNotFound => Get(nameof(LaunchErrorDiscImageNotFound));
    public static string LaunchErrorDiscImageNotAllowed => Get(nameof(LaunchErrorDiscImageNotAllowed));
    public static string LaunchErrorDiscImageInUse => Get(nameof(LaunchErrorDiscImageInUse));
    public static string LaunchErrorEmulatorLaunchInProgress => Get(nameof(LaunchErrorEmulatorLaunchInProgress));

    public static string RepairStepApplying => Get(nameof(RepairStepApplying));
    public static string RepairNotAppliedTitle => Get(nameof(RepairNotAppliedTitle));
    public static string RepairRolledBackMessage => Get(nameof(RepairRolledBackMessage));
    public static string RepairRefusedMessage => Get(nameof(RepairRefusedMessage));
    public static string RepairRecoveryRequiredMessage => Get(nameof(RepairRecoveryRequiredMessage));
    public static string InterruptedRepairOneTransactionMessage => Get(nameof(InterruptedRepairOneTransactionMessage));
    public static string VerifyRecoveryAfterOneTransactionRepairMessage => Get(nameof(VerifyRecoveryAfterOneTransactionRepairMessage));
    public static string InstallationPlanChanged => Get(nameof(InstallationPlanChanged));
    public static string RecoveryNoticeTitle => Get(nameof(RecoveryNoticeTitle));
    public static string RecoveryNoticeMessage => Get(nameof(RecoveryNoticeMessage));
    public static string RecoverNow => Get(nameof(RecoverNow));
    public static string RecoverNowHelp => Get(nameof(RecoverNowHelp));
    public static string RecoverNowRunning => Get(nameof(RecoverNowRunning));
    public static string RecoveryBlockedWhileGameRuns => Get(nameof(RecoveryBlockedWhileGameRuns));
    public static string RecoveryDoneTitle => Get(nameof(RecoveryDoneTitle));
    public static string RecoveryDoneMessage => Get(nameof(RecoveryDoneMessage));
    public static string RecoveryFailedTitle => Get(nameof(RecoveryFailedTitle));
    public static string RecoveryFailedMessage => Get(nameof(RecoveryFailedMessage));
    public static string RecoveryNotDoneTitle => Get(nameof(RecoveryNotDoneTitle));
    public static string RecoveryNotDoneMessage => Get(nameof(RecoveryNotDoneMessage));
    public static string RecoveryUnexpectedMessage => Get(nameof(RecoveryUnexpectedMessage));
    public static string RecoveryLaunchBlocked => Get(nameof(RecoveryLaunchBlocked));
    public static string RecoveryLaunchChecking => Get(nameof(RecoveryLaunchChecking));
    public static string RecoveryLaunchUncertain => Get(nameof(RecoveryLaunchUncertain));
    public static string RecoveryUncertainTitle => Get(nameof(RecoveryUncertainTitle));
    public static string RecoveryUncertainMessage => Get(nameof(RecoveryUncertainMessage));
    public static string RecoveryBlocksActions => Get(nameof(RecoveryBlocksActions));
    public static string RecoveryCheckAgain => Get(nameof(RecoveryCheckAgain));
    public static string RecoveryCheckAgainHelp => Get(nameof(RecoveryCheckAgainHelp));
    public static string RecoveryCheckAgainRunning => Get(nameof(RecoveryCheckAgainRunning));
    public static string RecoveryCheckAgainWaits => Get(nameof(RecoveryCheckAgainWaits));

    public static string ChooseDiscImage => Get(nameof(ChooseDiscImage));
    public static string ChooseDiscImageTitle => Get(nameof(ChooseDiscImageTitle));
    public static string ChooseDiscImageHelp => Get(nameof(ChooseDiscImageHelp));
    public static string DiscImageFileType => Get(nameof(DiscImageFileType));
    public static string DiscImageLabel => Get(nameof(DiscImageLabel));
    public static string DiscImageNotChosen => Get(nameof(DiscImageNotChosen));
    public static string DiscImageFolderOnlyNote => Get(nameof(DiscImageFolderOnlyNote));
    public static string DiscImageChecking => Get(nameof(DiscImageChecking));
    public static string ChangeDiscImage => Get(nameof(ChangeDiscImage));
    public static string ChangeDiscImageName => Get(nameof(ChangeDiscImageName));
    public static string InstallationDiscImageNotDetectedExplanation => Get(nameof(InstallationDiscImageNotDetectedExplanation));
    public static string InstallationDiscImageExplanation => Get(nameof(InstallationDiscImageExplanation));
    public static string InstallationDiscImageUnavailableShort => Get(nameof(InstallationDiscImageUnavailableShort));
    public static string InstallationDiscImageUnavailable => Get(nameof(InstallationDiscImageUnavailable));
    public static string InstallationDiscImageUnavailableExplanation => Get(nameof(InstallationDiscImageUnavailableExplanation));
    public static string LaunchMethodPcsx2 => Get(nameof(LaunchMethodPcsx2));
    public static string Pcsx2ProgramLabel => Get(nameof(Pcsx2ProgramLabel));
    public static string Pcsx2ProgramNotChosen => Get(nameof(Pcsx2ProgramNotChosen));
    public static string ChoosePcsx2 => Get(nameof(ChoosePcsx2));
    public static string ChoosePcsx2Name => Get(nameof(ChoosePcsx2Name));
    public static string ChoosePcsx2Title => Get(nameof(ChoosePcsx2Title));
    public static string Pcsx2FileType => Get(nameof(Pcsx2FileType));
    public static string Pcsx2ProgramHelp => Get(nameof(Pcsx2ProgramHelp));
    public static string StartFullscreen => Get(nameof(StartFullscreen));
    public static string StartFullscreenHelp => Get(nameof(StartFullscreenHelp));
    public static string ExitWithGame => Get(nameof(ExitWithGame));
    public static string ExitWithGameHelp => Get(nameof(ExitWithGameHelp));
    public static string Pcsx2ProfileNoticeTitle => Get(nameof(Pcsx2ProfileNoticeTitle));
    public static string Pcsx2ProfileNoticeMessage => Get(nameof(Pcsx2ProfileNoticeMessage));
    public static string LaunchGamePcsx2Help => Get(nameof(LaunchGamePcsx2Help));
    public static string RunStatusStartingPcsx2 => Get(nameof(RunStatusStartingPcsx2));
    public static string RunStatusRunningPcsx2 => Get(nameof(RunStatusRunningPcsx2));
    public static string RunStatusNotConfiguredDiscImage => Get(nameof(RunStatusNotConfiguredDiscImage));
    public static string RunStatusNotConfiguredPcsx2 => Get(nameof(RunStatusNotConfiguredPcsx2));
    public static string LaunchUnavailableNoDiscImage => Get(nameof(LaunchUnavailableNoDiscImage));
    public static string LaunchUnavailableDiscImageUnavailable => Get(nameof(LaunchUnavailableDiscImageUnavailable));
    public static string LaunchUnavailableChooseDiscImage => Get(nameof(LaunchUnavailableChooseDiscImage));
    public static string LaunchUnavailableChoosePcsx2 => Get(nameof(LaunchUnavailableChoosePcsx2));
    public static string LaunchUnavailableReadingOptions => Get(nameof(LaunchUnavailableReadingOptions));
    public static string LaunchUnavailableRunningPcsx2 => Get(nameof(LaunchUnavailableRunningPcsx2));
    public static string QuickExitPcsx2Title => Get(nameof(QuickExitPcsx2Title));
    public static string QuickExitPcsx2Message => Get(nameof(QuickExitPcsx2Message));
    public static string Pcsx2PickerFailed => Get(nameof(Pcsx2PickerFailed));
    public static string Pcsx2PickerNoLocalPath => Get(nameof(Pcsx2PickerNoLocalPath));
    public static string ListMore => Get(nameof(ListMore));
    public static string ProfilePreloaderPatcherNoticeMany => Get(nameof(ProfilePreloaderPatcherNoticeMany));
    public static string ProfileUnmanagedPatcherOneForMods => Get(nameof(ProfileUnmanagedPatcherOneForMods));
    public static string ProfileUnmanagedPatcherManyForMods => Get(nameof(ProfileUnmanagedPatcherManyForMods));
    public static string ProfileConfirmAgain => Get(nameof(ProfileConfirmAgain));

    /// <summary>Formats a count with the zero, singular or plural string as appropriate.</summary>
    public static string Count(int count, string? zero, string one, string many)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return count switch
        {
            0 when zero is not null => zero,
            1 => string.Format(CultureInfo.CurrentCulture, one, count),
            _ => string.Format(CultureInfo.CurrentCulture, many, count)
        };
    }

    public static string Format(string format, params object?[] arguments)
    {
        return string.Format(CultureInfo.CurrentCulture, format, arguments);
    }

    /// <summary>The marker in front of each item of a <see cref="Lines"/> list (U+2022 BULLET).</summary>
    public const char ListBullet = '\u2022';

    /// <summary>
    /// The same bullet as text, for a list rendered as separate elements (q92): the bullet is its
    /// own <c>TextBlock</c>, so an item's text can never supply or imitate it.
    /// </summary>
    public const string ListBulletText = "\u2022";

    /// <summary>
    /// A list of shown items (paths or names) inside a sentence (q84, L-d): each item on its own line
    /// after a bullet, then, when there are more than <paramref name="maximum"/>, a last line "and n
    /// more" without a bullet. The text starts with a line break and has none at its end, so it is
    /// the last part of a message. A separator such as ", " can occur in a file name ("a.dll, b.dll"
    /// would read as two files); a line break cannot: <c>InstallationPathTexts.Neutralize</c>
    /// already shows every line or paragraph break of a path as <c>&lt;U+XXXX&gt;</c>, and this method
    /// does the same for any item, together with the bullet and its look-alikes, so a new line that
    /// starts with a bullet is always a new item. Display only.
    /// </summary>
    public static string Lines(IEnumerable<string> items, int maximum = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        var list = items.ToList();
        var text = new StringBuilder();
        foreach (var item in list.Take(maximum))
        {
            text.Append('\n').Append(ListBullet).Append(' ').Append(EscapeListItem(item));
        }

        if (list.Count > maximum)
        {
            text.Append('\n').Append(Format(ListMore, list.Count - maximum));
        }

        return text.ToString();
    }

    /// <summary>
    /// Shows line breaks, the bullet and its look-alikes in one list item as <c>&lt;U+XXXX&gt;</c>,
    /// the escape <c>InstallationPathTexts.Neutralize</c> uses, so an item can neither end its line
    /// nor appear to start another item. Decided per Unicode scalar value (q89 L1), so a look-alike
    /// outside the Basic Multilingual Plane is found as well; a lone surrogate is kept as it is (it
    /// renders as a replacement box and cannot pass for a bullet). Lists in texts that must stay
    /// one string (messages, tooltips, automation help text) depend on this; the switch notice
    /// and the blocked-mod files are separate elements instead (q92).
    /// </summary>
    internal static string EscapeListItem(string item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var text = new StringBuilder(item.Length);
        var index = 0;
        while (index < item.Length)
        {
            if (Rune.DecodeFromUtf16(item.AsSpan(index), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
            {
                text.Append(item[index]);
                index++;
                continue;
            }

            if (IsLineBreakOrListMarker(rune.Value))
            {
                text.Append("<U+").Append(rune.Value.ToString("X4", CultureInfo.InvariantCulture)).Append('>');
            }
            else
            {
                text.Append(item, index, consumed);
            }

            index += consumed;
        }

        return text.ToString();
    }

    /// <summary>
    /// True for a line or paragraph break and for a character that could pass for the list bullet
    /// at the start of a line (q84 L-d, widened by q89 L1).
    /// </summary>
    internal static bool IsLineBreakOrListMarker(int value) => value is
        // Line and paragraph breaks: LF, VT, FF, CR, NEL, LINE SEPARATOR, PARAGRAPH SEPARATOR.
        0x000A or 0x000B or 0x000C or 0x000D or 0x0085 or 0x2028 or 0x2029
        // Middle dots: middle dot, Greek ano teleia, runic single punctuation, Latin letter
        // sinological dot, katakana middle dot and its halfwidth form, word separator middle dot,
        // raised dot, ring point.
        or 0x00B7 or 0x0387 or 0x16EB or 0xA78F or 0x30FB or 0xFF65 or 0x2E31 or 0x2E33 or 0x2E30
        // Punctuation and operators: bullet, triangular bullet, one dot leader, hyphenation point,
        // hyphen bullet, ring operator, bullet operator, dot operator, z notation spot.
        or 0x2022 or 0x2023 or 0x2024 or 0x2027 or 0x2043 or 0x2218 or 0x2219 or 0x22C5 or 0x2981
        // Geometric shapes: small squares, fisheye, white circle, bullseye, black circle, inverse
        // bullet and inverse white circle, white bullet.
        or 0x25AA or 0x25AB or 0x25C9 or 0x25CB or 0x25CE or 0x25CF or 0x25D8 or 0x25D9 or 0x25E6
        // Medium white, medium black and medium small white circles, very small squares, large
        // circles.
        or 0x26AA or 0x26AB or 0x26AC or 0x2B1D or 0x2B1E or 0x2B24 or 0x2B55 or 0x2B58
        // Geometric Shapes Extended: the circles from light to extra heavy.
        or (>= 0x1F784 and <= 0x1F78B);

    private static string Get(string name)
    {
        return Resources.GetString(name, CultureInfo.CurrentUICulture)
            ?? throw new MissingManifestResourceException($"Required UI string '{name}' is missing.");
    }
}
