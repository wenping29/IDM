using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Idm.Desktop.Utilities;

namespace Idm.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Lifecycle.Write("app: startup");

        // 界面线程上的异常如果没人接，进程会静默消失，用户只看到窗口一闪。
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Lifecycle.Write($"app: 后台线程未处理异常 {args.ExceptionObject}");

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Lifecycle.Write($"app: 未观察的任务异常 {args.Exception}");
            args.SetObserved();
        };

        // XAML 绑定写错不会抛异常，只会在调试输出里静默失败。
        // 桌面端没有调试器挂着，落一份日志到临时目录，出问题时有据可查。
        PresentationTraceSources.Refresh();
        var listener = new TextWriterTraceListener(
            Path.Combine(Path.GetTempPath(), "idm-desktop-bind.log"))
        {
            TraceOutputOptions = TraceOptions.None
        };

        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        listener.Flush();

        // 默认跟随系统主题；「查看 → 深色模式」可在运行期临时切换。
        ThemeManager.Apply(ThemeManager.SystemPrefersDark());
        Lifecycle.Write($"app: 主题={(ThemeManager.IsDark ? "深色" : "浅色")}");

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Trace.Flush();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 先落盘再弹框：弹框是模态的，弹出来之后我在无头环境里既看不到也点不掉。
        Lifecycle.Write($"app: UI 线程未处理异常 {e.Exception}");

        MessageBox.Show(
            $"界面出现未处理的异常，操作可能未完成：\n\n{e.Exception.Message}",
            "IDM 下载器",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);

        e.Handled = true;
    }
}
