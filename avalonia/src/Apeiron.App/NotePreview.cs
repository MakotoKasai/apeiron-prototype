using System.Text;
using Apeiron.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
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
    public static void Render(Panel target, string source, PreviewImages images, string noteFolder)
    {
        target.Children.Clear();
        var renderer = new Renderer(images, noteFolder);
        try
        {
            renderer.Blocks(Markdown.Parse(WithoutFrontMatter(source)), target);
        }
        catch (ArgumentException)
        {
            // 入れ子が深すぎるなど、Markdig が扱えない原文
            target.Children.Clear();
            target.Children.Add(new TextBlock { Text = "プレビューを表示できません（原文は保存できます）" });
        }
    }

    private static string WithoutFrontMatter(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        return Encoding.UTF8.GetString(bytes.AsSpan(RecordDocument.FrontMatterLength(bytes)));
    }

    private sealed class Renderer(PreviewImages images, string noteFolder)
    {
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
                case LinkReferenceDefinitionGroup:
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
                    ColumnDefinitions = new ColumnDefinitions("28,*"),
                    Children =
                    {
                        new TextBlock { Text = list.IsOrdered ? $"{number++}." : "・" }, content,
                    },
                });
            }
        }

        /// <summary>文字は 1 つの部品にまとめ、画像があればその前後で分ける。</summary>
        private void Paragraph(ContainerInline? inlines, Panel target, double size = 15,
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
            var (data, refusal) = images.Load(noteFolder, image.Url ?? "");
            if (data is not null)
            {
                try
                {
                    var (bitmap, degrees) = PhotoLoader.Decode(new PhotoJpeg(data, null));
                    target.Children.Add(new LayoutTransformControl
                    {
                        LayoutTransform = new RotateTransform(degrees), MaxHeight = 420,
                        Child = new Image
                        {
                            Source = bitmap, Stretch = Stretch.Uniform,
                            StretchDirection = StretchDirection.DownOnly,
                            [Avalonia.Automation.AutomationProperties.NameProperty] = $"画像：{label}",
                        },
                    });
                    return;
                }
                catch (Exception error) when (PhotoLoader.IsReadFailure(error))
                {
                    refusal = "画像を読み取れません";
                }
            }
            Text(target, $"［画像を表示しません：{label}］{refusal}", null, Brushes.DimGray);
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
