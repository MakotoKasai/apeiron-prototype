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
            var window = new MainWindow();
            window.OpenWorkspace(WorkspaceFolder(desktop.Args ?? []));
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 引数 --workspace で指定した場所。なければ配布物に同梱した test-area/avalonia/workspace。
    /// </summary>
    private static string WorkspaceFolder(string[] args)
    {
        var option = Array.IndexOf(args, "--workspace");
        return option >= 0 && option + 1 < args.Length
            ? args[option + 1]
            : Path.Combine(AppContext.BaseDirectory, "..", "test-area", "avalonia", "workspace");
    }
}
