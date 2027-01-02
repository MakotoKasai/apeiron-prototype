using Apeiron.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Apeiron.App;

/// <summary>左の一覧の 1 行。写真とメモの組か、ノート。メモのない写真では Record が null。</summary>
public sealed record Entry(string Title, string Detail, Photo? Photo, RecordFile? Record)
{
    public override string ToString() => $"{Title} {Detail}"; // 読み上げと自動操作での名前
}

/// <summary>
/// 写真の画面と、撮影メモ・ノートの画面（一覧・編集欄・写真かプレビュー）を切り替える窓。
/// 編集の対象は常に 1 件だけで、切り替える前と閉じる前に <see cref="CanLeaveAsync"/> を必ず通す。
/// </summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _previewTimer;
    private readonly EnlargedPhotos _enlarged;
    private readonly LinkCompletion _links;
    private readonly InlineDisplay _inline;
    private Workspace? _workspace;
    private PhotoFiles? _photoFiles;
    private IReadOnlyList<Photo> _photos = [];
    private Entry? _current;
    private IReadOnlyList<Entry> _entries = [];
    private WorkspaceContents? _unindexed; // 索引を更新できなかったときだけ、最後に読んだ正本の中身
    private string? _term;        // 絞り込んでいる検索語。null ならすべて出す
    private bool _loading;        // 画面の側から一覧の選択を書き換えている間
    private bool _leaving;        // 保存・破棄・キャンセルを尋ねている間
    private bool _closeConfirmed;

    /// <summary>開いているメモかノート。メモのない写真では null。</summary>
    internal EditSession? Session { get; private set; }

    /// <summary>試験で、保存の途中に失敗や外部の変更を割り込ませる。通常は null。</summary>
    internal Action<SavePoint>? SaveCheckpoint { get; init; }

    /// <summary>試験で、確認の画面の代わりに答える。</summary>
    internal Func<string, Task<LeaveChoice>> AskLeave { get; init; }
    internal Func<string, Task> Notify { get; init; }

    /// <summary>試験で、写真を読む前に遅れや失敗を割り込ませる。別のスレッドから呼ぶ。通常は null。</summary>
    internal Action<Photo>? BeforePhotoLoad { get; init; }

    /// <summary>試験で、読み終えた画像が画面に届くのを遅らせる。別のスレッドから呼ぶ。通常は null。</summary>
    internal Action<Photo>? AfterPhotoLoad { get; init; }

    /// <summary>試験で、フォルダを選ぶ画面の代わりに答える。</summary>
    internal Func<Task<string?>> PickFolder { get; set; }

    internal EnlargedPhotos Enlarged => _enlarged;
    internal bool ShowsPhotos => Photos.IsVisible;

    /// <summary>キーを受け取った。処理を始める前に呼ぶ。測定だけが使う。</summary>
    internal event Action<Key>? KeyReceived;

    public MainWindow() : this(EnlargedPhotos.DefaultPrefetch) { }

    /// <param name="prefetch">前後に先読みする枚数。標準と違う値は、測定だけで使う。</param>
    internal MainWindow(int prefetch)
    {
        InitializeComponent();
        _enlarged = new EnlargedPhotos(photo => LoadPhoto(photo, null), prefetch);
        _enlarged.Changed += () =>
        {
            Photos.Show(Photos.IsVisible ? _enlarged.Current : new EnlargedState(null, null, null));
            RecordPhoto.Show(Records.IsVisible ? _enlarged.Current : new EnlargedState(null, null, null));
            ShowPosition();
            if (!_enlarged.IsBusy) Photos.Thumbnails?.Pump();
        };
        Photos.SelectionChanged += SelectEnlarged;
        Photos.Progressed += ShowPosition;
        PickFolder = PickFolderAsync;
        PhotosButton.Click += (_, _) => _ = ShowScreenAsync(photos: true);
        RecordsButton.Click += (_, _) => _ = ShowScreenAsync(photos: false);
        OpenPhotosButton.Click += (_, _) => _ = OpenPhotosAsync();
        // 一覧やボタンより先に受け取る。文字を入力する画面では何もしない
        AddHandler(KeyDownEvent, (_, e) =>
        {
            KeyReceived?.Invoke(e.Key);
            if (Photos.IsVisible && e.KeyModifiers == KeyModifiers.None && Photos.HandleKey(e.Key)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AskLeave = name => ChoiceDialog.AskLeaveAsync(this, name);
        Notify = message => ChoiceDialog.NotifyAsync(this, message);

        // 改行は LF で持ち、保存するときに元のファイルの改行へ戻す
        Editor.NewLine = "\n";
        _links = new LinkCompletion(Editor, LinkPanel, LinkChoices, () => _entries
            .Where(e => e.Record is { Kind: RecordKind.Note } && e.Record != _current?.Record)
            .Select(e => e.Record!.Name));
        Editor.TextChanged += (_, _) => { if (!IsInline) OnEdited(); };
        _inline = InlineDisplay.Attach(InlineEditor, () => _workspace!.Previews);
        InlineEditor.TextChanged += (_, _) => { if (IsInline) OnEdited(); };
        InlineToggle.IsCheckedChanged += (_, _) => ShowInline(Session?.Text ?? "");
        Entries.SelectionChanged += (_, _) => _ = SwitchAsync();
        SaveButton.Click += (_, _) => Save();
        SearchButton.Click += (_, _) => Search(SearchBox.Text);
        ClearSearchButton.Click += (_, _) => Search(null);
        // 変換の確定に使った Enter は、ここには別のキーとして届くので検索を始めない
        SearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Search(SearchBox.Text);
            else if (e.Key == Key.Escape) Search(null);
        };
        KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.S, KeyModifiers.Control), Command = new SaveCommand(this),
        });
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _previewTimer.Tick += (_, _) => ShowPreview();
        // Avalonia は最後に加えた処理の戻り値だけを使うので、IME に答えを返す再変換を最後にする
        ImeClause.Attach(this, Editor, ShowComposition);
        ImeReconversion.Attach(this, Editor);
        SetScreen(photos: true);
        ShowState("");
    }

    public void OpenWorkspace(string folder)
    {
        try
        {
            _workspace = Workspace.Open(folder);
            _photoFiles = new PhotoFiles(_workspace);
            ReloadEntries(selectFirst: true);
        }
        catch (Exception error) when (error is RecordException or ArgumentException or IOException)
        {
            ShowState(error is RecordException ? error.Message : "試験データの場所を読み取れません");
        }
    }

    // ---- 画面とフォルダの切り替え ----

    /// <summary>写真の画面と、撮影メモ・ノートの画面を切り替える。未保存なら先に尋ねる。</summary>
    internal async Task ShowScreenAsync(bool photos)
    {
        if (_leaving || photos == Photos.IsVisible || !await CanLeaveAsync()) return;
        // 破棄を選んだときに、戻っても編集前の内容が出るようにする
        if (Session?.IsDirty == true && _current is { } entry) Load(entry);
        SetScreen(photos);
    }

    private void SetScreen(bool photos)
    {
        Photos.IsVisible = photos;
        Records.IsVisible = !photos;
        PhotosButton.FontWeight = photos ? FontWeight.Bold : FontWeight.Normal;
        RecordsButton.FontWeight = photos ? FontWeight.Normal : FontWeight.Bold;
        DirtyState.IsVisible = SaveButton.IsVisible = !photos;
        SelectEnlarged();
        if (photos) Dispatcher.UIThread.Post(Photos.FocusSelected, DispatcherPriority.Loaded);
    }

    /// <summary>出ている画面で選んでいる写真を、拡大する対象にする。</summary>
    private void SelectEnlarged() =>
        _enlarged.Select(_photos, Photos.IsVisible ? Photos.Selected : _current?.Photo);

    private async Task<string?> PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = "写真のフォルダを開く（読み取り専用）" });
        return folders is [var folder, ..] ? folder.TryGetLocalPath() ?? "" : null;
    }

    /// <summary>選んだフォルダを開く。開けなければ、前の写真を出したままにする。</summary>
    /// <returns>開けなかった理由。開けたら null。場所や写真の名前は含まない。</returns>
    internal async Task<string?> OpenPhotosAsync()
    {
        if (_workspace is null || _leaving || await PickFolder() is not { } folder || !await CanLeaveAsync())
            return "フォルダを開く操作が取り消されました";
        try
        {
            if (folder == "") throw new RecordException("この場所は開けません。この PC の中のフォルダを指定してください");
            _workspace.OpenPhotos(folder);
        }
        catch (Exception error) when (error is RecordException or ArgumentException or IOException)
        {
            var reason = error is RecordException ? error.Message : "写真のフォルダを開けません";
            ShowState(reason);
            return reason;
        }
        _current = null;
        Session = null;
        Search(null);
        ReloadEntries(selectFirst: true, reopened: true);
        if (_current is null) Load(new Entry("", "", null, null));
        SetScreen(photos: true);
        ShowState(_photos.Count == 0 ? "このフォルダの直下に RAW（.arw）がありません" : "");
        return null;
    }

    // ---- 一覧 ----

    /// <summary>正本を読み直し、索引と一覧を作り直す。編集中の内容には触れない。</summary>
    /// <param name="reopened">作者がフォルダを開き直した。変わっていない写真も、一覧の画像を読み直す。</param>
    private void ReloadEntries(bool selectFirst = false, bool reopened = false)
    {
        var contents = _workspace!.Scan();
        var warnings = contents.Warnings.ToList();
        var index = new RecordIndex(_workspace);
        Func<string, IReadOnlyList<RecordFile>> memosOf = index.MemosOf;
        try
        {
            index.Rebuild(contents);
            _unindexed = null;
        }
        catch (RecordException error)
        {
            // 索引がなくても正本から読めるので、編集は続けられる
            warnings.Add(error.Message);
            _unindexed = contents;
            memosOf = id => contents.Memos.Where(m => m.Fields.PhotoId == id)
                .Select(m => m.File).ToList();
        }

        var entries = new List<Entry>();
        foreach (var photo in contents.Photos)
        {
            var memos = photo.Id is null ? [] : memosOf(photo.Id);
            if (memos.Count == 0)
                entries.Add(new Entry(photo.DisplayName, "メモなし", photo, null));
            entries.AddRange(memos.Select((memo, i) => new Entry(photo.DisplayName,
                $"メモ{(memos.Count > 1 ? $" {i + 1}/{memos.Count}" : "あり")}",
                photo, memo)));
        }
        entries.AddRange(contents.Notes.Select(n => new Entry("ノート", n.Name, null, n)));

        _entries = entries;
        _current = entries.FirstOrDefault(e => _current is not null && IsSame(e, _current));
        ShowEntries();
        Warnings.Text = string.Join("\n", warnings);
        WarningPanel.IsVisible = warnings.Count > 0;
        if (reopened || Photos.Thumbnails is null || !_photos.SequenceEqual(contents.Photos))
        {
            _photos = contents.Photos;
            Photos.SetPhotos(_photos, LoadPhoto, () => _enlarged.IsBusy);
            _enlarged.ForgetFailures();
            SelectEnlarged();
        }
        if (selectFirst && Entries.ItemCount > 0) Entries.SelectedIndex = 0;
    }

    // ---- 検索 ----

    /// <summary>開いている写真のフォルダのメモを、保存済みの本文で絞り込む。空なら元の一覧に戻す。</summary>
    internal void Search(string? term)
    {
        _term = string.IsNullOrWhiteSpace(term) ? null : term.Trim();
        if (_term is null) SearchBox.Text = "";
        if (_workspace is not null) ShowEntries();
    }

    private void ShowEntries()
    {
        var shown = _entries;
        ClearSearchButton.IsVisible = _term is not null;
        SearchState.Text = "";
        if (_term is not null)
        {
            try
            {
                // 索引を更新できなかったら、古い索引は使わず、一覧と同じ時点の保存済みの本文を直接探す
                var found = (_unindexed is { } contents
                    ? contents.Memos.Where(m => m.Body.Contains(_term, StringComparison.Ordinal)).Select(m => m.File)
                    : new RecordIndex(_workspace!).Search(_term)).ToHashSet();
                // 写真のないメモは一覧にないので、結果にも出ない
                shown = _entries.Where(e => e.Photo is not null && e.Record is { } r && found.Contains(r)).ToList();
                SearchState.Text = $"「{_term}」{shown.Count} 件";
            }
            catch (RecordException error)
            {
                shown = [];
                SearchState.Text = error.Message;
            }
        }
        _loading = true;
        Entries.ItemsSource = shown;
        Entries.SelectedItem = _current; // 結果になければ、編集欄はそのままで、どの行も選ばない
        _loading = false;
    }

    /// <summary>同じ行かどうか。写真は場所だけで比べ、差し替えられても同じ行とみなす。</summary>
    private static bool IsSame(Entry a, Entry b) => a.Photo?.Path == b.Photo?.Path && a.Record == b.Record;

    private async Task SwitchAsync()
    {
        if (_loading || _leaving || Entries.SelectedItem is not Entry next || next == _current) return;
        // 答えが出るまでは元の行を選んだままにし、一覧と編集欄の食い違いを見せない
        Select(_current);
        if (!await CanLeaveAsync()) return;
        next = ((IEnumerable<Entry>)Entries.ItemsSource!).FirstOrDefault(
            e => IsSame(e, next)) ?? next;
        Select(next);
        Load(next);
    }

    private void Select(Entry? entry)
    {
        _loading = true;
        Entries.SelectedItem = entry;
        _loading = false;
    }

    // ---- 表示 ----

    private void Load(Entry entry, string message = "")
    {
        _previewTimer.Stop();
        _current = entry;
        Session = null;
        if (entry.Record is { } file)
        {
            try { Session = new EditSession(_workspace!, file, SaveCheckpoint); }
            catch (RecordException error)
            {
                message = $"{message} {file.RelativePath} を開けません。{error.Message}".Trim();
            }
        }
        ShowInline(Session?.Text ?? "");
        Editor.IsReadOnly = Session is null;
        Editor.PlaceholderText = entry.Record is null ? "この写真にはメモがありません" : null;
        EditorLabel.Text = entry.Record switch
        {
            null => "撮影メモ",
            { Kind: RecordKind.Memo } memo => $"撮影メモの本文　{memo.RelativePath}",
            { } note => $"ノートの原文　{note.RelativePath}",
        };
        PhotoPanel.IsVisible = entry.Photo is not null;
        PreviewPanel.IsVisible = entry.Photo is null;
        OriginalPanel.IsVisible = Session?.Document.Memo is not null;
        Original.Text = Session?.Document.Memo?.Original.TrimEnd('\n');
        SelectEnlarged();
        _links.Close();
        _links.IsEnabled = Session?.File.Kind == RecordKind.Note;
        Preview.Children.Clear(); // 開き直したときは、画像も読み直す
        if (entry.Photo is null) ShowPreview();
        ShowState(message);
    }

    /// <summary>試作の編集欄（<see cref="InlineDisplay"/>）を使っているか。ノートだけで使う。</summary>
    private bool IsInline => InlinePanel.IsVisible;

    private string EditorText => IsInline ? InlineDisplay.TextOf(InlineEditor) : Editor.Text ?? "";

    /// <summary>標準の編集欄と試作の編集欄を切り替える。元に戻す履歴は引き継がない。</summary>
    private void ShowInline(string text)
    {
        InlineToggle.IsVisible = Session?.File.Kind == RecordKind.Note;
        InlinePanel.IsVisible = InlineToggle.IsVisible && InlineToggle.IsChecked == true;
        Editor.IsVisible = !IsInline;
        _links.Close();
        SetEditorText(text);
        // 本文が同じだと編集欄は置き換わらず、前の原稿の履歴が残る。無効にすると、取り消しもやり直しも消える
        Editor.IsUndoEnabled = false;
        Editor.IsUndoEnabled = true;
        InlineEditor.Document.UndoStack.ClearAll();
        if (IsInline) _inline.Forget(); // 開き直したときは、画像も読み直す
        else InlineEditor.Clear();
    }

    private void SetEditorText(string text)
    {
        if (IsInline)
        {
            if (EditorText == text) return;
            InlineEditor.Text = text;
            InlineEditor.Document.UndoStack.ClearAll();
            return;
        }
        var caret = Editor.CaretIndex;
        if (Editor.Text != text) Editor.Text = text; // 置き換えると元に戻す履歴も消える
        Editor.CaretIndex = Math.Min(caret, text.Length);
    }

    /// <summary>写真を読んで画像にする。画面とは別のスレッドで動く。</summary>
    private DecodedPhoto LoadPhoto(Photo photo, int? width)
    {
        BeforePhotoLoad?.Invoke(photo);
        var image = PhotoLoader.Decode(_photoFiles!.Read(photo), width);
        AfterPhotoLoad?.Invoke(photo);
        return image;
    }

    private void ShowPosition() => PhotoPosition.Text = !Photos.IsVisible ? "" : Photos.Position
        + (_photoFiles?.CacheFailed == true ? "　画像の控えを作れません（表示はできます）" : "");

    private void ShowPreview()
    {
        _previewTimer.Stop();
        NotePreview.Render(Preview, Session?.Text ?? "", _workspace!.Previews, "notes");
    }

    private void ShowState(string message)
    {
        var dirty = Session?.IsDirty == true;
        DirtyState.Text = Session is null ? "" : dirty ? "● 未保存" : "保存済み";
        DirtyState.Foreground = dirty ? Brushes.Firebrick : Brushes.DarkGreen;
        SaveButton.IsEnabled = dirty;
        Message.Text = message;
    }

    /// <summary>技術検証用。IME から受け取った内容を下に出し、実機で何が届いたかを確かめられるようにする。</summary>
    private void ShowComposition(Composition? composition) => ImeState.Text = (Composition = composition) switch
    {
        null => "",
        { Length: > 0 } c => $"変換中 {c.Text.Length} 文字　操作中の文節：{c.Start + 1}〜{c.Start + c.Length} 文字目",
        { HasAttributes: true } c => $"変換中 {c.Text.Length} 文字　操作中の文節：なし",
        { } c => $"変換中 {c.Text.Length} 文字　文節の情報を取得できません",
    };

    // ---- 測定（Measurement）だけが使う操作 ----

    internal int PhotoCount => _photos.Count;

    /// <summary>IME から受け取った、変換中の文字と操作中の文節。</summary>
    internal Composition? Composition { get; private set; }

    /// <summary>ノートを、保存済みの内容で開き直す。編集中の内容は捨てる。なければ false。</summary>
    internal bool OpenNote(string name)
    {
        if (_entries.FirstOrDefault(e => e.Record is { Kind: RecordKind.Note } r && r.Name == name) is not { } entry)
            return false;
        Select(entry);
        Load(entry);
        return Session is not null;
    }

    /// <summary>出ている写真がすべて、指定したフォルダの直下にある。</summary>
    internal bool ShowsPhotosOf(string folder) => _photos.All(p => string.Equals(Path.GetDirectoryName(p.Path),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    /// <summary>画面に出さない写真を 1 枚読む。終わりまで行ったら先頭に戻る。別のスレッドから呼ぶ。</summary>
    internal void LoadUnseen(int number)
    {
        try { LoadPhoto(_photos[number % _photos.Count], null).Dispose(); }
        catch (Exception error) when (PhotoLoader.IsReadFailure(error)) { } // 読めない写真は飛ばす
    }

    internal byte[] ReadJpeg(int index) => _photoFiles!.Read(_photos[index]).Data;

    /// <summary>
    /// 架空のメモを、開いているフォルダの先頭の写真と並べて編集欄に出す。打った文は保存しない。
    /// もう一度呼ぶと、保存済みの内容に戻る。
    /// </summary>
    internal void OpenForTyping()
    {
        var memo = _workspace!.Scan().Memos.FirstOrDefault()
                   ?? throw new MeasureException("測定に使う架空のメモがありません");
        Load(new Entry("", "", _photos.FirstOrDefault(), memo.File));
        Editor.Focus();
    }

    /// <summary>10 万件の検索の結果を、通常の検索と同じ一覧に出す。</summary>
    internal void ShowFound(string term, IReadOnlyList<Entry> found)
    {
        SearchBox.Text = term;
        SearchState.Text = $"「{term}」{found.Count} 件";
        _loading = true;
        Entries.ItemsSource = found;
        _loading = false;
    }

    /// <summary>測定で打った文が残っていても、尋ねずに閉じられるようにする。保存はしない。</summary>
    internal void AllowClose() => _closeConfirmed = true;

    internal void ShowNotice(string message) => ShowState(message);

    // ---- 編集と保存 ----

    private void OnEdited()
    {
        // 画面の側から入れた内容の通知は後から届くので、フラグではなく中身で見分ける
        if (Session is null || Session.Text == EditorText) return;
        Session.Text = EditorText;
        ShowState("");
        if (Session.File.Kind != RecordKind.Note) return;
        if (!IsInline) _links.Update();
        _previewTimer.Start(); // 動いていれば始め直さない。打ち続けている間も、プレビューが追い付く
    }

    /// <summary>手動保存。競合したときは編集内容を別のファイルに残し、外部の変更を読み直す。</summary>
    internal SaveResult? Save()
    {
        if (Session is not { } session) return null;
        session.Text = EditorText;
        var result = session.Save();
        switch (result.Status)
        {
            case SaveStatus.Failed:
                ShowState(result.Message);
                return result;
            case SaveStatus.Conflict:
                ReloadEntries();
                if (_current is { } entry) Load(entry, result.Message);
                else Load(new Entry("", "", null, null), result.Message);
                break;
            default:
                SetEditorText(session.Text);
                ReloadEntries();
                ShowState(result.Message);
                break;
        }
        return result;
    }

    /// <summary>未保存なら保存・破棄・キャンセルを尋ね、離れてよいときだけ true を返す。</summary>
    private async Task<bool> CanLeaveAsync()
    {
        if (Session is not { IsDirty: true } session) return true;
        _leaving = true;
        try
        {
            switch (await AskLeave(session.File.RelativePath))
            {
                case LeaveChoice.Discard:
                    return true;
                case LeaveChoice.Save:
                    var result = Save()!;
                    if (result.Status is SaveStatus.Conflict or SaveStatus.Failed)
                        await Notify(result.Message);
                    return result.Status != SaveStatus.Failed;
                default:
                    return false;
            }
        }
        finally
        {
            _leaving = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _enlarged.Dispose();
        Photos.Thumbnails?.Dispose();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closeConfirmed && Session?.IsDirty == true)
        {
            e.Cancel = true;
            if (!_leaving) _ = CloseAfterConfirmAsync();
        }
        base.OnClosing(e);
    }

    private async Task CloseAfterConfirmAsync()
    {
        if (!await CanLeaveAsync()) return;
        _closeConfirmed = true;
        Close();
    }

    private sealed class SaveCommand(MainWindow window) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => window.Save();
    }
}
