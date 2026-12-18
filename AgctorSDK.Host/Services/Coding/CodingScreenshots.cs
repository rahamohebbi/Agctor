using System.Text.Json;
using System.Text.RegularExpressions;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.Data.Sqlite;
using SixLabors.ImageSharp;

namespace AgctorSDK.Host.Services.Coding;

// Keep the gallery and DOM fingerprints out of the chat state. Replace the entire
// gallery atomically, under the same lease as the turn, including legacy single shots.
internal sealed class CodingScreenshots(string database)
{
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, DefaultTimeout = 10 }.ToString());
        db.Open();
        using var create = db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS coding_visual_frames (
                run_id TEXT NOT NULL REFERENCES agent_runs(id) ON DELETE CASCADE,
                capture TEXT NOT NULL, jpeg BLOB NOT NULL, boxes TEXT NOT NULL,
                PRIMARY KEY(run_id,capture));
            CREATE TABLE IF NOT EXISTS coding_screenshots (
                run_id TEXT PRIMARY KEY REFERENCES agent_runs(id) ON DELETE CASCADE,
                capture TEXT NOT NULL, jpeg BLOB NOT NULL);
            """;
        create.ExecuteNonQuery();
        return db;
    }

    private static BrowserFrame[] Validate(SandboxResult? result, VisualTarget target, bool before)
    {
        if (result is not { Code: 0 }) return [];
        var frames = result.Frames ?? (result.Screenshot == null ? [] :
            new[] { new BrowserFrame(target.Route, "page", result.Screenshot, []) });
        if (frames.Length > 11 || frames.Sum(f => (long)f.Jpeg.Length) > 6_000_000)
            throw new InvalidDataException("Oversized visual report.");
        var valid = new List<BrowserFrame>();
        foreach (var f in frames)
        {
            var alternate = f.Step is "alternate" or "alternate-fullscreen" or "alternate-escape";
            var interaction = f.Step is "fullscreen" or "escape" or "alternate-fullscreen" or "alternate-escape";
            if (!target.Routes.Contains(f.Route) || before && target.IsNew(f.Route) ||
                valid.Any(old => old.Route == f.Route && old.Step == f.Step) ||
                alternate && !target.Responsive ||
                f.Step != "page" && (f.Route != target.Route || !(f.Step == "alternate" ||
                    !before && target.Fullscreen && interaction))) continue;
            var size = alternate ? target.Alternate() : target;
            try
            {
                var jpeg = VisualBrowser.Sanitize(f.Jpeg, size);
                var boxes = f.Boxes.Take(160).Where(b => b != null && b.X >= 0 && b.Y >= 0 && b.Width > 0 && b.Height > 0 &&
                    b.X <= size.Width - b.Width && b.Y <= size.Height - b.Height &&
                    b.Tag is "button" or "a" or "input" or "select" or "textarea" or "label" or "h1" or "h2" or "h3" or
                        "p" or "img" or "svg" or "nav" or "header" or "footer" or "dialog" or "section" or "div" or "span" &&
                    b.Key is { Length: <= 14 } && Regex.IsMatch(b.Key, @"\A[0-9a-f]{1,8}-[0-9]{1,3}\z") &&
                    (b.Hook == null || Regex.IsMatch(b.Hook, @"\A[A-Za-z][a-zA-Z0-9_-]{1,63}\z")))
                    .DistinctBy(b => b.Key).ToArray();
                valid.Add(f with { Jpeg = jpeg, Boxes = boxes, Success = interaction ? f.Success : null });
            }
            catch (Exception ex) when (ex is InvalidDataException or ImageFormatException or NotSupportedException)
            {
                // Invalid optional evidence must never be served or counted as passed.
            }
        }
        return valid.ToArray();
    }

    internal VisualFrame[] Save(AgentRunLease lease, SandboxResult result, VisualTarget target)
    {
        var after = Validate(result, target, false);
        if (!after.Any(f => f.Route == target.Route && f.Step == "page"))
            throw new InvalidDataException("The primary screenshot was missing, invalid or blank.");
        var before = target.Compare ? Validate(result.Before, target, true) : [];
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM coding_visual_frames WHERE run_id=$id;
            DELETE FROM coding_screenshots WHERE run_id=$id;
            SELECT id FROM agent_runs WHERE id=$id AND revision=$revision AND lease=$lease AND lease_until>$now;
            """;
        cmd.Parameters.AddWithValue("$id", lease.Run.Id);
        cmd.Parameters.AddWithValue("$revision", lease.Run.Revision);
        cmd.Parameters.AddWithValue("$lease", lease.Token);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (cmd.ExecuteScalar() as string != lease.Run.Id) throw new OperationCanceledException("This check has expired.");
        string Insert(BrowserFrame frame)
        {
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            var key = Guid.NewGuid().ToString("N");
            insert.CommandText = "INSERT INTO coding_visual_frames(run_id,capture,jpeg,boxes) VALUES($id,$capture,$jpeg,$boxes)";
            insert.Parameters.AddWithValue("$id", lease.Run.Id);
            insert.Parameters.AddWithValue("$capture", key);
            insert.Parameters.AddWithValue("$jpeg", frame.Jpeg);
            insert.Parameters.AddWithValue("$boxes", JsonSerializer.Serialize(frame.Boxes));
            insert.ExecuteNonQuery();
            return key;
        }
        var gallery = after.OrderByDescending(f => f.Route == target.Route && f.Step == "page").Select(frame =>
        {
            var prior = before.FirstOrDefault(f => f.Route == frame.Route && f.Step == frame.Step);
            var size = frame.Step.StartsWith("alternate", StringComparison.Ordinal) ? target.Alternate() : target;
            return new VisualFrame(frame.Route, frame.Step, size.Width, size.Height, Insert(frame),
                prior == null ? null : Insert(prior), target.IsNew(frame.Route), frame.Success);
        }).ToArray();
        tx.Commit();
        return gallery;
    }

    internal (byte[]? Image, BrowserBox[] Boxes) Evidence(string id, string key)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT jpeg,boxes FROM coding_visual_frames WHERE run_id=$id AND capture=$capture
            UNION ALL SELECT jpeg,'[]' FROM coding_screenshots WHERE run_id=$id AND capture=$capture
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$capture", key);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ((byte[])reader[0], JsonSerializer.Deserialize<BrowserBox[]>(reader.GetString(1))!) : (null, []);
    }
    internal byte[]? Read(string id, string key) => Evidence(id, key).Image;
}
