using Microsoft.Data.Sqlite;

namespace Steward;

public static class History
{
    static History() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    public static void Record(Report report, string? directory = null)
    {
        if (report.Skipped != 0) return;
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkspaceSteward");
        Directory.CreateDirectory(directory);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory, "history.db"), Pooling = false }.ToString());
        db.Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS sizes (id TEXT PRIMARY KEY, bytes INTEGER NOT NULL)";
        cmd.ExecuteNonQuery();
        foreach (var project in report.Projects)
        {
            cmd.Parameters.Clear();
            var id = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(project.Path.ToUpperInvariant()));
            cmd.Parameters.AddWithValue("$id", Convert.ToHexString(id));
            cmd.CommandText = "SELECT bytes FROM sizes WHERE id=$id";
            if (cmd.ExecuteScalar() is long old) project.Change = project.Bytes - old;
            cmd.CommandText = "INSERT OR REPLACE INTO sizes VALUES ($id, $size)";
            cmd.Parameters.AddWithValue("$size", project.Bytes);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
