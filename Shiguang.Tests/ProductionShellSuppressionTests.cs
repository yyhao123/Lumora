using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;

namespace Shiguang.Tests;

/// <summary>
/// Long-press release defect, device recurrence round:
/// resolves the mobile shell through the PRODUCTION composition
/// root (AppBootstrapper — the same registrations App.axaml.cs
/// resolves MobileMainViewModel from on device) and checks the
/// instance identity the long-press suppression contract silently
/// depends on: the shell view arms the suppression on ITS
/// CardActions (MobileMainViewModel.CardActions) while the card
/// click's open path consults the CardActions handed to the
/// editor session. If those are two different objects, the
/// suppression is armed on one and read from the other — a dead
/// letter on device, however green the hand-built fixture is
/// (MobileShellFixture passes ONE shared instance to both).
/// </summary>
public sealed class ProductionShellSuppressionTests
{
    public ProductionShellSuppressionTests()
    {
        // Every test here calls BuildServiceProvider, which
        // reconfigures the shared localizer; its NotifyObserversLocked
        // touches every live {localize:Loc} binding — including views
        // from earlier tests that are dead but uncollected. Collect
        // them first (the same hazard LocalizationTestHost documents
        // for language switches). Without this the four tests throw
        // cross-thread once a view test has run before them.
        LocalizationTestHost.ReleaseUiObservers();
    }

    private static MobileCardActionsViewModel EditorSessionCardActions(MobileMainViewModel shell) =>
        (MobileCardActionsViewModel)typeof(MobileEditorSessionViewModel)
            .GetField("_cardActions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(shell.Editor)!;

    [Fact]
    public void ProductionShell_ShellAndEditorSession_ShareOneCardActionsInstance()
    {
        using var provider = AppBootstrapper.BuildServiceProvider();
        var shell = provider.GetRequiredService<MobileMainViewModel>();

        Assert.Same(shell.CardActions, EditorSessionCardActions(shell));
    }

    [Fact]
    public void ProductionShell_SuppressionArmedViaShell_IsVisibleToEditorOpenPath()
    {
        using var provider = AppBootstrapper.BuildServiceProvider();
        var shell = provider.GetRequiredService<MobileMainViewModel>();

        var entryId = Guid.NewGuid();
        shell.CardActions.SuppressNextCardOpen(entryId);

        Assert.True(
            EditorSessionCardActions(shell).TryConsumeSuppression(entryId),
            "the suppression the long-press tick arms on the shell's CardActions " +
            "must be consumable by the editor session's open path");
    }

    /// <summary>
    /// The user's exact sequence on the production instance topology:
    /// a still hold (the tick's two view-model calls, verbatim) opens
    /// the menu, then the finger lifts in place and the card button's
    /// Click executes the editor session's OpenCardCommand. The entry
    /// is seeded through the production repository so the open path
    /// can really complete — nothing masks an erroneous open behind
    /// "entry not found".
    /// </summary>
    [Fact]
    public async Task ProductionShell_LongPressThenReleaseInPlace_EntryDoesNotOpen()
    {
        using var provider = AppBootstrapper.BuildServiceProvider();
        var repository = provider.GetRequiredService<IDiaryRepository>();
        var entry = new DiaryEntry
        {
            Id = Guid.NewGuid(),
            Title = "生产拓扑长按复现",
            Content = "生产拓扑长按复现的正文。",
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
        };
        await repository.SaveAsync(entry);

        var shell = provider.GetRequiredService<MobileMainViewModel>();
        var card = new MobileEntryCardViewModel(entry);

        // The long-press tick (MobileMainView.OnLongPressTimerTick),
        // its two view-model calls verbatim.
        shell.CardActions.SuppressNextCardOpen(entry.Id);
        shell.CardActions.OpenCardActionsCommand.Execute(card);
        Assert.True(shell.CardActions.IsCardSheetOpen, "precondition: the menu opens");

        // The finger lifts in place: the card button's Click.
        shell.Editor.OpenCardCommand.Execute(card);
        var execution = ((IAsyncRelayCommand)shell.Editor.OpenCardCommand).ExecutionTask;
        if (execution is not null)
        {
            await execution.WaitAsync(TimeSpan.FromSeconds(15));
        }

        Assert.True(shell.CardActions.IsCardSheetOpen, "the menu must stay open after the lift");
        Assert.False(
            shell.Editor.IsEditorOpen,
            "the release click must be swallowed by the suppression the tick armed, not open the entry");
    }

    /// <summary>
    /// The excerpt card on the same production topology, as a
    /// control: its actions view-model is constructed and held by
    /// MobileDiaryViewModel itself (never container-resolved), so
    /// the tick's arm and the tap's consult already meet on one
    /// instance. This pins that the excerpt path was NOT part of
    /// the defect — and keeps it that way.
    /// </summary>
    [Fact]
    public void ProductionShell_ExcerptLongPressThenReleaseInPlace_DetailDoesNotOpen()
    {
        using var provider = AppBootstrapper.BuildServiceProvider();
        var shell = provider.GetRequiredService<MobileMainViewModel>();

        var excerpt = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(),
            BookId = Guid.NewGuid(),
            ChapterIndex = 0,
            StartOffset = 0,
            EndOffset = 6,
            ChapterTitle = "第一章",
            BookTitle = "某书",
            Text = "被长按的引文",
            PipelineVersion = TextPipeline.CurrentVersion,
            CreatedAt = DateTimeOffset.Now,
        };
        var card = new MobileExcerptCardViewModel(excerpt);

        // The excerpt tick's two view-model calls, verbatim.
        shell.Diary.ExcerptActions.SuppressNextOpen(excerpt.Id);
        shell.Diary.ExcerptActions.OpenSheetCommand.Execute(card);
        Assert.True(shell.Diary.ExcerptActions.IsSheetOpen, "precondition: the excerpt menu opens");

        // The finger lifts in place: the excerpt card's tap command.
        shell.OpenExcerptDetailCommand.Execute(card);

        Assert.True(shell.Diary.ExcerptActions.IsSheetOpen, "the excerpt menu must stay open after the lift");
        Assert.False(
            shell.IsExcerptDetailOpen,
            "the release tap must be swallowed by the excerpt suppression, not open the detail page");
    }
}
