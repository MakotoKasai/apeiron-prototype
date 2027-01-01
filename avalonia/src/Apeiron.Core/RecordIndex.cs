using Microsoft.Data.Sqlite;

namespace Apeiron.Core;

/// <summary>
/// 正本から作り直せる最小限の索引（.apeiron/database/index.sqlite3）。写真からメモを引くために使う。
/// ここだけにある情報は持たない。
/// </summary>
public sealed class RecordIndex(Workspace workspace)
{
    private const string Folder = ".apeiron/database";

    private string FilePath => Path.Combine(workspace.Root, ".apeiron", "database", "index.sqlite3");

    /// <summary>正本を読んだ結果から作り直す。途中で失敗したら、前の索引のまま残る。</summary>
    public void Rebuild(WorkspaceContents contents)
    {
        // リンク先へ書かないよう、作る前に確かめる
        if (PathGuard.HasLink(workspace.Root, Folder + "/index.sqlite3"))
            throw new RecordException("索引の置き場所がリンクのため、作れません");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            try { Write(contents); }
            catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
            {
                // 壊れた索引（SQLITE_CORRUPT・SQLITE_NOTADB）は捨てて作り直す
                foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
                    File.Delete(FilePath + suffix);
                Write(contents);
            }
        }
        catch (Exception error) when (error is SqliteException or IOException
                                          or UnauthorizedAccessException)
        {
            throw new RecordException("索引を作れませんでした。記録のファイルには影響ありません", error);
        }
    }

    private void Write(WorkspaceContents contents)
    {
        using var db = Connect(SqliteOpenMode.ReadWriteCreate);
        using var transaction = db.BeginTransaction();
        Execute(db, """
            DROP TABLE IF EXISTS memos;
            DROP TABLE IF EXISTS notes;
            CREATE TABLE memos (name TEXT PRIMARY KEY, id TEXT NOT NULL, photo_id TEXT NOT NULL,
                                body TEXT NOT NULL);
            CREATE TABLE notes (name TEXT PRIMARY KEY);
            """);
        foreach (var memo in contents.Memos)
            Execute(db, "INSERT INTO memos VALUES ($a, $b, $c, $d)",
                memo.File.Name, memo.Fields.Id, memo.Fields.PhotoId, memo.Body);
        foreach (var note in contents.Notes)
            Execute(db, "INSERT INTO notes VALUES ($a)", note.Name);
        transaction.Commit();
    }

    /// <summary>写真に付いたメモを、ファイル名の順で返す。</summary>
    public IReadOnlyList<RecordFile> MemosOf(string photoId)
    {
        try
        {
            using var db = Connect(SqliteOpenMode.ReadOnly);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT name FROM memos WHERE photo_id = $a ORDER BY name";
            command.Parameters.AddWithValue("$a", photoId);
            using var reader = command.ExecuteReader();
            var files = new List<RecordFile>();
            while (reader.Read()) files.Add(new RecordFile(RecordKind.Memo, reader.GetString(0)));
            return files;
        }
        catch (SqliteException error)
        {
            throw new RecordException("索引を読めませんでした", error);
        }
    }

    private SqliteConnection Connect(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FilePath, Mode = mode, Pooling = false,
        }.ToString());
        db.Open();
        return db;
    }

    private static void Execute(SqliteConnection db, string sql, params string[] values)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++)
            command.Parameters.AddWithValue("$" + (char)('a' + i), values[i]);
        command.ExecuteNonQuery();
    }
}
