using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// 记账 surface host plumbing: forwards the view-model's close
/// request, collapses the side columns on narrow (mobile) widths,
/// and implements the mockup transaction-row gestures — swipe
/// left / long-press on phone, hover on desktop — revealing
/// 退款/删除 behind the row. The buttons are never resident and
/// never take row width while hidden (2026-12-24 mockup contract;
/// the ⋯ expander from the first implementation is gone).
/// </summary>
public partial class AccountingView : UserControl
{
    // Phone: two 64px full-height action blocks. Desktop: two
    // 62px hover pills + spacing. Refund hidden = one block only.
    private double ActionsWidthFor(AccountingTxItemViewModel item) =>
        _wide
            ? item.CanRefund ? 132 : 66
            : item.CanRefund ? 128 : 64;
    private AccountingViewModel? _viewModel;
    private bool _wide;

    /// <summary>Desktop main-window page hosting (PC 五模块入主窗）:
    /// no back/close button (the module rail is the navigation) and
    /// the desktop breakpoints apply at every width — content
    /// &gt;=1100 three columns, 900-1100 right column sinks into the
    /// centre, &lt;900 single column with the overview strip — so the
    /// 860px minimum window (798px of content) never falls back to
    /// the phone layout. Mobile hosting leaves this false and keeps
    /// the phone/desktop split at 900 exactly as before.</summary>
    public static readonly StyledProperty<bool> IsEmbeddedInDesktopShellProperty =
        AvaloniaProperty.Register<AccountingView, bool>(nameof(IsEmbeddedInDesktopShell));

    public bool IsEmbeddedInDesktopShell
    {
        get => GetValue(IsEmbeddedInDesktopShellProperty);
        set => SetValue(IsEmbeddedInDesktopShellProperty, value);
    }

    /// <summary>Current layout tier name, for structure tests:
    /// Phone / Single / Mid / Wide.</summary>
    public string LayoutTier { get; private set; } = "Phone";

    private AccountingTxItemViewModel? _pressItem;
    private Point _pressPoint;
    private double _pressStartOffset;
    private bool _dragging;
    private bool _gestureRejected;
    private bool _justDragged;
    private bool _longPressed;
    private readonly List<(double X, double TimeMs)> _samples = [];
    private DispatcherTimer? _longPressTimer;
    private AccountingTxItemViewModel? _hoverItem;
    private readonly Dictionary<AccountingTxItemViewModel, int> _animationTokens = [];

    public AccountingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;
        ActualThemeVariantChanged += (_, _) => ApplyPhoneTokens();

        // Tunnel + handledEventsToo: buttons inside the row mark
        // PointerPressed handled while building their Click, so a
        // bubble handler on the row would never see the press
        // (same trap as CardLongPressTarget).
        AddHandler(PointerPressedEvent, OnPointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPointerMoved,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerReleased,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(TappedEvent, OnTapped,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        // If the ScrollViewer (or the OS) steals the pointer
        // mid-swipe, PointerReleased may never arrive and the row
        // used to stay half-open (2026-12-24 device report).
        // Capture-lost is a release: snap by displacement.
        AddHandler(PointerCaptureLostEvent, OnPointerCaptureLost,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += (_, _) => SetHoverItem(null);
        // Scrolling the list closes any open row.
        HomeScrollViewer.ScrollChanged += (_, _) =>
        {
            if (!_dragging)
            {
                CloseAllActions();
            }
        };
    }

    public event EventHandler? CloseRequested;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnViewModelCloseRequested;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = DataContext as AccountingViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnViewModelCloseRequested;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        UpdatePhoneHeader();
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyLayout(e.NewSize.Width);
        ApplyQuickSheetLayout(e.NewSize.Height);
    }

    /// <summary>Quick-entry one-screen contract (2026-12-24 device
    /// report: save key cut off at the bottom, sheet needed
    /// scrolling). The sheet has no ScrollViewer; on phone widths
    /// its metrics scale to the available height — amount font,
    /// category icon, stack spacing and keypad key height (never
    /// below the 44dp touch floor) — so segmented control, amount,
    /// categories, account/date, merchant/note, keypad and
    /// save/cancel/save-and-new are all visible at once, down to
    /// 360x740. Desktop keeps the original roomier metrics.</summary>
    private void ApplyQuickSheetLayout(double height)
    {
        if (height <= 0 || QuickSheet is null)
        {
            return;
        }

        var phone = LayoutTier == "Phone";
        if (!phone)
        {
            QuickSheet.Padding = new Thickness(20, 10, 20, 20);
            QuickStack.Spacing = 12;
            QuickAmountText.FontSize = 44;
            QuickAmountText.LineHeight = 52;
            QuickAmountCurrency.FontSize = 28;
            SetQuickKeypadMetrics(keyHeight: 52, saveHeight: 102, actionHeight: 48);
            SetQuickCategoryIconSize(44);
            return;
        }

        QuickSheet.Padding = new Thickness(16, 8, 16, 12);
        QuickStack.Spacing = height >= 800 ? 10 : 8;

        var amountFont = height >= 820 ? 40 : height >= 760 ? 36 : 32;
        QuickAmountText.FontSize = amountFont;
        QuickAmountText.LineHeight = amountFont + 6;
        QuickAmountCurrency.FontSize = Math.Round(amountFont * 0.62);
        QuickAmountCurrency.Margin = new Thickness(0, 0, 0, 4);

        // Fixed (non-keypad) height budget: sheet padding 20 +
        // handle 4 + segmented ~50 + amount line + expression ~14
        // + category rows + two field rows ~92 + stack gaps.
        // Whatever remains is split over the 5 keypad rows.
        var categoryRows = _viewModel is { IsQuickTransfer: true }
            ? 0
            : Math.Max(1, (int)Math.Ceiling(
                (_viewModel?.QuickCategories.Count ?? 8) / 4.0));
        var iconSize = categoryRows > 2 || height < 700 ? 32 : 38;
        SetQuickCategoryIconSize(iconSize);
        var categoryHeight = categoryRows * (iconSize + 32);
        var refundHint = _viewModel is { IsRefundMode: true } ? 26 : 0;
        var fixedHeight = 20 + 4 + 50 + (amountFont + 6) + 14
            + categoryHeight + 92 + refundHint
            + QuickStack.Spacing * 6;
        var keyHeight = Math.Clamp((height - fixedHeight) / 5 - 6, 44, 52);
        SetQuickKeypadMetrics(
            keyHeight,
            saveHeight: keyHeight * 2 + 6,
            actionHeight: keyHeight);
    }

    private void SetQuickKeypadMetrics(
        double keyHeight, double saveHeight, double actionHeight)
    {
        foreach (var button in QuickKeypad.Children.OfType<Button>())
        {
            if (button == QuickSaveButton)
            {
                button.Height = saveHeight;
            }
            else if (button == QuickCancelButton || button == QuickSaveNewButton)
            {
                button.Height = actionHeight;
            }
            else
            {
                button.Height = keyHeight;
                button.FontSize = keyHeight >= 50 ? 20 : 18;
            }
        }
    }

    private void SetQuickCategoryIconSize(double size)
    {
        foreach (var border in QuickCategories.GetVisualDescendants()
                     .OfType<Border>()
                     .Where(b => b.Classes.Contains("cat-icon")))
        {
            border.Width = size;
            border.Height = size;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEmbeddedInDesktopShellProperty && Bounds.Width > 0)
        {
            ApplyLayout(Bounds.Width);
        }
    }

    private void ApplyLayout(double width)
    {
        // Tiers (approved PC sidebar mockup, 1440/1024/860):
        //  Wide   content >=1100: 左概览 / 中流水 / 右资产+目标三列
        //  Mid    900-1100: left + centre, right column sinks into
        //         the centre column (WealthCardsHost) below the flow
        //  Single embedded <900: one column, overview strip
        //         (SummaryCard) on top, wealth cards sunk likewise
        //  Phone  mobile <900: the phone layout, unchanged
        // Non-embedded >=900 (old desktop window) stays Wide.
        var embedded = IsEmbeddedInDesktopShell;
        LayoutTier = embedded
            ? width >= 1100 ? "Wide" : width >= 900 ? "Mid" : "Single"
            : width >= 900 ? "Wide" : "Phone";
        var phone = LayoutTier == "Phone";
        var wide = LayoutTier == "Wide";
        var mid = LayoutTier == "Mid";
        _wide = !phone;
        LeftPanel.IsVisible = wide || mid;
        RightPanel.IsVisible = wide;
        DesktopHeader.IsVisible = !phone;
        UpdatePhoneHeader();
        WealthCardsHost.IsVisible = !wide;
        PhoneHomeHead.IsVisible = phone;
        SingleOverviewStrip.IsVisible = LayoutTier == "Single";
        // Order: phone keeps wealth under the phone head; Mid sinks
        // the right column BELOW the flow (mockup 1024); Single puts
        // the overview strip on top, flow, then wealth (mockup 860).
        Control[] order = LayoutTier switch
        {
            "Mid" => [PhoneHomeHead, SingleOverviewStrip, TxCard, WealthCardsHost, SummaryCard],
            "Single" => [PhoneHomeHead, SingleOverviewStrip, TxCard, WealthCardsHost, SummaryCard],
            _ => [PhoneHomeHead, SingleOverviewStrip, WealthCardsHost, TxCard, SummaryCard],
        };
        if (!HomeStack.Children.SequenceEqual(order))
        {
            HomeStack.Children.Clear();
            foreach (var child in order)
            {
                HomeStack.Children.Add(child);
            }
        }
        SummaryCard.IsVisible = !phone;
        FabHost.IsVisible = phone;
        TxHeader.IsVisible = !phone;
        TxHint.IsVisible = phone;
        GoalsFab.IsVisible = phone;
        Classes.Set("wide", !phone);
        Classes.Set("phone", phone);
        ApplyPhoneTokens();
        // Embedded in the main window there is no page-level back:
        // the module rail is the navigation.
        PhoneBackButton.IsVisible = !embedded;
        DesktopBackButton.IsVisible = !embedded;
        // Single-column header must fit 798px: narrower search, and
        // the sync line yields to the title-bar capsule (same entry).
        DesktopSearchBox.Width = LayoutTier == "Single" ? 128 : 190;
        DesktopSyncLineButton.IsVisible = LayoutTier != "Single"
            && !string.IsNullOrEmpty(_viewModel?.SyncStatusText);
        CenterGrid.Margin = wide || mid ? new Thickness(16, 0) : new Thickness(0);
        HomeStack.Spacing = phone ? 14 : 16;
        BodyGrid.Margin = phone
            ? new Thickness(18, 4, 18, 0)
            : LayoutTier == "Single"
                ? new Thickness(16, 14, 16, 18)
                : new Thickness(20, 18, 20, 22);
        BodyGrid.ColumnDefinitions = wide
            ? new ColumnDefinitions("292,*,364")
            : mid
                ? new ColumnDefinitions("292,*,0")
                : new ColumnDefinitions("0,*,0");
        if (phone)
        {
            SetHoverItem(null);
        }

        if (Bounds.Height > 0)
        {
            ApplyQuickSheetLayout(Bounds.Height);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountingViewModel.ShowHomeList))
        {
            UpdatePhoneHeader();
        }

        if (e.PropertyName == nameof(AccountingViewModel.SyncStatusText)
            && Bounds.Width > 0)
        {
            ApplyLayout(Bounds.Width);
        }

        if (e.PropertyName is nameof(AccountingViewModel.IsQuickOpen)
                or nameof(AccountingViewModel.IsQuickTransfer)
                or nameof(AccountingViewModel.IsRefundMode)
            && Bounds.Height > 0)
        {
            // Post so category tiles exist before icon sizing runs.
            Dispatcher.UIThread.Post(() => ApplyQuickSheetLayout(Bounds.Height));
        }
    }

    // Phone sub-screens （统计/目标/目标详情/资产/管理） carry their own
    // back + title header in the mockup; the global 记账 header is
    // home-only there. Desktop keeps its top bar on every screen.
    private void UpdatePhoneHeader() =>
        PhoneHeader.IsVisible = !_wide && (_viewModel?.ShowHomeList ?? true);

    // Android mockup dark tokens differ from the desktop mockup
    // (blue-grey #1A1D22 / card #242931 / amber #F6A609 / green
    // #45C483, blue relation box). Swap them in only at phone
    // widths in the dark theme; light/eye-care keep their palettes.
    private static readonly (string Key, string Color)[] PhoneDarkTokens =
    [
        ("AcctBg", "#1A1D22"),
        ("AcctCard", "#242931"),
        ("AcctNested", "#2B313B"),
        ("AcctTrack", "#171A1F"),
        ("AcctBorder", "#12FFFFFF"),
        ("AcctBorderStrong", "#24FFFFFF"),
        ("AcctText", "#F3F4F6"),
        ("AcctText2", "#9AA3AE"),
        ("AcctText3", "#6F7885"),
        ("AcctAccent", "#F6A609"),
        ("AcctAccentBright", "#FFB92E"),
        ("AcctAccentWash", "#24F6A609"),
        ("AcctAccentBorder", "#59F6A609"),
        ("AcctOnAccent", "#1C1402"),
        ("AcctGreen", "#45C483"),
        ("AcctRed", "#F26D6D"),
        ("AcctRelationBg", "#175B8DEF"),
        ("AcctRelationBorder", "#475B8DEF"),
        ("AcctRelationText", "#BCD0F5"),
        ("AcctSheet", "#23272F"),
        ("AcctToast", "#333A45"),
        ("AcctRingTrack", "#262B33"),
        ("AcctInputInner", "#171A1F"),
        ("AcctMenu", "#2E343F"),
        ("AcctScrim", "#9E000000"),
    ];

    private void ApplyPhoneTokens()
    {
        var phoneDark = !_wide && ActualThemeVariant == ThemeVariant.Dark;
        foreach (var (key, color) in PhoneDarkTokens)
        {
            if (phoneDark)
            {
                Resources[key] = new SolidColorBrush(Color.Parse(color));
            }
            else
            {
                Resources.Remove(key);
            }
        }
    }

    // ---- transaction row gestures ----------------------------------

    private static AccountingTxItemViewModel? FindTxItem(Visual? hit, bool rowOnly)
    {
        for (var current = hit; current is not null; current = current.GetVisualParent())
        {
            if (current is Control { DataContext: AccountingTxItemViewModel item } control
                && (rowOnly
                    ? control.Classes.Contains("tx-row")
                    : control.Classes.Contains("tx-wrap")))
            {
                return item;
            }
        }

        return null;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var item = FindTxItem(e.Source as Visual, rowOnly: true);
        _pressItem = item;
        _dragging = false;
        _gestureRejected = false;
        _justDragged = false;
        _longPressed = false;
        _samples.Clear();
        StopLongPressTimer();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (item is null)
        {
            // Tap anywhere else closes the open row. Presses on the
            // revealed action blocks land here too (they are not
            // .tx-row) — but those must not close before the button
            // click fires, so only close when the press is outside
            // every transaction wrap.
            if (FindTxItem(e.Source as Visual, rowOnly: false) is null)
            {
                CloseAllActions();
            }

            return;
        }

        // Touching another row closes the previously open one;
        // grabbing this row cancels its snap animation so the
        // finger, not the timer, owns the offset.
        CloseOtherActions(item);
        _animationTokens[item] = _animationTokens.GetValueOrDefault(item) + 1;
        if (item.SwipeOffset != 0)
        {
            item.ShowActions = true;
        }

        _pressPoint = e.GetPosition(this);
        _pressStartOffset = item.SwipeOffset;
        _samples.Add((_pressPoint.X, e.Timestamp));
        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _longPressTimer.Tick += (_, _) =>
        {
            StopLongPressTimer();
            if (_pressItem == item && !_dragging && !_gestureRejected)
            {
                _longPressed = true;
                OpenActions(item);
            }
        };
        _longPressTimer.Start();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (_pressItem is { } item && point.Properties.IsLeftButtonPressed)
        {
            var pos = e.GetPosition(this);
            var dx = pos.X - _pressPoint.X;
            var dy = pos.Y - _pressPoint.Y;
            _samples.Add((pos.X, e.Timestamp));
            if (_samples.Count > 24)
            {
                _samples.RemoveAt(0);
            }

            if (!_dragging && !_gestureRejected)
            {
                if (AccountingSwipeGesture.IsVerticalScroll(dx, dy))
                {
                    // Committed to list scrolling: never claim this
                    // press as a swipe, however it moves later.
                    _gestureRejected = true;
                    StopLongPressTimer();
                }
                else if (AccountingSwipeGesture.IsHorizontalSwipe(dx, dy))
                {
                    _dragging = true;
                    StopLongPressTimer();
                    // Own the pointer so release reaches us even if
                    // the finger slides off the row / the
                    // ScrollViewer tries to take over.
                    e.Pointer.Capture(this);
                }
            }

            if (_dragging)
            {
                item.SwipeOffset = AccountingSwipeGesture.DragOffset(
                    _pressStartOffset, dx, ActionsWidthFor(item));
                item.ShowActions = item.SwipeOffset < -2;
                e.Handled = true;
            }

            return;
        }

        // Desktop hover reveal (mouse, no button pressed).
        if (_wide && point.Pointer.Type == PointerType.Mouse)
        {
            SetHoverItem(FindTxItem(e.Source as Visual, rowOnly: false));
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        StopLongPressTimer();
        if (_pressItem is { } item && _dragging)
        {
            _samples.Add((e.GetPosition(this).X, e.Timestamp));
            var velocity = AccountingSwipeGesture.Velocity(_samples, e.Timestamp);
            SnapActions(item, velocity);
            _justDragged = true;
            e.Handled = true;
        }

        _pressItem = null;
        _dragging = false;
        _gestureRejected = false;
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Pointer stolen mid-swipe (scroll takeover / system
        // gesture): treat as a release with no fling so the row
        // still snaps fully open or fully closed, never half.
        if (_pressItem is { } item && _dragging)
        {
            SnapActions(item, velocityPxPerSecond: 0);
        }

        _pressItem = null;
        _dragging = false;
        _gestureRejected = false;
        StopLongPressTimer();
    }

    private void SnapActions(AccountingTxItemViewModel item, double velocityPxPerSecond)
    {
        if (AccountingSwipeGesture.ShouldOpen(
                item.SwipeOffset, velocityPxPerSecond, ActionsWidthFor(item)))
        {
            OpenActions(item);
        }
        else
        {
            CloseActions(item);
        }
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        var item = FindTxItem(e.Source as Visual, rowOnly: true);
        if (item is null)
        {
            return;
        }

        if (_longPressed)
        {
            _longPressed = false;
            e.Handled = true;
            return;
        }

        if (_justDragged)
        {
            // The tap synthesized after a swipe release is not a
            // tap on the row: do not close/edit.
            _justDragged = false;
            e.Handled = true;
            return;
        }

        if (_dragging || _gestureRejected)
        {
            return;
        }

        if (item.ShowActions && item.SwipeOffset < -4)
        {
            // Tap on an open row closes it instead of editing.
            CloseActions(item);
            e.Handled = true;
            return;
        }

        _viewModel?.EditTransactionCommand.Execute(item);
        e.Handled = true;
    }

    private void SetHoverItem(AccountingTxItemViewModel? item)
    {
        if (_hoverItem == item)
        {
            return;
        }

        if (_hoverItem is not null && _pressItem != _hoverItem)
        {
            CloseActions(_hoverItem);
        }

        _hoverItem = item;
        if (item is not null)
        {
            OpenActions(item);
        }
    }

    private void OpenActions(AccountingTxItemViewModel item)
    {
        CloseOtherActions(item);
        item.ShowActions = true;
        AnimateOffset(item, -ActionsWidthFor(item));
    }

    private void CloseActions(AccountingTxItemViewModel item)
    {
        AnimateOffset(item, 0, () => item.ShowActions = false);
    }

    private void CloseOtherActions(AccountingTxItemViewModel keep)
    {
        if (_viewModel is null)
        {
            return;
        }

        foreach (var group in _viewModel.Groups)
        {
            foreach (var other in group.Items)
            {
                if (other != keep && other != _hoverItem
                    && (other.ShowActions || other.SwipeOffset != 0))
                {
                    CloseActions(other);
                }
            }
        }
    }

    private void CloseAllActions()
    {
        if (_viewModel is null)
        {
            return;
        }

        foreach (var group in _viewModel.Groups)
        {
            foreach (var other in group.Items)
            {
                if (other != _hoverItem
                    && (other.ShowActions || other.SwipeOffset != 0))
                {
                    CloseActions(other);
                }
            }
        }
    }

    private void AnimateOffset(AccountingTxItemViewModel item, double target, Action? done = null)
    {
        var token = _animationTokens.GetValueOrDefault(item) + 1;
        _animationTokens[item] = token;
        var start = item.SwipeOffset;
        if (Math.Abs(start - target) < 0.5)
        {
            item.SwipeOffset = target;
            done?.Invoke();
            return;
        }

        var started = DateTime.UtcNow;
        var durationMs = Math.Clamp(Math.Abs(target - start) * 1.6, 120, 240);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            if (_animationTokens.GetValueOrDefault(item) != token)
            {
                timer.Stop();
                return;
            }

            var t = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / durationMs);
            var eased = 1 - Math.Pow(1 - t, 3);
            item.SwipeOffset = start + (target - start) * eased;
            if (t >= 1)
            {
                timer.Stop();
                done?.Invoke();
            }
        };
        timer.Start();
    }

    private void StopLongPressTimer()
    {
        _longPressTimer?.Stop();
        _longPressTimer = null;
    }
}
