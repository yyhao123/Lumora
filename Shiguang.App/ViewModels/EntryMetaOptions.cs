namespace Shiguang.App.ViewModels;

/// <summary>A selectable text option whose stored value may be null (displayed with a placeholder label).</summary>
public sealed record EntryMetaOption(string? Value, string Display);

/// <summary>
/// A category picker choice. A null <see cref="CategoryId"/> either means
/// "all categories" (filter pickers) or "uncategorized"
/// (<see cref="IsUncategorized"/>), depending on the list it appears in.
/// </summary>
public sealed record CategoryChoice(Guid? CategoryId, string Name, bool IsUncategorized = false);

/// <summary>A tag filter picker choice; null <see cref="TagId"/> means "all tags".</summary>
public sealed record TagChoice(Guid? TagId, string Name);
