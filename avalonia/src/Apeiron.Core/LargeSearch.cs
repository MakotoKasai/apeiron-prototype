using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Apeiron.Core;

/// <summary>
/// 共通の search-db で作った架空の 10 万件を探す。通常の検索とは別の、件数と速さを確かめるためだけのもの。
/// 探し方は通常の検索と同じで、先頭から本文を比べる。追加の索引は作らず、データベースにも書き込まない。
/// </summary>
public static class LargeSearch
{
    public static IReadOnlyList<(long Id, string Body)> Find(string database, string term)
    {
        using var db = Connect(database);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id, body FROM memos WHERE instr(body, $a) > 0 ORDER BY id";
        command.Parameters.AddWithValue("$a", term);
        using var reader = command.ExecuteReader();
        var found = new List<(long, string)>();
        while (reader.Read()) found.Add((reader.GetInt64(0), reader.GetString(1)));
        return found;
    }

    public static string SqliteVersion()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        return db.ServerVersion;
    }

    /// <summary>共通の期待値（search-expected.json）と同じ決まりで、ID の集合を 1 つの値にする。</summary>
    public static string Hash(IEnumerable<long> ids) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(ids.Order().Select(id => $"{id}\n")))));

    private static SqliteConnection Connect(string database)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();
        return db;
    }
}
