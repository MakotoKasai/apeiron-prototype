using System.Text;
using Apeiron.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdInline = Markdig.Syntax.Inlines.Inline;

namespace Apeiron.App;

/// <summary>
/// Markdown を文字と画像の部品だけで表示する。Web の表示部品を使わないため、HTML とスクリプトは
/// 動かず、書かれたとおりの文字として見える。画像は <see cref="PreviewImages"/> が許可したものだけ。
/// リンクは文字だけを表示し、押しても開かない。
/// </summary>
internal static class NotePreview
{
    /// <summary>
    /// target の中身を source に合わせる。前に表示したときと原文が同じ段落は、部品も画像もそのまま残し、
    /// 変わった段落だけを作り直す。入力のたびに画像がちらついたり、読む位置が動いたりしない。
    /// </summary>
    public static void Render(Panel target, string source, PreviewImages images, string noteFolder)
    {
        // 変わった段落の中の画像も、読み直さずに使い回す。target を空にすると忘れる
        if (target.Children.Count == 0 || target.Tag is not Dictionary<string, LoadedImage>)
            target.Tag = new Dictionary<string, LoadedImage>();
        var renderer = new Renderer(images, noteFolder, (Dictionary<string, LoadedImage>)target.Tag);
        try
        {
            source = source[FrontMatterLength(source)..];
            var document = Markdown.Parse(source);
            // 参照の定義（[名前]: 場所）が変わると、ほかの段落の表示も変わる
            var definitions = string.Join("\n", document.Descendants<LinkReferenceDefinition>()
                .Select(d => $"{d.Label} {d.Url}"));
            var blocks = document.Where(b => b is not (LinkReferenceDefinition or LinkReferenceDefinitionGroup))
                .Select(b => (Block: b, Key: $"{b.GetType().Name}\n{Slice(source, b)}\n{definitions}")).ToList();
            var shown = target.Children;
            var (head, tail) = (0, 0);
            while (head < shown.Count && head < blocks.Count && Equals(shown[head].Tag, blocks[head].Key)) head++;
            while (tail < shown.Count - head && tail < blocks.Count - head
                   && Equals(shown[^(tail + 1)].Tag, blocks[^(tail + 1)].Key)) tail++;
            var changed = new List<Control>();
            foreach (var (block, key) in blocks[head..^tail])
            {
                var panel = new StackPanel { Spacing = 8, Tag = key };
                renderer.Blocks([block], panel);
                changed.Add(panel);
            }
            shown.RemoveRange(head, shown.Count - head - tail);
            shown.InsertRange(head, changed);
        }
        catch (ArgumentException)
        {
            // 入れ子が深すぎるなど、Markdig が扱えない原文
            target.Children.Clear();
            target.Children.Add(new TextBlock { Text = "プレビューを表示できません（原文は保存できます）" });
        }
    }

    private static string Slice(string source, Block block) => block.Span.IsEmpty ? ""
        : source[block.Span.Start..Math.Min(source.Length, block.Span.End + 1)];

    /// <summary>先頭の付加情報の文字数。なければ 0。</summary>
    internal static int FrontMatterLength(string source)
    {
        if (!source.StartsWith("---", StringComparison.Ordinal)) return 0;
        var bytes = Encoding.UTF8.GetBytes(source);
        return Encoding.UTF8.GetCharCount(bytes.AsSpan(0, RecordDocument.FrontMatterLength(bytes)));
    }

    /// <summary>読み終えた画像か、表示しない理由。</summary>
    private sealed record LoadedImage(DecodedPhoto? Photo, string? Refusal);

    /// <summary>許可した画像なら画像を、そうでなければ表示しない理由を出す部品。</summary>
    internal static Control Picture(PreviewImages images, string noteFolder, string url, string label) =>
        Picture(Load(images, noteFolder, url), label);

    private static Control Picture(LoadedImage found, string label) => found.Photo is not var (bitmap, degrees)
        ? new SelectableTextBlock
        {
            Text = $"［画像を表示しません：{label}］{found.Refusal}", TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.DimGray,
        }
        : new LayoutTransformControl
        {
            LayoutTransform = new RotateTransform(degrees), MaxHeight = 420,
            Child = new Image
            {
                Source = bitmap, Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                [Avalonia.Automation.AutomationProperties.NameProperty] = $"画像：{label}",
            },
        };

    private static LoadedImage Load(PreviewImages images, string noteFolder, string url)
    {
        var (data, refusal) = images.Load(noteFolder, url);
        if (data is null) return new LoadedImage(null, refusal);
        try
        {
            return new LoadedImage(PhotoLoader.Decode(new PhotoJpeg(data, null)), null);
        }
        catch (Exception error) when (PhotoLoader.IsReadFailure(error))
        {
            return new LoadedImage(null, "画像を読み取れません");
        }
    }

    private sealed class Renderer(PreviewImages images, string noteFolder, Dictionary<string, LoadedImage> loaded)
    {
        private const double TextSize = 15;

        public void Blocks(IEnumerable<Block> blocks, Panel target)
        {
            foreach (var block in blocks) Add(block, target);
        }

        private void Add(Block block, Panel target)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    Paragraph(heading.Inline, target, Math.Max(16, 30 - heading.Level * 4),
                        FontWeight.Bold);
                    break;
                case ListBlock list:
                    List(list, target);
                    break;
                case QuoteBlock quote:
                    var quoted = new StackPanel { Spacing = 6 };
                    target.Children.Add(new Border
                    {
                        BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(10, 0, 0, 0), Child = quoted,
                    });
                    Blocks(quote, quoted);
                    break;
                case ThematicBreakBlock:
                    target.Children.Add(new Border { Height = 1, Background = Brushes.LightGray });
                    break;
                case LeafBlock { Inline: not null } paragraph:
                    Paragraph(paragraph.Inline, target);
                    break;
                case LinkReferenceDefinition or LinkReferenceDefinitionGroup:
                    break;
                case LeafBlock raw: // コードと HTML は書かれたとおりの文字で見せる
                    Text(target, raw.Lines.ToString(), new FontFamily("Consolas, BIZ UDGothic, monospace"));
                    break;
                case ContainerBlock container:
                    Blocks(container, target);
                    break;
            }
        }

        private void List(ListBlock list, Panel target)
        {
            var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
            foreach (var item in list.OfType<ListItemBlock>())
            {
                var content = new StackPanel { Spacing = 4 };
                Blocks(item, content);
                Grid.SetColumn(content, 1);
                target.Children.Add(new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                    Children = { list.IsOrdered ? Number(number++) : Bullet(), content },
                });
            }
        }

        private static TextBlock Number(int number) =>
            new() { Text = $"{number}.", FontSize = TextSize, Margin = new Thickness(4, 0, 6, 0) };

        /// <summary>書体によって大きさや余白が変わらないよう、「・」の文字ではなく図形で描く。</summary>
        private static Avalonia.Controls.Shapes.Ellipse Bullet() => new()
        {
            Width = 7, Height = 7, Fill = Brushes.Black, Margin = new Thickness(5, 7, 7, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };

        /// <summary>文字は 1 つの部品にまとめ、画像があればその前後で分ける。</summary>
        private void Paragraph(ContainerInline? inlines, Panel target, double size = TextSize,
            FontWeight weight = FontWeight.Normal)
        {
            SelectableTextBlock? text = null;
            void Run(string value, FontWeight w, FontStyle style, bool code)
            {
                if (text is null)
                {
                    text = new SelectableTextBlock { FontSize = size, TextWrapping = TextWrapping.Wrap };
                    target.Children.Add(text);
                }
                var run = new Run(value) { FontWeight = w, FontStyle = style };
                if (code) run.Background = Brushes.Gainsboro;
                text.Inlines!.Add(run);
            }

            void Visit(MdInline inline, FontWeight w, FontStyle style)
            {
                switch (inline)
                {
                    case LinkInline { IsImage: true } image:
                        text = null;
                        Image(image, target);
                        break;
                    case EmphasisInline emphasis:
                        foreach (var child in emphasis)
                            Visit(child, emphasis.DelimiterCount >= 2 ? FontWeight.Bold : w,
                                emphasis.DelimiterCount == 1 ? FontStyle.Italic : style);
                        break;
                    case ContainerInline container:
                        foreach (var child in container) Visit(child, w, style);
                        break;
                    case CodeInline code:
                        Run(code.Content, w, style, code: true);
                        break;
                    case LineBreakInline: // 原文の改行をそのまま見せる
                        if (text is not null) Run("\n", w, style, code: false);
                        break;
                    case HtmlInline html:
                        Run(html.Tag, w, style, code: false);
                        break;
                    case HtmlEntityInline entity:
                        Run(entity.Transcoded.ToString(), w, style, code: false);
                        break;
                    case AutolinkInline link:
                        Run(link.Url, w, style, code: false);
                        break;
                    case LiteralInline literal:
                        Run(literal.Content.ToString(), w, style, code: false);
                        break;
                }
            }

            foreach (var inline in inlines ?? []) Visit(inline, weight, FontStyle.Normal);
        }

        private void Image(LinkInline image, Panel target)
        {
            var label = string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content));
            var url = image.Url ?? "";
            if (!loaded.TryGetValue(url, out var found)) loaded[url] = found = Load(images, noteFolder, url);
            target.Children.Add(Picture(found, label));
        }

        private static void Text(Panel target, string value, FontFamily? font, IBrush? brush = null)
        {
            var block = new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap };
            if (font is not null) block.FontFamily = font;
            if (brush is not null) block.Foreground = brush;
            target.Children.Add(block);
        }
    }
}
