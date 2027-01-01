using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using QuickCut.App.Services;
using QuickCut.App.ViewModels;
using QuickCut.Core.Abstractions;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using QuickCut.Infrastructure;
using QuickCut.Infrastructure.Data;
using QuickCut.Infrastructure.Media;
using QuickCut.Infrastructure.OnlineMedia.Data;
using QuickCut.Infrastructure.OnlineMedia.Infrastructure;
using QuickCut.Infrastructure.OnlineMedia.Resolver;
using QuickCut.Infrastructure.OnlineMedia.Services;
using Serilog;

namespace QuickCut.App;

public partial class App : Application
{
    private ServiceProvider? _provider;
    private IVlcPlaybackService? _playback;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Fatal(args.ExceptionObject as Exception, "未处理的进程异常");
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Error(args.Exception, "未观察到的任务异常"); args.SetObserved(); };

        try
        {
            var paths = AppPaths.CreateDefault();
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.File(
                    Path.Combine(paths.LogDirectory, "quickcut-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    shared: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
            // 让 WPF UI 的 Fluent 控件（复选框、输入框焦点线、开关等）也使用 QuickCut 的紫色强调色
            try
            {
                Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
                    System.Windows.Media.Color.FromRgb(0x8B, 0x5C, 0xF6),
                    Wpf.Ui.Appearance.ApplicationTheme.Dark);
            }
            catch (Exception ex) { Log.Warning(ex, "应用强调色失败"); }

            Log.Information("QuickCut 启动，数据目录 {Dir}", paths.RootDirectory);
            // 全局输入法控制：窗口默认英文直通（不弹候选框、不吞单键快捷键），只有进入文本框才切中文输入法
            ImeController.Install();

            var services = new ServiceCollection();
            services.AddSingleton(paths);
            services.AddSingleton<ILogger>(_ => Log.Logger);
            services.AddSingleton<IQuickCutRepository>(_ => new QuickCutRepository(paths.DatabasePath));
            services.AddSingleton<IFfmpegTools>(sp => new FfmpegTools(sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IMediaAnalyzer>(sp => new FfprobeMediaAnalyzer(sp.GetRequiredService<IFfmpegTools>(), sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IThumbnailService>(sp => new ThumbnailService(sp.GetRequiredService<IFfmpegTools>(), sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IClipExportService>(sp => new ClipExportService(
                sp.GetRequiredService<IQuickCutRepository>(),
                sp.GetRequiredService<IFfmpegTools>(),
                sp.GetRequiredService<IMediaAnalyzer>(),
                sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IFullVideoExportService>(sp => new FullVideoExportService(
                sp.GetRequiredService<IMediaAnalyzer>(),
                sp.GetRequiredService<ILogger>()));
            services.AddSingleton<ISettingsService>(sp => new SettingsService(sp.GetRequiredService<IQuickCutRepository>()));

            // 在线视频模块（可选模块，独立解析器与独立缓存目录；本地粗剪完全不依赖它）
            services.AddSingleton<IYtDlpTools>(sp => new YtDlpTools(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IOnlineMediaResolver>(sp => new YtDlpResolver(sp.GetRequiredService<IYtDlpTools>(), sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IOnlineTaskStore>(_ => new SqliteOnlineTaskStore(paths.DatabasePath));
            services.AddSingleton<IMediaCacheService>(sp => new MediaCacheService(
                sp.GetRequiredService<AppPaths>(),
                sp.GetRequiredService<IOnlineTaskStore>(),
                sp.GetRequiredService<IQuickCutRepository>(),
                sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IMediaDownloadService>(sp => new MediaDownloadService(
                sp.GetRequiredService<IOnlineTaskStore>(),
                sp.GetRequiredService<IOnlineMediaResolver>(),
                sp.GetRequiredService<IMediaAnalyzer>(),
                sp.GetRequiredService<IMediaCacheService>(),
                sp.GetRequiredService<IQuickCutRepository>(),
                sp.GetRequiredService<ISettingsService>(),
                sp.GetRequiredService<ILogger>()));
            services.AddSingleton<IMediaQueueService>(sp => new MediaQueueService(
                sp.GetRequiredService<IOnlineTaskStore>(),
                sp.GetRequiredService<IQuickCutRepository>(),
                sp.GetRequiredService<IMediaAnalyzer>(),
                sp.GetRequiredService<ILogger>()));

            services.AddSingleton<IWaveformService>(sp => new FfmpegWaveformService(
                sp.GetRequiredService<IFfmpegTools>(),
                sp.GetRequiredService<AppPaths>(),
                sp.GetRequiredService<ILogger>()));

            services.AddSingleton<VideoScanner>();
            services.AddSingleton<ProjectSyncService>();
            services.AddSingleton<LocalTaskService>();
            services.AddSingleton<TaskBoardService>();
            services.AddSingleton<TaskExportService>();
            services.AddSingleton<IVlcPlaybackService, VlcPlaybackService>();
            services.AddSingleton<IDialogService, DialogService>();
            services.AddSingleton<MainViewModel>();

            _provider = services.BuildServiceProvider();
            _playback = _provider.GetRequiredService<IVlcPlaybackService>();
            var vm = _provider.GetRequiredService<MainViewModel>();
            var window = new MainWindow(vm);
            MainWindow = window;
            window.Show();

            // 端到端自动化测试入口（仅命令行显式传入时启用，不参与正常使用）
            if (e.Args.Length >= 3 && e.Args[0] == "--autotest")
            {
                var runner = new AutomationRunner(window, vm, e.Args[1], e.Args[2]);
                _ = runner.RunAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "启动失败");
            MessageBox.Show("QuickCut 启动失败：\n" + ex.Message, "QuickCut", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "未处理的界面线程异常");
        e.Handled = true;
        try
        {
            MessageBox.Show("发生了一个未预期的错误：\n" + e.Exception.Message + "\n\n详细信息已写入日志。", "QuickCut", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { /* 忽略 */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _playback?.Dispose(); } catch { /* 忽略 */ }
        Log.Information("QuickCut 退出");
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
