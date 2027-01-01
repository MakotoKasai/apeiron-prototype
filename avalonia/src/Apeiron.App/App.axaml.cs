using Apeiron.Core;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Apeiron.App;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var job = Option(args, "--measure") is { } path ? Measurement.Read(path) : null;
            var window = new MainWindow(job?.Prefetch ?? EnlargedPhotos.DefaultPrefetch);
            window.OpenWorkspace(WorkspaceFolder(args));
            desktop.MainWindow = window;
            if (job is not null) Measure(desktop, window, job);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 引数 --workspace で指定した場所。なければ配布物に同梱した test-area/avalonia/workspace。
    /// </summary>
    private static string WorkspaceFolder(string[] args)
    {
        return Option(args, "--workspace")
               ?? Path.Combine(AppContext.BaseDirectory, "..", "test-area", "avalonia", "workspace");
    }

    private static string? Option(string[] args, string name)
    {
        var at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>引数 --measure で指定した測定をして終了する。キーを送るため Windows だけで動く。</summary>
    private static void Measure(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, MeasureJob job)
    {
        window.Topmost = true;
        window.Opened += async (_, _) =>
        {
            if (!OperatingSystem.IsWindows())
            {
                desktop.Shutdown(2);
                return;
            }
            window.Activate();
            var done = await new Measurement(window, job, new WindowsKeyboard(window)).RunAsync();
            window.AllowClose();
            desktop.Shutdown(done ? 0 : 1);
        };
    }
}
