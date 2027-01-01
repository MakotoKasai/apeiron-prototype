using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Apeiron.App;

/// <summary>
/// 画像を回転して、枠の中央に収めて描く。元の大きさより大きくはしない。
/// LayoutTransformControl は、後から回転を変えると画像の位置がずれたため使わない。
/// </summary>
public sealed class TurnedImage : Control
{
    public static readonly StyledProperty<Bitmap?> SourceProperty =
        AvaloniaProperty.Register<TurnedImage, Bitmap?>(nameof(Source));
    public static readonly StyledProperty<double> DegreesProperty =
        AvaloniaProperty.Register<TurnedImage, double>(nameof(Degrees));

    static TurnedImage() => AffectsRender<TurnedImage>(SourceProperty, DegreesProperty);

    public TurnedImage() => RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);

    public Bitmap? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>時計回りの角度。90 度きざみ。</summary>
    public double Degrees { get => GetValue(DegreesProperty); set => SetValue(DegreesProperty, value); }

    /// <summary>回転した後の画像が占める場所。</summary>
    internal Rect Placement
    {
        get
        {
            if (Source is null) return default;
            var size = Source.PixelSize.ToSize(1);
            if (Degrees % 180 != 0) size = new Size(size.Height, size.Width);
            var scale = Math.Min(1, Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height));
            return new Rect(Bounds.Size).CenterRect(new Rect(size * scale));
        }
    }

    public override void Render(DrawingContext context)
    {
        if (Source is null) return;
        var place = Placement;
        var size = Degrees % 180 != 0 ? new Size(place.Height, place.Width) : place.Size;
        var turn = Matrix.CreateRotation(Degrees * Math.PI / 180)
                   * Matrix.CreateTranslation(place.Center.X, place.Center.Y);
        using (context.PushTransform(turn))
            context.DrawImage(Source, new Rect(-size.Width / 2, -size.Height / 2, size.Width, size.Height));
    }
}

/// <summary>写真 1 枚か、読み込み中・表示できない理由を見せる。</summary>
public sealed class PhotoView : Panel
{
    private readonly TextBlock _text = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
    };

    public PhotoView()
    {
        AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
        Children.Add(Image);
        Children.Add(_text);
    }

    internal TurnedImage Image { get; } = new();
    internal string Text => _text.Text ?? "";

    internal void Show(EnlargedState state)
    {
        Image.Source = state.Image?.Bitmap;
        Image.Degrees = state.Image?.Degrees ?? 0;
        _text.Text = state switch
        {
            { Photo: null } or { Image: not null } => "",
            { Error: { } error } => $"この写真を表示できません\n{error}",
            _ => "読み込み中",
        };
    }
}
