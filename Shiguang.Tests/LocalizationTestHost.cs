using System.Globalization;
using System.Runtime.CompilerServices;
using FuX.Core.Aot.Localization;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Pins the process to zh-CN before any test runs. Existing assertions
/// quote Chinese UI text, and <see cref="LocalizationService"/> is a
/// process-wide singleton: without a configured resource set, lookups
/// return the key. Persistence stays off here; tests that need a
/// preference file pass their own path to <c>AddFuXLocalization</c>.
/// </summary>
internal static class LocalizationTestHost
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Production DI tests must never open the installed application's data.
        StorageOptions.DataDirectoryOverride = Directory.CreateTempSubdirectory("shiguang-test-app-").FullName;
        var localizer = LocalizationService.Instance;
        localizer.ApplyToCurrentProcess = true;
        localizer.ConfigureResources(
            LanguageModel.Create<global::Shiguang.App.App>("Shiguang.App.Localization.Resources", "AppTranslations"),
            CultureInfo.GetCultureInfo("zh-CN"));
        localizer.SetLanguage(LanguageType.zh);
    }

    /// <summary>
    /// Loc bindings subscribe to the process-wide localizer. A view created
    /// by an earlier test can still be reachable until a collection, and
    /// updating it from another thread throws. Collect before a language
    /// switch so those bindings are gone.
    /// </summary>
    internal static void ReleaseUiObservers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
