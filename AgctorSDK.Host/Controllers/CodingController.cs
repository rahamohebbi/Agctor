using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.AspNetCore.Mvc;
using AgctorSDK.Host.Services.Models;

namespace AgctorSDK.Host.Controllers;

[ApiController, LocalDashboard, Route("api/coding"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CodingController(CodingWorkspace workspace, OllamaServers servers) : ControllerBase
{
    public sealed record Decision(long Revision, string QuestionId, string Choice, string? Text);

    [HttpGet]
    public async Task<IActionResult> Home(CancellationToken ct)
    {
        var runs = await workspace.Store.ListAsync("coding", ct);
        return Ok(new
        {
            workspace.Root, projects = workspace.Projects(), model = servers.Read().EffectiveCoding.Model,
            stages = CodingFlow.Stages,
            runs = runs.Select(r => new { r.Id, r.Status, r.CreatedAt, input = CodingState.Read(r).Input })
        });
    }

    [HttpPost("runs")]
    public async Task<IActionResult> Start(CodingRequest input, CancellationToken ct)
    {
        var path = workspace.Project(input.Project);
        var settings = servers.Read();
        var server = settings.Find(input.ServerId ?? settings.EffectiveCoding.ServerId);
        if (input.Model == null && server.Id != settings.EffectiveCoding.ServerId)
            return BadRequest(new { error = "Select a model on the chosen server." });
        input = input with { ServerId = server.Id, Model = input.Model ?? settings.EffectiveCoding.Model };
        OllamaServers.ValidateChoice(new(server.Id, input.Model));
        if (!Guid.TryParse(input.RequestId, out _) || string.IsNullOrWhiteSpace(input.Goal) || input.Goal.Length > 4000)
            return BadRequest(new { error = "Provide a project, model, request ID and task up to 4,000 characters." });
        if (Directory.Exists(path) == input.Create)
            return Conflict(new { error = input.Create ? "Folder already exists. Open it as an existing project." : "Project not found." });
        var run = await workspace.Store.CreateAsync(new AgentRun
        {
            RequestId = input.RequestId, RequestHash = SourceFiles.Hash(JsonSerializer.Serialize(input)),
            WorkspaceId = CodingFlow.Key(path), Workflow = "coding", ScenarioId = "coding", Phase = "Index",
            Summary = "Waiting to index the workspace.", State = JsonSerializer.SerializeToElement(new CodingState(input) { Server = server }, JsonSerializerOptions.Web)
        }, ct);
        workspace.Wake();
        return Ok(new { run.Id });
    }

    [HttpGet("runs/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null) return NotFound();
        var events = await workspace.Store.EventsAsync(id, 0, ct);
        return Ok(new { run, events });
    }

    [HttpPost("runs/{id}/reply")]
    public async Task<IActionResult> Reply(string id, Decision decision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(decision.Choice) || decision.Choice == "revise" && string.IsNullOrWhiteSpace(decision.Text))
            return BadRequest(new { error = "Enter revision instructions." });
        await workspace.Store.ReplyAsync(id, decision.Revision, new(decision.QuestionId, decision.Choice, decision.Text), ct);
        workspace.Wake();
        return Ok(new { id });
    }

    [HttpPost("runs/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct)
    {
        await workspace.Store.CancelAsync(id, ct);
        return Ok(new { id });
    }
}
