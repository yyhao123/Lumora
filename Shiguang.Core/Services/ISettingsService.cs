namespace Shiguang.Core.Services;

/// <summary>
/// Typed key-value application settings. Implementations persist values so
/// they survive restarts; missing keys return the supplied default.
/// </summary>
public interface ISettingsService
{
    /// <summary>Raised after a value has been persisted (carries the setting key).</summary>
    event EventHandler<string>? SettingsChanged;

    Task<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default);

    Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);
}

/// <summary>Well-known setting keys and their defaults for Phase 0.</summary>
public static class SettingKeys
{
    public const string UiLanguage = "UiLanguage";
    public const string EditorFontFamily = "EditorFontFamily";
    public const string EditorFontSize = "EditorFontSize";
    public const string AutoSaveEnabled = "AutoSaveEnabled";
    public const string AutoSaveIntervalSeconds = "AutoSaveIntervalSeconds";

    /// <summary>Salted PBKDF2 record of the mobile app-lock PIN (see AppLockPin); empty/absent = no lock.</summary>
    public const string AppLockPinHash = "AppLockPinHash";

    /// <summary>
    /// Opt-in flag for biometric app-lock unlock (bool). Only a flag is
    /// stored — no biometric data ever leaves the system. The flag is
    /// meaningless without a PIN and is cleared when the PIN is removed.
    /// </summary>
    public const string AppLockBiometricEnabled = "AppLockBiometricEnabled";

    /// <summary>Daily writing reminder switch (bool); the alarm only posts on days not yet written.</summary>
    public const string ReminderWritingEnabled = "ReminderWritingEnabled";

    /// <summary>Writing reminder time as minutes after local midnight (int).</summary>
    public const string ReminderWritingTimeMinutes = "ReminderWritingTimeMinutes";

    /// <summary>User-customized writing reminder body; empty = ReminderPolicy's default copy.</summary>
    public const string ReminderWritingText = "ReminderWritingText";

    /// <summary>"On this day" morning push switch (bool); silent when no earlier-year entry exists.</summary>
    public const string ReminderOnThisDayEnabled = "ReminderOnThisDayEnabled";

    /// <summary>On-this-day push time as minutes after local midnight (int).</summary>
    public const string ReminderOnThisDayTimeMinutes = "ReminderOnThisDayTimeMinutes";

    /// <summary>Global theme choice name (Phase 2 package F): System / Light / Dark / EyeCare.</summary>
    public const string AppTheme = "AppTheme";

    /// <summary>Last editor mode chosen for a new entry (MDLive fallback): "RichText" / "Markdown".</summary>
    public const string NewEntryEditorMode = "NewEntryEditorMode";

    /// <summary>Display nickname on the mobile 我的 tab header; absent = the default below.</summary>
    public const string ProfileNickname = "ProfileNickname";

    /// <summary>
    /// First-use book-setup wizard completion flag (bool, C1 eDiary-style
    /// alignment). Written when the wizard creates the book, and also when
    /// the first-use check finds an existing user (diary data, encryption,
    /// PIN, vault, …) so the wizard can never intercept them later — e.g.
    /// after they delete every entry. Absent/false alone never proves a
    /// new user; the check is fail-safe (see BookSetupWizardViewModel).
    /// </summary>
    public const string BookSetupWizardCompleted = "BookSetupWizardCompleted";

    /// <summary>
    /// Desktop writing-first layout: whether the icon rail + entry
    /// column are shown (bool). A shell presentation preference, not
    /// diary metadata — safe to read before unlock.
    /// </summary>
    public const string DesktopSidebarVisible = "DesktopSidebarVisible";

    /// <summary>
    /// Desktop writing-first layout: middle-column mode name —
    /// "EntryList" / "Archive" / "Timeline" / "Directories" (string).
    /// </summary>
    public const string DesktopListMode = "DesktopListMode";

    /// <summary>
    /// Desktop 「只看日记」 switch (bool, default on): on = list /
    /// archive / timeline / calendar / entry counts cover diary-kind
    /// directories only; off = knowledge entries mix in with a
    /// directory badge. Streak, reminders, the annual report and
    /// search ignore this switch (diary-only / all respectively).
    /// </summary>
    public const string DesktopDiaryOnly = "DesktopDiaryOnly";

    /// <summary>
    /// BYOK AI master switch (bool, default off). Only the switch and
    /// the privacy tier live in settings — base URL / API key / model
    /// live in platform custody, never here, never in sync.
    /// </summary>
    public const string AiEnabled = "AiEnabled";

    /// <summary>AI privacy tier name: "L0" / "L1" / "L2" (L3 has no setting; it is forbidden).</summary>
    public const string AiPrivacyLevel = "AiPrivacyLevel";

    /// <summary>
    /// Daily update check switch (bool, default on). The request
    /// carries only platform + current version and stores no device
    /// identifier. Off = zero requests.
    /// </summary>
    public const string UpdateCheckEnabled = "UpdateCheckEnabled";

    /// <summary>Local date (yyyy-MM-dd) of the last successful update check.</summary>
    public const string UpdateCheckLastDate = "UpdateCheckLastDate";

    /// <summary>Newer release version found by the last check; empty = none.</summary>
    public const string UpdateAvailableVersion = "UpdateAvailableVersion";

    /// <summary>Download URL of that newer release; empty = none.</summary>
    public const string UpdateAvailableUrl = "UpdateAvailableUrl";

    /// <summary>Release notes supplied by the backend for that release; empty = none supplied.</summary>
    public const string UpdateAvailableNotes = "UpdateAvailableNotes";

    /// <summary>Local date (yyyy-MM-dd) the new-version prompt was last shown.</summary>
    public const string UpdatePromptLastDate = "UpdatePromptLastDate";

    /// <summary>Desktop start page: "Last" (restore list mode) / "Home" (diary home).</summary>
    public const string DesktopStartPage = "DesktopStartPage";

    /// <summary>Desktop close action: "Tray" / "Exit" (tray only where supported).</summary>
    public const string DesktopCloseAction = "DesktopCloseAction";

    /// <summary>Desktop interface font family name; absent = system default.</summary>
    public const string DesktopUiFontFamily = "DesktopUiFontFamily";

    public const bool DefaultUpdateCheckEnabled = true;

    public const bool DefaultDesktopSidebarVisible = true;

    public const string DefaultDesktopListMode = "EntryList";

    public const bool DefaultDesktopDiaryOnly = true;

    public const string DefaultProfileNickname = "我的时光";

    /// <summary>The shipped default theme is the dark + amber定版.</summary>
    public const string DefaultAppTheme = "Dark";

    public const string DefaultEditorFontFamily = "Default";
    public const int DefaultEditorFontSize = 15;
    public const bool DefaultAutoSaveEnabled = true;
    public const int DefaultAutoSaveIntervalSeconds = 10;

    /// <summary>Reminders are opt-in: nothing is armed until the user turns a switch on.</summary>
    public const bool DefaultReminderEnabled = false;

    /// <summary>The writing reminder defaults to the evening (21:00 local).</summary>
    public const int DefaultWritingReminderTimeMinutes = 21 * 60;

    /// <summary>The on-this-day push defaults to the morning (08:00 local).</summary>
    public const int DefaultOnThisDayReminderTimeMinutes = 8 * 60;
}
