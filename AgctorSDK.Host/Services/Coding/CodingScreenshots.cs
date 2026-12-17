using AgctorSDK.Core.Workflows;
using Microsoft.Data.Sqlite;

namespace AgctorSDK.Host.Services.Coding;

// One bounded image per turn, separate from uploaded photos and polled JSON.
// A cancelled or expired worker cannot replace the current screenshot.
internal sealed class CodingScreenshots(string database)
{
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, DefaultTimeout = 10 }.ToString());
        db.Open();
        return db;
    }

    internal string Save(AgentRunLease lease, byte[] jpeg)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        var key = Guid.NewGuid().ToString("N");
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS coding_screenshots (
                run_id TEXT PRIMARY KEY REFERENCES agent_runs(id) ON DELETE CASCADE,
                capture TEXT NOT NULL, jpeg BLOB NOT NULL);
            INSERT OR REPLACE INTO coding_screenshots(run_id,capture,jpeg)
            SELECT id,$capture,$jpeg FROM agent_runs
            WHERE id=$id AND revision=$revision AND lease=$lease AND lease_until>$now RETURNING capture;
            """;
        cmd.Parameters.AddWithValue("$id", lease.Run.Id);
        cmd.Parameters.AddWithValue("$revision", lease.Run.Revision);
        cmd.Parameters.AddWithValue("$lease", lease.Token);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$capture", key);
        cmd.Parameters.AddWithValue("$jpeg", jpeg);
        if (cmd.ExecuteScalar() as string != key) throw new OperationCanceledException("This check has expired.");
        return key;
    }

    internal byte[]? Read(string id, string key)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT jpeg FROM coding_screenshots WHERE run_id=$id AND capture=$capture";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$capture", key);
        return cmd.ExecuteScalar() as byte[];
    }
}
