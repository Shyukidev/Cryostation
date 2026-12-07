using Launcher.App.Resources;
using Launcher.Core.Installations;

namespace Launcher.App.ViewModels;

/// <summary>
/// How the result of an installation operation is shown: one tone per outcome, decided for every
/// member of <see cref="InstallationOutcome"/> by name, so a new outcome cannot fall through to a
/// default (ADR 0013 added <see cref="InstallationOutcome.PlanChanged"/>).
/// </summary>
internal static class InstallationResultTexts
{
    /// <summary>
    /// Success for a completed change; warning when nothing was changed for a reason the user can
    /// resolve (a conflict, a busy game, records that changed since the plan) or when recovery is
    /// required; danger for a refusal, a cancellation or a rollback.
    /// </summary>
    public static StatusTone Tone(InstallationOutcome outcome) => outcome switch
    {
        InstallationOutcome.Succeeded => StatusTone.Success,
        InstallationOutcome.Conflict
            or InstallationOutcome.Busy
            or InstallationOutcome.RecoveryRequired
            or InstallationOutcome.PlanChanged => StatusTone.Warning,
        InstallationOutcome.Rejected
            or InstallationOutcome.Cancelled
            or InstallationOutcome.RolledBack => StatusTone.Danger,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown installation outcome.")
    };

    /// <summary>
    /// The text of a result. A changed plan gets the launcher's own explanation; every other
    /// outcome keeps the operation's own message, which never holds an absolute path.
    /// </summary>
    public static string Message(InstallationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            InstallationOutcome.PlanChanged => AppStrings.InstallationPlanChanged,
            InstallationOutcome.Succeeded
                or InstallationOutcome.Rejected
                or InstallationOutcome.Conflict
                or InstallationOutcome.Busy
                or InstallationOutcome.Cancelled
                or InstallationOutcome.RolledBack
                or InstallationOutcome.RecoveryRequired => result.Message,
            _ => throw new ArgumentOutOfRangeException(nameof(result), result.Outcome, "Unknown installation outcome.")
        };
    }
}
