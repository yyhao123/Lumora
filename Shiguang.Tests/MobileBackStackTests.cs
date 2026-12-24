using Shiguang.App.ViewModels;

namespace Shiguang.Tests;

/// <summary>
/// System-back stack (user ruling 2026-12-20): every second/third
/// level page returns to the previous level first; only a top-level
/// tab with nothing open declines so the platform default (leaving
/// the app) applies. Before this, the editor page, the 我的
/// sub-pages （设置/同步中心/关于/…), inner sub-pages (vault detail,
/// server edit form) and sheets were not in the walk at all, so a
/// side-swipe from them exited the whole app.
/// </summary>
public sealed class MobileBackStackTests
{
    [Fact]
    public void ProfileSubPages_BackReturnsHome_ThenDeclines()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.SelectedTab = 3;

        foreach (var page in Enum.GetValues<MobileProfilePage>())
        {
            if (page == MobileProfilePage.Home)
            {
                continue;
            }

            shell.Profile.CurrentPage = page;
            Assert.True(shell.HandleBackRequested(), $"back from {page}");
            Assert.Equal(MobileProfilePage.Home, shell.Profile.CurrentPage);
        }

        Assert.False(shell.HandleBackRequested());
    }

    [Fact]
    public void AboutInnerSections_WalkBackOneLevelAtATime()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.SelectedTab = 3;
        shell.Profile.CurrentPage = MobileProfilePage.About;
        shell.About.CurrentSection = AboutSection.LicenseDetail;

        Assert.True(shell.HandleBackRequested());
        Assert.Equal(AboutSection.Licenses, shell.About.CurrentSection);
        Assert.Equal(MobileProfilePage.About, shell.Profile.CurrentPage);

        Assert.True(shell.HandleBackRequested());
        Assert.Equal(AboutSection.Home, shell.About.CurrentSection);

        Assert.True(shell.HandleBackRequested());
        Assert.Equal(MobileProfilePage.Home, shell.Profile.CurrentPage);
    }

    [Fact]
    public void SettingsFactoryResetConfirm_BackCancelsConfirmFirst()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.SelectedTab = 3;
        shell.Profile.CurrentPage = MobileProfilePage.Settings;
        shell.Settings.IsFactoryResetConfirming = true;

        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.Settings.IsFactoryResetConfirming);
        Assert.Equal(MobileProfilePage.Settings, shell.Profile.CurrentPage);
    }

    [Fact]
    public void Editor_BackClosesEditorInsteadOfExiting()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.Editor.IsEditorOpen = true;
        shell.Editor.IsMetaSheetOpen = true;

        // Inner sheet first, editor page second, then decline.
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.Editor.IsMetaSheetOpen);
        Assert.True(shell.Editor.IsEditorOpen);

        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.Editor.IsEditorOpen);

        Assert.False(shell.HandleBackRequested());
    }

    [Fact]
    public void EntryInfoOverEditor_WalksSheetThenInfoThenEditor()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.Editor.IsEditorOpen = true;
        shell.IsEntryInfoOpen = true;
        shell.EntryInfo.IsCategorySheetOpen = true;

        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.EntryInfo.IsCategorySheetOpen);
        Assert.True(shell.IsEntryInfoOpen);

        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.IsEntryInfoOpen);
        Assert.True(shell.Editor.IsEditorOpen);

        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.Editor.IsEditorOpen);
    }

    [Fact]
    public void VaultAndServers_InnerPagesBeforeOverlayClose()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;

        shell.IsVaultOpen = true;
        shell.Vault.Page = VaultPage.Detail;
        Assert.True(shell.HandleBackRequested());
        Assert.Equal(VaultPage.List, shell.Vault.Page);
        Assert.True(shell.IsVaultOpen);
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.IsVaultOpen);

        shell.IsServersOpen = true;
        shell.Servers.Page = SshServersPage.Edit;
        Assert.True(shell.HandleBackRequested());
        Assert.Equal(SshServersPage.List, shell.Servers.Page);
        Assert.True(shell.IsServersOpen);
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.IsServersOpen);
    }

    [Fact]
    public void SheetsOverTabs_CloseBeforeDeclining()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;

        shell.Editor.IsTemplateSheetOpen = true;
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.Editor.IsTemplateSheetOpen);

        shell.CardActions.IsCardSheetOpen = true;
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.CardActions.IsCardSheetOpen);

        shell.IsCalendarOpen = true;
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.IsCalendarOpen);

        shell.IsFabExpanded = true;
        Assert.True(shell.HandleBackRequested());
        Assert.False(shell.IsFabExpanded);

        Assert.False(shell.HandleBackRequested());
    }

    [Fact]
    public void Wizard_StepBackToChoice_ThenBackExitsWithoutDismiss()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.IsBookSetupWizardOpen = true;
        fixture.BookSetupWizard.Step = BookSetupWizardStep.Create;

        Assert.True(shell.HandleBackRequested());
        Assert.Equal(BookSetupWizardStep.Choose, fixture.BookSetupWizard.Step);
        Assert.True(shell.IsBookSetupWizardOpen);

        // No skip on the choice step: the shell declines the press
        // so the system exits the app, wizard still open — it is
        // never dismissed into a guest main UI.
        Assert.False(shell.HandleBackRequested());
        Assert.True(shell.IsBookSetupWizardOpen);
        Assert.Equal(BookSetupWizardStep.Choose, fixture.BookSetupWizard.Step);
    }

    [Fact]
    public void Wizard_ChooseStep_BackReturnsFalse_KeepsWizardOpen()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        shell.IsBookSetupWizardOpen = true;
        fixture.BookSetupWizard.Step = BookSetupWizardStep.Choose;

        Assert.False(shell.HandleBackRequested());
        Assert.True(shell.IsBookSetupWizardOpen);
        Assert.Equal(BookSetupWizardStep.Choose, fixture.BookSetupWizard.Step);
    }
}
