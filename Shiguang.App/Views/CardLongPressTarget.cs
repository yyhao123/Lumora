using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// Resolves a pointer press somewhere inside an entry card to the card
/// view-model, by walking up from the hit element until the card
/// <see cref="Button"/> is found.
///
/// This indirection exists because the press cannot be observed on the
/// card button itself: Avalonia's Button handles PointerPressed
/// internally (it sets IsHandled to true while building its Click), so a
/// handler attached to the button — in XAML or otherwise — never runs
/// for a primary press. The long-press timer wired that way in the P0
/// batch therefore never started, on any platform. The shell instead
/// observes presses at the view level (tunnel routing,
/// handledEventsToo) and maps them back to the card through this walk.
/// The button remains the long-press boundary, so presses on the diary
/// date rail (outside the button) do not count, exactly as originally
/// designed.
///
/// Two walks are tried: the visual tree first (the on-device shape,
/// where the hit element sits inside the button's content presenter),
/// then the logical tree (covers template parts whose visual chain does
/// not pass through the button, and template-less trees).
/// </summary>
public static class CardLongPressTarget
{
    /// <summary>
    /// The card whose button contains <paramref name="hitElement"/>, or
    /// null when the press did not land inside an entry card button.
    /// </summary>
    public static MobileEntryCardViewModel? FindCard(Visual? hitElement)
    {
        return Find<MobileEntryCardViewModel>(hitElement);
    }

    /// <summary>
    /// The excerpt card whose button contains <paramref name="hitElement"/>,
    /// or null when the press did not land inside an excerpt card button
    /// (excerpt-diary batch: excerpt cards share the stream and the
    /// long-press mechanism, but open their own menu).
    /// </summary>
    public static MobileExcerptCardViewModel? FindExcerptCard(Visual? hitElement)
    {
        return Find<MobileExcerptCardViewModel>(hitElement);
    }

    private static T? Find<T>(Visual? hitElement)
        where T : class
    {
        for (var current = hitElement; current is not null; current = current.GetVisualParent())
        {
            if (current is Button { DataContext: T card })
            {
                return card;
            }
        }

        for (StyledElement? current = hitElement; current is not null; current = current.Parent)
        {
            if (current is Button { DataContext: T card })
            {
                return card;
            }
        }

        return null;
    }
}
