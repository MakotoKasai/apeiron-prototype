using Apeiron.Core;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace Apeiron.App;

/// <summary>左の一覧の 1 行。写真とメモの組か、ノート。メモのない写真では Record が null。</summary>
public sealed record Entry(string Title, string Detail, Photo? Photo, RecordFile? Record)
{
    public override string ToString() => $"{Title} {Detail}"; // 読み上げと自動操作での名前
}

/// <summary>
/// 一覧・編集欄・写真かプレビューを並べた 1 つの画面。編集の対象は常に 1 件だけで、
/// 切り替える前と閉じる前に <see cref="CanLeaveAsync"/> を必ず通す。
/// </summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _previewTimer;
    private Workspace? _workspace;
    private Entry? _current;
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

    public MainWindow()
    {
        InitializeComponent();
        AskLeave = name => ChoiceDialog.AskLeaveAsync(this, name);
        Notify = message => ChoiceDialog.NotifyAsync(this, message);

        // 改行は LF で持ち、保存するときに元のファイルの改行へ戻す
        Editor.NewLine = "\n";
        Editor.TextChanged += (_, _) => OnEdited();
        Entries.SelectionChanged += (_, _) => _ = SwitchAsync();
        SaveButton.Click += (_, _) => Save();
        KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.S, KeyModifiers.Control), Command = new SaveCommand(this),
        });
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _previewTimer.Tick += (_, _) => ShowPreview();
        // Avalonia は最後に加えた処理の戻り値だけを使うので、IME に答えを返す再変換を最後にする
        ImeClause.Attach(this, Editor, ShowComposition);
        ImeReconversion.Attach(this, Editor);
        ShowState("");
    }

    public void OpenWorkspace(string folder)
    {
        try
        {
            _workspace = Workspace.Open(folder);
            ReloadEntries(selectFirst: true);
        }
        catch (Exception error) when (error is RecordException or ArgumentException or IOException)
        {
            ShowState(error is RecordException ? error.Message : "試験データの場所を読み取れません");
        }
    }

    // ---- 一覧 ----

    /// <summary>正本を読み直し、索引と一覧を作り直す。編集中の内容には触れない。</summary>
    private void ReloadEntries(bool selectFirst = false)
    {
        var contents = _workspace!.Scan();
        var warnings = contents.Warnings.ToList();
        var index = new RecordIndex(_workspace);
        Func<string, IReadOnlyList<RecordFile>> memosOf = index.MemosOf;
        try
        {
            index.Rebuild(contents);
        }
        catch (RecordException error)
        {
            // 索引がなくても正本から読めるので、編集は続けられる
            warnings.Add(error.Message);
            memosOf = id => contents.Memos.Where(m => m.Fields.PhotoId == id)
                .Select(m => m.File).ToList();
        }

        var entries = new List<Entry>();
        foreach (var (photo, number) in contents.Photos.Select((p, i) => (p, i)))
        {
            var title = number < 26 ? $"写真 {(char)('A' + number)}" : $"写真 {number + 1}";
            var memos = photo.Id is null ? [] : memosOf(photo.Id);
            if (memos.Count == 0)
                entries.Add(new Entry(title, $"{photo.FileName}・メモなし", photo, null));
            entries.AddRange(memos.Select((memo, i) => new Entry(title,
                $"{photo.FileName}・メモ{(memos.Count > 1 ? $" {i + 1}/{memos.Count}" : "あり")}",
                photo, memo)));
        }
        entries.AddRange(contents.Notes.Select(n => new Entry("ノート", n.Name, null, n)));

        _loading = true;
        Entries.ItemsSource = entries;
        Entries.SelectedItem = _current = entries.FirstOrDefault(
            e => _current is not null && e.Photo == _current.Photo && e.Record == _current.Record);
        _loading = false;
        Warnings.Text = string.Join("\n", warnings);
        WarningPanel.IsVisible = warnings.Count > 0;
        if (selectFirst && entries.Count > 0) Entries.SelectedIndex = 0;
    }

    private async Task SwitchAsync()
    {
        if (_loading || _leaving || Entries.SelectedItem is not Entry next || next == _current) return;
        // 答えが出るまでは元の行を選んだままにし、一覧と編集欄の食い違いを見せない
        Select(_current);
        if (!await CanLeaveAsync()) return;
        next = ((IEnumerable<Entry>)Entries.ItemsSource!).FirstOrDefault(
            e => e.Photo == next.Photo && e.Record == next.Record) ?? next;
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
        SetEditorText(Session?.Text ?? "");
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
        if (entry.Photo is not null) ShowPhoto(entry.Photo);
        else ShowPreview();
        ShowState(message);
    }

    private void SetEditorText(string text)
    {
        var caret = Editor.CaretIndex;
        if (Editor.Text != text) Editor.Text = text; // 置き換えると元に戻す履歴も消える
        Editor.CaretIndex = Math.Min(caret, text.Length);
    }

    private void ShowPhoto(Photo photo)
    {
        (PhotoImage.Source as IDisposable)?.Dispose();
        PhotoImage.Source = null;
        PhotoError.Text = "";
        try
        {
            var (bitmap, degrees) = PhotoLoader.Load(photo.Path);
            PhotoImage.Source = bitmap;
            PhotoRotation.LayoutTransform = new RotateTransform(degrees);
        }
        catch (Exception error) when (PhotoLoader.IsReadFailure(error))
        {
            PhotoError.Text = "この写真を表示できません";
        }
    }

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
    private void ShowComposition(Composition? composition) => ImeState.Text = composition switch
    {
        null => "",
        { Length: > 0 } c => $"変換中 {c.Text.Length} 文字　操作中の文節：{c.Start + 1}〜{c.Start + c.Length} 文字目",
        { HasAttributes: true } c => $"変換中 {c.Text.Length} 文字　操作中の文節：なし",
        { } c => $"変換中 {c.Text.Length} 文字　文節の情報を取得できません",
    };

    // ---- 編集と保存 ----

    private void OnEdited()
    {
        // 画面の側から入れた内容の通知は後から届くので、フラグではなく中身で見分ける
        if (Session is null || Session.Text == (Editor.Text ?? "")) return;
        Session.Text = Editor.Text ?? "";
        ShowState("");
        if (Session.File.Kind != RecordKind.Note) return;
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    /// <summary>手動保存。競合したときは編集内容を別のファイルに残し、外部の変更を読み直す。</summary>
    internal SaveResult? Save()
    {
        if (Session is not { } session) return null;
        session.Text = Editor.Text ?? "";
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
