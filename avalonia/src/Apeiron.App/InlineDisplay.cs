using Apeiron.Core;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using LogicalDirection = AvaloniaEdit.Document.LogicalDirection;

namespace Apeiron.App;

/// <summary>
/// 試作：編集欄（AvaloniaEdit）の中で、見出しと強調を大きさと太さで見せ、最初の画像 1 枚を参照の下に出す。
/// 原文の記号は隠さず薄くするだけで、表示のために原文を変えない。画像の選択と移動はできない。
/// </summary>
internal sealed class InlineDisplay : DocumentColorizingTransformer
{
    private enum Kind { Heading, Strong, Mark, Image }

    private sealed record Span(Kind Kind, int Start, int End, int Level = 0, string Label = "", string Url = "");

    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UsePreciseSourceLocation().Build();

    private readonly TextEditor _editor;
    private readonly Func<PreviewImages> _images;
    private readonly Border _picture = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private List<Span> _spans = [];
    private string? _shownUrl, _shownLabel;
    private NotePreview.LoadedImage? _loaded;

    private InlineDisplay(TextEditor editor, Func<PreviewImages> images)
    {
        (_editor, _images) = (editor, images);
        var view = editor.TextArea.TextView;
        view.LineTransformers.Add(this);
        view.ElementGenerators.Add(new PictureGenerator(this));
        view.SizeChanged += (_, _) =>
        {
            _picture.Width = Math.Max(1, view.Bounds.Width - 2); // 幅いっぱいにして、文字の隣ではなく下の行に出す
            view.Redraw();
        };
        editor.TextChanged += (_, _) => Update();
        var caret = editor.TextArea.Caret;
        caret.PositionChanged += (_, _) =>
        {
            // 参照の終わりに置いたカーソルが、下の画像の行の先頭に出ないようにする
            if (caret.Position.IsAtEndOfLine || caret.Offset != PictureOffset(editor.Document)) return;
            caret.Position = caret.Position with { IsAtEndOfLine = true };
        };
    }

    public static InlineDisplay Attach(TextEditor editor, Func<PreviewImages> images)
    {
        var options = editor.Options;
        options.EnableHyperlinks = options.EnableEmailHyperlinks = false; // 押しても何も開かない
        options.EnableRectangularSelection = options.EnableTextDragDrop = options.CutCopyWholeLine = false;
        options.AllowScrollBelowDocument = false;
        options.AcceptsTab = false;
        editor.TextArea.IndentationStrategy = null; // 改行のときに、前の行の空白を写さない
        PreeditDisplay.Attach(editor.TextArea);
        return new InlineDisplay(editor, images);
    }

    /// <summary>改行は LF で返す。改行のない原稿では、この部品が OS の改行を入れるため。</summary>
    public static string TextOf(TextEditor editor) => editor.Text.Replace("\r\n", "\n");

    /// <summary>次に表示するとき、画像を読み直す。</summary>
    public void Forget()
    {
        _shownUrl = null;
        Update();
    }

    private void Update()
    {
        var before = _spans;
        _spans = Parse(_editor.Text);
        var image = _spans.Find(s => s.Kind == Kind.Image);
        if (image is not null && (image.Url != _shownUrl || image.Label != _shownLabel))
        {
            // 説明だけが変わったときは、読み終えた画像を使い回す
            if (_loaded is null || image.Url != _shownUrl) _loaded = NotePreview.Load(_images(), "notes", image.Url);
            (_shownUrl, _shownLabel) = (image.Url, image.Label);
            _picture.Child = NotePreview.Picture(_loaded, image.Label);
        }
        // 編集した行は部品が描き直す。ほかの行の見え方が変わりうるときだけ、全体を描き直す
        if (!before.Select(s => (s.Kind, s.End - s.Start, s.Url, s.Label)).SequenceEqual(
                _spans.Select(s => (s.Kind, s.End - s.Start, s.Url, s.Label))))
            _editor.TextArea.TextView.Redraw();
    }

    private static List<Span> Parse(string source)
    {
        var skipped = NotePreview.FrontMatterLength(source);
        var spans = new List<Span>();
        MarkdownDocument document;
        try { document = Markdown.Parse(source[skipped..], Pipeline); }
        catch (ArgumentException) { return spans; } // 入れ子が深すぎるなど。普通の文字として見せる
        foreach (var node in document.Descendants())
        {
            if (node.Span.IsEmpty) continue;
            var (start, end) = (skipped + node.Span.Start, skipped + node.Span.End + 1);
            switch (node)
            {
                case HeadingBlock heading:
                    spans.Add(new Span(Kind.Heading, start, end, heading.Level));
                    if (!heading.IsSetext) spans.Add(new Span(Kind.Mark, start, start + heading.Level));
                    break;
                case EmphasisInline { DelimiterCount: >= 2 }:
                    spans.Add(new Span(Kind.Strong, start, end));
                    spans.Add(new Span(Kind.Mark, start, start + 2));
                    spans.Add(new Span(Kind.Mark, end - 2, end));
                    break;
                case LinkInline { IsImage: true } image when spans.TrueForAll(s => s.Kind != Kind.Image):
                    spans.Add(new Span(Kind.Image, start, end, 0,
                        string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content)), image.Url ?? ""));
                    spans.Add(new Span(Kind.Mark, start, end));
                    break;
            }
        }
        return spans;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        foreach (var span in _spans)
        {
            var (start, end) = (Math.Max(span.Start, line.Offset), Math.Min(span.End, line.EndOffset));
            if (start >= end || span.Kind == Kind.Image) continue;
            ChangeLinePart(start, end, element =>
            {
                var text = element.TextRunProperties;
                if (span.Kind == Kind.Mark)
                {
                    text.SetForegroundBrush(Brushes.Gray);
                    return;
                }
                text.SetTypeface(new Typeface(text.Typeface.FontFamily, text.Typeface.Style, FontWeight.Bold));
                if (span.Kind == Kind.Heading) text.SetFontRenderingEmSize(Math.Max(17, 30 - span.Level * 4));
            });
        }
    }

    private int PictureOffset(TextDocument document) =>
        _spans.Find(s => s.Kind == Kind.Image) is { } image && image.End <= document.TextLength
            ? document.GetLineByOffset(image.End).EndOffset : -1;

    /// <summary>最初の画像を、参照のある行の終わりに、長さ 0 の部品として加える。</summary>
    private sealed class PictureGenerator(InlineDisplay display) : VisualLineElementGenerator
    {
        private int Offset => display.PictureOffset(CurrentContext.Document);

        public override int GetFirstInterestedOffset(int startOffset) => Offset >= startOffset ? Offset : -1;

        public override VisualLineElement? ConstructElement(int offset) =>
            offset == Offset ? new PictureElement(display._picture) : null;
    }

    private sealed class PictureElement(Control picture) : InlineObjectElement(0, picture)
    {
        // カーソルは画像の前だけに置く
        public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction,
            CaretPositioningMode mode) =>
            direction == LogicalDirection.Forward ? visualColumn < VisualColumn ? VisualColumn : -1
            : visualColumn > VisualColumn ? VisualColumn : -1;
    }
}

/// <summary>
/// 変換中の文字を、カーソルの位置に下線付きで見せる。AvaloniaEdit 12.0.0 は変換中の文字に対応せず
/// （SupportsPreedit が false）、Windows の Avalonia も代わりの窓を出さないため、補わないと確定まで何も見えない。
/// 操作中の文節の強調と再変換は補っていない。
/// </summary>
internal sealed class PreeditDisplay : TextInputMethodClient
{
    private readonly TextArea _area;
    private string _composing = "";

    private PreeditDisplay(TextArea area)
    {
        _area = area;
        area.TextView.ElementGenerators.Add(new Generator(this));
        area.Caret.PositionChanged += (_, _) =>
        {
            RaiseCursorRectangleChanged();
            RaiseSurroundingTextChanged();
            RaiseSelectionChanged();
        };
        area.LostFocus += (_, _) => SetPreeditText(null);
        // 部品が自分の窓口を渡した後で、差し替える
        area.AddHandler(InputElement.TextInputMethodClientRequestedEvent, (_, e) =>
        {
            if (!area.IsReadOnly) e.Client = this;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public static void Attach(TextArea area) => _ = new PreeditDisplay(area);

    public override Visual TextViewVisual => _area.TextView;
    public override bool SupportsPreedit => true;
    public override bool SupportsSurroundingText => true;

    private DocumentLine Line => _area.Document.GetLineByOffset(_area.Caret.Offset);

    public override string SurroundingText => _area.Document.GetText(Line);

    public override Rect CursorRectangle =>
        _area.Caret.CalculateCaretRectangle().Translate(-(Vector)_area.TextView.ScrollOffset);

    public override TextSelection Selection
    {
        get
        {
            var (line, caret) = (Line, _area.Caret.Offset);
            var (start, end) = _area.Selection.SurroundingSegment is { } s ? (s.Offset, s.EndOffset) : (caret, caret);
            return new TextSelection(Math.Clamp(start - line.Offset, 0, line.Length),
                Math.Clamp(end - line.Offset, 0, line.Length));
        }
        set
        {
            var line = Line;
            _area.Selection = AvaloniaEdit.Editing.Selection.Create(_area,
                line.Offset + Math.Clamp(value.Start, 0, line.Length), line.Offset + Math.Clamp(value.End, 0, line.Length));
        }
    }

    public override void SetPreeditText(string? text)
    {
        if (_composing == (text ?? "")) return;
        _composing = text ?? "";
        _area.TextView.Redraw(Line);
        if (_composing != "") _area.Caret.BringCaretToView();
        RaiseCursorRectangleChanged();
    }

    private sealed class Generator(PreeditDisplay display) : VisualLineElementGenerator
    {
        public override int GetFirstInterestedOffset(int startOffset) =>
            display._composing != "" && display._area.Caret.Offset >= startOffset ? display._area.Caret.Offset : -1;

        public override VisualLineElement? ConstructElement(int offset) =>
            display._composing != "" && offset == display._area.Caret.Offset ? new Composing(display._composing) : null;
    }

    private sealed class Composing(string text) : FormattedTextElement(text, 0)
    {
        public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
        {
            TextRunProperties.SetTextDecorations(TextDecorations.Underline);
            return base.CreateTextRun(startVisualColumn, context);
        }
    }
}
