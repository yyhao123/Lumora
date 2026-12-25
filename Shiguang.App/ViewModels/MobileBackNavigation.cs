namespace Shiguang.App.ViewModels;

/// <summary>
/// System-back handling for the mobile shell's second/third-level
/// surfaces (user ruling 2026-12-20: side-swipe back returns to the
/// previous level first; only the top-level tabs leave the app).
/// Each surface exposes <c>TryHandleBack()</c>: it consumes the press
/// exactly when it closed its own topmost inner layer (a sheet, a
/// confirm state, an edit/detail sub-page) through the same path its
/// own back/cancel button uses, and returns false when it is already
/// at its root page — the shell then closes the surface itself.
/// The one dispatch that walks these in z-order is
/// MobileMainViewModel.HandleBackRequested.
/// </summary>
public sealed partial class VaultViewModel
{
    public bool TryHandleBack()
    {
        if (ShowEnableSyncPanel)
        {
            CancelEnableSync();
            return true;
        }

        if (ShowForeignVaultPanel)
        {
            ShowForeignVaultPanel = false;
            return true;
        }

        if (ConfirmingDelete)
        {
            ConfirmingDelete = false;
            return true;
        }

        switch (Page)
        {
            case VaultPage.Generator:
                BackFromGenerator();
                return true;
            case VaultPage.Edit:
                CancelEdit();
                return true;
            case VaultPage.Detail:
            case VaultPage.ChangePassword:
                BackToList();
                return true;
            default:
                // Create / Unlock / List are the vault's root pages:
                // the shell closes the vault overlay itself.
                return false;
        }
    }
}

public sealed partial class SshServersViewModel
{
    public bool TryHandleBack()
    {
        if (Page != SshServersPage.Edit)
        {
            return false;
        }

        BackToList();
        return true;
    }
}

public sealed partial class AccountingViewModel
{
    public bool TryHandleBack()
    {
        if (IsQuickOpen)
        {
            CloseQuick();
            return true;
        }

        if (ShowStats)
        {
            ShowStats = false;
            return true;
        }

        return false;
    }
}

public sealed partial class SyncSettingsViewModel
{
    public bool TryHandleBack()
    {
        if (ConfirmingDisable)
        {
            CancelDisable();
            return true;
        }

        if (ConfirmingForget)
        {
            CancelForget();
            return true;
        }

        if (Page == SyncPage.Status)
        {
            return false;
        }

        if (Page == SyncPage.JoinVault)
        {
            // Back from the vault step = skip for now (the
            // pending reminder stays); in the first-run wizard
            // this also completes the join into the main shell
            // instead of stranding the user on a status page
            // inside the wizard.
            if (!IsBusy)
            {
                SkipVaultJoin();
            }

            return true;
        }

        // A join/configure round in flight owns the press: leaving
        // mid-round would orphan its progress surface, and exiting
        // the app is never the right answer either.
        if (!IsBusy)
        {
            BackToStatus();
        }

        return true;
    }
}

public sealed partial class AboutViewModel
{
    public bool TryHandleBack()
    {
        if (IsMessageOpen)
        {
            CloseMessage();
            return true;
        }

        if (IsFeedbackOpen)
        {
            CloseFeedback();
            return true;
        }

        if (CurrentSection == AboutSection.Home)
        {
            return false;
        }

        Back();
        return true;
    }
}

public sealed partial class MobileEntryInfoViewModel
{
    public bool TryHandleBack()
    {
        if (IsWeatherSheetOpen)
        {
            CloseWeatherSheet();
            return true;
        }

        if (IsCategorySheetOpen)
        {
            CloseCategorySheet();
            return true;
        }

        if (IsMoodSheetOpen)
        {
            CloseMoodSheet();
            return true;
        }

        if (IsTagSheetOpen)
        {
            CloseTagSheet();
            return true;
        }

        if (IsAttachmentSheetOpen)
        {
            CloseAttachmentSheet();
            return true;
        }

        return false;
    }
}

public sealed partial class MobileCardActionsViewModel
{
    public bool TryHandleBack()
    {
        if (IsCardTagPanelOpen)
        {
            IsCardTagPanelOpen = false;
            return true;
        }

        if (!IsCardSheetOpen)
        {
            return false;
        }

        CloseSheet();
        return true;
    }
}

public sealed partial class MobileExcerptActionsViewModel
{
    public bool TryHandleBack()
    {
        if (!IsSheetOpen)
        {
            return false;
        }

        if (IsConfirmingDelete)
        {
            IsConfirmingDelete = false;
            return true;
        }

        CloseSheet();
        return true;
    }
}

public sealed partial class MobileDiaryViewModel
{
    public bool TryHandleBack()
    {
        if (ExcerptActions.TryHandleBack())
        {
            return true;
        }

        if (Directories is { } directories)
        {
            if (directories.IsConfirmOpen)
            {
                directories.ConfirmNoCommand.Execute(null);
                return true;
            }

            if (directories.IsEditorOpen)
            {
                directories.CloseEditorCommand.Execute(null);
                return true;
            }

            if (directories.IsMoveOpen)
            {
                directories.CancelMoveCommand.Execute(null);
                return true;
            }

            if (directories.IsEntriesOpen)
            {
                directories.BackToDirectoriesCommand.Execute(null);
                return true;
            }
        }

        if (!IsTagSheetOpen)
        {
            return false;
        }

        CloseTagSheet();
        return true;
    }
}

public sealed partial class MobileEditorSessionViewModel
{
    /// <summary>
    /// Inner editor layers only (meta sheet, history, template
    /// sheet); closing the editor page itself is the shell's step,
    /// through the same Back command as the ✓ button.
    /// </summary>
    public bool TryHandleBack()
    {
        if (IsMetaSheetOpen)
        {
            IsMetaSheetOpen = false;
            return true;
        }

        if (DiaryEditor.IsHistoryOpen)
        {
            DiaryEditor.IsHistoryOpen = false;
            return true;
        }

        if (!IsTemplateSheetOpen)
        {
            return false;
        }

        CloseTemplateSheet();
        return true;
    }
}

public sealed partial class BookSetupWizardViewModel
{
    /// <summary>
    /// Step back inside the wizard (join sub-pages first, then the
    /// create/join step back to the two-way choice); false only on
    /// the choice step, where the shell declines the press and the
    /// system exits the app — the wizard is never dismissed into
    /// a guest main UI.
    /// </summary>
    public bool TryHandleBack()
    {
        if (Step == BookSetupWizardStep.Join && _sync is not null && _sync.TryHandleBack())
        {
            return true;
        }

        if (Step == BookSetupWizardStep.Choose)
        {
            return false;
        }

        BackToChoice();
        return true;
    }
}

public sealed partial class SettingsViewModel
{
    public bool TryHandleBack()
    {
        // Inner layers first: an open picker sheet, then the
        // factory-reset confirmation (About page foot).
        if (IsAnySheetOpen)
        {
            CloseSheet();
            return true;
        }

        if (!IsFactoryResetConfirming)
        {
            return false;
        }

        CancelFactoryReset();
        return true;
    }
}

public sealed partial class AppLockViewModel
{
    public bool TryHandleBack()
    {
        if (!IsPinSheetOpen)
        {
            return false;
        }

        CancelPad();
        return true;
    }
}

public sealed partial class MobileRecycleBinViewModel
{
    public bool TryHandleBack()
    {
        if (ConfirmingEmpty)
        {
            ConfirmingEmpty = false;
            return true;
        }

        var confirming = Items.FirstOrDefault(item => item.ConfirmingDelete);
        if (confirming is null)
        {
            return false;
        }

        confirming.ConfirmingDelete = false;
        return true;
    }
}

public sealed partial class DiaryEncryptionViewModel
{
    public bool TryHandleBack()
    {
        if (Page != DiaryEncryptionPage.ChangePassword)
        {
            return false;
        }

        OpenStatus();
        return true;
    }
}

public sealed partial class MobileExcerptDetailViewModel
{
    public bool TryHandleBack()
    {
        if (!IsConfirmingDelete)
        {
            return false;
        }

        IsConfirmingDelete = false;
        return true;
    }
}
