using Apeiron.Core;

namespace Apeiron.App;

/// <summary>拡大して見せる 1 枚の状態。Image も Error もなければ読み込み中。</summary>
internal sealed record EnlargedState(Photo? Photo, DecodedPhoto? Image, string? Error);

/// <summary>
/// 選んでいる写真と、その前後（標準は 2 枚ずつ）の画像を持つ。画面のスレッドだけから使い、読み込みは別のスレッドで行う。
/// 読み込み中の分も数えて、同時に持つ画像を 5 枚までにする。遅れて届いた画像は、選択が変わっていれば捨てる。
/// </summary>
internal sealed class EnlargedPhotos(Func<Photo, DecodedPhoto> load, int prefetch) : IDisposable
{
    public const int DefaultPrefetch = 2;
    public const int Limit = 5;

    private readonly Dictionary<Photo, DecodedPhoto> _ready = [];
    private readonly Dictionary<Photo, CancellationTokenSource> _loading = [];
    private readonly Dictionary<Photo, string> _failed = [];
    private List<Photo> _wanted = []; // 先頭が選んでいる写真。後ろほど優先度が低い

    /// <summary>選んでいる写真の状態が変わった。</summary>
    public event Action? Changed;

    public int Held => _ready.Count + _loading.Count;

    /// <summary>選んでいる写真を読んでいる間 true。その間、一覧の画像の読み込みは譲る。</summary>
    public bool IsBusy => _wanted is [var photo, ..] && _loading.ContainsKey(photo);

    /// <summary>先読みも含めて、読み込んでいるものがない。</summary>
    public bool IsIdle => _loading.Count == 0;

    public EnlargedState Current => _wanted is [var photo, ..]
        ? new EnlargedState(photo, _ready.GetValueOrDefault(photo), _failed.GetValueOrDefault(photo))
        : new EnlargedState(null, null, null);

    /// <summary>写真を選ぶ。null なら何も選ばない。</summary>
    public void Select(IReadOnlyList<Photo> photos, Photo? photo)
    {
        var at = photo is null ? -1 : photos.ToList().IndexOf(photo);
        _wanted = at < 0 ? [] : Enumerable.Range(1, prefetch).SelectMany(n => new[] { at + n, at - n }).Prepend(at)
            .Where(i => i >= 0 && i < photos.Count).Select(i => photos[i]).ToList();

        var unused = _ready.Where(r => !_wanted.Contains(r.Key)).ToList();
        foreach (var (key, _) in unused) _ready.Remove(key);
        foreach (var (key, cancel) in _loading)
            if (!_wanted.Contains(key)) cancel.Cancel();
        foreach (var key in _failed.Keys.Except(_wanted).ToList()) _failed.Remove(key); // 選び直せば読み直す
        Pump();            // 知らせる前に読み始め、一覧の画像に先を越されないようにする
        Changed?.Invoke(); // 前の画像を画面から外してから捨てる
        foreach (var (_, image) in unused) image.Dispose();
    }

    /// <summary>読めなかった写真を、次に選んだときに読み直せるようにする。</summary>
    public void ForgetFailures() => _failed.Clear();

    private void Pump()
    {
        foreach (var photo in _wanted)
        {
            if (_ready.ContainsKey(photo) || _loading.ContainsKey(photo) || _failed.ContainsKey(photo)) continue;
            // 前後の写真は 1 枚ずつ読み、選んでいる写真の読み込みを待たせない
            if (photo != _wanted[0] && _loading.Count > 0) return;
            if (Held >= Limit) return; // 終わった読み込みが、続きを始める
            _ = LoadAsync(photo);
        }
    }

    private async Task LoadAsync(Photo photo)
    {
        using var cancel = _loading[photo] = new CancellationTokenSource();
        var token = cancel.Token;
        DecodedPhoto? image = null;
        string? error = null;
        try
        {
            image = await Task.Run(() => load(photo), token);
        }
        catch (OperationCanceledException) { }
        catch (Exception failure)
        {
            // 壊れた画像で部品がどんな失敗をしても、この 1 枚だけのエラーにし、次の写真へ進めるようにする
            error = failure is InvalidDataException ? failure.Message : "ファイルを読み取れません";
        }
        _loading.Remove(photo);
        if (!_wanted.Contains(photo)) image?.Dispose();
        else if (image is not null) _ready[photo] = image;
        else if (error is not null) _failed[photo] = error;
        if (_wanted is [var current, ..] && current == photo) Changed?.Invoke();
        Pump();
    }

    public void Dispose() => Select([], null);
}
