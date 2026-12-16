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

**Recent chats** groups the latest 100 runs into threads. Opening a thread restores its project list and up to 30 turns. AGCTOR considers the last six turns when assembling model context, skipping turns that used any project no longer attached. This context can include draft edits and test results. Changing the model or server for a follow-up shares that context with the newly selected server.

## Edit or retry a message

Use the pencil beside your message to edit it in place. Press Enter or **Save & retry** to replace its reply. Shift + Enter adds a line and Escape cancels the edit. Use the circular arrow to retry without editing. Hover over older messages to reveal the controls.

A retry uses the original projects, model, mode and photos, and reads the current project files. It refreshes that turn’s activity and keeps later replies unchanged. Retry a later reply separately if you want it to use the updated context. Unmerged proposals ask for confirmation before replacement. For merged changes, use **Revert** first or send a follow-up.

## Check context usage

Click the ring beside **Send** to see the last model request in this chat. The bar splits the configured context window into input, generated output and free space. Each agent gets a separate window. The meter uses Ollama’s reported token counts when available. An ≈ marks an estimate. If no counts are available for a chat, the ring shows the retained chat text and draft instead.

**Next message** estimates the text of your draft and the eligible history from the last six turns. It excludes source excerpts, instructions and images. Text estimates use roughly four UTF-8 bytes per token and can vary by model and language. Changing projects updates this estimate without sending anything to Ollama.

## Share screenshots and photos

Use **Add photo**, drop files onto the conversation, or paste an image with Ctrl+V or ⌘V. Click a thumbnail to enlarge it or use × to remove it. Attach up to four JPG, PNG or WebP images per message, up to 20 MB each. The browser prepares each image locally, limiting it to 1920 pixels on its longest side and 2 MB. Sending a photo without text asks for a description.

Choose a model marked **Vision** on the selected Ollama server. AGCTOR checks the model's advertised capabilities when you attach a photo or switch models, and again before starting work. If it cannot confirm vision support, change models or remove the photos to send. Use **Auto**, **Ask only** or **Edit**. Test-only commands do not take images.

The **Tech Lead** coordinates the coding agents. When you attach images, **Vision** inspects them together on the selected Ollama server before code search. It receives your goal and the images. It sends its observations and search terms back to the Tech Lead. The other agents use that report for this turn without resending the images. Open **Vision report to Tech Lead** in the reply to check what Vision saw. Text-only messages skip Vision.

AGCTOR stores the images and report with the message in the local coding database without encryption. Expand the photo count on the message to see the images again. Later messages can include previous answers in their context. Reattach an image if you want Vision to inspect it again.

## Follow a turn

The activity button beside **Graph** shows the current agent, task and elapsed time. Select it to see live progress and the steps already completed. When the turn finishes, the button collapses to **Activity**. Reopen it for a timeline of Tech Lead handoffs, model calls, results, the Vision report and source excerpts when available. Active time adds up completed agent work and excludes time waiting for your approval. The summary uses recorded events and makes no additional model calls.

## Arrange the agent graph

Select **Agent graph** for the latest turn or **Graph** on an earlier reply. Choose **Full screen** to expand the graph. Drag the background to pan and scroll to zoom around the pointer. **Fit graph** brings the visible nodes into view without changing their arrangement.

Drag an agent card to move it, or focus it with Tab and use the arrow keys. Hold Shift for larger steps. The browser saves positions for that turn when you release a card or move it with the keyboard. **Reset layout** removes the saved positions and restores the default arrangement. These changes affect only the graph view in this browser. The agents and their message routes stay the same.

## Review edits and run checks

In **Auto**, reply “Go ahead and make those changes” to turn a discussion into a concrete proposal. **Edit** goes directly to planning. **Ask only** stays read-only.

The **File Editor** reads each target from the project and prepares one file at a time. While Ollama is streaming, the compact preview shows the latest lines being matched or written. Expand a finished file to inspect its diff, or collapse the preview to keep reading the chat. Servers that return a single response show the completed diff. Reloading the page reconnects to the active draft.

Only validated changes enter the proposal. The live preview stays in memory and the working files stay untouched until approval. A proposed change stays in the workspace database while you ask follow-up questions.

- **Merge into project** creates, edits and deletes files after checking the whole batch against the original content. The dashboard lists deletions for confirmation. Merge does not create a Git commit or merge branches.
- **Ignore** closes a proposal without applying it.
- **Revert** restores edited and deleted files and removes files created by that change. It checks all affected paths first and refuses if any changed or a deleted file was recreated. Empty directories can remain.

Tests run in one project at a time. In a multi-project chat, click a project name to move the **Tests** label to that project. A **New** project stays first until you merge its creation or detach it. Tests run against the files currently on disk, so merge a draft first to test it. Review the proposed command and approve it only for a trusted project. If AGCTOR cannot identify a matching suite, it reports that in chat. **All tests** uses the project's detected default command. Separate suite detection uses these conventions.

| Project | Unit tests | Integration tests |
| --- | --- | --- |
| .NET | Project filenames containing Test with no Integration in the path | Test project filenames with Integration in the path |
| npm on Unix | `test:unit` script | `test:integration` script |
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

## Cost and limits

- The worker uses AGCTOR in-memory mailboxes. SQLite checkpoints each turn. A browser refresh does not cancel work. Concurrent runs with the same primary project are rejected.
- A scan reads supported UTF-8 text files up to 256 KiB each, with a limit of 8,000 files or 24 million characters. The UI marks a partial index. The last workspace's content hashes and sparse vectors stay in memory. Refreshes reread content to detect edits and reuse unchanged vectors.
- Retrieval scans each selected project separately. With multiple projects, filenames include the folder, such as `app/README.md` and `api/README.md`. Retrieval weights identifier parts and source terms by frequency and expands likely neighbors from unique declarations and imports. These links are estimates. With embeddings enabled, one batch reranks up to 18 candidates by combining cosine and sparse ranks. An unavailable embedding model falls back to sparse ranking. Retrieval normally returns up to six excerpts, allowing one per project for larger selections.
- Chat uses structured JSON, a 16,384-token context setting and two correction attempts per invalid plan or file. Plans can touch up to 12 supported source files. Existing files use unique literal replacements. Large edits may need a smaller task. Directory deletion and native renames are unsupported.
- Validation checks patch consistency and parses C#, JSON and selected XML files. Other formats receive text checks only. Successful syntax checks do not establish that a project builds.
- The runner detects a root-level .NET, npm (Unix), Go, Rust or Python project, then offers a fixed test command with a three-minute deadline. The command executes on the host with the user's permissions, without a sandbox. A successful process exit does not guarantee that the runner discovered tests. Files are replaced individually. Keep version control or a backup for recovery from interrupted writes.
