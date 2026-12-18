using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgctorSDK.Core.Workflows;

/// <summary>Transactional snapshots + ordered events, optimistic revisions and renewable work leases.</summary>
public sealed class SqliteAgentRunStore : IAgentRunStore, IGraphBridge
{
    private readonly string _connection;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public SqliteAgentRunStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 10 }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS agent_runs (
              id TEXT PRIMARY KEY, request_id TEXT NOT NULL UNIQUE, request_hash TEXT NOT NULL,
              workspace TEXT NOT NULL, scenario TEXT NOT NULL, status TEXT NOT NULL,
              revision INTEGER NOT NULL, due INTEGER NOT NULL, lease TEXT, lease_until INTEGER,
              body TEXT NOT NULL);
            DROP INDEX IF EXISTS agent_run_workspace;
            CREATE UNIQUE INDEX IF NOT EXISTS agent_run_workspace_scenario ON agent_runs(workspace, scenario)
              WHERE status IN ('queued','running','waiting');
            CREATE INDEX IF NOT EXISTS agent_run_due ON agent_runs(status,due);
            CREATE TABLE IF NOT EXISTS agent_run_attachments (
              run_id TEXT NOT NULL REFERENCES agent_runs(id) ON DELETE CASCADE,
              ordinal INTEGER NOT NULL, data BLOB NOT NULL, PRIMARY KEY(run_id,ordinal));
            CREATE TABLE IF NOT EXISTS agent_run_events (
              seq INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL, at TEXT NOT NULL,
              agent TEXT NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS agent_run_event_lookup ON agent_run_events(run_id,seq);
            CREATE INDEX IF NOT EXISTS agent_run_restart ON agent_run_events(run_id,seq) WHERE kind='restarted';
            CREATE TABLE IF NOT EXISTS agent_run_active_calls (
              run_id TEXT NOT NULL, exchange_id TEXT NOT NULL, lease TEXT NOT NULL, at TEXT NOT NULL, body TEXT NOT NULL,
              PRIMARY KEY(run_id,exchange_id));
            CREATE TABLE IF NOT EXISTS agent_run_event_routes (
              event_seq INTEGER PRIMARY KEY REFERENCES agent_run_events(seq), body TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS agent_run_interventions (
              run_id TEXT PRIMARY KEY, requested_at TEXT NOT NULL, note TEXT);
            CREATE TABLE IF NOT EXISTS agent_run_graph_envelopes (
              seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, from_run_id TEXT NOT NULL,
              to_run_id TEXT NOT NULL, consumed INTEGER NOT NULL DEFAULT 0, at TEXT NOT NULL, body TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS agent_run_envelope_inbox ON agent_run_graph_envelopes(to_run_id, consumed, seq);
            """;
        cmd.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(_connection); db.Open(); return db; }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] values)
    {
        var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return cmd;
    }
    private static AgentRun? Read(SqliteConnection db, SqliteTransaction? tx, string key, bool request = false)
    {
        using var cmd = Command(db, tx, "SELECT body FROM agent_runs WHERE " + (request ? "request_id" : "id") + "=$id", ("$id", key));
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<AgentRun>(json, Json) : null;
    }
    private static void Event(SqliteConnection db, SqliteTransaction tx, string id, string agent, string kind, string message, AgentMessageRoute? route = null)
    {
        using var cmd = Command(db, tx, "INSERT INTO agent_run_events(run_id,at,agent,kind,message) VALUES($id,$at,$agent,$kind,$message)",
            ("$id", id), ("$at", DateTimeOffset.UtcNow.ToString("O")), ("$agent", agent), ("$kind", kind), ("$message", message));
        cmd.ExecuteNonQuery();
        if (route != null) {
            using var routing = Command(db, tx, "INSERT INTO agent_run_event_routes(event_seq,body) VALUES(last_insert_rowid(),$body)", ("$body", JsonSerializer.Serialize(route, Json)));
            routing.ExecuteNonQuery();
        }
    }
    public Task<AgentRun> CreateAsync(AgentRun run, CancellationToken ct = default) =>
        CreateWithAttachmentsAsync(run, Array.Empty<byte[]>(), ct);

    // Keep binary data out of the frequently rewritten, listed and polled JSON snapshots.
    public Task<AgentRun> CreateWithAttachmentsAsync(AgentRun run, IReadOnlyList<byte[]> attachments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open(); using var tx = db.BeginTransaction();
        var existing = Read(db, tx, run.RequestId, request: true);
        if (existing != null)
        {
            if (existing.RequestHash != run.RequestHash) throw new InvalidOperationException("This request ID was already used for different inputs.");
            return Task.FromResult(existing);
        }
        EnsureCodingThreadIdle(db, tx, run);
        using var cmd = Command(db, tx, """
            INSERT INTO agent_runs(id,request_id,request_hash,workspace,scenario,status,revision,due,body)
            VALUES($id,$request,$hash,$workspace,$scenario,$status,0,$due,$body)
            """, ("$id", run.Id), ("$request", run.RequestId), ("$hash", run.RequestHash), ("$workspace", run.WorkspaceId),
            ("$scenario", run.ScenarioId), ("$status", run.Status), ("$due", run.DueAt.ToUnixTimeMilliseconds()), ("$body", JsonSerializer.Serialize(run, Json)));
        try { cmd.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException(run.Workflow == "coding" ? "This project already has an active run. Resume or cancel it first." : "This Scene Memory workspace already has an active run. Finish or cancel it before starting another."); }
        for (int i = 0; i < attachments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var insert = Command(db, tx, "INSERT INTO agent_run_attachments(run_id,ordinal,data) VALUES($run,$i,$data)",
                ("$run", run.Id), ("$i", i), ("$data", attachments[i]));
            insert.ExecuteNonQuery();
        }
        Event(db, tx, run.Id, run.Coordinator, "queued", run.Summary,
            run.Workflow == "coding" ? new("Human", run.Coordinator, run.Phase, run.Id, "human", Operation: "Message") : null);
        tx.Commit();
        return Task.FromResult(run);
    }
    public byte[][] ReadAttachments(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var cmd = Command(db, null, "SELECT data FROM agent_run_attachments WHERE run_id=$run ORDER BY ordinal", ("$run", id));
        using var reader = cmd.ExecuteReader();
        var files = new List<byte[]>();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            files.Add((byte[])reader[0]);
        }
        return files.ToArray();
    }

    public Task<AgentRun?> GetAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open();
        var run = Read(db, null, id);
        if (run != null)
        {
            run.ActiveCalls = ActiveCalls(db, id);
            run.InterveneRequested = HasPendingIntervention(db, id);
        }
        return Task.FromResult(run);
    }
    // The coding sidebar needs neither full drafts and history nor live calls
    // and interventions for each of the last 100 turns.
    public sealed record CodingTurnSummary(string Id, string WorkspaceId, string Status, DateTimeOffset CreatedAt,
        string ThreadId, string InputJson);

    public IReadOnlyList<CodingTurnSummary> ListCodingTurns(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT id, workspace, status, json_extract(body,'$.createdAt'),
                   coalesce(json_extract(body,'$.state.threadId'),id), json_extract(body,'$.state.input')
            FROM agent_runs WHERE scenario='coding' AND json_extract(body,'$.workflow')='coding'
            ORDER BY rowid DESC LIMIT 100
            """);
        using var reader = cmd.ExecuteReader();
        var rows = new List<CodingTurnSummary>();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.IsDBNull(5))
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3)), reader.GetString(4), reader.GetString(5)));
        }
        return rows;
    }

    // Most polls during generation are for an unchanged revision. Avoid
    // materializing the checkpoint while still returning lease-filtered activity.
    public (string WorkspaceId, string Project, IReadOnlyList<AgentActiveCall> Calls)? PollCodingTurn(
        string id, long revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT workspace, json_extract(body,'$.state.input.project')
            FROM agent_runs WHERE id=$id AND revision=$revision AND scenario='coding'
                AND status IN ('queued','running','waiting') AND json_extract(body,'$.workflow')='coding'
            """, ("$id", id), ("$revision", revision));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(1)) return null;
        var workspace = reader.GetString(0);
        var project = reader.GetString(1);
        reader.Close();
        return (workspace, project, ActiveCalls(db, id));
    }

    public Task<IReadOnlyList<AgentRun>> ListAsync(string? scenarioId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open();
        using var cmd = Command(db, null, "SELECT body FROM agent_runs WHERE ($s IS NULL OR scenario=$s) ORDER BY rowid DESC LIMIT 100", ("$s", scenarioId));
        using var reader = cmd.ExecuteReader(); var rows = new List<AgentRun>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<AgentRun>(reader.GetString(0), Json)!);
        reader.Close();
        foreach (var run in rows)
        {
            run.ActiveCalls = ActiveCalls(db, run.Id);
            run.InterveneRequested = HasPendingIntervention(db, run.Id);
        }
        return Task.FromResult<IReadOnlyList<AgentRun>>(rows);
    }
    public Task<AgentRunLease?> ClaimAsync(TimeSpan lifetime, CancellationToken ct = default, IReadOnlyList<AgentWaitMonitor>? monitors = null)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open(); using var tx = db.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        using var select = Command(db, tx, """
            SELECT id FROM agent_runs WHERE
              (status IN ('queued','running') OR (status='waiting' AND EXISTS (
                SELECT 1 FROM json_each($monitors) m
                WHERE json_extract(body,'$.workflow')=json_extract(m.value,'$.workflow')
                  AND json_extract(body,'$.phase')=json_extract(m.value,'$.phase')
                  AND json_extract(body,'$.question.kind')=json_extract(m.value,'$.questionKind'))))
              AND due<=$now AND (lease IS NULL OR lease_until<=$now) ORDER BY due LIMIT 1
            """, ("$now", now.ToUnixTimeMilliseconds()), ("$monitors", JsonSerializer.Serialize(monitors ?? [], Json)));
        if (select.ExecuteScalar() is not string id) return Task.FromResult<AgentRunLease?>(null);
        var token = Guid.NewGuid().ToString("N");
        using var claim = Command(db, tx, "UPDATE agent_runs SET lease=$lease,lease_until=$until WHERE id=$id",
            ("$lease", token), ("$until", (now + lifetime).ToUnixTimeMilliseconds()), ("$id", id));
        claim.ExecuteNonQuery();
        using (var clear = Command(db, tx, "DELETE FROM agent_run_active_calls WHERE run_id=$id", ("$id", id))) clear.ExecuteNonQuery();
        var run = Read(db, tx, id)!; tx.Commit(); return Task.FromResult<AgentRunLease?>(new(run, token));
    }
    public Task<bool> RenewAsync(AgentRunLease lease, TimeSpan lifetime, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open();
        using var cmd = Command(db, null, "UPDATE agent_runs SET lease_until=$until WHERE id=$id AND lease=$lease AND revision=$revision AND status IN ('queued','running','waiting') AND lease_until>$now",
            ("$until", (DateTimeOffset.UtcNow + lifetime).ToUnixTimeMilliseconds()), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ("$id", lease.Run.Id), ("$lease", lease.Token), ("$revision", lease.Run.Revision));
        return Task.FromResult(cmd.ExecuteNonQuery() == 1);
    }
    // Durably consume a single-use approval before an external side effect. If the
    // worker is interrupted the next lease will see no reply and must ask again.
    public void ConsumeReply(AgentRunLease lease, string questionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var cmd = Command(db, null, """
            UPDATE agent_runs SET body=json_remove(body,'$.reply','$.question')
            WHERE id=$id AND revision=$revision AND lease=$lease AND lease_until>$now
              AND json_extract(body,'$.reply.questionId')=$question
            """, ("$id", lease.Run.Id), ("$revision", lease.Run.Revision), ("$lease", lease.Token),
            ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$question", questionId));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("This approval expired or was already used.");
    }
    public Task SaveAsync(AgentRunLease lease, string agent, string kind, string message, CancellationToken ct = default, AgentMessageRoute? route = null)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open(); using var tx = db.BeginTransaction();
        var run = lease.Run; var previous = run.Revision;
        var changed = run.Summary != message;
        // Heartbeats persist freshness without flooding activity history. Lease/revision checks still protect human replies.
        run.Revision++; run.UpdatedAt = DateTimeOffset.UtcNow; run.Summary = message;
        using var cmd = Command(db, tx, """
            UPDATE agent_runs SET workspace=$workspace,status=$status,revision=$next,due=$due,body=$body,lease=NULL,lease_until=NULL
            WHERE id=$id AND revision=$old AND lease=$lease AND lease_until>$now
            """, ("$workspace", run.WorkspaceId), ("$status", run.Status), ("$next", run.Revision), ("$due", run.DueAt.ToUnixTimeMilliseconds()),
            ("$body", JsonSerializer.Serialize(run, Json)), ("$id", run.Id), ("$old", previous), ("$lease", lease.Token), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("The run changed or its work lease expired. This worker cannot overwrite it.");
        using (var clear = Command(db, tx, "DELETE FROM agent_run_active_calls WHERE run_id=$id", ("$id", run.Id))) clear.ExecuteNonQuery();
        if (kind != "observation" || changed || route != null) Event(db, tx, run.Id, agent, kind, message, route);
        if (kind != "observation" && run.Question != null && run.Status == "waiting")
            Event(db, tx, run.Id, run.Coordinator, "question", run.Question.Prompt, new(run.Coordinator, "Human", run.Phase, route?.ExchangeId ?? Guid.NewGuid().ToString("N")));
        tx.Commit(); return Task.CompletedTask;
    }
    public Task ActivityAsync(AgentRunLease lease, string agent, string message, CancellationToken ct = default, AgentMessageRoute? route = null)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open(); using var tx = db.BeginTransaction();
        using var cmd = Command(db, tx, "SELECT COUNT(*) FROM agent_runs WHERE id=$id AND lease=$lease AND lease_until>$now AND revision=$revision",
            ("$id", lease.Run.Id), ("$lease", lease.Token), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$revision", lease.Run.Revision));
        if ((long)cmd.ExecuteScalar()! != 1) throw new OperationCanceledException("The run no longer belongs to this worker.");
        Event(db, tx, lease.Run.Id, agent, "activity", message, route);
        if (route?.Outcome == "started") {
            using var pending = Command(db, tx, "INSERT OR IGNORE INTO agent_run_active_calls(run_id,exchange_id,lease,at,body) VALUES($id,$exchange,$lease,$at,$body)",
                ("$id", lease.Run.Id), ("$exchange", route.ExchangeId), ("$lease", lease.Token), ("$at", DateTimeOffset.UtcNow.ToString("O")), ("$body", JsonSerializer.Serialize(route, Json)));
            pending.ExecuteNonQuery();
        } else if (route?.Outcome is "completed" or "failed" or "cancelled") {
            using var finished = Command(db, tx, "DELETE FROM agent_run_active_calls WHERE run_id=$id AND exchange_id=$exchange AND lease=$lease",
                ("$id", lease.Run.Id), ("$exchange", route.ExchangeId), ("$lease", lease.Token));
            finished.ExecuteNonQuery();
        }
        tx.Commit(); return Task.CompletedTask;
    }
    public Task<AgentRun> ReplyAsync(string id, long revision, AgentReply reply, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open(); using var tx = db.BeginTransaction();
        var run = Read(db, tx, id) ?? throw new KeyNotFoundException("Run not found.");
        if (run.Revision != revision || run.Status != "waiting" || run.Question?.Id != reply.QuestionId)
            throw new InvalidOperationException("This question has changed or was already answered. Refresh the run.");
        if ((!string.IsNullOrEmpty(reply.Choice) && !run.Question.Choices.Any(c => c.Id == reply.Choice && c.Disabled != true)) ||
            (string.IsNullOrWhiteSpace(reply.Choice) && string.IsNullOrWhiteSpace(reply.Text)) || reply.Text?.Length > 4000 ||
            (!run.Question.AllowFreeText && !string.IsNullOrWhiteSpace(reply.Text)))
            throw new ArgumentException("Choose an offered answer or enter up to 4,000 characters.");
        run.Reply = reply; run.Status = "queued"; run.Revision++; run.DueAt = DateTimeOffset.UtcNow;
        run.UpdatedAt = DateTimeOffset.UtcNow; run.Summary = run.Workflow == "coding"
            ? $"Answer received. {run.Coordinator} will resume the task."
            : "Answer received. The director will resume the task.";
        WriteInteractive(db, tx, run); Event(db, tx, id, "Human", "answered", run.Summary, new("Human", run.Coordinator, run.Phase, reply.QuestionId)); tx.Commit(); return Task.FromResult(run);
    }
    // Two turns can have different primary projects. The workspace index alone cannot
    // prevent a retry in another tab from overlapping a follow-up in the same chat.
    private static void EnsureCodingThreadIdle(SqliteConnection db, SqliteTransaction tx, AgentRun run)
    {
        if (run.Workflow != "coding") return;
        var thread = run.State.ValueKind == JsonValueKind.Object && run.State.TryGetProperty("threadId", out var value)
            ? value.GetString() : null;
        using var cmd = Command(db, tx, """
            SELECT 1 FROM agent_runs WHERE scenario='coding' AND status IN ('queued','running','waiting')
            AND coalesce(json_extract(body,'$.state.threadId'),id)=$thread LIMIT 1
            """, ("$thread", thread ?? run.Id));
        if (cmd.ExecuteScalar() != null)
            throw new InvalidOperationException("Finish or stop the active message in this chat first.");
    }

    // A retry keeps the original creation key, attachments and parent links. Advance the
    // revision even for the queued snapshot so stale replies and old leases cannot win.
    public AgentRun Restart(string id, long revision, string phase, JsonElement state, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction();
        var previous = Read(db, tx, id) ?? throw new KeyNotFoundException("Run not found.");
        if (previous.Workflow != "coding" || !previous.IsTerminal || previous.Revision != revision)
            throw new InvalidOperationException("This message has changed. Reopen the chat before retrying.");
        EnsureCodingThreadIdle(db, tx, previous);
        var run = new AgentRun
        {
            Id = previous.Id, CreatedAt = previous.CreatedAt, RequestId = previous.RequestId,
            RequestHash = previous.RequestHash, WorkspaceId = previous.WorkspaceId,
            Workflow = previous.Workflow, ScenarioId = previous.ScenarioId,
            Phase = phase, State = state, Revision = revision + 1, Summary = "Queued for the coding agent."
        };
        try { WriteInteractive(db, tx, run); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("Another task is still active in this project."); }
        Event(db, tx, id, run.Coordinator, "restarted", run.Summary,
            new("Human", run.Coordinator, phase, Guid.NewGuid().ToString("N"), "human", Operation: "Message"));
        tx.Commit();
        return run;
    }

    // Resume an already completed proposal only after an explicit, revision-checked decision.
    public AgentRun ResumeCompleted(string id, long revision, string phase, string summary)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var run = Read(db, tx, id) ?? throw new KeyNotFoundException("Run not found.");
        // Stopping a post-edit browser check leaves the underlying proposal/merge intact.
        var stoppedCheck = run.Workflow == "coding" && run.Phase is "VisualCheck" or "VisualReview" or "BrowserCapture" or "VisualInspect"
            && run.Status is "cancelled" or "failed";
        if ((!stoppedCheck && run.Status != "completed") || run.Revision != revision)
            throw new InvalidOperationException("This proposal has changed. Refresh the conversation.");
        run.Question = null;
        run.Reply = null;
        EnsureCodingThreadIdle(db, tx, run);
        run.Phase = phase;
        run.Status = "queued";
        run.Revision++;
        run.UpdatedAt = run.DueAt = DateTimeOffset.UtcNow;
        run.Summary = summary;
        try { WriteInteractive(db, tx, run); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        { throw new InvalidOperationException("Another task is still active in this project."); }
        Event(db, tx, id, "Human", "decision", summary, new("Human", run.Coordinator, phase, Guid.NewGuid().ToString("N"), "human", Operation: phase));
        tx.Commit();
        return run;
    }

    public Task<AgentRun> CancelAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open(); using var tx = db.BeginTransaction();
        var run = Read(db, tx, id) ?? throw new KeyNotFoundException("Run not found.");
        if (!run.IsTerminal)
        {
            // Check in the write transaction as a reply can race a cancellation.
            if (run.Workflow == "coding" && (run.Phase is "Apply" or "Revert" || run.Phase == "Git" && run.Status != "waiting"))
                throw new InvalidOperationException("An approved file or Git operation cannot be stopped.");
            run.Status = "cancelled"; run.Question = null; run.Revision++; run.UpdatedAt = DateTimeOffset.UtcNow;
            run.Summary = run.Workflow == "coding" ? "Run cancelled. Any files already saved remain on disk." : "Run cancelled. Already submitted provider jobs may still finish; no further clips will be submitted.";
            WriteInteractive(db, tx, run); Event(db, tx, id, run.Coordinator, "cancelled", run.Summary);
        }
        tx.Commit(); return Task.FromResult(run);
    }
    private static void WriteInteractive(SqliteConnection db, SqliteTransaction tx, AgentRun run)
    {
        using var cmd = Command(db, tx, "UPDATE agent_runs SET body=$body,status=$status,revision=$revision,due=$due,lease=NULL,lease_until=NULL WHERE id=$id",
            ("$body", JsonSerializer.Serialize(run, Json)), ("$status", run.Status), ("$revision", run.Revision), ("$due", run.DueAt.ToUnixTimeMilliseconds()), ("$id", run.Id));
        cmd.ExecuteNonQuery();
        using var clear = Command(db, tx, "DELETE FROM agent_run_active_calls WHERE run_id=$id", ("$id", run.Id));
        clear.ExecuteNonQuery();
    }
    public Task<AgentRunGraph> GraphAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open();
        using var cmd = Command(db, null, """
            WITH connections AS (
              SELECT MAX(r.event_seq) AS seq, COUNT(*) AS total
              FROM agent_run_event_routes r JOIN agent_run_events e ON e.seq=r.event_seq
              WHERE e.run_id=$id AND e.seq >= coalesce(
                (SELECT max(seq) FROM agent_run_events WHERE run_id=$id AND kind='restarted'),0)
              GROUP BY json_extract(r.body,'$.from'),json_extract(r.body,'$.to'),json_extract(r.body,'$.operation'))
            SELECT r.body,e.at,c.total FROM connections c
              JOIN agent_run_event_routes r ON r.event_seq=c.seq JOIN agent_run_events e ON e.seq=c.seq
              ORDER BY c.seq
            """, ("$id", id));
        using var reader = cmd.ExecuteReader();
        var nodes = new Dictionary<string, AgentGraphNode>(); var edges = new List<AgentGraphEdge>();
        while (reader.Read()) {
            var route = JsonSerializer.Deserialize<AgentMessageRoute>(reader.GetString(0), Json)!;
            nodes[route.From] = new(route.From, route.From == "Human" ? "human" : route.FromKind, route.FromDetail ?? nodes.GetValueOrDefault(route.From)?.Detail);
            nodes[route.To] = new(route.To, route.To == "Human" ? "human" : route.ToKind, route.ToDetail ?? nodes.GetValueOrDefault(route.To)?.Detail);
            edges.Add(new(route.From, route.To, route.Operation, route.Outcome, reader.GetInt64(2), DateTimeOffset.Parse(reader.GetString(1))));
        }
        reader.Close();
        return Task.FromResult(new AgentRunGraph(nodes.Values.ToArray(), edges, ActiveCalls(db, id)));
    }
    // A projection only: never infer pending work from the last N history messages.
    // Matching the current lease excludes cancelled, superseded and interrupted attempts.
    private static IReadOnlyList<AgentActiveCall> ActiveCalls(SqliteConnection db, string id)
    {
        using var cmd = Command(db, null, """
            SELECT c.body,c.at,r.lease_until FROM agent_run_active_calls c JOIN agent_runs r ON r.id=c.run_id AND r.lease=c.lease
            WHERE c.run_id=$id AND r.status IN ('queued','running','waiting') AND r.lease_until>$now ORDER BY c.at,c.exchange_id
            """, ("$id", id), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        using var reader = cmd.ExecuteReader(); var calls = new List<AgentActiveCall>();
        while (reader.Read()) {
            var route = JsonSerializer.Deserialize<AgentMessageRoute>(reader.GetString(0), Json)!;
            calls.Add(new(route.ExchangeId, route.From, route.To, route.Operation ?? "Processing request", DateTimeOffset.Parse(reader.GetString(1)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), route.FromKind, route.ToKind));
        }
        return calls;
    }
    public Task<IReadOnlyList<AgentRunEvent>> EventsAsync(string id, long after = 0, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); using var db = Open();
        using var cmd = Command(db, null, """
            SELECT e.seq,e.at,e.agent,e.kind,e.message,r.body FROM agent_run_events e
            LEFT JOIN agent_run_event_routes r ON r.event_seq=e.seq
            WHERE e.run_id=$id AND e.seq>$after AND e.seq >= coalesce(
              (SELECT max(seq) FROM agent_run_events WHERE run_id=$id AND kind='restarted'),0)
            ORDER BY e.seq LIMIT 200
            """, ("$id", id), ("$after", after));
        using var reader = cmd.ExecuteReader(); var events = new List<AgentRunEvent>();
        while (reader.Read()) events.Add(new(reader.GetInt64(0), id, DateTimeOffset.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<AgentMessageRoute>(reader.GetString(5), Json)));
        return Task.FromResult<IReadOnlyList<AgentRunEvent>>(events);
    }

    private static bool HasPendingIntervention(SqliteConnection db, string runId)
    {
        using var cmd = Command(db, null, "SELECT COUNT(*) FROM agent_run_interventions WHERE run_id=$id", ("$id", runId));
        return (long)cmd.ExecuteScalar()! > 0;
    }

    public Task<AgentRun> RequestInterventionAsync(string id, string? note = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (note?.Length > 2000) throw new ArgumentException("Intervention note must be at most 2,000 characters.");
        using var db = Open();
        using var tx = db.BeginTransaction();
        var run = Read(db, tx, id) ?? throw new KeyNotFoundException("Run not found.");
        if (run.IsTerminal) throw new InvalidOperationException("This run has already finished.");

        var now = DateTimeOffset.UtcNow;
        using var upsert = Command(db, tx, """
            INSERT INTO agent_run_interventions(run_id, requested_at, note)
            VALUES($id, $at, $note)
            ON CONFLICT(run_id) DO UPDATE SET requested_at=excluded.requested_at, note=COALESCE(excluded.note, agent_run_interventions.note)
            """, ("$id", id), ("$at", now.ToString("O")), ("$note", string.IsNullOrWhiteSpace(note) ? null : note.Trim()));
        upsert.ExecuteNonQuery();

        // Wake queued/backoff runs immediately without breaking any active worker lease!
        using var wake = Command(db, tx, "UPDATE agent_runs SET due=$now WHERE id=$id AND status IN ('queued','running') AND lease IS NULL",
            ("$now", now.ToUnixTimeMilliseconds()), ("$id", id));
        wake.ExecuteNonQuery();

        var directorLabel = run.Workflow == "scene-stage-3d" ? "3D Director" : run.Coordinator;
        Event(db, tx, id, "Human", "intervene",
            string.IsNullOrWhiteSpace(note) ? "Creator requested to intervene after the current step." : $"Creator requested intervention: {note.Trim()}",
            new("Human", directorLabel, run.Phase, Guid.NewGuid().ToString("N"), "human", "agent", Operation: "Intervene"));
        tx.Commit();

        run.InterveneRequested = true;
        return Task.FromResult(run);
    }

    public Task<PendingIntervention?> ConsumeInterventionAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var select = Command(db, tx, "SELECT note, requested_at FROM agent_run_interventions WHERE run_id=$id", ("$id", id));
        using var reader = select.ExecuteReader();
        if (!reader.Read()) return Task.FromResult<PendingIntervention?>(null);
        var note = reader.IsDBNull(0) ? null : reader.GetString(0);
        var at = DateTimeOffset.Parse(reader.GetString(1));
        reader.Close();

        using var del = Command(db, tx, "DELETE FROM agent_run_interventions WHERE run_id=$id", ("$id", id));
        del.ExecuteNonQuery();
        tx.Commit();
        return Task.FromResult<PendingIntervention?>(new PendingIntervention(id, note, at));
    }

    public Task<GraphBridgeEnvelope> SendAsync(GraphBridgeEnvelope envelope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction();
        var fromRun = Read(db, tx, envelope.FromRunId) ?? throw new KeyNotFoundException($"Sender run '{envelope.FromRunId}' not found.");
        var toRun = Read(db, tx, envelope.ToRunId) ?? throw new KeyNotFoundException($"Target run '{envelope.ToRunId}' not found.");

        var normalized = envelope with
        {
            Id = string.IsNullOrWhiteSpace(envelope.Id) ? Guid.NewGuid().ToString("N") : envelope.Id,
            SentAt = DateTimeOffset.UtcNow
        };

        using var insert = Command(db, tx, """
            INSERT INTO agent_run_graph_envelopes(id, from_run_id, to_run_id, consumed, at, body)
            VALUES($id, $from, $to, 0, $at, $body)
            """, ("$id", normalized.Id), ("$from", normalized.FromRunId), ("$to", normalized.ToRunId),
            ("$at", normalized.SentAt.ToString("O")), ("$body", JsonSerializer.Serialize(normalized, Json)));
        insert.ExecuteNonQuery();

        // Record visible cross-graph peer route on BOTH independent graphs!
        string peerLabelOnSender = normalized.ToScenarioId == "scene-stage-3d" ? "3D Stage Graph" : "Video Graph";
        string peerLabelOnReceiver = normalized.FromScenarioId == "scene-stage-3d" ? "3D Stage Graph" : "Video Graph";

        Event(db, tx, fromRun.Id, normalized.FromDirector, "graph-bridge",
            $"Sent {normalized.Kind} ({normalized.Intent}) to {peerLabelOnSender}: {normalized.Summary}",
            new(normalized.FromDirector, peerLabelOnSender, fromRun.Phase, normalized.Id, "agent", "peer-graph",
                ToDetail: normalized.ToRunId, Operation: normalized.Intent, Outcome: "completed"));

        Event(db, tx, toRun.Id, normalized.ToDirector, "graph-bridge",
            $"Received {normalized.Kind} ({normalized.Intent}) from {peerLabelOnReceiver}: {normalized.Summary}",
            new(peerLabelOnReceiver, normalized.ToDirector, toRun.Phase, normalized.Id, "peer-graph", "agent",
                FromDetail: normalized.FromRunId, Operation: normalized.Intent, Outcome: "completed"));

        // Wake the target run if it is queued or running on backoff (without touching an active worker lease).
        using var wake = Command(db, tx, "UPDATE agent_runs SET due=$now WHERE id=$id AND status IN ('queued','running') AND lease IS NULL",
            ("$now", normalized.SentAt.ToUnixTimeMilliseconds()), ("$id", toRun.Id));
        wake.ExecuteNonQuery();

        tx.Commit();
        return Task.FromResult(normalized);
    }

    public Task<IReadOnlyList<GraphBridgeEnvelope>> ConsumeInboxAsync(string toRunId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var select = Command(db, tx, "SELECT seq, body FROM agent_run_graph_envelopes WHERE to_run_id=$id AND consumed=0 ORDER BY seq", ("$id", toRunId));
        using var reader = select.ExecuteReader();
        var seqs = new List<long>();
        var list = new List<GraphBridgeEnvelope>();
        while (reader.Read())
        {
            seqs.Add(reader.GetInt64(0));
            list.Add(JsonSerializer.Deserialize<GraphBridgeEnvelope>(reader.GetString(1), Json)!);
        }
        reader.Close();

        foreach (var seq in seqs)
        {
            using var mark = Command(db, tx, "UPDATE agent_run_graph_envelopes SET consumed=1 WHERE seq=$seq", ("$seq", seq));
            mark.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.FromResult<IReadOnlyList<GraphBridgeEnvelope>>(list);
    }

    public Task<IReadOnlyList<GraphBridgeEnvelope>> InspectHistoryAsync(string runId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var db = Open();
        using var select = Command(db, null, "SELECT body FROM agent_run_graph_envelopes WHERE from_run_id=$id OR to_run_id=$id ORDER BY seq", ("$id", runId));
        using var reader = select.ExecuteReader();
        var list = new List<GraphBridgeEnvelope>();
        while (reader.Read())
            list.Add(JsonSerializer.Deserialize<GraphBridgeEnvelope>(reader.GetString(0), Json)!);
        return Task.FromResult<IReadOnlyList<GraphBridgeEnvelope>>(list);
    }
}
