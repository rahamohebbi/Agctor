# Coding workspace

Start the Host with the .NET 10 SDK and open [Coding](http://localhost:5274/Dashboard/CodeGraph) on localhost. The workspace works independently of the CodeGraph demo. Expand **CodeGraph scenario diagnostics** to use the original actor tree, chat and vector debugger.

1. Select **New project** and enter a folder name, or **Open existing** and choose a direct child of the configured coding root.
2. Describe the task. For example, “Build a Python expense tracker with CSV import, monthly totals and unittest coverage.” Choose an installed Ollama chat model or enter its full tag.
3. Select **Start coding**. A local actor indexes the source, the planner picks up to 12 files, and the coder drafts each file separately. Inspect the plan, source excerpts, linked files and agent activity.
4. Review all edits. **Revise** accepts feedback. **Apply changes** checks the original content hashes before writing. Stopping before approval leaves the project untouched. Stopping after approval does not undo saved changes.
5. Run the offered test command only for a trusted project. On failure, **Prepare fix** sends a bounded portion of the test output to the selected model. The next patch requires a new approval. Use **Run history** to return to an active run or inspect the latest 100 runs.

## Use local and remote Ollama servers

1. Open **Manage servers** on [Overview](http://localhost:5274/Dashboard) or [Coding](http://localhost:5274/Dashboard/CodeGraph). The initial list includes localhost and the current app endpoint.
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

- The worker uses AGCTOR in-memory mailboxes with one active turn across projects. SQLite checkpoints each turn. A browser refresh does not cancel work. Concurrent runs for the same project are rejected.
- A scan reads supported UTF-8 text files up to 256 KiB each, with a limit of 8,000 files or 24 million characters. The UI marks a partial index. The last workspace's content hashes and sparse vectors stay in memory. Refreshes reread content to detect edits and reuse unchanged vectors.
- Retrieval weights identifier parts and source terms by frequency and expands likely neighbors from unique declarations and imports. These links are estimates. With embeddings enabled, one batch reranks up to 18 candidates by combining cosine and sparse ranks. An unavailable embedding model falls back to sparse ranking. At most six excerpts reach the planner.
- Chat uses structured JSON, a 16,384-token context setting and two correction attempts per invalid plan or file. Large edits may need a smaller task. Existing files use unique literal replacements. File deletion and renaming are unsupported.
- Validation checks patch consistency and parses C#, JSON and selected XML files. Other formats receive text checks only. Successful syntax checks do not establish that a project builds.
- The runner detects a root-level .NET, npm (Unix), Go, Rust or Python project, then offers a fixed test command with a three-minute deadline. The command executes on the host with the user's permissions, without a sandbox. A successful process exit does not guarantee that the runner discovered tests. Files are replaced individually. Keep version control or a backup for recovery from interrupted writes.
