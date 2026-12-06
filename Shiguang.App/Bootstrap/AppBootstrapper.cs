using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Navigation;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Navigation;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Infrastructure.Platform;

namespace Shiguang.App.Bootstrap;

public static class AppBootstrapper
{
    public static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();

        services.AddSingleton(CreateStorageOptions());
        services.AddSingleton<IDiaryRepository, SqliteDiaryRepository>();
        services.AddSingleton<IDiaryCategoryRepository, SqliteDiaryCategoryRepository>();
        services.AddSingleton<IDiaryTagRepository, SqliteDiaryTagRepository>();
        services.AddSingleton<IAttachmentRepository, SqliteAttachmentRepository>();
        services.AddSingleton<IAttachmentStorageService, AttachmentStorageService>();
        services.AddSingleton<IDiarySearchService, SqliteDiarySearchService>();
        services.AddSingleton<IDiaryArchiveService, SqliteDiaryArchiveService>();
        services.AddSingleton<IDiaryCalendarService, DiaryCalendarService>();
        services.AddSingleton<IDiaryStatisticsService, DiaryStatisticsService>();
        services.AddSingleton<IDiaryTimelineService, DiaryTimelineService>();
        services.AddSingleton<IEditorDocumentService, EditorDocumentService>();
        services.AddSingleton<IMarkdownRenderService, PlainMarkdownRenderService>();
        services.AddSingleton<ITemplateService, DefaultTemplateService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ISettingsService, SqliteSettingsService>();

        // The file picker is backed by Avalonia's StorageProvider; the host
        // view registers its TopLevel with the service once attached.
        services.AddSingleton<IFilePickerService, StorageProviderFilePickerService>();
        services.AddSingleton<INotificationService, NoopNotificationService>();
        services.AddSingleton<IPlatformInfoService, DefaultPlatformInfoService>();

        services.AddTransient<DiaryListViewModel>();
        services.AddTransient<DiaryEditorViewModel>();
        services.AddTransient<CalendarPanelViewModel>();
        services.AddTransient<TagPanelViewModel>();
        services.AddTransient<ArchivePanelViewModel>();
        services.AddTransient<CategoryPanelViewModel>();
        services.AddTransient<TimelinePanelViewModel>();
        services.AddTransient<StatisticsPanelViewModel>();
        services.AddTransient<EditorStatusViewModel>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<MobileMainViewModel>();

        return services.BuildServiceProvider();
    }

    private static StorageOptions CreateStorageOptions()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dataDirectory = Path.Combine(appData, "Shiguang");

        return new StorageOptions(Path.Combine(dataDirectory, "shiguang.db"));
    }
}
