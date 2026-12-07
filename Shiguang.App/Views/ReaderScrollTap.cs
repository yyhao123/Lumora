using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Shiguang.App.Views;

/// <summary>
/// Tap recognition for the reader's SCROLL surface (B2 fix batch,
/// defect 2). In paged modes <see cref="ReaderPageControl"/> owns its
/// surface outright — it captures the pointer and classifies taps
/// itself. The scroll surface is a ScrollViewer, which owns dragging;
/// a tap recognizer there must only OBSERVE (tunnel routing, never
/// handled), or it would fight the scroll gesture — the same lesson
/// as the diary cards' shell-level long-press. These are the pure
/// rules the observation applies; the wiring lives in ReaderView.
/// </summary>
public static class ReaderScrollTap
{
    /// <summary>Press→release travel (DIPs) beyond which the gesture was a scroll, not a tap.</summary>
    public const double MaxTapMovement = 10;

    /// <summary>Press→release duration beyond which the gesture was a hold, not a tap.</summary>
    public static readonly TimeSpan MaxTapDuration = TimeSpan.FromMilliseconds(500);

    /// <summary>True when a press/release pair reads as a tap: short, and it stayed near its start.</summary>
    public static bool IsTap(Point press, Point release, TimeSpan duration)
    {
        if (duration < TimeSpan.Zero || duration > MaxTapDuration)
        {
            return false;
        }

        var dx = release.X - press.X;
        var dy = release.Y - press.Y;
        return dx * dx + dy * dy <= MaxTapMovement * MaxTapMovement;
    }

    /// <summary>
    /// The reading surface's three tap zones, identical to the paged
    /// control's rule (ReaderPageControl.OnPointerReleased): left
    /// third −1 (previous), centre 0 (menu), right third +1 (next).
    /// </summary>
    public static int ClassifyZone(double x, double width)
    {
        var w = Math.Max(1, width);
        if (x < w / 3)
        {
            return -1;
        }

        return x > w * 2 / 3 ? 1 : 0;
    }

    /// <summary>
    /// True when a press that landed inside <paramref name="boundary"/>
    /// started on an interactive descendant (a Button — the chapter-end
    /// 「下一章」, the scrollbar's repeat buttons): such presses belong
    /// to that control and must never double as surface taps.
    /// </summary>
    public static bool StartsOnInteractive(Control? source, Control boundary)
    {
        for (var current = source; current is not null; current = current.GetVisualParent() as Control)
        {
            if (current is Button)
            {
                return true;
            }

            if (ReferenceEquals(current, boundary))
            {
                return false;
            }
        }

        return false;
    }
}
