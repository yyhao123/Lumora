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
    private bool _longPressed;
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
        PointerExited += (_, _) => SetHoverItem(null);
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

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ApplyLayout(e.NewSize.Width);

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
        _longPressed = false;
        StopLongPressTimer();
        if (item is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pressPoint = e.GetPosition(this);
        _pressStartOffset = item.SwipeOffset;
        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _longPressTimer.Tick += (_, _) =>
        {
            StopLongPressTimer();
            if (_pressItem == item && !_dragging)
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
            if (!_dragging && Math.Abs(dx) > 10 && Math.Abs(dx) > Math.Abs(dy) * 1.4)
            {
                _dragging = true;
                StopLongPressTimer();
                CloseOtherActions(item);
            }

            if (_dragging)
            {
                item.SwipeOffset = Math.Clamp(_pressStartOffset + dx, -ActionsWidthFor(item), 0);
                item.ShowActions = item.SwipeOffset < -4;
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
            if (item.SwipeOffset < -ActionsWidthFor(item) / 2.4)
            {
                OpenActions(item);
            }
            else
            {
                CloseActions(item);
            }

            e.Handled = true;
        }

        _pressItem = null;
        _dragging = false;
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
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            if (_animationTokens.GetValueOrDefault(item) != token)
            {
                timer.Stop();
                return;
            }

            var t = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 180);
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
