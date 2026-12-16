using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgctorSDK.Host.Services.Coding;

// Order matters. The first project is the target for commands. Each run keeps its own immutable snapshot.
public sealed record ChatProjects(string[] Projects, bool Create = false)
{
    public static ChatProjects From(CodingRequest input) => new(input.Projects ?? [input.Project], input.Create);
    public bool Includes(string[] names) => names.All(name => Projects.Contains(name, StringComparer.Ordinal));
}

// The selection may change without sending another message. Keep it separate from workflow checkpoints.
internal sealed class ChatProjectStore
{
    private readonly string _connection;

    public ChatProjectStore(string database)
    {
        _connection = new SqliteConnectionStringBuilder { DataSource = database, DefaultTimeout = 10 }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS coding_chat_projects (
                thread TEXT PRIMARY KEY REFERENCES agent_runs(id) ON DELETE CASCADE,
                selection TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        db.Open();
        return db;
    }

    public Dictionary<string, ChatProjects> Read(IEnumerable<string> threads)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT thread, selection FROM coding_chat_projects WHERE thread IN (SELECT value FROM json_each($ids))";
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(threads.Distinct()));
        using var rows = cmd.ExecuteReader();
        var result = new Dictionary<string, ChatProjects>();
        while (rows.Read()) result.Add(rows.GetString(0), JsonSerializer.Deserialize<ChatProjects>(rows.GetString(1))!);
        return result;
    }

    public bool TrySave(string thread, ChatProjects selection)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO coding_chat_projects(thread,selection)
            SELECT $id,$value WHERE NOT EXISTS (
                SELECT 1 FROM agent_runs WHERE scenario='coding' AND status IN ('queued','running','waiting')
                AND coalesce(json_extract(body,'$.state.threadId'),id)=$id)
            ON CONFLICT(thread) DO UPDATE SET selection=excluded.selection;
            """;
        cmd.Parameters.AddWithValue("$id", thread);
        cmd.Parameters.AddWithValue("$value", JsonSerializer.Serialize(selection));
        return cmd.ExecuteNonQuery() == 1;
    }
}
