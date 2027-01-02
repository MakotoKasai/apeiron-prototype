using Apeiron.Core;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Apeiron.App;

/// <summary>写真の画面。左に一覧、右に選んだ 1 枚。右側は窓いっぱいに広げられる。</summary>
public partial class PhotoScreen : UserControl
{
    private const double TileWidth = 176, TileHeight = 160; // PhotoScreen.axaml の WrapPanel と同じ
    private const int ThumbnailWidth = 202;                 // 1616 の 1/8。JPEG を小さいまま速く読める

    private Thumbnails? _thumbnails;
    private bool _replacing;

    public PhotoScreen()
    {
        InitializeComponent();
        Tiles.SelectionChanged += (_, _) =>
        {
            if (_replacing) return;
            ShowName();
            SelectionChanged?.Invoke();
        };
        Tiles.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => UpdateVisible());
        Tiles.DoubleTapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null) Widen(true);
        };
        WidenButton.Click += (_, _) => Widen(!IsWide);
        Widen(false);
    }

    /// <summary>選んだ写真か、一覧の読み込みの進み具合が変わった。</summary>
    internal event Action? SelectionChanged;
    internal event Action? Progressed;

    internal bool IsWide { get; private set; }
    internal Photo? Selected => (Tiles.SelectedItem as PhotoTile)?.Photo;
    internal Thumbnails? Thumbnails => _thumbnails;

    internal string Position => _thumbnails is not { Tiles.Count: > 0 } all ? "写真なし"
        : $"{Tiles.SelectedIndex + 1} / {all.Tiles.Count}"
          + (all.Done < all.Tiles.Count ? $"　一覧を読み込み中（{all.Done} 枚まで）" : "");

    /// <summary>一覧を入れ替える。同じ写真が残っていれば選んだままにする。</summary>
    internal void SetPhotos(IReadOnlyList<Photo> photos, Func<Photo, int?, DecodedPhoto> load, Func<bool> isBusy)
    {
        var selected = Selected;
        var old = _thumbnails;
        _thumbnails = new Thumbnails(photos, p => load(p, ThumbnailWidth), isBusy);
        _thumbnails.Progressed += () => Progressed?.Invoke();
        _replacing = true;
        Tiles.ItemsSource = _thumbnails.Tiles;
        Tiles.SelectedIndex = Math.Max(photos.ToList().FindIndex(p => p.Path == selected?.Path), photos.Count > 0 ? 0 : -1);
        _replacing = false;
        old?.Dispose();
        ShowName();
        // 並べ終わって、見えている範囲が分かってから読み始める
        Dispatcher.UIThread.Post(UpdateVisible, DispatcherPriority.Loaded);
    }

    private int Columns => Math.Max(1, (int)((Tiles.Scroll?.Viewport.Width ?? 0) / TileWidth));

    private void UpdateVisible()
    {
        if (Tiles.Scroll is not { } scroll || scroll.Viewport.Height <= 0) return; // まだ画面に出ていない
        var first = (int)(scroll.Offset.Y / TileHeight) * Columns;
        var last = ((int)((scroll.Offset.Y + scroll.Viewport.Height) / TileHeight) + 1) * Columns - 1;
        _thumbnails?.SetVisible(first, last);
    }

    internal void Show(EnlargedState state) => View.Show(state);

    private void ShowName() => PhotoName.Text = Selected?.DisplayName ?? "";

    internal void Widen(bool wide)
    {
        IsWide = wide;
        Grid.SetColumn(Enlarged, wide ? 0 : 1);
        Grid.SetColumnSpan(Enlarged, wide ? 2 : 1);
        WidenButton.Content = wide ? "一覧に戻る（Esc）" : "広げる（Enter）";
        FocusSelected();
    }

    internal void FocusSelected() => Tiles.ContainerFromIndex(Tiles.SelectedIndex)?.Focus();

    /// <summary>この画面が出ている間のキー。処理したら true。</summary>
    internal bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.Left: return Move(-1);
            case Key.Right: return Move(1);
            case Key.Up when !IsWide: return Move(-Columns);
            case Key.Down when !IsWide: return Move(Columns);
            case Key.Enter when !IsWide && !WidenButton.IsFocused && Selected is not null:
                Widen(true);
                return true;
            case Key.Escape when IsWide:
                Widen(false);
                return true;
            default: return false;
        }
    }

    private bool Move(int step)
    {
        var next = Tiles.SelectedIndex + step;
        if (next >= 0 && next < Tiles.ItemCount)
        {
            Tiles.SelectedIndex = next;
            Tiles.ScrollIntoView(next);
            FocusSelected();
        }
        return true; // 端でも、ほかの部品へ移らないようにする
    }
}
