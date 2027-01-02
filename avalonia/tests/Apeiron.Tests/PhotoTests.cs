using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Apeiron.App;
using Apeiron.Core;
using Apeiron.Probe;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Apeiron.Tests;

/// <summary>RAW の一覧・拡大・前後の移動。RAW はすべて、架空の画像から作った代わりのファイル。</summary>
public class PhotoTests
{
    private static byte[] Large(TestArea area, string name = "sample-a.jpg") =>
        File.ReadAllBytes(Path.Combine(area.Root, "avalonia", "photos", name));

    /// <summary>試験領域の外に置いた、架空の RAW のフォルダ。</summary>
    private sealed class RawFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("apeiron-raw-").FullName;
        public void Add(string name, byte[] data) => File.WriteAllBytes(System.IO.Path.Combine(Path, name), data);
        public void Dispose() => Directory.Delete(Path, recursive: true);

        public Dictionary<string, (string, DateTime)> Snapshot() => Directory
            .EnumerateFileSystemEntries(Path, "*", SearchOption.AllDirectories).ToDictionary(p => p,
                p => (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))), File.GetLastWriteTimeUtc(p)));
    }

    // ---- 取り出し ----

    [Theory]
    [InlineData(1, false)]
    [InlineData(6, false)]
    [InlineData(8, true)]
    public void RAWから_決めた大きさのJPEGと向きだけをそのまま取り出す(int orientation, bool inSubDirectory)
    {
        using var area = new TestArea();
        var large = Large(area);
        var small = File.ReadAllBytes(area.PathOf("previews/sample.jpg")); // 大きさの違う画像
        using var file = new MemoryStream(FakeArw.Build(large, orientation, small, inSubDirectory), writable: false);
        var found = ArwPreview.Extract(file);
        Assert.Equal(large, found.Data);
        Assert.Equal(orientation, found.Orientation);
    }

    [Fact]
    public void 決めた大きさの画像がなければ_別の画像で代用しない()
    {
        using var area = new TestArea();
        var other = File.ReadAllBytes(area.PathOf("previews/sample.jpg"));
        var error = Assert.Throws<InvalidDataException>(() =>
            ArwPreview.Extract(new MemoryStream(FakeArw.Build(other, 1, other))));
        Assert.Contains("1616×1080", error.Message);
    }

    [Fact]
    public void 途中で切れたRAWやでたらめな中身でも_決めた種類の失敗で止まる()
    {
        using var area = new TestArea();
        var raw = FakeArw.Build(Large(area), 1);
        var random = new Random(1);
        for (var i = 0; i < 2000; i++)
        {
            byte[] broken;
            if (i < 320) broken = raw[..i];
            else
            {
                broken = raw[..(random.Next(2) == 0 ? raw.Length : 1000)];
                for (var n = 0; n < 4; n++) broken[random.Next(4, 260)] = (byte)random.Next(256);
            }
            try { ArwPreview.Extract(new MemoryStream(broken)); }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { }
        }
    }

    // ---- 控え ----

    [Fact]
    public void 取り出したJPEGを加工せずに控え_次からはRAWを読まずに使う()
    {
        using var area = new TestArea();
        using var folder = new RawFolder();
        var large = Large(area);
        folder.Add("A.ARW", FakeArw.Build(large, 6));
        var photo = Assert.Single(Open(area, folder).Scan().Photos);
        var hash = Convert.ToHexStringLower(SHA256.HashData(large));

        new PhotoFiles(area.Open()).Read(photo);
        Assert.Equal([hash + ".jpg"], area.Names(".apeiron/cache"));
        Assert.Equal(large, area.Bytes($".apeiron/cache/{hash}.jpg"));

        // 中身だけを壊し、大きさと更新日時を元に戻す。控えを使っていれば読める
        var time = File.GetLastWriteTimeUtc(photo.Path);
        File.WriteAllBytes(photo.Path, new byte[new FileInfo(photo.Path).Length]);
        File.SetLastWriteTimeUtc(photo.Path, time);
        var restarted = new PhotoFiles(area.Open()).Read(photo);
        Assert.Equal(large, restarted.Data);
        Assert.Equal(6, restarted.Orientation);

        // 更新日時が変わったら控えを使わない
        File.SetLastWriteTimeUtc(photo.Path, time.AddSeconds(2));
        Assert.Throws<InvalidDataException>(() => new PhotoFiles(area.Open()).Read(photo));
    }

    [Theory]
    [InlineData("変わった")]
    [InlineData("消えた")]
    [InlineData("索引ごと消えた")]
    public void 控えが壊れても消えても_RAWから作り直す(string damage)
    {
        using var area = new TestArea();
        using var folder = new RawFolder();
        var large = Large(area);
        folder.Add("A.ARW", FakeArw.Build(large, 1));
        var photo = Assert.Single(Open(area, folder).Scan().Photos);
        new PhotoFiles(area.Open()).Read(photo);
        var cached = area.PathOf($".apeiron/cache/{area.Names(".apeiron/cache")[0]}");
        if (damage == "変わった") File.WriteAllBytes(cached, large[..1000]);
        else if (damage == "消えた") File.Delete(cached);
        else Directory.Delete(area.PathOf(".apeiron"), recursive: true);

        var files = new PhotoFiles(area.Open());
        Assert.Equal(large, files.Read(photo).Data);
        Assert.False(files.CacheFailed);
        Assert.Equal(large, File.ReadAllBytes(cached));
    }

    [Fact]
    public void キャッシュの置き場所がリンクなら書かず_表示は続ける()
    {
        using var area = new TestArea();
        using var folder = new RawFolder();
        using var outside = new RawFolder();
        folder.Add("A.ARW", FakeArw.Build(Large(area), 1));
        var photo = Assert.Single(Open(area, folder).Scan().Photos);
        Directory.CreateDirectory(area.PathOf(".apeiron"));
        TestArea.LinkFolder(area.PathOf(".apeiron/cache"), outside.Path);
        var files = new PhotoFiles(area.Open());
        Assert.Equal(Large(area), files.Read(photo).Data);
        Assert.True(files.CacheFailed);
        Assert.Empty(outside.Snapshot());
    }

    [Theory]
    [InlineData("通常のファイル")]
    [InlineData("リンク")]
    [InlineData("リンク先のないリンク")]
    public void 控えの一時ファイルが既にあれば_たどらず上書きせず_表示は続ける(string kind)
    {
        using var area = new TestArea();
        using var folder = new RawFolder();
        using var outside = new RawFolder();
        var large = Large(area);
        folder.Add("A.ARW", FakeArw.Build(large, 6));
        var photo = Assert.Single(Open(area, folder).Scan().Photos);
        Directory.CreateDirectory(area.PathOf(".apeiron/cache"));
        var temp = area.PathOf($".apeiron/cache/{Convert.ToHexStringLower(SHA256.HashData(large))}.jpg.tmp");
        outside.Add("keep.txt", [1, 2, 3]);
        if (kind == "通常のファイル") File.WriteAllBytes(temp, [4, 5, 6]);
        else
        {
            try
            {
                File.CreateSymbolicLink(temp, Path.Combine(outside.Path, kind == "リンク" ? "keep.txt" : "none.txt"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("リンクを作る権限がない環境");
            }
        }
        var before = outside.Snapshot();

        foreach (var _ in new[] { 1, 2 }) // 次に開いたときも同じ
        {
            var files = new PhotoFiles(area.Open());
            var read = files.Read(photo);
            Assert.Equal(large, read.Data);
            Assert.Equal(6, read.Orientation);
            Assert.Equal(before, outside.Snapshot());
            Assert.True(files.CacheFailed);
        }
        Assert.Equal([Path.GetFileName(temp)], area.Names(".apeiron/cache"));
        if (kind == "通常のファイル") Assert.Equal([4, 5, 6], File.ReadAllBytes(temp));
        else Assert.NotNull(new FileInfo(temp).LinkTarget);

        // 邪魔をしていたものがなくなれば、控えを作って次から使う
        File.Delete(temp);
        var again = new PhotoFiles(area.Open());
        Assert.Equal(large, again.Read(photo).Data);
        Assert.False(again.CacheFailed);
        Assert.Equal([Path.GetFileNameWithoutExtension(temp)], area.Names(".apeiron/cache"));
    }

    // ---- フォルダ ----

    private static Workspace Open(TestArea area, RawFolder folder)
    {
        var workspace = area.Open();
        workspace.OpenPhotos(folder.Path);
        return workspace;
    }

    [Fact]
    public void RAWだけを共通の並び順で扱い_下位フォルダは見ない()
    {
        using var area = new TestArea();
        using var folder = new RawFolder();
        foreach (var name in new[] { "a2.arw", "A10.ARW", "b.Arw", "A10.JPG", "memo.txt" }) folder.Add(name, [1]);
        Directory.CreateDirectory(Path.Combine(folder.Path, "sub"));
        folder.Add(Path.Combine("sub", "A1.ARW"), [1]);
        var photos = Open(area, folder).Scan().Photos;
        Assert.Equal(["A10.ARW", "a2.arw", "b.Arw"], photos.Select(p => p.FileName));
    }

    [Fact]
    public void 共有フォルダ_作業フォルダの中_ない場所は開かず_前のフォルダのままにする()
    {
        using var area = new TestArea();
        var workspace = area.Open();
        var before = workspace.PhotoFolder;
        foreach (var refused in new[] { @"\\apeiron-test.invalid\share", "//apeiron-test.invalid/share",
                     area.WorkspaceFolder, area.PathOf("notes"), Path.Combine(area.Root, "none") })
            Assert.Throws<RecordException>(() => workspace.OpenPhotos(refused));
        Assert.Equal(before, workspace.PhotoFolder);
    }

    [Fact]
    public void prepareで指定したRAWのフォルダを最初に開き_写真とメモを対応付ける()
    {
        using var source = new TestArea();
        using var folder = new RawFolder();
        foreach (var name in new[] { "a.arw", "b.arw", "c.arw" }) folder.Add(name, FakeArw.Build(Large(source), 1));
        using var area = new TestArea(folder.Path);
        var contents = area.Open().Scan();
        Assert.Equal(["a.arw", "b.arw", "c.arw"], contents.Photos.Select(p => p.FileName));
        Assert.Equal(contents.Memos.Select(m => m.Fields.PhotoId), contents.Photos.Take(2).Select(p => p.Id));
        Assert.Null(contents.Photos[2].Id);
        Assert.Empty(contents.Warnings);
    }

    // ---- 画面 ----

    private sealed class Screen : IDisposable
    {
        public TestArea Area { get; } = new();
        public RawFolder Raw { get; } = new();
        public MainWindow Window { get; }
        public PhotoScreen Photos => Window.FindControl<PhotoScreen>("Photos")!;
        public PhotoView View => Photos.FindControl<PhotoView>("View")!;
        public ListBox Tiles => Photos.FindControl<ListBox>("Tiles")!;
        public ConcurrentQueue<string> Loads { get; } = [];
        public int MostHeld { get; private set; }
        public Queue<LeaveChoice> Answers { get; } = new();

        public Screen(int count, Action<Photo>? before = null, int? broken = null, Action<Photo>? after = null)
        {
            byte[][] images = [Large(Area), Large(Area, "sample-b.jpg"), Large(Area, "sample-c.jpg")];
            for (var i = 0; i < count; i++)
            {
                var data = FakeArw.Build(images[i % 3], i % 3 == 2 ? 8 : 1);
                Raw.Add($"{i:0000}.ARW", i == broken ? data[..400] : data);
            }
            Window = new MainWindow
            {
                BeforePhotoLoad = photo => { Loads.Enqueue(photo.FileName); before?.Invoke(photo); },
                AfterPhotoLoad = after is null ? null : photo => { if (photo.FileName.EndsWith(".ARW")) after(photo); },
                PickFolder = () => Task.FromResult<string?>(Raw.Path),
                AskLeave = _ => Task.FromResult(Answers.Dequeue()),
            };
            Window.OpenWorkspace(Area.WorkspaceFolder);
            Window.Show();
            Settle();
        }

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            MostHeld = Math.Max(MostHeld, Window.Enlarged.Held);
        }

        public async Task Until(Func<bool> done, string what)
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(20); await Task.Delay(5))
            {
                Settle();
                if (done()) return;
            }
            Assert.Fail($"待ち時間を過ぎました：{what}（選択 {Window.Enlarged.Current}、保持 {Window.Enlarged.Held}、"
                        + $"一覧 {Position}、読んだ順 {string.Join(" ", Loads.TakeLast(12))}）");
        }

        public async Task OpenRaw()
        {
            await Window.OpenPhotosAsync();
            Settle();
        }

        public Task Shown(int index) => Until(() => Window.Enlarged.Current is { Image: not null } now
            && now.Photo!.FileName == $"{index:0000}.ARW" && View.Image.Source == now.Image.Bitmap, $"{index} 枚目");

        public void Press(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Settle();
        }

        public string Position => Window.FindControl<TextBlock>("PhotoPosition")!.Text ?? "";

        public void Dispose()
        {
            Answers.Enqueue(LeaveChoice.Discard);
            Window.Close();
            Settle();
            Raw.Dispose();
            Area.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task 一覧から選んで前後に動き_広げて戻っても選択とスクロールが残る()
    {
        using var screen = new Screen(40);
        var before = screen.Raw.Snapshot();
        await screen.OpenRaw();
        await screen.Shown(0);
        Assert.StartsWith("1 / 40", screen.Position);
        Assert.Equal(new PixelSize(1616, 1080), ((Bitmap)screen.View.Image.Source!).PixelSize);

        for (var i = 1; i <= 20; i++) screen.Press(PhysicalKey.ArrowRight);
        await screen.Shown(20);
        Assert.Equal(270, screen.View.Image.Degrees);

        screen.Press(PhysicalKey.Enter);
        Assert.True(screen.Photos.IsWide);
        screen.Press(PhysicalKey.ArrowRight);
        screen.Press(PhysicalKey.ArrowLeft);
        var offset = screen.Tiles.Scroll!.Offset;
        Assert.True(offset.Y > 0); // 広げている間も、選んだ写真が見える所まで動いている
        screen.Press(PhysicalKey.Escape);
        Assert.False(screen.Photos.IsWide);
        Assert.Equal(offset, screen.Tiles.Scroll!.Offset);
        Assert.Equal("0020.ARW", screen.Photos.Selected!.FileName);

        // ほかの画面へ行って戻っても同じ
        await screen.Window.ShowScreenAsync(photos: false);
        screen.Settle();
        await screen.Window.ShowScreenAsync(photos: true);
        await screen.Shown(20);
        Assert.Equal(offset, screen.Tiles.Scroll!.Offset);

        await screen.Until(() => screen.Photos.Thumbnails!.Done == 40, "一覧の読み込み");
        Assert.Equal("21 / 40", screen.Position);
        Assert.True(screen.MostHeld <= EnlargedPhotos.Limit);
        Assert.Equal(before, screen.Raw.Snapshot()); // 撮影フォルダは変わらない
        Assert.Equal(3, screen.Area.Names(".apeiron/cache").Length); // 架空の画像は 3 種類
    }

    [AvaloniaTheory]
    [InlineData(0, 1)]
    [InlineData(2, 6)]
    public async Task 横位置も縦位置も_枠の中央に全体が正立して描かれる(int index, int orientation)
    {
        using var screen = new Screen(3);
        // 左上だけが白い画像。正しい向きで描けていれば、白い角の位置が回転に合う
        using var drawn = new SkiaSharp.SKBitmap(1616, 1080);
        drawn.Erase(SkiaSharp.SKColors.Navy);
        using (var canvas = new SkiaSharp.SKCanvas(drawn))
            canvas.DrawRect(0, 0, 400, 270, new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White });
        var jpeg = SkiaSharp.SKImage.FromBitmap(drawn).Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 95).ToArray();
        screen.Raw.Add($"{index:0000}.ARW", FakeArw.Build(jpeg, orientation));
        await screen.OpenRaw();
        for (var i = 0; i < index; i++) screen.Press(PhysicalKey.ArrowRight);
        await screen.Shown(index);

        var place = screen.View.Image.Placement;
        var bounds = screen.View.Image.Bounds;
        Assert.Equal(orientation == 6 ? 1080 / 1616.0 : 1616 / 1080.0, place.Width / place.Height, 2);
        Assert.True(place.Width >= bounds.Width - 1 || place.Height >= bounds.Height - 1);
        Assert.Equal(bounds.Width / 2, place.Center.X, 1);
        Assert.Equal(bounds.Height / 2, place.Center.Y, 1);

        using var frame = screen.Window.CaptureRenderedFrame()!;
        using var saved = new MemoryStream();
        frame.Save(saved, new PngBitmapEncoderOptions());
        using var pixels = SkiaSharp.SKBitmap.Decode(saved.ToArray());
        var origin = screen.View.Image.TranslatePoint(place.Position, screen.Window)!.Value;
        bool White(double x, double y) => pixels.GetPixel((int)(origin.X + place.Width * x),
            (int)(origin.Y + place.Height * y)).Red > 200;
        var corners = new[] { White(.1, .1), White(.9, .1), White(.9, .9), White(.1, .9) };
        Assert.Equal(orientation == 6 ? [false, true, false, false] : [true, false, false, false], corners);
        Assert.False(White(.5, .5));
    }

    [AvaloniaFact]
    public async Task 壊れた1枚だけにエラーが出て_次の写真へ進める()
    {
        using var screen = new Screen(5, broken: 1);
        await screen.OpenRaw();
        await screen.Shown(0);
        screen.Press(PhysicalKey.ArrowRight);
        await screen.Until(() => screen.View.Text.Contains("表示できません"), "エラーの表示");
        Assert.Null(screen.View.Image.Source);
        screen.Press(PhysicalKey.ArrowRight);
        await screen.Shown(2);
        Assert.Equal("", screen.View.Text);
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 5, "一覧の読み込み");
        Assert.Equal([false, true, false, false, false],
            screen.Photos.Thumbnails!.Tiles.Select(t => t.State == "表示できません"));
    }

    private static void Replace(Screen screen, string name, byte[] data)
    {
        screen.Raw.Add(name, data);
        File.SetLastWriteTimeUtc(Path.Combine(screen.Raw.Path, name), DateTime.UtcNow.AddMinutes(1));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 同じフォルダを開き直すと_差し替えた写真を一覧でも拡大でも読み直す(bool wasBroken)
    {
        using var screen = new Screen(3, broken: wasBroken ? 0 : null);
        await screen.OpenRaw();
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 3 && screen.Window.Enlarged.Held >= (wasBroken ? 2 : 3)
            && !screen.Window.Enlarged.IsBusy, "最初の読み込み");
        // 選んでいる写真と、先に読んである次の写真を差し替える
        foreach (var name in new[] { "0000.ARW", "0001.ARW" })
            Replace(screen, name, FakeArw.Build(Large(screen.Area, "sample-c.jpg"), 8));
        screen.Loads.Clear();
        await screen.OpenRaw();
        await screen.Shown(0);
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 3, "開き直した一覧");
        Assert.Equal(270, screen.View.Image.Degrees);
        Assert.Equal([270, 270, 270], screen.Photos.Thumbnails!.Tiles.Select(t => t.Degrees));
        Assert.All(screen.Photos.Thumbnails.Tiles, t => Assert.NotNull(t.Image));
        screen.Press(PhysicalKey.ArrowRight);
        await screen.Shown(1);
        Assert.Equal(270, screen.View.Image.Degrees);
        Assert.Equal(2, screen.Loads.Count(n => n == "0001.ARW")); // 一覧と拡大で 1 回ずつ
    }

    [AvaloniaFact]
    public async Task 差し替え前の読み込みが遅れて終わっても_新しい写真のままにする()
    {
        using var gate = new ManualResetEventSlim();
        var old = 0;
        // 最初の読み込みだけを、差し替え前の中身を読み終えた所で止める
        using var screen = new Screen(1, after: _ => { if (Interlocked.Increment(ref old) == 1) gate.Wait(); });
        await screen.OpenRaw();
        await screen.Until(() => Volatile.Read(ref old) >= 1, "差し替え前の読み込み");
        Replace(screen, "0000.ARW", FakeArw.Build(Large(screen.Area, "sample-c.jpg"), 8));
        await screen.OpenRaw();
        await screen.Shown(0);
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 1, "開き直した一覧");
        var shown = screen.View.Image.Source;
        gate.Set();
        await screen.Until(() => screen.Window.Enlarged.Held == 1, "遅れた読み込みの終わり");
        Assert.Same(shown, screen.View.Image.Source);
        Assert.Equal(270, screen.View.Image.Degrees);
        Assert.Equal(270, screen.Photos.Thumbnails!.Tiles[0].Degrees);
    }

    [AvaloniaFact]
    public async Task 読めなかった写真は_変わっていなくても開き直せば読み直す()
    {
        var fail = true;
        using var screen = new Screen(1, p =>
        {
            if (Volatile.Read(ref fail) && p.FileName == "0000.ARW") throw new IOException("読めない");
        });
        await screen.OpenRaw();
        await screen.Until(() => screen.View.Text.Contains("表示できません")
            && screen.Photos.Thumbnails!.Done == 1, "エラーの表示");
        Volatile.Write(ref fail, false);
        await screen.OpenRaw();
        await screen.Shown(0);
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 1, "開き直した一覧");
        Assert.Equal("", screen.Photos.Thumbnails!.Tiles[0].State);
    }

    [AvaloniaFact]
    public async Task 代用画像でも_壊れた1枚だけにエラーが出る()
    {
        using var screen = new Screen(0);
        var folder = Path.Combine(screen.Area.Root, "avalonia");
        File.Copy(Path.Combine(folder, "faults", "broken.jpg"), Path.Combine(folder, "photos", "sample-b2.jpg"));
        screen.Window.OpenWorkspace(screen.Area.WorkspaceFolder);
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 4, "一覧の読み込み");
        Assert.Equal(["sample-a", "sample-b", "sample-b2 表示できません", "sample-c"],
            screen.Photos.Thumbnails!.Tiles.Select(t => t.ToString()));
    }

    [AvaloniaFact]
    public async Task 遅れて届いた前の画像で_新しい選択を上書きしない()
    {
        using var gate = new ManualResetEventSlim();
        using var screen = new Screen(12, photo => { if (photo.FileName == "0000.ARW") gate.Wait(); });
        await screen.OpenRaw();
        Assert.Equal("読み込み中", screen.View.Text);
        for (var i = 0; i < 9; i++) screen.Press(PhysicalKey.ArrowRight);
        await screen.Shown(9);
        var shown = screen.View.Image.Source;
        gate.Set();
        await screen.Until(() => screen.Photos.Thumbnails!.Done == 12, "一覧の読み込み");
        Assert.Same(shown, screen.View.Image.Source);
        Assert.Equal("0009.ARW", screen.Photos.Selected!.FileName);
        Assert.True(screen.MostHeld <= EnlargedPhotos.Limit);
    }

    [AvaloniaFact]
    public async Task 読み込みが遅くても素早く送れ_画像は5枚までに収まり_最後の選択が出る()
    {
        using var screen = new Screen(60, _ => Thread.Sleep(30));
        await screen.OpenRaw();
        for (var i = 0; i < 59; i++)
        {
            screen.Press(PhysicalKey.ArrowRight);
            // 前の写真の画像を、新しい選択の画像として見せない
            var now = screen.Window.Enlarged.Current;
            Assert.Equal($"{i + 1:0000}.ARW", now.Photo!.FileName);
            Assert.Same(now.Image?.Bitmap, screen.View.Image.Source);
            await Task.Delay(5);
        }
        await screen.Shown(59);
        Assert.InRange(screen.MostHeld, 1, EnlargedPhotos.Limit);
    }

    [AvaloniaFact]
    public async Task 一覧は見えている範囲から読み_全部を待たずに操作できる()
    {
        using var gate = new SemaphoreSlim(0);
        using var screen = new Screen(200, _ => gate.Wait());
        await screen.OpenRaw();
        await screen.Until(() => screen.Loads.Contains("0000.ARW"), "選んだ写真の読み込みの開始");
        Assert.Equal(["0000.ARW"], screen.Loads.Where(n => n.EndsWith(".ARW"))); // 一覧の画像より先に読む
        screen.Tiles.Scroll!.Offset = new Vector(0, 160 * 30);
        screen.Settle();
        while (screen.Loads.TryDequeue(out _)) { }
        gate.Release(8);
        await screen.Until(() => screen.Loads.Count >= 6, "読み込みの開始");
        var columns = (int)(screen.Tiles.Scroll.Viewport.Width / 176);
        // 拡大する 1 枚とその前後のほかは、いま見えている行から読む
        var tiles = screen.Loads.Where(n => n.EndsWith(".ARW")).Select(n => int.Parse(n[..4])).Where(i => i > 2).ToList();
        Assert.NotEmpty(tiles);
        Assert.All(tiles, i => Assert.InRange(i, 30 * columns, 36 * columns));
        screen.Tiles.SelectedIndex = 150;
        screen.Settle();
        Assert.StartsWith("151 / 200", screen.Position);
        gate.Release(1000);
        await screen.Shown(150);
    }

    [AvaloniaFact]
    public async Task 編集中にフォルダや画面を変えるときは確認し_キャンセルなら内容を残す()
    {
        using var screen = new Screen(3);
        await screen.Window.ShowScreenAsync(photos: false);
        var editor = screen.Window.FindControl<TextBox>("Editor")!;
        editor.Text += "追記";
        screen.Settle();
        screen.Answers.Enqueue(LeaveChoice.Cancel);
        await screen.Window.ShowScreenAsync(photos: true);
        Assert.False(screen.Window.ShowsPhotos);
        screen.Answers.Enqueue(LeaveChoice.Cancel);
        await screen.OpenRaw();
        Assert.Equal("窓のひかり\n追記", editor.Text);

        screen.Answers.Enqueue(LeaveChoice.Discard);
        await screen.Window.ShowScreenAsync(photos: true);
        Assert.True(screen.Window.ShowsPhotos);
        Assert.False(screen.Window.Session!.IsDirty);
        Assert.Equal("窓のひかり\n", editor.Text);

        await screen.Window.ShowScreenAsync(photos: false);
        editor.Text += "追記";
        screen.Settle();
        screen.Answers.Enqueue(LeaveChoice.Discard);
        await screen.OpenRaw(); // 尋ねるのは 1 回だけ
        Assert.Empty(screen.Answers);
        Assert.Equal("", editor.Text); // RAW にはメモがない
        await screen.Shown(0);
    }
}
