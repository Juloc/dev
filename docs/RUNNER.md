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
| `RUNNER_GIT_AUTHOR` | author and committer of `version_save`, `Name <email>` (default the owner's GitHub noreply address) |
| `RUNNER_SKILLS` | folder of the skills handed to sessions (default: `skills/` beside the program, built from `runner/skills/`) |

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
| `kit_lookup` | `part`: letters only, 2 to 40 | the lines of `base/GUIDE-CONTENTS.md` with the part (at most 20) and the `///` lines of `base/src/Base.Ui/Components/<Part>/*.cs`; at most 60 lines. |
| `rule_lookup` | `id`: like `AUTH-03` | the line of `base/RULES-INDEX.md` and the paragraph of `base/RULES.md` (the rule's item up to the next item or empty line); at most 60 lines. |

The lookups read only fixed files below the project's `base/`; the part is matched against the names of the component folders (never used as a path), and a link in `base/` or on the way is refused. Each check is the event `Werkstatt.check` and each version `Werkstatt.version`. The skill `slice` (`runner/skills/slice`) holds the flow: step running, code, `check_run`, fix (at most 3 tries, then step red and `ask`), `version_save`, step done. The tool call of claude waits for the longer of ask timeout and check limit, plus two minutes.

At most 20 questions are open per session. The state is kept in memory per session; each change is also one event in the event file (`Werkstatt.plan`, `.step`, `.progress`, `.ask`, `.answer`, `.check`, `.version`), so the page's event list shows it. `Werkstatt.ask` makes the session state `waiting`, `Werkstatt.answer` `running`.

Security of the endpoint: only a loopback peer (else 403); the token is 32 random bytes per session, made at start, written only into that session's config file and never logged or put into an event; the runner keeps its SHA-256 and compares in constant time (as for the key). A missing, wrong or other session's token, an unknown session and a stopped session all give a bare 401. After a restart of the runner the tokens of running sessions are read from their config files again. The runner key does not open `/mcp`, and a session token does not open `/v1`. Body at most 64 KiB.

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
