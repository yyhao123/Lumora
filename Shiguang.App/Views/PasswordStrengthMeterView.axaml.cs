using Avalonia;
using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// Segmented password-strength meter shared by the book-creation
/// wizard and diary-book management's set-password section (C3).
/// <see cref="Score"/> is the number of filled segments (0–4, the
/// view-models clamp the entropy score and keep one segment lit for
/// any typed password); <see cref="Label"/> is the strength word.
/// </summary>
public partial class PasswordStrengthMeterView : UserControl
{
    public static readonly StyledProperty<int> ScoreProperty =
        AvaloniaProperty.Register<PasswordStrengthMeterView, int>(nameof(Score));

    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<PasswordStrengthMeterView, string>(nameof(Label), string.Empty);

    public PasswordStrengthMeterView()
    {
        InitializeComponent();
        ApplyScore(Score);
    }

    public int Score
    {
        get => GetValue(ScoreProperty);
        set => SetValue(ScoreProperty, value);
    }

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ScoreProperty)
        {
            ApplyScore(change.GetNewValue<int>());
        }
    }

    private void ApplyScore(int score)
    {
        var filled = Math.Clamp(score, 0, 4);
        Seg1.Classes.Set("filled", filled >= 1);
        Seg2.Classes.Set("filled", filled >= 2);
        Seg3.Classes.Set("filled", filled >= 3);
        Seg4.Classes.Set("filled", filled >= 4);
    }
}
