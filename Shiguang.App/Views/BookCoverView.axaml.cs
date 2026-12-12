using Avalonia;
using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// The diary-book cover shared by the whole-book login page and the
/// book-creation / book-management password surfaces (C3 visual
/// landing, 沈清和's BookLogin / BookCreate mockups). Pure layout:
/// hosts bind <see cref="BookName"/> (and <see cref="CoverMark"/> in
/// preview mode) and pick the mode with <see cref="ShowLock"/>.
/// </summary>
public partial class BookCoverView : UserControl
{
    public static readonly StyledProperty<string> BookNameProperty =
        AvaloniaProperty.Register<BookCoverView, string>(nameof(BookName), string.Empty);

    public static readonly StyledProperty<string> CoverMarkProperty =
        AvaloniaProperty.Register<BookCoverView, string>(nameof(CoverMark), string.Empty);

    public static readonly StyledProperty<bool> ShowLockProperty =
        AvaloniaProperty.Register<BookCoverView, bool>(nameof(ShowLock), true);

    public BookCoverView()
    {
        InitializeComponent();
    }

    /// <summary>The book's name, printed on the cover in login mode (two lines max, ellipsized).</summary>
    public string BookName
    {
        get => GetValue(BookNameProperty);
        set => SetValue(BookNameProperty, value);
    }

    /// <summary>Preview-mode cover mark (the book name's first character).</summary>
    public string CoverMark
    {
        get => GetValue(CoverMarkProperty);
        set => SetValue(CoverMarkProperty, value);
    }

    /// <summary>True for the login cover (lock + name + brand); false for the creation preview (name mark).</summary>
    public bool ShowLock
    {
        get => GetValue(ShowLockProperty);
        set => SetValue(ShowLockProperty, value);
    }
}
