# A2A support (spec v1.0)

Goal: let another program talk to Agctor, and let Agctor talk to another program, using the [Agent2Agent protocol v1.0](https://a2a-protocol.org/latest/specification/). The actor runtime stays free of A2A types, the same way it stays free of MCP. A new project, `Agctor.A2A`, is the adapter. The host turns it on.

Binding for v1 is JSON-RPC 2.0 over HTTP. Method names are PascalCase: `SendMessage`, `SendStreamingMessage`, `GetTask`, `CancelTask`. Streaming uses Server-Sent Events. The NuGet packages are `A2A` and `A2A.AspNetCore` at `1.0.0-preview4` (the newest v1.0 build on NuGet; the repo is [a2aproject/a2a-dotnet](https://github.com/a2aproject/a2a-dotnet)). The adapter calls `MapA2A`, `MapWellKnownAgentCard`, and `IA2ARequestHandler`. It stores tasks in the SDK `InMemoryTaskStore`.

`AddAgctor()` still builds the actor runtime. `AddAgctorA2A()` and `MapAgctorA2A()` attach the protocol. The JSON-RPC path defaults to `POST /a2a`. The card is always `GET /.well-known/agent-card.json`.

## Rules

R1. `GET /.well-known/agent-card.json` returns HTTP 200 and a v1.0 Agent Card. Required fields are `name`, `description`, `version`, `supportedInterfaces`, `capabilities`, `defaultInputModes`, `defaultOutputModes`, and `skills`. The first interface has `protocolBinding` `JSONRPC` and `protocolVersion` `1.0`. `capabilities.streaming` is true. `capabilities.pushNotifications` is false. Input and output modes include `text/plain`. The card has no `securitySchemes` and no signatures. Skills come from `AddAgctor()` registration, not from a second catalog: root agents in `IAgentRegistry` (empty `ParentAgentId`) are listed first, then other registered agents. Skill `id` is the agent id, `name` is `IAgent.Name`, `description` is `IAgent.Description`, and `tags` contains the actor type. If the registry has no agent for a type registered with `AddAgentType` / `AgentTypeOptions`, that type is still a skill whose id is the registered type name. A type is not listed twice when an instance already uses that id.

R2. `SendMessage` to a quick agent returns HTTP 200 and a JSON-RPC result whose `task.status.state` is `TASK_STATE_COMPLETED`. The reply text is a text part on the task (artifact or status message). The server returns a Task, not a bare Message, so the task can be stored and fetched. The task `id` is the actor envelope correlation id (`AgctorMessageHeaders.CorrelationId`). The text sent to the actor is the joined text parts. With no `metadata.agctorSkillId`, the first root skill handles the message. `GetTask` with that id returns the same task. The store is memory only: a new host does not know the id. A missing `A2A-Version` header and `A2A-Version: 1.0` are both accepted. `SendMessage` waits until the task is terminal unless `configuration.returnImmediately` is true.

R3. `GetTask` with an unknown id returns a JSON-RPC error. `error.code` is `-32001` (`TaskNotFound`). The call returns; it does not stay open.

R4. The gateway registers the actor call with the existing `ITimeoutSupervisor` before `ReceiveAsync`. The operation id is the task id. The budget is `AgctorA2AOptions.ActorTimeout` and the policy is a fixed timeout (progress does not extend it). If the actor does not finish in time, the HTTP call still finishes within the budget plus two seconds. The task state is `TASK_STATE_FAILED`. The partial result is the last `AgentProgress.PartialResults` the actor stored with `UpdateProgressAsync` for that operation, written as an artifact text part. The gateway uses that stored partial. It does not wait for the supervisor's partial-result grace period.

R5. `CancelTask` on a task that is still running returns a task whose state is `TASK_STATE_CANCELED` and cancels the actor call. The caller starts that work with `SendMessage` and `configuration.returnImmediately` true, so a task id exists while the actor is still working.

R6. `SendStreamingMessage` responds with `Content-Type: text/event-stream`. The stream contains status updates whose states appear in this order: `TASK_STATE_SUBMITTED`, then `TASK_STATE_WORKING`, then `TASK_STATE_COMPLETED`. It also contains the final artifact text. The stream ends after the terminal state. The call does not stay open.

R7. An inbound HTTP header `trace-id` is copied onto the actor envelope with the existing activity helpers (`IActivityTracker.PropagateContext` / `PropagateActivityContext`). The actor sees that same `trace-id` header. The header name is the one the observability helpers already use.

R8. Loopback has no auth, same as MCP. `GET /.well-known/agent-card.json` and `SendMessage` succeed with no `Authorization` header.

R9. The client resolves a remote card from a base URL by reading `/.well-known/agent-card.json` on the `HttpClient` it was given. All of its HTTP uses that client, so an in-process test server works. The resolved card exposes the remote name and `protocolVersion` `1.0`.

R10. A remote agent is an Agctor actor, `RemoteA2AActor`. `ReceiveAsync` reads the card URL from header `A2A-Agent-Card`, the user text from the payload, an optional skill id from metadata `agctorSkillId`, and `trace-id` when present. The reply envelope is a normal response (`AgctorMessageTypes.Response`). Its payload text is the remote reply. Its correlation id is the request correlation id.

R11. The client can consume a remote `SendStreamingMessage` SSE stream. The updates include `TASK_STATE_SUBMITTED`, then `TASK_STATE_WORKING`, then `TASK_STATE_COMPLETED`, plus the final artifact text.

R12. A remote task in `TASK_STATE_FAILED`, a remote that refuses the connection, or a remote that does not answer before `A2A-Timeout-Ms` becomes an actor failure envelope (`AgctorMessageTypes.ErrorResponse`) with a non-empty reason. The correlation id is kept. The call returns. Connection refused does not wait for the full timeout. A silent remote returns when the timeout elapses.

## Wire notes

JSON field names are camelCase. Task states and roles use the spec strings (`TASK_STATE_COMPLETED`, `ROLE_USER`). A JSON-RPC error is an `error` object on an HTTP 200 body. `TaskNotFound` is `-32001`.

Example card shape:

```json
{
  "name": "Agctor",
  "version": "1.0.0",
  "supportedInterfaces": [
    { "url": "http://127.0.0.1/a2a", "protocolBinding": "JSONRPC", "protocolVersion": "1.0" }
  ],
  "capabilities": { "streaming": true, "pushNotifications": false },
  "skills": [ { "id": "root-skill", "name": "Root", "description": "First agent", "tags": ["ScriptedAgent"] } ]
}
```

Example call:

```json
{
  "jsonrpc": "2.0",
  "id": "1",
  "method": "SendMessage",
  "params": {
    "message": {
      "messageId": "m1",
      "role": "ROLE_USER",
      "parts": [ { "text": "hello" } ]
    }
  }
}
```

## Out of scope

Not in v1: `TASK_STATE_INPUT_REQUIRED` and `TASK_STATE_AUTH_REQUIRED` flows, push notifications, auth schemes, v0.3 compatibility, gRPC, the REST binding, signed Agent Cards, and a persistent task store. Also not in v1: `ListTasks`, `SubscribeToTask`, `GetExtendedAgentCard`, and multi-agent tenants.

## Open questions

These are choices the tests assume. Please change them before implementation if you want different behavior.

1. `Agctor.A2A` targets `net10.0` only, like the Host. The SDK also ships `net8.0`. Should this library multi-target too?
2. Is the skill metadata key `agctorSkillId` ok?
3. Is the default JSON-RPC path `/a2a` ok?
4. Unknown `agctorSkillId`: return JSON-RPC `-32602`, or send the message to the root agent?
5. `ListTasks` and `SubscribeToTask`: return `-32601` Method not found, or `-32004` Unsupported operation?
6. Client failure as an `ErrorResponse` envelope (not a thrown exception) matches other actors. Is that the failure you want?
7. Trace propagation uses the existing `trace-id` header only. Should `traceparent` be copied as well?
8. Stay on NuGet `1.0.0-preview4` until a stable `1.0.0` package exists?
