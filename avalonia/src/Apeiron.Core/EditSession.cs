namespace Apeiron.Core;

public enum SaveStatus { NoChange, Saved, Conflict, Failed }

/// <param name="Message">作者に見せる説明。端末のパスは含めない。</param>
/// <param name="ConflictName">競合したときに、編集内容を書いたファイルの名前。</param>
public sealed record SaveResult(SaveStatus Status, string Message, string? ConflictName = null);

/// <summary>1 つの撮影メモかノートを開いてから閉じるまで。未保存の判定と保存を受け持つ。</summary>
public sealed class EditSession
{
    private readonly Workspace _workspace;
    private readonly Action<SavePoint>? _at;

    public RecordFile File { get; }
    public RecordDocument Document { get; private set; }

    /// <summary>編集欄の現在の内容。保存に失敗しても変えない。</summary>
    public string Text { get; set; }

    public bool IsDirty => TextCodec.ToEditor(Text) != Document.EditorText;

    public EditSession(Workspace workspace, RecordFile file, Action<SavePoint>? at = null)
    {
        _workspace = workspace;
        _at = at;
        File = file;
        Document = workspace.Read(file);
        Text = Document.EditorText;
    }

    /// <summary>
    /// 手動保存。<see cref="SaveStatus.Failed"/> のときは編集内容と未保存の状態をそのまま保つ。
    /// </summary>
    public SaveResult Save()
    {
        if (!IsDirty) return new SaveResult(SaveStatus.NoChange, "変更はありません");
        try
        {
            var updated = Document.Build(Text);
            var path = _workspace.PathForWriting(File);
            using var _ = SaveLock.Acquire(path);
            if (SafeFile.TryReplace(path, Document.Loaded, updated, _at))
            {
                Document = RecordDocument.Parse(File.Kind, updated);
                Text = Document.EditorText;
                return new SaveResult(SaveStatus.Saved, $"保存しました：{File.RelativePath}");
            }
            var name = SafeFile.WriteConflict(path, updated, _at);
            return new SaveResult(SaveStatus.Conflict,
                $"{File.RelativePath} は、開いた後に外部で変更されていました。外部の変更は"
                + $"そのまま残し、編集中の全文を {File.Folder}/{name} に保存しました", name);
        }
        catch (RecordException error)
        {
            return Failed(error.Message);
        }
        catch (SaveBusyException)
        {
            return Failed("ほかの画面が同じファイルを保存しています。少し待ってから保存し直してください");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Failed("ファイルに書き込めません。空き容量、書き込み権限、ほかのアプリで"
                          + "開いていないかを確かめてください");
        }
    }

    private static SaveResult Failed(string reason) =>
        new(SaveStatus.Failed, $"保存できませんでした。編集内容は画面に残っています。{reason}");
}
