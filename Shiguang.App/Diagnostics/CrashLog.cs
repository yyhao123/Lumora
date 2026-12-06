namespace Shiguang.App.Diagnostics;

/// <summary>
/// Minimal, dependency-free diagnostic logging used to surface startup
/// crashes on platforms where no debugger/logcat is available (Android).
///
/// Two append-only files are written into <see cref="LogDirectory"/>:
/// <list type="bullet">
/// <item><c>startup.log</c> — one timestamped line per startup step,
/// flushed on every call, so even a hard native crash leaves a trail
/// showing the last step reached.</item>
/// <item><c>crash.log</c> — full exception text for every captured crash.
/// It is never deleted by the app, so a log from a previous run survives
/// until the user can retrieve it.</item>
/// </list>
/// Every method is best-effort and never throws: diagnostics must not be
/// able to crash the app themselves.
/// </summary>
public static class CrashLog
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static string? _logDirectory;

    public static string LogDirectory
    {
        get
        {
            if (_logDirectory is not null)
            {
                return _logDirectory;
            }

            string directory;
            try
            {
                var overrideDirectory = PlatformLog.DirectoryOverride;
                if (!string.IsNullOrWhiteSpace(overrideDirectory))
                {
                    Directory.CreateDirectory(overrideDirectory);
                    directory = overrideDirectory;
                }
                else
                {
                    var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    directory = Path.Combine(appData, "Shiguang", "logs");
                    Directory.CreateDirectory(directory);
                }
            }
            catch
            {
                // Last-resort fallback; even this is allowed to fail silently —
                // Append() below simply becomes a no-op then.
                directory = Path.Combine(Path.GetTempPath(), "Shiguang", "logs");
                try
                {
                    Directory.CreateDirectory(directory);
                }
                catch
                {
                    // ignored: diagnostics never throw
                }
            }

            _logDirectory = directory;
            return directory;
        }
    }

    public static string StartupLogPath => Path.Combine(LogDirectory, "startup.log");

    public static string CrashLogPath => Path.Combine(LogDirectory, "crash.log");

    /// <summary>
    /// Registers the process-wide managed exception handlers and opens the
    /// startup trail. Safe to call more than once.
    /// </summary>
    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
        }

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        Step($"diagnostics initialized; log directory = {LogDirectory}");
        try
        {
            if (File.Exists(CrashLogPath))
            {
                Step("note: crash.log from a previous run exists; it is left untouched for retrieval");
            }
        }
        catch
        {
            // ignored: diagnostics never throw
        }
    }

    /// <summary>Appends one timestamped line to startup.log, flushed immediately.</summary>
    public static void Step(string step)
    {
        Append(StartupLogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {step}");
    }

    /// <summary>Appends a full exception dump to crash.log, synchronously.</summary>
    public static void WriteCrash(string source, Exception? exception)
    {
        Append(
            CrashLogPath,
            $"===== {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} crash ({source}) ====="
            + Environment.NewLine
            + (exception?.ToString() ?? "(no exception object)"));
    }

    /// <summary>Returns the accumulated crash.log content, or null if there is none.</summary>
    public static string? ReadCrashLog()
    {
        try
        {
            return File.Exists(CrashLogPath) ? File.ReadAllText(CrashLogPath) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        WriteCrash(
            $"AppDomain.UnhandledException (isTerminating={e.IsTerminating})",
            e.ExceptionObject as Exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrash("TaskScheduler.UnobservedTaskException", e.Exception);
    }

    private static void Append(string path, string text)
    {
        try
        {
            // AppendAllText opens, writes and closes the file on every call,
            // so each line is flushed to storage immediately — the trail
            // survives even if the process dies right afterwards.
            lock (Gate)
            {
                File.AppendAllText(path, text + Environment.NewLine);
            }
        }
        catch
        {
            // ignored: diagnostics never throw
        }
    }
}
