using Avalonia;
using Avalonia.Controls;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// The card long-press is observed at the shell level (Button swallows
/// PointerPressed, so per-button handlers never run) and mapped back to
/// a card by <see cref="CardLongPressTarget"/>. These tests pin the
/// mapping: presses inside a card button resolve to that card, presses
/// anywhere else resolve to nothing. The view-level timer itself has no
/// headless test infrastructure in this project; the view-model side of
/// the chain (OpenCardActions → IsCardSheetOpen, open suppression) is
/// covered by MobileViewModelTests.
/// </summary>
public sealed class CardLongPressTargetTests
{
    [Fact]
    public void FindCard_PressOnTheButtonItself_ReturnsCard()
    {
        var card = Card();
        var button = new Button { DataContext = card };

        Assert.Same(card, CardLongPressTarget.FindCard(button));
    }

    [Fact]
    public void FindCard_PressOnVisualChildInsideButton_ReturnsCard()
    {
        var card = Card();
        var inner = new TextBlock { Text = "title" };
        var button = new VisualHostButton(inner) { DataContext = card };

        Assert.Same(card, CardLongPressTarget.FindCard(inner));
    }

    [Fact]
    public void FindCard_PressOnButtonContent_ReturnsCardThroughLogicalTree()
    {
        // Without an applied control template the content's visual parent
        // is not the button yet; the logical walk must still resolve it.
        var card = Card();
        var inner = new TextBlock { Text = "title" };
        _ = new Button { DataContext = card, Content = inner };

        Assert.Same(card, CardLongPressTarget.FindCard(inner));
    }

    [Fact]
    public void FindCard_PressInsideNonCardButton_ReturnsNull()
    {
        // The per-day "+" button is a Button too, but its data context is
        // the day, not a card: a hold on it must not open the card menu.
        var inner = new TextBlock { Text = "+" };
        _ = new Button { DataContext = "not a card", Content = inner };

        Assert.Null(CardLongPressTarget.FindCard(inner));
    }

    [Fact]
    public void FindCard_PressOutsideAnyButton_ReturnsNull()
    {
        var panel = new StackPanel();
        var text = new TextBlock { Text = "2026年2月（5篇）" };
        panel.Children.Add(text);

        Assert.Null(CardLongPressTarget.FindCard(text));
        Assert.Null(CardLongPressTarget.FindCard(null));
    }

    private static MobileEntryCardViewModel Card()
    {
        return new MobileEntryCardViewModel(new DiaryEntry
        {
            Title = "Diary",
            Content = "Diary content",
            DiaryDate = new DateOnly(2026, 7, 12),
            CreatedAt = new DateTimeOffset(2026, 7, 12, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 7, 12, 10, 0, 0, TimeSpan.Zero)
        });
    }

    /// <summary>A button that hosts a direct visual child, standing in for
    /// the content presenter chain a templated button has on device.</summary>
    private sealed class VisualHostButton : Button
    {
        public VisualHostButton(Visual child)
        {
            VisualChildren.Add(child);
        }
    }
}
