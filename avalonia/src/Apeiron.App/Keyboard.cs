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
    /// <returns>今の設定を読み取れなければ、何も変えずに false。</returns>
    bool TurnOnIme();

    /// <summary>日本語入力を、最初に TurnOnIme を呼ぶ前の設定にそのまま戻す。画面のスレッドから呼ぶ。</summary>
    /// <returns>戻せたら true。変えていなかったときも true。</returns>
    bool RestoreIme();
}

/// <summary>日本語入力の設定。Conversion は入力の方式、Sentence は変換の方式（0 は無変換）。</summary>
internal readonly record struct ImeStatus(bool Open, uint Conversion, uint Sentence);

/// <summary>日本語入力の設定を、測定の間だけ変えて元に戻す。</summary>
/// <param name="read">今の設定。読み取れなければ null。</param>
/// <param name="write">設定を変える。</param>
internal sealed class ImeSwitch(Func<ImeStatus?> read, Action<ImeStatus> write)
{
    private const uint Native = 0x0001, Katakana = 0x0002, FullShape = 0x0008, Roman = 0x0010;
    private const uint PhrasePredict = 0x0008;

    private ImeStatus? _before;

    public bool TurnOn()
    {
        if (read() is not { } before) return false;
        _before ??= before;
        write(before with { Open = true });
        // オンにすると変わる設定もあるので、読み直して、足りない所だけを変える
        if (read() is { } opened && ForTyping(opened) is var wanted && wanted != opened) write(wanted);
        return true;
    }

    /// <summary>取っておいた設定を、値を補わずにそのまま戻す。無変換だったなら無変換に戻る。</summary>
    public bool Restore()
    {
        if (_before is not { } before) return true;
        write(before);
        if (read() != before) return false; // 取っておいた設定は捨てず、次の機会にもう一度戻す
        _before = null;
        return true;
    }

    /// <summary>ひらがな・ローマ字。変換の方式は、スペースで変換できない無変換のときだけ標準にする。</summary>
    private static ImeStatus ForTyping(ImeStatus status) => status with
    {
        Conversion = (status.Conversion | Native | FullShape | Roman) & ~Katakana,
        Sentence = status.Sentence == 0 ? PhrasePredict : status.Sentence,
    };
}

/// <summary>Windows に打鍵として渡す。IME とアプリには、実際のキーボードと同じ経路で届く。</summary>
internal sealed class WindowsKeyboard : IKeyboard
{
    private const uint KeyUp = 0x0002, ExtendedKey = 0x0001;
    private readonly nint _window;
    private readonly ImeSwitch _ime;

    public WindowsKeyboard(Window window)
    {
        _window = window.TryGetPlatformHandle()!.Handle;
        _ime = new ImeSwitch(ReadIme, WriteIme);
    }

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

    public bool TurnOnIme() => _ime.TurnOn();
    public bool RestoreIme() => _ime.Restore();

    private ImeStatus? ReadIme()
    {
        var context = ImmGetContext(_window);
        if (context == 0) return null;
        try
        {
            return ImmGetConversionStatus(context, out var conversion, out var sentence)
                ? new ImeStatus(ImmGetOpenStatus(context), conversion, sentence) : null;
        }
        finally { ImmReleaseContext(_window, context); }
    }

    private void WriteIme(ImeStatus status)
    {
        var context = ImmGetContext(_window);
        if (context == 0) return;
        // オンにすると入力の方式が変わることがあるので、オンは先に、オフは後にする
        if (status.Open) ImmSetOpenStatus(context, true);
        ImmSetConversionStatus(context, status.Conversion, status.Sentence);
        if (!status.Open) ImmSetOpenStatus(context, false);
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
    private static extern bool ImmGetOpenStatus(nint context);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetConversionStatus(nint context, out uint conversion, out uint sentence);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetConversionStatus(nint context, uint conversion, uint sentence);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(nint window, nint context);
}
