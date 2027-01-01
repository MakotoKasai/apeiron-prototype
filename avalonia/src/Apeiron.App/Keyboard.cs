using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;

namespace Apeiron.App;

/// <summary>測定で使うキー入力の送り先。自動試験では、窓へ直接届けるものに差し替える。</summary>
internal interface IKeyboard
{
    /// <summary>この窓が手前にあり、送ったキーがほかのアプリへ行かない。</summary>
    bool IsReady { get; }

    /// <summary>どのスレッドから呼んでもよい。</summary>
    void Send(Key key, bool down);

    /// <summary>日本語入力をひらがなにする。画面のスレッドから呼ぶ。</summary>
    void TurnOnIme();
}

/// <summary>Windows に打鍵として渡す。IME とアプリには、実際のキーボードと同じ経路で届く。</summary>
internal sealed class WindowsKeyboard(Window window) : IKeyboard
{
    private const uint KeyUp = 0x0002, ExtendedKey = 0x0001;
    private const uint Hiragana = 0x0001 | 0x0008 | 0x0010; // NATIVE・FULLSHAPE・ROMAN

    private readonly nint _window = window.TryGetPlatformHandle()!.Handle;

    public bool IsReady => GetForegroundWindow() == _window;

    public void Send(Key key, bool down)
    {
        var code = (ushort)(key switch
        {
            >= Key.A and <= Key.Z => 'A' + (key - Key.A),
            Key.Enter => 0x0D,
            Key.Escape => 0x1B,
            Key.Space => 0x20,
            Key.Left => 0x25,
            Key.Right => 0x27,
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        });
        var input = new Input
        {
            Type = 1, Code = code, Scan = (ushort)MapVirtualKey(code, 0),
            Flags = (down ? 0 : KeyUp) | (key is Key.Left or Key.Right ? ExtendedKey : 0),
        };
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    public void TurnOnIme()
    {
        var context = ImmGetContext(_window);
        if (context == 0) return;
        ImmSetOpenStatus(context, true);
        ImmSetConversionStatus(context, Hiragana, 0);
        ImmReleaseContext(_window, context);
    }

    // 64 ビットの INPUT 構造体のうち、キー入力で使う部分。全体の大きさは 40 バイト
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Code;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static extern uint MapVirtualKey(uint code, uint type);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("imm32.dll")]
    private static extern nint ImmGetContext(nint window);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetOpenStatus(nint context, bool open);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetConversionStatus(nint context, uint conversion, uint sentence);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(nint window, nint context);
}
