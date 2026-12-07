using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using Launcher.App.Resources;

namespace Launcher.App.Tests;

public sealed class StringsTests
{
    private static readonly PropertyInfo[] StringProperties = typeof(AppStrings)
        .GetProperties(BindingFlags.Public | BindingFlags.Static)
        .Where(property => property.PropertyType == typeof(string))
        .ToArray();

    [Fact]
    public void EveryStringPropertyResolvesToText()
    {
        Assert.NotEmpty(StringProperties);
        Assert.All(StringProperties, property =>
            Assert.False(string.IsNullOrWhiteSpace((string?)property.GetValue(null)), $"{property.Name} is blank."));
    }

    [Fact]
    public void EveryResourceStringIsExposedAndEveryPropertyHasAResource()
    {
        var manager = new ResourceManager("Launcher.App.Resources.Strings", typeof(AppStrings).Assembly);
        var resourceSet = manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: true)
            ?? throw new InvalidOperationException("The neutral string resources are missing.");
        var keys = resourceSet.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).Order(StringComparer.Ordinal);

        Assert.Equal(keys, StringProperties.Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(0, "none")]
    [InlineData(1, "1 item")]
    [InlineData(4, "4 items")]
    public void CountChoosesZeroSingularOrPluralText(int count, string expected)
    {
        Assert.Equal(expected, AppStrings.Count(count, "none", "{0} item", "{0} items"));
    }

    [Fact]
    public void CountWithoutZeroTextUsesThePluralAndRejectsNegatives()
    {
        Assert.Equal("0 items", AppStrings.Count(0, null, "{0} item", "{0} items"));
        Assert.Throws<ArgumentOutOfRangeException>(() => AppStrings.Count(-1, null, "{0} item", "{0} items"));
    }

    [Fact]
    public void PluralCountStringsContainTheirPlaceholder()
    {
        Assert.All(
            new[]
            {
                AppStrings.GameCountOne, AppStrings.GameCountMany, AppStrings.ModCountMany,
                AppStrings.UpdateCountMany, AppStrings.InstalledModsEmptyDescription, AppStrings.ModOlderReleasesMany
            },
            text => Assert.Contains("{0}", text, StringComparison.Ordinal));
    }

    [Fact]
    public void TheDiagnosticsExportTextsPromiseBestEffortRedactionAndAReviewNotMore()
    {
        var description = AppStrings.SettingsExportDiagnosticsDescription;

        Assert.Contains("it recognises", description, StringComparison.Ordinal);
        Assert.Contains("best effort", description, StringComparison.Ordinal);
        Assert.Contains("review the file before sharing", description, StringComparison.Ordinal);
        Assert.Contains("Nothing is sent", description, StringComparison.Ordinal);
        // The destination rule names the whole data folder, not only two of its subfolders.
        Assert.Contains("data folder", AppStrings.SettingsExportDestinationUnavailable, StringComparison.Ordinal);
        // The recovery note says that a loader may go; the unknown-state note says the run may stop.
        Assert.Contains("loader may be removed", AppStrings.RemoveAllGameNeedsRecovery, StringComparison.Ordinal);
        Assert.Contains("stops here", AppStrings.RemoveAllGameLoaderUnknown, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNoCatalogTextFitsTheBuiltInDefaultCatalog()
    {
        // Since the owner decision of 2026-12-06 a catalog is built in, so "no catalog" happens
        // only after an invalid catalog option; the text must not say none is configured yet.
        var text = AppStrings.BrowseNextStep;

        Assert.Contains("not valid", text, StringComparison.Ordinal);
        Assert.Contains("published catalog", text, StringComparison.Ordinal);
        Assert.DoesNotContain("yet", text, StringComparison.Ordinal);
        Assert.DoesNotContain("--", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(AppStrings.BrowseCachedMessage), 2)]
    [InlineData(nameof(AppStrings.ModVersion), 1)]
    [InlineData(nameof(AppStrings.ModDownloadName), 1)]
    [InlineData(nameof(AppStrings.DownloadCancelName), 1)]
    [InlineData(nameof(AppStrings.DownloadRetryName), 1)]
    [InlineData(nameof(AppStrings.DownloadRemoveName), 1)]
    [InlineData(nameof(AppStrings.DownloadProgress), 2)]
    [InlineData(nameof(AppStrings.SizeBytes), 1)]
    [InlineData(nameof(AppStrings.SizeKilobytes), 1)]
    [InlineData(nameof(AppStrings.SizeMegabytes), 1)]
    [InlineData(nameof(AppStrings.SizeGigabytes), 1)]
    [InlineData(nameof(AppStrings.ModBlockedRequiredMissing), 1)]
    [InlineData(nameof(AppStrings.ModBlockedRequiredUnverifiable), 1)]
    [InlineData(nameof(AppStrings.ModBlockedGameNotSupported), 1)]
    [InlineData(nameof(AppStrings.ModBlockedIncompatible), 1)]
    [InlineData(nameof(AppStrings.ModBlockedDependencyMissing), 1)]
    [InlineData(nameof(AppStrings.ModBlockedDependencyUnsupported), 1)]
    [InlineData(nameof(AppStrings.ModBlockedDependencyNoRelease), 2)]
    [InlineData(nameof(AppStrings.ModBlockedDependencyConflict), 4)]
    [InlineData(nameof(AppStrings.ModBlockedDependencyCycle), 1)]
    [InlineData(nameof(AppStrings.ModVersionChange), 2)]
    [InlineData(nameof(AppStrings.ModDetailsName), 1)]
    [InlineData(nameof(AppStrings.ModInstalledVersion), 1)]
    [InlineData(nameof(AppStrings.ModGameVersion), 1)]
    [InlineData(nameof(AppStrings.ModReleasePublished), 1)]
    [InlineData(nameof(AppStrings.CheckForUpdatesHelp), 1)]
    [InlineData(nameof(AppStrings.InstalledPrerequisiteMissing), 2)]
    [InlineData(nameof(AppStrings.InstalledPrerequisiteUnverifiable), 2)]
    [InlineData(nameof(AppStrings.BackToName), 1)]
    [InlineData(nameof(AppStrings.DependencyUses), 1)]
    [InlineData(nameof(AppStrings.DependencyRequiredBy), 1)]
    [InlineData(nameof(AppStrings.RemoveAllConfirmTitle), 1)]
    [InlineData(nameof(AppStrings.RemoveAllGameModsAndLoader), 1)]
    [InlineData(nameof(AppStrings.RemoveAllGameNeedsRecovery), 1)]
    [InlineData(nameof(AppStrings.RemoveAllGameLoaderUnknown), 1)]
    [InlineData(nameof(AppStrings.RemoveAllChangedDuringRunMessage), 1)]
    [InlineData(nameof(AppStrings.RemoveAllProgressMod), 4)]
    [InlineData(nameof(AppStrings.RemoveAllProgressLoader), 3)]
    [InlineData(nameof(AppStrings.RemoveAllRemovedCounts), 2)]
    [InlineData(nameof(AppStrings.RemoveAllCompletedMessage), 1)]
    [InlineData(nameof(AppStrings.RemoveAllCancelledMessage), 1)]
    [InlineData(nameof(AppStrings.RemoveAllFailedTitle), 1)]
    [InlineData(nameof(AppStrings.RemoveAllFailedMod), 2)]
    [InlineData(nameof(AppStrings.RemoveAllFailedLoader), 1)]
    [InlineData(nameof(AppStrings.RemoveAllFailedMessage), 2)]
    [InlineData(nameof(AppStrings.RemoveAllFailedGenericMessage), 1)]
    [InlineData(nameof(AppStrings.LoaderCountMany), 1)]
    [InlineData(nameof(AppStrings.SettingsExportSucceeded), 2)]
    [InlineData(nameof(AppStrings.SettingsExportSucceededOmitted), 3)]
    [InlineData(nameof(AppStrings.DiagnosticsFileCountMany), 1)]
    [InlineData(nameof(AppStrings.DiagnosticsOmittedCountMany), 1)]
    [InlineData(nameof(AppStrings.RepairConfirmation), 3)]
    [InlineData(nameof(AppStrings.RepairDoneMessage), 2)]
    [InlineData(nameof(AppStrings.RepairDoneUnconfirmedMessage), 2)]
    [InlineData(nameof(AppStrings.RepairReinstallWouldFail), 1)]
    [InlineData(nameof(AppStrings.RepairInTheWay), 1)]
    [InlineData(nameof(AppStrings.ProfileStepConflicts), 1)]
    [InlineData(nameof(AppStrings.ProfileBlockedFilesLine), 1)]
    [InlineData(nameof(AppStrings.ProfileUnmanagedPatcherOneForMods), 1)]
    [InlineData(nameof(AppStrings.ProfileUnmanagedPatcherManyForMods), 1)]
    [InlineData(nameof(AppStrings.ListMore), 1)]
    [InlineData(nameof(AppStrings.RepairRolledBackMessage), 1)]
    [InlineData(nameof(AppStrings.RepairRefusedMessage), 1)]
    [InlineData(nameof(AppStrings.RepairRecoveryRequiredMessage), 1)]
    [InlineData(nameof(AppStrings.InterruptedRepairOneTransactionMessage), 2)]
    [InlineData(nameof(AppStrings.VerifyRecoveryAfterOneTransactionRepairMessage), 1)]
    [InlineData(nameof(AppStrings.RecoveryNoticeMessage), 1)]
    [InlineData(nameof(AppStrings.RecoveryNotDoneMessage), 1)]
    [InlineData(nameof(AppStrings.ProfileCatalogLoadFailed), 1)]
    [InlineData(nameof(AppStrings.PreloaderPatcherPath), 1)]
    public void FormatStringsUseEveryArgument(string name, int argumentCount)
    {
        var format = (string)typeof(AppStrings).GetProperty(name)!.GetValue(null)!;
        var arguments = Enumerable.Range(0, argumentCount).Select(index => (object)$"<argument {index}>").ToArray();

        var text = AppStrings.Format(format, arguments);

        Assert.All(arguments, argument => Assert.Contains((string)argument, text, StringComparison.Ordinal));
    }
}
