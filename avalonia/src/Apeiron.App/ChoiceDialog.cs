using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Apeiron.App;

public enum LeaveChoice { Cancel, Save, Discard }

/// <summary>
/// 小さな確認の画面。Enter で選ばれる既定のボタンは置かず、日本語の確定に使った Enter が
/// 続けて届いても保存や破棄にならないようにする。Esc と × は「キャンセル」と同じ。
/// </summary>
internal static class ChoiceDialog
{
    public static async Task<LeaveChoice> AskLeaveAsync(Window owner, string name) =>
        await Create($"{name} に保存していない変更があります。",
            ("保存", LeaveChoice.Save), ("破棄", LeaveChoice.Discard),
            ("キャンセル", LeaveChoice.Cancel)).ShowDialog<LeaveChoice>(owner);

    public static Task NotifyAsync(Window owner, string message) =>
        Create(message, ("閉じる", LeaveChoice.Cancel)).ShowDialog<LeaveChoice>(owner);

    private static Window Create(string message, params (string Label, LeaveChoice Value)[] choices)
    {
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var dialog = new Window
        {
            Title = "apeiron 試作", Width = 460, SizeToContent = SizeToContent.Height,
            CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new(20), Spacing = 20,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, buttons },
            },
        };
        foreach (var (label, value) in choices)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => dialog.Close(value);
            buttons.Children.Add(button);
        }
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) dialog.Close(LeaveChoice.Cancel);
        };
        return dialog;
    }
}
