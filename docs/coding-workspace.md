# Coding workspace

Start the Host with the .NET 10 SDK and open [Coding](http://localhost:5274/Dashboard/CodeGraph) on localhost. The workspace works independently of the CodeGraph demo. Expand **CodeGraph scenario diagnostics** to use the original actor tree, chat and vector debugger.

## Work in a conversation

Open the model picker below the message box and select an Ollama server and model. Choose a project at the top, then use **＋ Add project** to attach more folders to this chat. Choose **＋ New project** to name a new folder and select **Add**. Projects are direct children of the configured coding root, which defaults to the Projects directory in your home folder.

Each **New chat** starts with an empty project list. The browser saves project selections for unsent drafts. After the first message, AGCTOR saves the list with that conversation in SQLite. You can change it between messages without sending another prompt. Use **×** beside a name to detach a project. Its files and earlier messages stay intact. To merge or revert a proposal, attach all projects it changes.

With **Auto** selected, press Enter to send each message. Shift + Enter adds a line. Try these messages in the same chat.

1. “What is this project all about? Show the main entry points.”
2. “Draw a Mermaid diagram of the high-level architecture.” The dashboard renders diagrams locally. If rendering fails, inspect the diagram source.
3. “Add a health check to the API and write a unit test for it.”
4. Review and merge the draft, then ask “Run the unit tests.” Follow up with “Run the integration tests” or “Explain that failure.”

Use **Ask only** for a read-only conversation, or choose **Edit** or a test suite to specify the action yourself. Use **Agent graph** to see the latest turn's agents and the messages they exchanged. Open the graph on an earlier reply to inspect that turn. This view shows workflow activity. The architecture diagram in chat is the model's interpretation of the selected source excerpts.

You can leave Coding during a run. AGCTOR Host continues processing while you use another tab, page or chat. Returning reconnects to the same run, including its elapsed time, live file preview and pending approvals. Each browser tab remembers its own conversation and unsent follow-up text for the session. Finish uploading photos before leaving. **Stop** explicitly cancels the selected task. No approval is granted by navigating away.

**Recent chats** groups the latest 100 runs into threads. Opening a thread restores its project list and up to 30 turns. AGCTOR considers the preceding 30 turns on the current branch and excludes turns that used a detached project. It keeps the newest two eligible turns and selects up to four more by relevance, filling gaps with recent turns. The history budget is approximately 2,400 tokens. This context can include draft edits and Visual QA findings. Changing the model or server for a follow-up shares that context with the newly selected server.

**Memory → Code graph** opens the selected project's source index before or after a chat. Each dot represents one eligible file, including files with no links. Larger dots have more links. Use the legend to filter by category, or press `/` to find a path or symbol. Select a file to inspect **References** and **Referenced by**. **Focus connections** isolates its direct neighbors. Use **Back** beside **Fit** or press **Esc** to return one step with your previous filters, pan and zoom. **All files** clears the navigation history. Drag a file to reposition it, drag empty space to pan, and use the wheel, pinch, or zoom buttons to zoom. **Fit** resets the view. **Refresh** checks for changes and reports scan limits.

Links are inferred from unique symbols, imports, assets and project references. They do not establish runtime calls. C# method names and nested types are searchable without creating links from name matches alone. Cached indexes rebuild once for the new symbol format.

To embed the explorer on another dashboard page, render `@await Component.InvokeAsync("SourceGraph", new { project = "AGCTOR" })`. The view component loads its own styles and module. For a project picker, omit the argument and update the `project` attribute on `agctor-source-graph` when the selection changes.

**Memory → Chat memory** shows only the evidence retained for the latest message or recent chat history. **Files retrieved** counts distinct files used in a turn. **Saved knowledge** counts excerpts from separately configured collections. A zero here is normal for live source searches. The last scan totals can belong to an earlier message, including when the latest request went directly to Git.

Selecting a project warms its index. The open coding page checks attached projects every minute while visible with the memory dialog closed. Each source lookup also verifies file hashes. Only changed documents need new sparse vectors. The host saves compressed metadata (paths, hashes, symbols, references and sparse vectors) in a per-checkout file under the coding database path with the suffix <code>.source-index</code>. This cache contains no raw excerpts or prompts. It can be deleted with the host stopped. Corrupt caches are rebuilt and a read-only location falls back to memory. Existing chat checkpoints still contain retrieved excerpts.

Focused requests normally use up to six chunks. Architecture, impact, review and multi-project questions use up to twelve within the same 10,800-character excerpt budget. Large selections can retain one result per project. AGCTOR prioritizes explicit paths and relevant implementation and test files.

The default chat retriever uses AGCTOR's local GraphRAG Zero ranking without embedding calls or a second index of the conversation. A host can replace the registered IRetrievalProvider for RagPassageQuery and RagQueryResult. Use a trusted implementation because it sees eligible messages. Only matching turn IDs can select text for the prompt. If retrieval fails, recent turns remain available.

## Edit or retry a message

Use the pencil beside your message to edit it in place. Press Enter or **Save & retry** to replace its reply. Shift + Enter adds a line and Escape cancels the edit. Use the circular arrow to retry without editing. Hover over older messages to reveal the controls.

A retry uses the original projects, model, mode and photos, and reads the current project files. It refreshes that turn’s activity and keeps later replies unchanged. Retry a later reply separately if you want it to use the updated context. Unmerged proposals ask for confirmation before replacement. For merged changes, use **Revert** first or send a follow-up.

## Check context usage

Click the ring beside **Send** to see the last model request in this chat. The bar splits the configured context window into input, generated output and free space. Each agent gets a separate window. The meter uses Ollama’s reported token counts when available. An ≈ marks an estimate. If no counts are available for a chat, the ring shows the retained chat text and draft instead.

**Next message** estimates the text of your draft and recent eligible turns before relevance ranking. It excludes source excerpts, instructions and images. Text estimates use roughly four UTF-8 bytes per token and can vary by model and language. Changing projects updates this estimate without sending anything to Ollama.

## Share screenshots and photos

Use **Add photo**, drop files onto the conversation, or paste an image with Ctrl+V or ⌘V. Click a thumbnail to enlarge it or use × to remove it. Attach up to four JPG, PNG or WebP images per message, up to 20 MB each. The browser prepares each image locally, limiting it to 1920 pixels on its longest side and 2 MB. Sending a photo without text asks for a description.

Choose a model marked **Vision** on the selected Ollama server. AGCTOR checks the model's advertised capabilities when you attach a photo or switch models, and again before starting work. If it cannot confirm vision support, change models or remove the photos to send. Use **Auto**, **Ask only** or **Edit**. Test-only commands do not take images.

The **Tech Lead** coordinates the coding agents. When you attach images, **Vision** inspects them together on the selected Ollama server before code search. It receives your goal and the images. It sends its observations and search terms back to the Tech Lead. The other agents use that report for this turn without resending the images. Open **Vision report to Tech Lead** in the reply to check what Vision saw. Text-only messages skip Vision.

AGCTOR stores the images and report with the message in the local coding database without encryption. Expand the photo count on the message to see the images again. Later messages can include previous answers in their context. Reattach an image if you want Vision to inspect it again.

## Follow a turn

The activity button beside **Graph** shows the current agent, task and elapsed time. Select it to see live progress and the steps already completed. When the turn finishes, the button collapses to **Activity**. Reopen it for a timeline of Tech Lead handoffs, model calls, results, the Vision report and source excerpts when available. Active time adds up completed agent work and excludes time waiting for your approval. The summary uses recorded events and makes no additional model calls.

## Arrange the agent graph

Open **Agent graph** to see the coding team, even before sending your first message. The **Tech Lead** delegates work through twelve local actor mailboxes. **Vision** reads attachments, **RAG Router** chooses how to retrieve evidence, **Indexer** finds source excerpts, and **Discussion** answers questions or identifies the next task. **Planner** defines file changes, **Coder** drafts them, **Reviewer** checks the proposal, and **Tester** detects and runs approved test commands. **Repository** handles direct Git requests. **Visual QA** scopes the check and asks for approval. The **Browser Agent** captures the app in the sandbox. The **Visual Inspector** compares the images and marks differences. **Vision** assesses the approved views. The worker saves each handoff and runs one model request at a time.

The **Coding team** view dims specialists that have no activity in this turn. Select **Conversation flow** to see just the recorded routes, including Ollama requests. Open **Graph** on an earlier reply to inspect that turn. Each view saves its own layout. Choose **Full screen** to expand the graph. Drag the background to pan and scroll to zoom around the pointer. **Fit graph** brings the visible nodes into view without changing their arrangement.

Drag an agent card to move it, or focus it with Tab and use the arrow keys. Hold Shift for larger steps. The browser saves positions for that turn when you release a card or move it with the keyboard. **Reset layout** removes the saved positions and restores the default arrangement. These changes affect only the graph view in this browser. The agents and their message routes stay the same.

## Review edits and run checks

In **Auto**, reply “Go ahead and make those changes” to turn a discussion into a concrete proposal. **Edit** goes directly to planning. **Ask only** stays read-only.

The **Coder** reads each target from the project and prepares one file at a time. While Ollama is streaming, the compact preview shows the latest lines being matched or written. Expand a finished file to inspect its diff, or collapse the preview to keep reading the chat. Servers that return a single response show the completed diff. Reloading the page reconnects to the active draft.

After the last draft, **Reviewer** compares the batch against the plan and current source, checks for conflicting paths and merge markers, verifies the rollback data, and checks syntax for supported files. This local check makes no model request. Open **Activity** to read the report.

For a separate read-only assessment, choose **Review** in the message menu or ask for a code review in **Auto**. Reviewer uses the selected model to look for defects and missing tests in retrieved excerpts and relevant conversation context. Ask right after a proposal to include its bounded draft excerpt. A review cannot apply changes or run tests.

Only validated changes enter the proposal. The live preview stays in memory and the working files stay untouched until approval. A proposed change stays in the workspace database while you ask follow-up questions.

- **Merge into project** creates, edits and deletes files after checking the whole batch against the original content. AGCTOR rechecks each file before writing. If a write fails, it attempts to roll back the batch, preserves intervening edits and lists paths that need manual review. The dashboard lists deletions for confirmation. Merge does not create a Git commit or merge branches.
- **Ignore** closes a proposal without applying it.
- **Revert** restores edited and deleted files and removes files created by that change. It checks all affected paths first and refuses if any changed or a deleted file was recreated. Empty directories can remain.

## Work on AGCTOR and publish changes

Keep the AGCTOR checkout under the coding root and choose **Work on AGCTOR** in a new chat. The shortcut prefers the running source checkout. A published host can also recognize a single checkout by its solution, Host project and coding team source. With multiple copies, pick the intended folder explicitly. Keep that project selected by itself for draft checks.

1. Choose **Explore coding agents** or ask about a feature. AGCTOR prioritizes named source paths and related implementation and test files alongside retrieved excerpts. The normal source restrictions still apply.
2. Request an edit and inspect the proposed diff. For Host C# changes the reviewer compares compiler diagnostics before and after the draft in memory, using the running dependencies. This advisory check excludes Razor, generators, other projects and tests. **Repair draft** prepares a follow-up message with the findings available to the agent. Review the replacement proposal before merging.
3. Choose **Check coding draft** on the latest proposal or **Run coding tests** for saved files. Send the request and review the sandbox approval. These commands also work without Ollama. They target the Host coding, visual check and sandbox test classes. Use the broader unit and integration checks for changes outside this area. Run visual QA separately for UI changes.
4. Choose **Merge into project** to write the reviewed changes. Rebuild and restart the Host to activate compiled changes. A published instance must be redeployed from the edited checkout. AGCTOR never launches a modified host as part of a Git request.

For AGCTOR tests, select a custom offline image in **Overview → Coding sandbox** with the .NET 10 SDK, Git and the restored NuGet cache available to the guest user. Include the .NET 8 runtime for the multi-target unit suites. Prepare the cache from the trusted checkout before running drafts. The stock Python and browser images lack the build dependencies. The guest has no network access and AGCTOR will never fall back to running the project's tests on the host.

The [sandbox image recipe](../docker/coding-sandbox/Dockerfile) restores dependencies in a separate build stage. On a trusted machine with Docker, run `docker build -f docker/coding-sandbox/Dockerfile -t agctor-checks:net10 .` from a reviewed repository root. Restore evaluates MSBuild files, so only build from trusted revisions. Rebuild when dependencies change. The image must already be in the selected provider’s local image store. A Docker build alone does not populate the Microsandbox cache.

Use the custom image name `agctor-checks:net10` for tests, enable **Reviewer** and **Tester**, and set a separate browser image for visual checks. Allow up to 4 GiB RAM and 240 seconds for a clean build. The focused tests use the running Host’s bundled Mermaid and DOMPurify scripts. Those two assets are included in the approved snapshot. The test image has no browser. A full ASP.NET visual check needs a separate image with Chromium, Node.js and the offline .NET dependencies.

Select **Git** in the composer or type a direct request in **Auto**. The Repository agent uses the primary project only. A local Git installation on the host handles the request. The agent does not send repository output to Ollama. The local chat database retains the output, including any diff you request.

With AGCTOR selected as primary, “check git status for Agctor project” reads the working tree directly. The name is checked against the primary folder and never switches projects. In **Auto** or **Ask only**, ask “Are there any outstanding changes in the current Git branch?” without attachments. The Repository agent checks the primary project directly, even without a selected model. It lists staged, unstaged, untracked and conflicted files. One file can have both staged and unstaged edits. A clean working tree can still have unpushed commits. Ahead and behind counts use the last known upstream state. To refresh it, request and approve a fetch, then ask again.

| Goal | Example messages |
| --- | --- |
| Inspect work | Git status, git diff, git log, git branches, git remotes |
| Prepare a repository | git init, git remote add origin https://host/owner/project.git |
| Work on a branch | Create branch feature/toolbar, switch branch main, merge branch feature/toolbar |
| Stage files | git add README.md, unstage README.md, stage all, unstage all |
| Commit | commit all: Improve diagram controls, git commit -m "Update toolbar" |
| Synchronize | fetch origin, pull origin main, push to remote main |
| Include saved changes | Commit and push everything |

**Commit & push** fills the composer. Review the primary project, branch, remote and pending files before approving. It includes all eligible saved changes, including edits made outside chat. Unmerged proposals stay in chat. **Push** alone sends existing commits. Pull and merge require a clean working tree and a fast-forward. If a commit succeeds and the push fails, the commit remains local for review and another push.

Only use trusted checkouts. Git runs on the host and may invoke installed hooks, signing tools and saved credentials. Use a regular repository under the coding root and a credential-free HTTPS or SSH remote. The agent also accepts a sibling bare repository for local testing. Staging follows the coding workspace source policy and also accepts the root .gitignore. Force pushes, destructive resets, arbitrary shell commands and custom repository transport settings are excluded.

## Verify a UI change

When you merge a visible change in Coding, AGCTOR uses the planner’s suggested page and the changed files to decide whether to offer a visual check. For a draft, select **Check UI** before merging. The sandbox uses the **Tester** grant for saved files and **Reviewer** for drafts. A chat can have multiple projects attached, but a visual check needs a change confined to one project.

**Recheck UI** refreshes an unmerged draft against the latest source before requesting approval. Each original edit must still match exactly once, in order, without overlap. AGCTOR checks the whole batch and updates the rollback data together. Revert preserves unrelated changes made before the refresh. If a file changes after approval, request a new check. If a conflict blocks the refresh, resolve it and recheck, or select **Regenerate draft** to replace the proposal in the same chat turn. No project files change until you merge.

1. Keep your normal test toolchain selected. With a built-in toolchain, Visual QA uses Chromium and Node in a separate browser image. On Microsandbox the first approved visual run downloads this image if missing. To prepare it in advance, select **Prepare browser** under [Visual checks](http://localhost:5274/Dashboard#sandbox-visual). The probe uses a sample page without project data. Docker requires a locally cached image.
2. Review the project, routes, viewports, browser actions and Ollama destination. **Run & verify** sends the updated page views to this turn’s vision model, one at a time. **Capture only** keeps everything local, including when vision support is unknown. **Skip** leaves files unchanged. Source or policy changes invalidate approval.
3. Expand **Visual QA** below the diff. Select a thumbnail to see checks for that view. A checkmark means the indicated review or action passed. **Captured** means you can inspect the image yourself. A failed action overrides a positive model verdict. Missing evidence is reported as inconclusive.
4. Choose **Compare changes** for a side-by-side view. Use **Slider** to move the split or **Difference** to see changed pixels in purple. Toggle **Highlights** to inspect the original image. Zoom, drag to pan, or download the current view as a PNG.
5. Select a numbered marker or click a region, then choose **Refine selection**. Review the route, coordinates and related files in the composer, describe your change, and send when ready. **Attach screenshot to message** adds a marked copy through the usual photo and model checks. The follow-up creates a fresh proposal. The previous draft stays unmerged.

The inspector compares element positions and pixel differences. Green indicates additions, blue indicates modifications, purple indicates areas affected by a fix request, dashed red appears on the original view for removals, and orange calls out possible overflow. Markers and source matches are estimates. Animation and changing data may produce differences. More than five markers are grouped, with an option to expand the individual changes. **New page** identifies a newly created page file and has no baseline.

A comparison runs the original source separately in a second disposable sandbox after checking the revised app. Only matching routes and viewport sizes can be compared. When the original cannot run, the current screenshot remains available. Baselines and interaction screenshots stay local unless you explicitly attach one to a message. Screenshots are stored separately from attachments in the local coding database without encryption. **Recheck UI** requests fresh approval and a new gallery replaces the previous captures for that turn. Older single screenshots remain readable. A failed or stopped check leaves the original merge and revert controls available.

Each check includes up to six concrete routes, with the planner’s route first. Detection covers static HTML, Razor Pages, explicit Razor component routes and common file-based JavaScript page routes. Dynamic routes need a concrete path. The default viewport is 1280 × 800. Mobile, responsive and fullscreen requests also check the primary route at the alternate size of 390 × 844 or 1280 × 800. A fullscreen request checks the button, expansion and Escape independently at both sizes. The inspector highlights the detected control even if it already appeared in the baseline. If Vision reviewed the primary view successfully but its second request fails, the inspector can report **Browser verified** for the fullscreen interaction when all six checks pass. A negative Vision verdict, incomplete checks or additional layout requirements still need attention. Use **Recheck UI** to rerun an older gallery. Other actions, authenticated screens and pages that require prior navigation may still need manual review. No personal cookies, host browser session or host project directory is mounted.

For AGCTOR CodeGraph diagram edits, the built-in browser runs the Mermaid component with a sample flowchart. It uses the selected draft or saved renderer, page styles and AGCTOR’s bundled Mermaid and DOMPurify libraries. The approval and report label this as a component check. This preview does not launch ASP.NET or read previous chats.

The toolbar in chat-diagrams.js provides **Fullscreen**. Select **Exit fullscreen** or press Escape to return to the inline view. If a changed script or stylesheet is outside the component preview, Visual QA identifies the omitted asset and withholds a passing verdict.

For full application checks, set **Custom browser image** under **Visual checks** and save settings. The image must already be cached. The browser probe verifies that a sample page can be captured. App-specific dependencies are checked when the app starts. Existing custom test images continue to serve both purposes unless you choose a separate browser image.

| App | Guest requirements |
| --- | --- |
| Static HTML | Visual UI preset. The embedded Node server serves the changed page or index.html. |
| Node web app | An npm dev or start script that listens on port 4173. Supply dependencies in the image, for example through a global toolchain and a configured NODE_PATH. |
| ASP.NET Core | A web SDK project, a compatible .NET SDK, an offline package cache accessible to UID 65534 and any required runtime assets. The runner uses dotnet run without launch profiles. |

Custom browser images need Node.js 22 or newer and Chromium at `/usr/bin/chromium`, `/usr/bin/chromium-browser`, `/usr/bin/google-chrome` or the standard Playwright browser directory. Use a writable temporary directory and provide any application assets omitted by the source filter. Docker runs with an empty temporary filesystem, so use preinstalled global tools or dependencies outside that filesystem. Only use trusted projects and images. Chromium runs with its internal sandbox disabled inside the unprivileged guest. Prefer Microsandbox for VM isolation. Nothing falls back to a host browser or host app.

## Configure the coding sandbox

Execution starts disabled. On [Overview](http://localhost:5274/Dashboard#sandbox), open **Coding sandbox** and select **Microsandbox** for a local Linux microVM or **Docker** for a local Linux container. Docker shares its host kernel. Prefer a VM for unfamiliar projects. Keep the host, runtime and images patched.

1. Open **Set up Microsandbox** on the host's localhost dashboard. Choose Python, .NET, Node.js, Go, Rust or Visual UI. **Install & verify** downloads the official [Microsandbox 0.8.5 release](https://github.com/superradcompany/microsandbox/releases/tag/v0.8.5) for Apple silicon, Linux x64/ARM64 or Windows x64/ARM64. AGCTOR verifies the archive against its pinned SHA-256, then installs the CLI and firmware together in the current account’s private `~/.agctor/msb-0.8.5` folder. No admin privileges, installer scripts or PATH edits are used. Existing installations are reused by **Prepare & verify**.
2. Setup checks the host with `msb doctor`, caches the selected public image if missing, then creates and removes a test VM with synthetic input. Visual UI captures a sample page and other language presets check the toolchain version. AGCTOR Host keeps the setup running when you leave Overview. Return to see the current step or result, including the unsaved image and resource limits. **Cancel setup** explicitly stops the job. Restarting the host ends it. A retry reuses completed downloads. Hardware virtualization must be available to the AGCTOR process. OS-level permissions and features such as Linux KVM access or Windows Hypervisor Platform may require an administrator. The portal does not change those settings.
3. The presets include the language tools. Tests run offline, so project-specific packages must already be available in the image. For a prepared image, choose **Custom local image** and enter a cached tag or digest. The managed CLI uses its installation folder as `MSB_HOME`, including its own image cache. Custom images are never downloaded by AGCTOR. Prefer an immutable digest for repeatable approvals. Docker users need an existing local Docker installation and a preloaded image, then **Check sandbox**. Both providers require a Linux image with `/bin/sh`, `mkdir`, `tar`, `cat` and writable `/tmp` for UID 65534.
4. Grant **Tester** permission to run saved files and optionally **Reviewer** permission to check unmerged changes. Set resource limits and select **Save settings**. Settings are stored in the user's local application data under `Agctor/sandbox.json`. Set `Agctor:Sandbox:SettingsPath` to change this location. Keep it outside any agent-editable workspace.
5. In Coding, choose a test suite or ask to run tests. For an unmerged single-project proposal, select **Test draft** immediately after the proposal, then send the request. Review the detected command, project, image and file count. **Run in sandbox** authorizes that snapshot. **Skip** executes nothing. If the files or settings change, retry the request for a new approval.

Administrators can set an absolute CLI path through `Agctor:Sandbox:Executables:microsandbox` or `Agctor:Sandbox:Executables:docker`. Set `Agctor:Sandbox:RuntimeRoot` to change the managed runtime parent directory. Keep both runtime and settings outside agent-editable workspaces. A missing CLI override blocks managed installation. Setup needs network access to GitHub release assets and the selected image registry. The host HTTPS proxy is available to image downloads only. Setup leaves agent permissions unchanged until settings are saved.

Tester uses the selected primary project. Click the project's name to move the **Tests** label in a multi-project chat. Reviewer overlays draft edits, creations and deletions in memory. No test changes are copied back. Merge remains a separate action. View the sandbox handoff under **Graph → Conversation flow**.

Each approval gets a fresh guest. Related suite commands run together after one file transfer. AGCTOR sends a filtered source snapshot over standard input, disables guest networking and automatic image pulls, runs as a non-root user and requests cleanup after success, failure or cancellation. Saving settings cancels active checks and invalidates outstanding approvals. Failed setup never triggers a local test process. If cleanup fails, inspect the named local runtime instance before continuing.

The snapshot uses the coding source filter and excludes hidden paths, symlinks, appsettings, common local settings and credential filenames, dependencies, build outputs and unsupported files. Limits are 5,000 files, 32 MiB total and 256 KiB per included file. Projects that require omitted fixtures, executable bits, external services or downloads may need a purpose-built image. Filename filters cannot detect secrets embedded in source. Treat test output as untrusted. These protections apply to the Coding workspace, and do not isolate the separate SDK Code Executor or third-party tools.

### Adding a provider

Implement `ISandboxProvider` and register it as a singleton alongside the other providers in `HostWebServiceExtensions`. Use a unique stable ID. Overview discovers its name and description automatically. The trusted adapter receives the in-memory snapshot and structured argument lists. It must enforce local isolation, resource limits, bounded output, cancellation and cleanup. Use the same sample check to validate it. Agent handlers use `IAgentSandbox` for approval and execution. Access is restricted by role in `SandboxService.ForAgent`. There is no public command execution endpoint.

### Detected test suites

| Project | Unit tests | Integration tests |
| --- | --- | --- |
| .NET | Project filenames containing Test with no Integration in the path | Test project filenames with Integration in the path |
| npm | `test:unit` script | `test:integration` script |
| Python unittest | `tests/unit` or `unit_tests`, with discovery for unsplit Python projects | `tests/integration` or `integration_tests` |
| Rust | `cargo test --lib` | Individual Rust test files under `tests/` |

## Use local and remote Ollama servers

1. Open **Manage servers** on [Overview](http://localhost:5274/Dashboard) or in the model picker on [Coding](http://localhost:5274/Dashboard/CodeGraph). The initial list includes localhost and the current app endpoint.
2. Add a name and the base URL reachable from the AGCTOR Host, such as `http://desktop:11434` on a private network or `https://desktop.example/ollama` through a trusted bridge. Leave off `/api/chat`. Use only trusted servers because they receive project excerpts.
3. Select the server and a model. **Set coding default** saves the pair independently of the rest of AGCTOR. **Set app default** on Overview changes the app runtime and its existing configuration files. **Follow app default** clears the separate coding preference.
4. Choose a model from the **Ollama model** dropdown in Coding. This browser remembers the last server and each server's last selected model across visits. Setting a new coding default takes precedence. Each run keeps its own destination for chat, revisions and optional embeddings, even if the defaults change.

The picker refreshes the selected server's installed models on focus, on **Refresh models** and every 45 seconds while the page is visible and the server manager is closed. If discovery is unavailable, enter a tag manually. If the server itself is offline, the task cannot reach it. AGCTOR does not silently forward code to a different server.

## Local configuration

Use Host environment variables or the equivalent nested keys in appsettings.User.json. Restart the Host after changing the root or database.

| Setting | Behavior |
| --- | --- |
| Agctor__Coding__Root | Defaults to the Projects directory in the current user's home. Use an absolute path to a trusted parent directory. |
| Agctor__Coding__StorePath | Defaults to Agctor/coding.db under the OS local application data directory. Keep it outside the project tree. |
| Agctor__LLM__OllamaApiUrl | Existing AGCTOR endpoint, for example http://127.0.0.1:11434 or a private desktop server. |
| Agctor__LLM__DefaultModel | Default chat tag. Use an installed model such as qwen4:35b-a3b or gemma4. The selected tag is fixed per run. |
| Agctor__LLM__ServersPath | Optional path for the named server list and coding default. Defaults to the gitignored appsettings.ollama.local.json in the Host directory. Restart after changing the path. |
| Agctor__Coding__EmbeddingModel | Optional Ollama embedding tag such as nomic-embed-text. Leave unset for sparse search alone. |

The coding API accepts same-origin local requests with the X-Agctor-Coding header set to 1. Keep the Host private. Do not expose it through a reverse proxy. A configured remote Ollama endpoint receives task text and source excerpts. The private SQLite database stores prompts, selected source excerpts, patches, test output and run history in plaintext. Use a trusted root and keep sensitive files out of it. The scanner skips hidden paths, selected secret filenames, linked paths and common output directories. It does not interpret every ignore rule or detect secrets embedded in source code.

## How the coding team chooses context

Open **Agent graph** to see the RAG Router’s decision. Expand **Retrieval** in the turn’s activity to check which provider ran and whether it fell back. The router uses local rules on the goal, feedback, mode and project selection. It runs before indexing, including replans, without an extra chat model call. Test-only commands can skip retrieval.

| Task | Source search | Optional project evidence |
| --- | --- | --- |
| Locate a named symbol or file | CodeGraph identifier and file search | None |
| Focused change in natural language | CodeGraph with optional Ollama reranking | None |
| Architecture, dependencies, reviews or multiple projects | GraphRAG Zero (AGCTOR) | Live files across the selected projects |
| Investigate a regression or change history | GraphRAG Zero (AGCTOR) | Graphiti |
| Recall earlier decisions or conventions | GraphRAG Zero (AGCTOR) | Cognee |
| Compare code with documented requirements | GraphRAG Zero (AGCTOR) | LightRAG |

AGCTOR’s independent implementation is inspired by [Microsoft Research’s GraphRAG Zero](https://www.microsoft.com/en-us/research/story/the-evolution-of-graphrag-advancing-systems-and-evaluation-together/). It ranks chunks across the allowed source snapshot, connects them by distinctive shared terms, file references and optional embedding clusters, then discounts repeated topics. It uses no generative model for this step. When there are no graph matches the Indexer falls back to CodeGraph.

### Enable local semantic search

Open **RAG providers → GraphRAG Zero (AGCTOR)**. Leave the embedding model blank for term and file links. To add semantic clusters, enter an installed local Ollama embedding model such as `nomic-embed-text`. Saving in this dashboard also selects the Project Memory default. To keep a different default, set `Agctor:Rag:GraphRAGZero:EmbeddingModel` directly in the host configuration. The local embedding client always uses loopback, with `OllamaPort` defaulting to 11434. It is separate from the chat server and the focused search reranker.

The provider stores ingested documents in SQLite at `Agctor:Rag:GraphRAGZero:DatabasePath`, defaulting to the local application data folder under `Agctor/topic-graph.db`. Use **Index data** and **Test retrieval** with the same collection name. Reingesting a path replaces its document in that collection. Coding scans live files independently. With embeddings enabled, the provider sends eligible chunks to local Ollama in batches, caching content hashes and vectors. Each embedding pass has a 20-second budget. Completed batches survive a timeout, and retrieval continues with shared terms.

### Connect existing collections

Coding uses live source by default. To supplement it for one project, add only the providers you want to the host's `Agctor:Coding:RagCollections` configuration. Replace `demo` with the exact project folder name and each value with an indexed collection. The example below shows the shape of the section.

```json
{
  "Agctor": {
    "Coding": {
      "RagCollections": {
        "demo": {
          "GraphRAGZero": "demo-docs",
          "Graphiti": "demo-history",
          "Cognee": "demo-decisions",
          "LightRAG": "demo-docs"
        }
      }
    }
  }
}
```

For history, decisions and documentation, the router can use a mapped local GraphRAGZero collection when the corresponding specialist is unconfigured. A mapped provider receives the current goal, which may include text pasted into the prompt. The router does not append scanned source, attachments, prior messages or test output to that request. LightRAG uses its shared index, so map it only when its entire index is appropriate for that project. Multi-project turns skip collection queries. If a collection is unavailable, empty or exceeds the eight-second budget, live source remains available. Memory excerpts enter the model prompt separately from editable source paths.

## Cost and limits

- The worker uses AGCTOR in-memory mailboxes. SQLite checkpoints each turn. A browser refresh does not cancel work. Concurrent runs with the same primary project are rejected.
- A scan reads supported UTF-8 text files up to 256 KiB each, with a limit of 8,000 files or 24 million characters. The UI marks a partial index. Up to eight recent projects share those same limits for cached hashes, symbols and sparse vectors. Refreshes verify file contents, reuse unchanged vectors and rebuild links. A scan retries once if a file changes during a read.
- Retrieval scans each selected project separately. With multiple projects, filenames include the folder, such as `app/README.md` and `api/README.md`. Retrieval weights identifier parts and source terms by frequency and expands likely neighbors from unique declarations and imports. These links are estimates. For focused hybrid searches with coding embeddings enabled, one batch reranks up to 18 candidates by combining cosine and sparse ranks. An unavailable embedding model falls back to sparse ranking. Retrieval normally returns up to six excerpts, allowing one per project for larger selections.
- Hybrid retrieval caches embeddings for five minutes with a 4 MiB budget. It sends only missing inputs for the selected server and model. A rejected batch falls back to sparse ranking.
- Chat uses structured JSON, a 16,384-token context setting and two correction attempts per invalid plan or file. A transient HTTP 429, 502, 503 or 504 may trigger one short retry within the original deadline. An interrupted stream cannot become a patch.
- Plans can touch up to 12 supported source files. Existing files use unique literal replacements. In large files the Coder reads a window of up to 9,500 characters near a named symbol or retrieved excerpt. Large edits may need a smaller task. Directory deletion and native renames are unsupported.
- Validation checks patch consistency and parses C#, JSON and selected XML files. Other formats receive text checks only. Successful syntax checks do not establish that a project builds.
- Coding test execution requires an enabled sandbox and per-run approval. The default deadline is 120 seconds.
