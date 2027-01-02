using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Apeiron.App;

/// <summary>
/// ノートで [[ と打つと、名前に続きの文字を含むノートを候補に出し、選ぶと [[名前]] を入れる。
/// 候補は短縮識別子（末尾の _ と 16 進 8 桁）の付いたノートだけ。付加情報は変えない。
/// 変換中は候補を隠し、変換を確定する Enter では選ばない。
/// </summary>
internal sealed partial class LinkCompletion
{
    [GeneratedRegex(@"_[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ShortId();

    private readonly TextBox _editor;
    private readonly Control _panel;
    private readonly ListBox _list;
    private readonly Func<IEnumerable<string>> _notes;
    private TextPresenter? _presenter;
    private int _start = -1;       // 候補を出している [[ の位置
    private int _dismissed = -1;   // Esc で閉じた [[ の位置。そこに続けて打っても出し直さない
    private bool _enterIsCommit;   // 変換の確定に使った Enter が、まだ離されていない

    public LinkCompletion(TextBox editor, Control panel, ListBox list, Func<IEnumerable<string>> notes)
    {
        (_editor, _panel, _list, _notes) = (editor, panel, list, notes);
        editor.TemplateApplied += (_, e) =>
        {
            _presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
            if (_presenter is null) return;
            _presenter.PropertyChanged += OnPresenterChanged;
            // 変換を確定した直後などは、文字の配置がまだ決まっていない。決まってから場所を合わせる
            _presenter.LayoutUpdated += (_, _) => { if (_panel.IsVisible) Place(); };
        };
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        editor.AddHandler(InputElement.KeyUpEvent, (_, e) =>
        {
            if (e.Key is Key.Enter or Key.ImeProcessed) _enterIsCommit = false;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty && _panel.IsVisible) Update();
        };
        editor.LostFocus += (_, _) => Close();
        list.Tapped += (_, _) => Accept();
    }

    /// <summary>ノートを編集しているか。撮影メモでは候補を出さない。</summary>
    public bool IsEnabled { get; set; }

    private bool IsComposing => !string.IsNullOrEmpty(_presenter?.PreeditText);

    /// <summary>カーソルの直前にある、まだ閉じていない [[ と、その後に打った文字。なければ null。</summary>
    internal static (int Start, string Typed)? Find(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var lineStart = text.AsSpan(0, caret).LastIndexOf('\n') + 1;
        var open = text.AsSpan(lineStart, caret - lineStart).LastIndexOf("[[");
        if (open < 0) return null;
        var start = lineStart + open;
        var typed = text[(start + 2)..caret];
        if (typed.AsSpan().IndexOfAny("[]|") >= 0) return null;
        // 既にあるリンクの途中では出さない。表示名や ]] を二重にしないため
        var rest = text.AsSpan(caret);
        var lineEnd = rest.IndexOf('\n');
        if (lineEnd >= 0) rest = rest[..lineEnd];
        var (close, next) = (rest.IndexOf("]]"), rest.IndexOf("[["));
        if (close >= 0 && (next < 0 || close < next)) return null;
        return start < NotePreview.FrontMatterLength(text) ? null : (start, typed);
    }

    internal static IReadOnlyList<string> Candidates(IEnumerable<string> files, string typed) =>
        files.Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(name => ShortId().IsMatch(name) && name.Contains(typed, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).ToList();

    /// <summary>編集欄の中身かカーソルが変わったときに、候補を出すか隠す。</summary>
    public void Update()
    {
        if (!IsEnabled || IsComposing || _editor.SelectionStart != _editor.SelectionEnd
            || Find(_editor.Text ?? "", _editor.CaretIndex) is not { } found)
        {
            if (!IsComposing) _dismissed = -1;
            Close();
            return;
        }
        if (found.Start == _dismissed) return;
        _dismissed = -1;
        var names = Candidates(_notes(), found.Typed);
        if (names.Count == 0)
        {
            Close();
            return;
        }
        if (_start != found.Start || !names.SequenceEqual(_list.ItemsSource?.Cast<string>() ?? []))
        {
            _list.ItemsSource = names;
            _list.SelectedIndex = 0;
        }
        _start = found.Start;
        _panel.IsVisible = true;
        _presenter?.InvalidateArrange(); // 配置が変わらない場合も、場所を合わせ直す
    }

    public void Close()
    {
        _panel.IsVisible = false;
        _start = -1;
    }

    /// <summary>カーソルのある行のすぐ下に置く。下に入らなければ上に置く。</summary>
    private void Place()
    {
        if (_presenter is null || _panel.GetVisualParent() is not Visual parent) return;
        var caret = _presenter.TextLayout.HitTestTextPosition(_editor.CaretIndex);
        if (_presenter.TranslatePoint(caret.BottomLeft, parent) is not { } below) return;
        var size = _panel.Bounds.Size;
        var top = below.Y + 4;
        if (top + size.Height > parent.Bounds.Height) top = below.Y - caret.Height - size.Height - 4;
        // 配置の終わりに呼ばれるので、配置をやり直させない方法で動かす
        _panel.RenderTransform = new TranslateTransform(
            Math.Clamp(below.X, 0, Math.Max(0, parent.Bounds.Width - size.Width)), Math.Max(0, top));
    }

    private void OnPresenterChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextPresenter.PreeditTextProperty) return;
        if (IsComposing) Close();
        else
        {
            _enterIsCommit = !string.IsNullOrEmpty(e.OldValue as string);
            // 確定した文字はこの後に入る。取り消したときは中身が変わらないので、ここで出し直す
            Update();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_panel.IsVisible || IsComposing || e.Key == Key.ImeProcessed || e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {
            case Key.Down or Key.Up:
                var step = e.Key == Key.Down ? 1 : -1;
                _list.SelectedIndex = (_list.SelectedIndex + step + _list.ItemCount) % _list.ItemCount;
                _list.ScrollIntoView(_list.SelectedIndex);
                break;
            case Key.Enter when _enterIsCommit: // 押したままの Enter。候補も改行も入れない
                break;
            case Key.Enter or Key.Tab:
                Accept();
                break;
            case Key.Escape:
                _dismissed = _start;
                Close();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Accept()
    {
        if (!_panel.IsVisible || _list.SelectedItem is not string name) return;
        var start = _start;
        var end = _editor.CaretIndex;
        Close();
        // 1 回の取り消しで、打った文字に戻る
        _editor.SelectionStart = start;
        _editor.SelectionEnd = end;
        _editor.SelectedText = $"[[{name}]]";
        _editor.Focus();
    }
}
