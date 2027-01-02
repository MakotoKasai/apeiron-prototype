using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

namespace Apeiron.App;

/// <summary>IME から受け取った変換中の文字と、操作中の文節の範囲（UTF-16 の文字数）。</summary>
/// <param name="Length">0 なら、操作中の文節はないか、IME が知らせていない。</param>
/// <param name="HasAttributes">IME が文字ごとの状態を知らせてきたか。</param>
internal readonly record struct Composition(string Text, int Start, int Length, bool HasAttributes)
{
    private const byte TargetConverted = 1, TargetNotConverted = 3;

    /// <summary>
    /// 文字ごとの状態（GCS_COMPATTR）から操作中の文節を探す。数が文字と合わない、離れた 2 か所に
    /// あるなど、確かでないときは範囲なしとし、カーソルの位置などから推測しない。
    /// </summary>
    internal static Composition From(string text, ReadOnlySpan<byte> attributes)
    {
        if (attributes.Length != text.Length || text == "") return new(text, 0, 0, false);
        var start = attributes.IndexOfAny(TargetConverted, TargetNotConverted);
        if (start < 0) return new(text, 0, 0, true);
        var length = attributes[start..].IndexOfAnyExcept(TargetConverted, TargetNotConverted);
        if (length < 0) length = attributes.Length - start;
        return attributes[(start + length)..].IndexOfAny(TargetConverted, TargetNotConverted) >= 0
            ? new(text, 0, 0, true) : new(text, start, length, true);
    }
}

/// <summary>
/// 技術検証：変換中の文字のうち、操作中の文節だけを濃い青の背景・白い文字・太い下線で示す。
/// Avalonia 12.2.2 の編集欄は全体に同じ細い下線を引くだけなので、その上に重ねて描く。
/// 編集欄の中身や変換の処理には手を加えない。Windows でだけ IME に尋ねる。
/// </summary>
internal sealed class ImeClause : Control
{
    internal static readonly IBrush Background = new SolidColorBrush(Color.Parse("#174EA6")).ToImmutable();
    private const uint WmImeStartComposition = 0x010D;
    private const uint WmImeEndComposition = 0x010E;
    private const uint WmImeComposition = 0x010F;
    private const uint GcsCompStr = 0x0008, GcsCompAttr = 0x0010;

    private readonly TextPresenter _presenter;
    private readonly Action<Composition?> _changed;
    private Composition? _composition;

    private ImeClause(TextPresenter presenter, Action<Composition?> changed)
    {
        (_presenter, _changed) = (presenter, changed);
        IsHitTestVisible = false;
        // 変換中の文字、折り返し、大きさが変わるたびに描き直す
        presenter.PropertyChanged += (_, _) => InvalidateVisual();
        presenter.LayoutUpdated += (_, _) => { if (_composition is not null) InvalidateVisual(); };
    }

    /// <param name="changed">変換の状態が変わるたびに呼ぶ。変換が終わると null。</param>
    public static void Attach(TopLevel window, TextBox editor, Action<Composition?> changed)
    {
        ImeClause? clause = null;
        editor.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<TextPresenter>("PART_TextPresenter") is not { } presenter
                || presenter.GetVisualParent() is not Panel panel) return;
            clause = new ImeClause(presenter, changed);
            panel.Children.Add(clause);
        };
        editor.LostFocus += (_, _) => clause?.Show(null);
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(window,
            (nint hWnd, uint message, nint _, nint lParam, ref bool _) =>
            {
                if (clause is null || !editor.IsFocused) return 0;
                if (message == WmImeComposition && (lParam & (GcsCompStr | GcsCompAttr)) != 0)
                    clause.Show(Read(hWnd));
                else if (message is WmImeStartComposition or WmImeEndComposition)
                    clause.Show(null);
                return 0; // 見るだけで、処理は Avalonia に任せる
            });
    }

    internal void Show(Composition? composition)
    {
        if (_composition == composition) return;
        _composition = composition;
        _changed(composition);
        InvalidateVisual();
    }

    /// <summary>操作中の文節を囲む四角。折り返すと行ごとに分かれる。</summary>
    internal IReadOnlyList<Rect> Areas()
    {
        // 編集欄に出ている文字と違う間は、ずれた場所を示さないように何も描かない
        if (_composition is not { Length: > 0 } composition || _presenter.PreeditText != composition.Text)
            return [];
        return _presenter.TextLayout
            .HitTestTextRange(_presenter.CaretIndex + composition.Start, composition.Length)
            .Where(r => r.Width > 0).ToList();
    }

    public override void Render(DrawingContext context)
    {
        var areas = Areas();
        if (areas.Count == 0) return;
        var origin = _presenter.Bounds.Position;
        var white = WhiteText();
        foreach (var area in areas.Select(a => a.Translate(origin)))
        {
            using (context.PushClip(area))
            {
                context.FillRectangle(Background, area);
                white.Draw(context, origin);
            }
            context.FillRectangle(Brushes.White, new Rect(area.X + 1, area.Bottom - 4, Math.Max(0, area.Width - 2), 2.5));
        }
    }

    /// <summary>編集欄と同じ文字の並びを白で作る。見える所だけを切り抜いて重ねる。</summary>
    private TextLayout WhiteText()
    {
        var p = _presenter;
        return new TextLayout((p.Text ?? "").Insert(Math.Clamp(p.CaretIndex, 0, p.Text?.Length ?? 0), p.PreeditText!),
            new Typeface(p.FontFamily, p.FontStyle, p.FontWeight, p.FontStretch), p.FontSize,
            Brushes.White, p.TextAlignment, p.TextWrapping, flowDirection: p.FlowDirection,
            maxWidth: p.TextLayout.MaxWidth, maxHeight: p.TextLayout.MaxHeight,
            lineHeight: p.LineHeight, letterSpacing: p.LetterSpacing, fontFeatures: p.FontFeatures);
    }

    private static Composition? Read(nint window)
    {
        var context = ImmGetContext(window);
        if (context == 0) return null;
        try
        {
            var text = MemoryMarshal.Cast<byte, char>(ReadBytes(context, GcsCompStr)).ToString();
            return text == "" ? null : Composition.From(text, ReadBytes(context, GcsCompAttr));
        }
        finally
        {
            ImmReleaseContext(window, context);
        }
    }

    private static byte[] ReadBytes(nint context, uint kind)
    {
        var size = ImmGetCompositionString(context, kind, null, 0);
        if (size <= 0) return [];
        var buffer = new byte[size];
        var read = ImmGetCompositionString(context, kind, buffer, (uint)size);
        return read == size ? buffer : [];
    }

    [DllImport("imm32.dll")]
    private static extern nint ImmGetContext(nint window);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(nint window, nint context);

    [DllImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
    private static extern int ImmGetCompositionString(nint context, uint kind, [Out] byte[]? buffer, uint size);
}
