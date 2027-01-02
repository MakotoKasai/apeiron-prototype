using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Apeiron.App;

/// <summary>再変換で IME に渡す範囲。位置は UTF-16 の文字数。</summary>
/// <param name="Line">対象を含む 1 行。</param>
/// <param name="LineStart">編集欄の先頭から見た、行の先頭。</param>
/// <param name="Start">行の先頭から見た、再変換する文字の先頭。</param>
internal readonly record struct ReconversionTarget(string Line, int LineStart, int Start, int Length);

/// <summary>
/// 確定した文字の再変換（変換キー、Windows＋/）。Avalonia 12.2.2 は、IME が確定済みの文字を尋ねる
/// WM_IME_REQUEST に答えないため、Windows でだけここで答える。
/// 対象は、選んだ文字か、確定した直後（カーソルを動かす前）の文字。
/// </summary>
internal sealed unsafe class ImeReconversion
{
    private const uint WmImeStartComposition = 0x010D;
    private const uint WmImeEndComposition = 0x010E;
    private const uint WmImeComposition = 0x010F;
    private const uint WmImeRequest = 0x0288;
    private const nint ImrReconvertString = 4;
    private const nint ImrConfirmReconvertString = 5;
    private const long GcsResultStr = 0x0800;

    private readonly TextBox _editor;
    private string _lastCommitted = "";
    private (string Before, string Removed, int Start)? _pending;

    private ImeReconversion(TextBox editor)
    {
        _editor = editor;
        // 編集欄が処理した後の、確定した文字を覚える
        editor.AddHandler(InputElement.TextInputEvent, (_, e) => _lastCommitted = e.Text ?? "",
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public static void Attach(TopLevel window, TextBox editor)
    {
        if (!OperatingSystem.IsWindows()) return;
        var self = new ImeReconversion(editor);
        Win32Properties.AddWndProcHookCallback(window, self.OnMessage);
    }

    private nint OnMessage(nint hWnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case WmImeRequest when wParam == ImrReconvertString && _editor.IsFocused
                                   && !_editor.IsReadOnly:
                handled = true;
                return Answer((byte*)lParam);
            case WmImeRequest when wParam == ImrConfirmReconvertString:
                handled = true;
                return 1;
            case WmImeStartComposition when _pending is { } asked && asked.Before != _editor.Text:
                _pending = null; // 尋ねられた後に文字が変わったので、再変換ではない
                break;
            case WmImeComposition when (lParam & GcsResultStr) != 0:
                _pending = null; // 変換し直した文字が確定した
                break;
            case WmImeEndComposition when _pending is { } pending:
                _pending = null;
                Dispatcher.UIThread.Post(() => RestoreIfLost(pending));
                break;
        }
        return 0;
    }

    private nint Answer(byte* buffer)
    {
        var text = _editor.Text ?? "";
        if (Find(text, _editor.SelectionStart, _editor.SelectionEnd, _lastCommitted) is not { } target)
            return 0;
        var size = Size(target);
        if (buffer is null) return size; // 1 回目は必要な大きさだけを尋ねられる
        if (!Write(target, new Span<byte>(buffer, *(int*)buffer))) return 0;

        // 変換が始まると、選んだ文字を Avalonia が消して変換中の表示に置き換える
        var start = target.LineStart + target.Start;
        _editor.SelectionStart = start;
        _editor.SelectionEnd = start + target.Length;
        _pending = (text, text.Substring(start, target.Length), start);
        return size;
    }

    /// <summary>確定せずに変換が終わり、元の文字だけが消えていたら戻す。</summary>
    private void RestoreIfLost((string Before, string Removed, int Start) pending)
    {
        if (_editor.Text != pending.Before.Remove(pending.Start, pending.Removed.Length)) return;
        _editor.CaretIndex = pending.Start;
        _editor.SelectedText = pending.Removed;
    }

    internal static ReconversionTarget? Find(string text, int selectionStart, int selectionEnd,
        string lastCommitted)
    {
        var start = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, text.Length);
        if (start == end)
        {
            if (lastCommitted == "" || !text.AsSpan(0, end).EndsWith(lastCommitted)) return null;
            start = end - lastCommitted.Length;
        }
        if (text.AsSpan(start, end - start).IndexOfAny('\r', '\n') >= 0) return null;
        var lineStart = text.AsSpan(0, start).LastIndexOfAny('\r', '\n') + 1;
        var rest = text.AsSpan(end).IndexOfAny('\r', '\n');
        var lineEnd = rest < 0 ? text.Length : end + rest;
        return new ReconversionTarget(text[lineStart..lineEnd], lineStart, start - lineStart,
            end - start);
    }

    internal static int Size(ReconversionTarget target) =>
        sizeof(ReconvertString) + (target.Line.Length + 1) * sizeof(char);

    internal static bool Write(ReconversionTarget target, Span<byte> buffer)
    {
        if (buffer.Length < Size(target)) return false;
        var header = new ReconvertString
        {
            Size = (uint)buffer.Length,
            StrLen = (uint)target.Line.Length,
            StrOffset = (uint)sizeof(ReconvertString),
            // 長さは文字数、位置はバイト数で渡す決まり
            CompStrLen = (uint)target.Length,
            CompStrOffset = (uint)(target.Start * sizeof(char)),
            TargetStrLen = (uint)target.Length,
            TargetStrOffset = (uint)(target.Start * sizeof(char)),
        };
        MemoryMarshal.Write(buffer, in header);
        var body = buffer[sizeof(ReconvertString)..];
        MemoryMarshal.AsBytes(target.Line.AsSpan()).CopyTo(body);
        body.Slice(target.Line.Length * sizeof(char), sizeof(char)).Clear();
        return true;
    }

    /// <summary>Windows の RECONVERTSTRING 構造体。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ReconvertString
    {
        public uint Size, Version, StrLen, StrOffset, CompStrLen, CompStrOffset, TargetStrLen,
            TargetStrOffset;
    }
}
