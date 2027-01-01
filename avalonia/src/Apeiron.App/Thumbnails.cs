using System.ComponentModel;
using Apeiron.Core;
using Avalonia.Media.Imaging;

namespace Apeiron.App;

/// <summary>一覧の 1 枚。</summary>
internal sealed class PhotoTile(Photo photo) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public Photo Photo { get; } = photo;
    public string Name => Photo.FileName;
    public Bitmap? Image { get; private set; }
    public double Degrees { get; private set; }
    public string State { get; private set; } = "";
    public bool IsDone { get; private set; }

    public void Show(DecodedPhoto? image)
    {
        IsDone = true;
        Image = image?.Bitmap;
        Degrees = image?.Degrees ?? 0;
        State = image is null ? "表示できません" : "";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public void Clear()
    {
        var image = Image;
        Image = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
        image?.Dispose();
    }

    public override string ToString() => State == "" ? Name : $"{Name} {State}"; // 読み上げと自動操作での名前
}

/// <summary>
/// 一覧の画像を、見えている範囲から順に別のスレッドで読む。見えている分が終わったら残りも読む。
/// 画面のスレッドだけから使う。
/// </summary>
internal sealed class Thumbnails(IReadOnlyList<Photo> photos, Func<Photo, DecodedPhoto> load, Func<bool> isBusy)
    : IDisposable
{
    private const int Parallel = 2;

    private readonly HashSet<PhotoTile> _loading = [];
    private (int First, int Last) _visible;
    private bool _disposed;

    public IReadOnlyList<PhotoTile> Tiles { get; } = photos.Select(p => new PhotoTile(p)).ToList();

    /// <summary>読み終えた枚数。表示できなかった写真も数える。</summary>
    public int Done { get; private set; }

    public event Action? Progressed;

    public void SetVisible(int first, int last)
    {
        _visible = (Math.Max(first, 0), Math.Min(last, Tiles.Count - 1));
        Pump();
    }

    public void Pump()
    {
        // 拡大する 1 枚を読んでいる間は譲る
        while (!_disposed && !isBusy() && _loading.Count < Parallel && Next() is { } tile) _ = LoadAsync(tile);
    }

    private PhotoTile? Next() => Tiles.Skip(_visible.First).Take(_visible.Last - _visible.First + 1)
        .Concat(Tiles.Skip(_visible.Last + 1)).Concat(Tiles.Take(_visible.First))
        .FirstOrDefault(t => !t.IsDone && !_loading.Contains(t));

    private async Task LoadAsync(PhotoTile tile)
    {
        _loading.Add(tile);
        DecodedPhoto? image = null;
        try { image = await Task.Run(() => load(tile.Photo)); }
        catch (Exception error) when (PhotoLoader.IsReadFailure(error)) { }
        _loading.Remove(tile);
        if (_disposed)
        {
            image?.Dispose();
            return;
        }
        tile.Show(image);
        Done++;
        Progressed?.Invoke();
        Pump();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var tile in Tiles) tile.Clear();
    }
}
