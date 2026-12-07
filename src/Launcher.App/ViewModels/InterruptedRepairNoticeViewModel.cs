using System.Windows.Input;
using Launcher.App.Resources;
using Launcher.Core.Installations;

namespace Launcher.App.ViewModels;

/// <summary>
/// One repair the launcher did not finish (UML-F5a): it ended while the repair ran. A repair of an
/// earlier version (two steps) may have left the mod uninstalled; a one-transaction repair (ADR 0013)
/// is finished or undone by the next change or "Recover now". The notice says so and offers the normal,
/// read-only "Verify files" of that mod; "Dismiss" only removes the launcher's own note. Neither
/// changes a game file.
/// </summary>
public sealed class InterruptedRepairNoticeViewModel : ObservableObject
{
    private readonly ModIntegrityViewModel _owner;
    private bool _dismissFailed;

    internal InterruptedRepairNoticeViewModel(ModIntegrityViewModel owner, InterruptedRepair repair)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(repair);
        _owner = owner;
        Repair = repair;
        VerifyCommand = new RelayCommand(() => _ = _owner.VerifyInterruptedAsync(this));
        DismissCommand = new RelayCommand(() =>
        {
            if (CanDismiss)
            {
                _owner.Dismiss(this);
            }
        });
    }

    internal InterruptedRepair Repair { get; }

    public string Title => AppStrings.InterruptedRepairTitle;

    /// <summary>The name the repair knew the mod by, or its ID.</summary>
    public string ModTitle => Repair.Record is { } record ? record.ModName ?? record.ModId : string.Empty;

    /// <summary>
    /// A note of a one-transaction repair (format 2) says that the repair is finished or undone,
    /// never half done; a note of the earlier two-step repair (format 1) that the mod may be gone.
    /// </summary>
    public string Message => Repair.Record is { } record
        ? AppStrings.Format(
            record.IsOneTransaction ? AppStrings.InterruptedRepairOneTransactionMessage : AppStrings.InterruptedRepairMessage,
            ModTitle,
            record.Version)
        : Repair.IsUnexpectedEntry
            ? AppStrings.InterruptedRepairUnexpectedEntryMessage
            : AppStrings.InterruptedRepairDamagedMessage;

    /// <summary>A note that could not be read names no mod, so there is nothing to verify from it.</summary>
    public bool ShowVerify => Repair.Record is not null;

    public bool CanVerify => ShowVerify && _owner.CanVerify;

    public string VerifyHelp => CanVerify ? AppStrings.InterruptedRepairVerifyHelp : _owner.VerifyHelp;

    public string VerifyName => AppStrings.Format(AppStrings.ModVerifyFilesName, ModTitle);

    public ICommand VerifyCommand { get; }

    public bool CanDismiss => !_owner.IsBusy;

    public string DismissHelp => AppStrings.InterruptedRepairDismissHelp;

    public ICommand DismissCommand { get; }

    public bool HasDismissError => _dismissFailed;

    public string DismissError => _dismissFailed ? AppStrings.InterruptedRepairDismissFailed : string.Empty;

    internal void ShowDismissFailed()
    {
        _dismissFailed = true;
        OnPropertyChanged(nameof(HasDismissError));
        OnPropertyChanged(nameof(DismissError));
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(CanVerify));
        OnPropertyChanged(nameof(VerifyHelp));
        OnPropertyChanged(nameof(CanDismiss));
    }
}
