using CampusNet.App.Services;
using Microsoft.UI.Xaml;

namespace CampusNet.App;

public partial class App : Application
{
    private static int _globalHandlersHooked;
    private static volatile bool _isTerminating;

    public MainWindow? MainWindow { get; private set; }

    public App()
    {
        InitializeComponent();

        if (Interlocked.Exchange(ref _globalHandlersHooked, 1) == 0)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.IsTerminating)
                    _isTerminating = true;
                try
                {
                    AppRuntime.Current?.Log.Error(
                        $"未捕获域异常（IsTerminating={e.IsTerminating}）：{e.ExceptionObject}");
                }
                catch { }
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                try
                {
                    AppRuntime.Current?.Log.Error($"未观察后台任务异常：{e.Exception}");
                }
                catch { }
                e.SetObserved();
            };
        }

        UnhandledException += (_, e) =>
        {
            try
            {
                AppRuntime.Current?.Log.Error(
                    $"未捕获 UI 异常：{e.Message} | {e.Exception} | Inner={e.Exception?.InnerException}");
            }
            catch { }

            if (!_isTerminating && !(AppRuntime.Current?.IsStopping ?? false))
            {
                e.Handled = true;
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var runtime = AppRuntime.Current;
        MainWindow = new MainWindow(runtime);
        runtime.StartDaemon();

        if (runtime.StartInBackground)
        {
            MainWindow.HideToTray();
        }
        else
        {
            MainWindow.ShowInitial();
        }
    }
}
