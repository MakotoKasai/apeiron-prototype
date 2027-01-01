using Microsoft.Data.Sqlite;

namespace Apeiron.Core;

/// <summary>
/// 正本から作り直せる最小限の索引（.apeiron/database/index.sqlite3）。写真からメモを引くために使う。
/// ここだけにある情報は持たない。RAW から取り出した画像の控えの目録も置く。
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

    /// <summary>
    /// 現在の本文に語を含むメモを、ファイル名の順で返す。取り込み時の原文は索引に入れていないので一致しない。
    /// 1 文字の日本語でも探せるよう、単語に区切らず、そのままの文字の並びで比べる。
    /// </summary>
    public IReadOnlyList<RecordFile> Search(string term)
    {
        try
        {
            using var db = Connect(SqliteOpenMode.ReadOnly);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT name FROM memos WHERE instr(body, $a) > 0 ORDER BY name";
            command.Parameters.AddWithValue("$a", term);
            using var reader = command.ExecuteReader();
            var files = new List<RecordFile>();
            while (reader.Read()) files.Add(new RecordFile(RecordKind.Memo, reader.GetString(0)));
            return files;
        }
        catch (SqliteException error)
        {
            throw new RecordException("検索できませんでした。アプリを開き直すと、索引を作り直します", error);
        }
    }

    private const string PreviewTable = """
        CREATE TABLE IF NOT EXISTS previews (path TEXT PRIMARY KEY, size INTEGER NOT NULL,
            modified INTEGER NOT NULL, hash TEXT NOT NULL, orientation INTEGER NOT NULL);
        """;

    /// <summary>画像の控えの目録。読めなければ空を返し、RAW から作り直させる。</summary>
    internal IReadOnlyList<CachedPreview> ReadPreviews()
    {
        var previews = new List<CachedPreview>();
        if (!File.Exists(FilePath) || PathGuard.HasLink(workspace.Root, Folder + "/index.sqlite3")) return previews;
        try
        {
            using var db = Connect(SqliteOpenMode.ReadOnly);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT path, size, modified, hash, orientation FROM previews";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                // 控えのファイル名に使うので、決めた形だけを受け取る
                if (reader.GetString(3) is { Length: 64 } hash && hash.All(char.IsAsciiHexDigitLower))
                    previews.Add(new CachedPreview(reader.GetString(0), reader.GetInt64(1),
                        reader.GetInt64(2), hash, reader.GetInt32(4)));
            }
        }
        catch (Exception error) when (error is SqliteException or InvalidOperationException or InvalidCastException)
        {
            previews.Clear();
        }
        return previews;
    }

    internal void WritePreview(CachedPreview preview)
    {
        if (PathGuard.HasLink(workspace.Root, Folder + "/index.sqlite3"))
            throw new RecordException("索引の置き場所がリンクのため、書き込みません");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using var db = Connect(SqliteOpenMode.ReadWriteCreate);
            // 失っても RAW から作り直せるので、1 枚ごとにディスクへの書き込みを待たない
            Execute(db, "PRAGMA synchronous = OFF");
            Execute(db, PreviewTable);
            using var command = db.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO previews VALUES ($path, $size, $modified, $hash, $orientation)";
            command.Parameters.AddWithValue("$path", preview.Path);
            command.Parameters.AddWithValue("$size", preview.Size);
            command.Parameters.AddWithValue("$modified", preview.Modified);
            command.Parameters.AddWithValue("$hash", preview.Hash);
            command.Parameters.AddWithValue("$orientation", preview.Orientation);
            command.ExecuteNonQuery();
        }
        catch (SqliteException error)
        {
            throw new RecordException("画像の控えを記録できませんでした", error);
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
