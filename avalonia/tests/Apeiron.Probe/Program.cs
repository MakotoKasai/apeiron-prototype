using System.Runtime.InteropServices;
using Apeiron.App;
using Apeiron.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Apeiron.Probe;

/// <summary>
/// 試験専用の小さなプログラム。配布物には入れない。
/// hold      保存を指定した位置で止めて待つ。試験の側が強制終了する（G01）
/// reconvert 本物の Windows の窓に、IME と同じ問い合わせを送って答えを確かめる
/// connect   わざと通信する。通信の観察が働いていることの確認に使う（G05）
/// raw       代用画像のフォルダから、架空の RAW のフォルダを作る。最後の 1 枚は壊す
/// </summary>
public static class Program
{
    public const string Ready = "READY";

    [STAThread]
    public static int Main(string[] args) => args[0] switch
    {
        "hold" => Hold(args[1], Enum.Parse<RecordKind>(args[2]), args[3],
            Enum.Parse<SavePoint>(args[4]), args[5]),
        "reconvert" => Reconvert(args[1]),
        "connect" => Connect(),
        "raw" => MakeRaw(args[1], args[2]),
        _ => 2,
    };

    private static int Hold(string folder, RecordKind kind, string name, SavePoint point, string text)
    {
        var session = new EditSession(Workspace.Open(folder), new RecordFile(kind, name), reached =>
        {
            if (reached != point) return;
            Console.WriteLine(Ready);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }) { Text = text };
        session.Save();
        return 1; // ここに来たら、指定した位置で止まらなかった
    }

    private static int MakeRaw(string photos, string output)
    {
        Directory.CreateDirectory(output);
        var images = Directory.GetFiles(photos, "*.jpg").Order(StringComparer.Ordinal).ToList();
        for (var i = 0; i < 12; i++)
        {
            var data = FakeArw.Build(File.ReadAllBytes(images[i % images.Count]), i % 3 == 2 ? 6 : 1);
            File.WriteAllBytes(Path.Combine(output, $"FAKE{i + 1:0000}.ARW"), i == 11 ? data[..400] : data);
        }
        return 0;
    }

    private static int Connect()
    {
        // 実在しないと決められた名前を問い合わせ、自分の PC の中だけで接続する
        try { System.Net.Dns.GetHostAddresses("apeiron-positive-control.invalid"); }
        catch (System.Net.Sockets.SocketException) { }
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var client = new System.Net.Sockets.TcpClient();
        client.Connect((System.Net.IPEndPoint)listener.LocalEndpoint);
        using var accepted = listener.AcceptTcpClient();
        client.GetStream().Write("apeiron"u8);
        Thread.Sleep(500);
        listener.Stop();
        Console.WriteLine($"PID {Environment.ProcessId}");
        return 0;
    }

    private static int Reconvert(string folder)
    {
        var failure = "窓が開きませんでした";
        AppBuilder.Configure<App.App>().UsePlatformDetect().Start((app, args) =>
        {
            var window = new MainWindow();
            window.OpenWorkspace(folder);
            _ = window.ShowScreenAsync(photos: false);
            window.Show();
            var stop = new CancellationTokenSource();
            DispatcherTimer.RunOnce(() =>
            {
                failure = Ask(window);
                stop.Cancel();
            }, TimeSpan.FromSeconds(1));
            app.Run(stop.Token);
        }, []);
        Console.WriteLine(failure == "" ? "PASS" : $"FAIL {failure}");
        return failure == "" ? 0 : 1;
    }

    private static string Ask(MainWindow window)
    {
        const uint wmImeRequest = 0x0288;
        const nint imrReconvertString = 4;
        var editor = window.FindControl<TextBox>("Editor")!;
        var handle = window.TryGetPlatformHandle()!.Handle;
        editor.Focus();
        editor.Text = "一行目\n暗い部分をもう少し見たい\n";
        editor.SelectionStart = 4;
        editor.SelectionEnd = 6;
        var size = (int)SendMessage(handle, wmImeRequest, imrReconvertString, 0);
        if (size <= 32) return $"大きさの答えが {size}";
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, size);
            if (SendMessage(handle, wmImeRequest, imrReconvertString, buffer) == 0)
                return "内容の答えがない";
            var line = Marshal.PtrToStringUni(buffer + Marshal.ReadInt32(buffer, 12),
                Marshal.ReadInt32(buffer, 8));
            var target = line.Substring(Marshal.ReadInt32(buffer, 28) / 2, Marshal.ReadInt32(buffer, 24));
            if ((line, target) != ("暗い部分をもう少し見たい", "暗い")) return $"{line} / {target}";
            // 変換していないときの知らせでは、文節の情報を読みに行っても落ちず、何も示さない
            const uint wmImeComposition = 0x010F;
            SendMessage(handle, wmImeComposition, 0, 0x0018);
            var state = window.FindControl<TextBlock>("ImeState")!.Text ?? "";
            return state == "" ? "" : $"変換していないのに表示がある: {state}";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}
