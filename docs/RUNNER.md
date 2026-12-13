# werkstatt-runner

A small program in the Dev Linux (`runner/Dev.Runner`, .NET 10, no package) that starts and stops `claude` sessions per project in tmux and collects their hook events. The page (step 2b) talks to it over one HTTP link. It never opens a port to the outside (PLAN 5).

## Config (environment only)

| Variable | Meaning |
|---|---|
| `RUNNER_KEY_SHA256` | hex SHA-256 of the key; the key itself is never stored |
| `RUNNER_PROJECTS` | root folder of the projects; a project is one folder directly below it |
| `RUNNER_STATE` | state folder: `meta/`, `settings/`, `sessions/<uuid>.jsonl` |
| `RUNNER_ACCOUNTS` | one sub-folder per Claude account, used as `CLAUDE_CONFIG_DIR` |
| `RUNNER_LISTEN` | `address:port` of the page link (default `127.0.0.1:8780`) |
| `RUNNER_ENGINE_CLAUDE` | path of the `claude` binary (default `claude`; tests use a fake script) |
| `RUNNER_TMUX_SOCKET` | optional: own tmux server (`tmux -L`), used by the tests |
| `RUNNER_ASK_TIMEOUT_MINUTES` | how long the tool `ask` waits for the owner, 1 to 720 (default 30) |
| `RUNNER_CHECK_CMD` | the check command for `check_run`, split at spaces and started as a program, never through a shell (default: `devq nice -n 10 <project>/base/tools/check.sh`); `--quick` is added unless `full` is asked; tests put a stub here |
| `RUNNER_CHECK_TIMEOUT_MINUTES` | time limit of one check, 1 to 240 (default 30) |
| `RUNNER_SHOT_CMD` | the words in front of `bash base/tools/walkthrough.sh --pictures ...` for the tool `screenshot`, split at spaces (default `devq nice -n 10`); tests put a stub here |
| `RUNNER_SHOT_TIMEOUT_MINUTES` | time limit of one picture run, 1 to 60 (default 20) |
| `RUNNER_GIT_AUTHOR` | author and committer of `version_save`, `Name <email>` (default the owner's GitHub noreply address) |
| `RUNNER_TOOLS_DIR` | the tools folder (default `/opt/tools`), see "Tools" below |
| `RUNNER_TOOLS_NIGHTLY` | time of the nightly update, `HH:mm` local (default `03:30`) |
| `RUNNER_TOOLS_NIGHTLY_COMMAND` | the words in front of `tools update <tool>` (default `devq nice -n 10 <this program>`, without `devq` where it is missing; tests put a stub here) |
| `RUNNER_TOOLS_DOTNET_CHANNEL` | the .NET channel the SDK is taken from (default `10.0`; an app's `global.json` pins the major version) |
| `RUNNER_TOOLS_NPM` | the `npm` program for Claude Code and Codex (default `npm`) |
| `RUNNER_SKILLS` | folder of the skills handed to sessions (default: `skills/` beside the program, built from `runner/skills/`) |
| `RUNNER_ANTHROPIC_KEY_FILE` | path of the file with the Anthropic API key; it must be a plain file with mode 600, else the SDK account is not offered (see "Second engine") |
| `RUNNER_SDK_BUDGET_USD` | budget in USD of one SDK session, above 0 and at most 1000 (default 5) |
| `RUNNER_SDK_DIR` | folder with `werkstatt-sdk.mjs` and its `node_modules` (default: `engine-sdk/` beside the program) |
| `RUNNER_NODE`, `RUNNER_TMUX` | paths of `node` and `tmux` (default: found on PATH; tests use stand-ins) |

## API (HTTP, JSON, `Authorization: Bearer <key>` on every request)

- `GET /v1/health` gives `{ok, version}`.
- `GET /v1/accounts` gives `{accounts:[name]}` (names only).
- `GET /v1/projects` gives `{projects:[name]}`: the kebab-case folders directly under `RUNNER_PROJECTS`, no link leaving the root, sorted, at most 200.
- `GET /v1/sessions` gives `{sessions:[{id, project, account, name, state, started, lastEvent, lastText}]}`; state is `starting`, `running`, `waiting` or `stopped`.
- `POST /v1/sessions` with `{project, account, prompt?, name?}` starts a session (201): tmux session `wb-<uuid8>` in the project folder, running `claude --session-id <uuid> --name <name> --remote-control --settings <file> [-- <prompt>]` with `CLAUDE_CONFIG_DIR` set.
- `POST /v1/sessions/{id}/stop` kills the tmux session; state `stopped`.
- `GET /v1/sessions/{id}/events?after=<n>` gives `{events:[{n, time, event, tool, text}]}`, the events after line n, at most 200.
- `GET /v1/sessions/{id}/work` gives `{plan:[{id,title,state,note}], live:{text,time}, questions:[{id,text,choices,recommended,mode,asked}], checks:[{time,green,seconds,full,timedOut,lines,log}], versions:[{time,hash,message,branch}]}`: the plan, the live line, the questions that are open now, the last 20 checks and the last 50 saved versions (from memory; empty after a restart of the runner).
- `POST /v1/sessions/{id}/answers` with `{questionId, choice?, text?}` answers one open question: `choice` must be one of its choices, else `text` (1 to 2000 characters, no NUL). Gives `{ok:true}`; `404 unknown_question` when the question is not open (unknown, already answered, timed out); `400 invalid_answer`.

- `GET /v1/tools` gives `{tools:[{name, version, previous, newest, lastCheck, lastError, automatic, updating}]}` for `claude-code`, `codex`, `node`, `dotnet`, `gh`.
- `GET /v1/sessions/{id}/work?after=<rev>&wait=<seconds>`: the work view carries `rev` (a number that rises by one on every change of the session's work: plan, step, live line, question, answer, check, version, shots, request). With `after`, the runner answers at once when `rev` is above it; otherwise it waits until the next change or `wait` seconds (1 to 25; no `wait` means no wait) and answers the current view. A `wait` outside 1 to 25 is `400 invalid_wait`. The app's `WorkWatcher` uses it as a long poll (decision 26) and tells the live stream `/api/live/work` (topic `work`, region `work-<session>`); `IRunnerClient.WorkAsync(access, id, after, waitSeconds, ct)` gives such a call its own limit of `waitSeconds + 5` s.
- `POST /v1/sessions/{id}/requests/{requestId}` with `{state: "confirmed"|"declined"}` marks one open install or update request (Bearer key; event `Werkstatt.request_settled`). Gives the request; `404 unknown_request` when it is not open (unknown or already settled); `400 invalid_input` for another state. The work view lists the last 20 requests as `requests:[{id,kind,app,asked,state}]`. The app's service `SettleInstallRequest` (permission `dev.store`) settles them: on confirm it first starts the install or update through the store's `StoreInstaller` and marks the request confirmed only when that gave a job; on decline it marks it declined and never asks the store.
- `POST /v1/tools/{name}/update` starts the update and answers `202` with the tool at once (the download goes on; the page reads the list again). `POST /v1/tools/{name}/rollback` goes back to the previous version (200). `POST /v1/tools/{name}/auto` with `{on}` switches the nightly update (200). Unknown tool: `404 not_found`; `409 update_running` while this tool is being updated or rolled back (one at a time per tool); `409 no_previous`.

Errors: `{error:{code,message}}` with the codes `unauthorized` (401), `bad_request`, `invalid_project`, `invalid_account`, `invalid_prompt`, `invalid_name` (400), `not_found` (404), `too_many_sessions` (409), `body_too_large` (413), `start_failed`, `internal` (500).

## MCP server `werkstatt` (the tools of the agent)

Every session gets `--mcp-config <state>/mcp/<uuid>.json` (readable by the owner only): one HTTP server `werkstatt` at `http://127.0.0.1:<port>/mcp/<uuid>` with that session's own token in the `Authorization` header. The settings file allows the tools (`mcp__werkstatt`); `--add-dir <state>/skillhome` hands over the skills (`runner/skills/<name>/SKILL.md`, copied to `<state>/skillhome/.claude/skills/` at each start). `MCP_TOOL_TIMEOUT` is set to the ask timeout plus two minutes, so claude does not give up before the runner does.

The endpoint is JSON-RPC 2.0 over streamable HTTP, written by hand (one POST, one JSON answer; no batches, no streaming). Methods: `initialize`, `ping`, `tools/list`, `tools/call`; notifications get 202. An unknown method gives error -32601, an unknown tool -32602, bad JSON -32700. A tool whose input is wrong answers with `isError` and the reason (the agent can fix it); nothing throws.

| Tool | Input | Effect |
|---|---|---|
| `plan_set` | `steps[{id,title}]`, 1 to 30, id `a-z0-9_-` up to 32 and unique, title up to 120 | replaces the plan; every step `waiting` |
| `step_update` | `id`, `state` (waiting, running, check, done, red), `note` up to 300 | moves one step |
| `progress` | `text` | the live line; one line, cut to 200 characters |
| `ask` | `questions[{id,text,choices[],recommended}]` (1 to 10, text up to 500, up to 8 choices of up to 120, recommended one of the choices), `mode` (plain or technical, default plain) | shows the questions on the page and waits until all are answered, the ask timeout is over or claude drops the call; returns `{timedOut, answers:[{id,answer}]}` (a timeout gives the answers so far; the open questions are closed) |

The build loop (step 4), in the project folder of the session:

| Tool | Input | Effect |
|---|---|---|
| `check_run` | `full` (default false) | runs `base/tools/check.sh --quick` (without `--quick` for `full`) through `devq` with `nice -n 10`, as a program with an argument list; time limit 30 minutes (config), then the whole process tree is killed. Gives `{result: green or red, seconds, timedOut, lines, log}`: when red, at most 40 lines (the last 10 and the lines with `FAIL` or the word `red`, cut to 300 characters); the full log (at most 20 MiB) is written to `<state>/checks/<uuid>/<time>.log`. One check per session at a time (a second call: `check_running`). |
| `version_save` | `message`: one line, 1 to 120 characters, no control character | `git add -A` and `git commit` in the project folder with the configured author (name and email as `-c`, so author and committer); refused on `main`, `dev` and with no branch (`protected_branch`, `no_branch`) and with nothing to commit (`nothing_to_save`). Never pushes. Gives `{hash, branch}` (short hash). |
| `screenshot` | `pages[{name,path}]`, 1 to 8; name kebab-case up to 40, path starts with `/`, up to 200, no `..`, space, quote or `=` | makes the pictures of the app (375 and 1440 px, light and dark, made-up data) with the base's picture mode: `<shot cmd> bash base/tools/walkthrough.sh --pictures <state>/shots/<session>/<yyyyMMdd-HHmmss> "name=path name=path"` in the project folder (the pages are ONE argument), time limit 20 minutes (config), then the process tree is killed. Exit 3 gives `cannot_run` (no Chromium or Docker here), another exit gives the last 20 lines. Gives the png file names or the error. One run per session at a time (`shot_running`); the last 10 run folders are kept. |
| `install_request` | `app`: `^[a-z0-9-]{1,40}$` | records that the agent asks the owner to install the app (event `Werkstatt.request`); does not wait and installs nothing; returns "asked the owner; nothing happens until he confirms on the page" and the request id. At most 5 open requests per session (`409 too_many_requests`); a second open request for the same app and kind is refused (`409 request_open`). |
| `update_request` | `app`: as above | the same for an update of an installed app. |
| `kit_lookup` | `part`: letters only, 2 to 40 | the lines of `base/GUIDE-CONTENTS.md` with the part (at most 20) and the `///` lines of `base/src/Base.Ui/Components/<Part>/*.cs`; at most 60 lines. |
| `rule_lookup` | `id`: like `AUTH-03` | the line of `base/RULES-INDEX.md` and the paragraph of `base/RULES.md` (the rule's item up to the next item or empty line); at most 60 lines. |

The lookups read only fixed files below the project's `base/`; the part is matched against the names of the component folders (never used as a path), and a link in `base/` or on the way is refused. Each check is the event `Werkstatt.check` and each version `Werkstatt.version`. The skill `slice` (`runner/skills/slice`) holds the flow: step running, code, `check_run`, fix (at most 3 tries, then step red and `ask`), `version_save`, step done. Each picture run is the event `Werkstatt.shots`; the work view lists the last 10 runs (`shots`: id, time, ok, error, files). `GET /v1/sessions/{id}/shots/{runId}/{file}` (with the key) returns one png: the run id must be `yyyyMMdd-HHmmss`, the file `[a-z0-9-]+.png`, the file a plain file inside that session's shots folder, else 404. The app reads it with `IRunnerClient.ShotAsync` (at most 5 MiB) and the service `GetShot`. The tool call of claude waits for the longest of ask timeout, check limit and picture limit, plus two minutes.

At most 20 questions are open per session. The state is kept in memory per session; each change is also one event in the event file (`Werkstatt.plan`, `.step`, `.progress`, `.ask`, `.answer`, `.check`, `.version`), so the page's event list shows it. `Werkstatt.ask` makes the session state `waiting`, `Werkstatt.answer` `running`.

Security of the endpoint: only a loopback peer (else 403); the token is 32 random bytes per session, made at start, written only into that session's config file and never logged or put into an event; the runner keeps its SHA-256 and compares in constant time (as for the key). A missing, wrong or other session's token, an unknown session and a stopped session all give a bare 401. After a restart of the runner the tokens of running sessions are read from their config files again. The runner key does not open `/mcp`, and a session token does not open `/v1`. Body at most 64 KiB.

## Second engine: the Claude Agent SDK (`runner/engine-sdk/`)

The list of accounts has one more entry, `api-guthaben`, **only while the key file is usable**. A session started with it runs `node werkstatt-sdk.mjs <job.json>` in tmux (same project folder, same MCP config and token, same skills, same events) instead of `claude`; it is billed to the API credit. Stop works the same way (kill the tmux session). The prompt is required; `model` is optional in the start request (a `claude-...` name, default `claude-sonnet-5-5`, C-20). Package: `@anthropic-ai/claude-agent-sdk`, pinned exactly to 0.3.346 (DECISIONS 22). Install it where the runner runs: `npm ci` in the SDK folder (the lock file is part of the repository).

- **Key file:** the owner makes it once, in the Dev Linux: put the key in a file, `chmod 600` it, set `RUNNER_ANTHROPIC_KEY_FILE`. Missing, empty or any other mode: the account is not offered and a start gives `invalid_account`. The runner never reads the key. The job file holds only the file's path; `werkstatt-sdk.mjs` reads the key itself, checks the mode again, keeps it in memory and hands it to the SDK's process as `ANTHROPIC_API_KEY` in its environment (never on a command line, so not in tmux's arguments or `ps`). Every text the script posts has the key cut out. `CLAUDE_CODE_SUBPROCESS_ENV_SCRUB=1` asks Claude Code to keep credentials out of the tools' environment.
- **Job file:** `state/sdk/<uuid>.json` (mode 600, deleted at stop): prompt, project folder (checked to lie under the projects root), model, paths of the MCP config, skills and key file, budget, hook address (must be loopback). The script checks all of it again.
- **Budget:** `RUNNER_SDK_BUDGET_USD` per session, given to the SDK as `maxBudgetUsd` and checked by the script against `total_cost_usd` of every result; when reached the script closes the query and posts `Stop` and `SessionEnd` with the reason "stopped: the budget of N USD is reached". The cost is an estimate of the SDK, not a bill.
- **Events:** the script posts the hook JSON (tool use, notification, stop with `last_assistant_message`, end with `reason`) to `POST /hook/<uuid>` (loopback only, the session's MCP token, body up to 64 KiB, answers 204); the runner turns it into the same event lines as the `claude` hooks.
- **Tools without a question:** `mcp__werkstatt`, Read, Glob, Grep, Edit, Write, Bash; nobody can answer a question in this engine, anything else is refused.
- **Not checked:** no real key and no real SDK run (the tests use stubs: `engine-sdk/run-tests.sh` for the script, in a node container; `SdkEngineTests` for the runner). Open: whether a tool the agent runs can still read the key from the environment of the SDK's process (a printed key is cut from events, but not stopped), whether Claude Code in the SDK finds the skills through `additionalDirectories`, and the model name `claude-sonnet-5-5` against the live API.
## Tools (PLAN section 14)

The coding tools live in the tools folder: `<RUNNER_TOOLS_DIR>/<tool>/<version>/` and a link `current` per tool (relative, to the version folder). The image only puts `/opt/tools/*/current/bin` on the PATH (moving the CLIs out of the image is a later step). Code: `runner/Dev.Runner/Tools/`.

| Tool | Newest version from | Archive | Checked against |
|---|---|---|---|
| `claude-code` | npm registry JSON `@anthropic-ai/claude-code` | the registry's tarball, then `npm install` of that file | the registry's `sha512` integrity |
| `codex` | npm registry JSON `@openai/codex` | the same way | the same |
| `node` | `nodejs.org/dist/index.json`, newest LTS | `node-v<v>-linux-<arch>.tar.gz` | `SHASUMS256.txt` |
| `dotnet` | release-metadata `<channel>/releases.json`, `latest-sdk` | the SDK `.tar.gz` | the `hash` (sha512) in the metadata |
| `gh` | GitHub API `cli/cli` latest release | `gh_<v>_linux_<arch>.tar.gz` | the release's `gh_<v>_checksums.txt` |

An update: look up the newest version, and stop when it is the installed one; download (HTTPS only, also after a redirect; at most 1 GiB) into a `.tmp-` folder; compare the vendor's checksum (SHA-256 or SHA-512 of .NET, constant time) and install nothing on a mismatch; unpack (no path with `..`, no link leaving the folder) or let npm install the checked tarball; move the folder to `<version>/`; **self-test** `<version>/bin/<program> --version` (exit 0 and the version in the output, 30 s); then move `current` with one rename over a new link, so there is never a moment without a link. Any failure leaves `current` where it was, removes the new folder and stores the reason (at most 300 characters, no address). The version folder is a plain version (`1.2.3`, `1.2.3-rc.1`); anything else from a vendor is refused, and a tool name only counts when it is one of the five.

The previous version stays for the way back (`rollback` self-tests it, moves `current` and makes the version it leaves the previous one, so a second rollback goes forward again); older versions are deleted after each update. Per tool the state folder's `tools.json` holds the previous version, the newest seen, the last check, the last error and the switch "automatic" (default on for `claude-code`, `codex`, `node`, `gh`; off for `dotnet`). Only the installed version is not stored: the link says it.

One update per tool at a time: an in-memory claim and a lock file `<tool>/.lock` (the nightly job is a second process); a second update or a rollback meanwhile is `409 update_running`.

**Nightly:** at `RUNNER_TOOLS_NIGHTLY` (clock: `TimeProvider`) the runner starts, one after another, `devq nice -n 10 <runner> tools update <tool>` for every tool with "automatic" on (C-08). The same command line works by hand: `Dev.Runner tools update <tool>` or `tools list`; exit 0 when done or already current, 1 when the update failed.

**Running sessions keep their version.** A session started with a PATH that names the version folders (`ToolManager.SessionPath`: `<tools>/<tool>/<version>/bin`, not `.../current/bin`) keeps its tools while an update moves `current`. The function exists and is tested; it is **not wired into the session start yet** (`SessionService.cs` is under change in another branch), so for now a session finds the tools through `current` and a tool it starts after an update is the new one.

Not checked against the real vendors: the real file names and JSON of the five feeds (read from the vendors' documented shapes and the npm registry's answer, tested only with a local stand-in), `npm install` of the real Claude Code and Codex tarballs (platform parts, install step), the .NET and Node archives' layout, and a full run of the nightly job under the real `devq`.

## Hooks and state

Each session gets its own settings file with a command hook for SessionStart, UserPromptSubmit, PreToolUse, PostToolUse, Notification, Stop and SessionEnd. The command is `<runner> hook <uuid>`: it reads the hook JSON from stdin and appends one line (time, event, tool, text) to `sessions/<uuid>.jsonl` under a file lock. No network. Text is short: for Stop the last assistant message (if the hook input has it), for tools at most 200 characters of the command or path, never the transcript. The hook always exits 0, so it can never block Claude Code.

State: Notification or Stop gives `waiting`; PreToolUse, PostToolUse or UserPromptSubmit gives `running`; SessionEnd, a stop through the API or a vanished tmux session gives `stopped`; before any such event `starting`.

## Security

- The key is compared by SHA-256 with `CryptographicOperations.FixedTimeEquals`; nothing else of cryptography is written here (C-13).
- Project and account are kebab-case names of an existing folder directly under their root; `..`, slashes and links leaving the root are refused.
- Prompt at most 8000 characters without NUL; name at most 80 characters without control characters; body at most 16 KiB; at most 8 sessions run at once.
- Every program (tmux, claude) is started with an argument list, never a shell string. The prompt follows `--`, so it can never act as an option.

## Checked and not checked

Tested with a fake engine in real tmux. Not checked against the real `claude`: `check_run` with the real `devq` and `check.sh` (tests use a stub), the skill `slice`, the `--` before the prompt, `--remote-control` together with `--settings`, `--mcp-config` with an HTTP server and a Bearer header, skills from `--add-dir`, the permission entry `mcp__werkstatt`, and `MCP_TOOL_TIMEOUT` for a long `ask`.

The Stop hook input has no text of the answer (checked in Claude Code 2.1.346), only `transcript_path`; the runner reads the last assistant text from the end of that file (at most 256 KiB, anything unexpected gives an empty text). The transcript's shape is not documented, so this may need a change after a Claude Code update; the page then shows an empty last text, nothing breaks.

## The page side of the work (step 3a)

`IRunnerClient.WorkAsync` and `AnswerAsync` call the two work endpoints. The services `GetWork` (session id gives plan, live line, open questions) and `AnswerQuestion` (`AnswerInput`: session, question id, choice or text) live in `Service/Work/` and need the permission `dev.runner`, the same as starting a session. A question that is no longer open gives the error `runner_question_gone`. No page uses them yet.

The app's models carry the new lists: `RunnerWork.Checks` (`RunnerCheck`: time, green, seconds, full, timedOut, failing lines) and `RunnerWork.Versions` (`RunnerVersion`: time, hash, message, branch); `GetWork` returns them. An older runner sends none, so both are empty. No page shows them yet.
The page side of the tools (step 6a): `IRunnerClient.ToolsAsync`, `UpdateToolAsync`, `RollbackToolAsync`, `SetToolAutoAsync` and the services `ListTools`, `UpdateTool`, `RollbackTool`, `SetToolAuto` in `Service/Tools/` (permission `dev.runner`, all Execute, no tool). A refusal comes back as `tool_busy`, `tool_no_previous` or `runner_tool_gone`. No page uses them yet.
