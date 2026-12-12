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

## API (HTTP, JSON, `Authorization: Bearer <key>` on every request)

- `GET /v1/health` gives `{ok, version}`.
- `GET /v1/accounts` gives `{accounts:[name]}` (names only).
- `GET /v1/projects` gives `{projects:[name]}`: the kebab-case folders directly under `RUNNER_PROJECTS`, no link leaving the root, sorted, at most 200.
- `GET /v1/sessions` gives `{sessions:[{id, project, account, name, state, started, lastEvent, lastText}]}`; state is `starting`, `running`, `waiting` or `stopped`.
- `POST /v1/sessions` with `{project, account, prompt?, name?}` starts a session (201): tmux session `wb-<uuid8>` in the project folder, running `claude --session-id <uuid> --name <name> --remote-control --settings <file> [-- <prompt>]` with `CLAUDE_CONFIG_DIR` set.
- `POST /v1/sessions/{id}/stop` kills the tmux session; state `stopped`.
- `GET /v1/sessions/{id}/events?after=<n>` gives `{events:[{n, time, event, tool, text}]}`, the events after line n, at most 200.

Errors: `{error:{code,message}}` with the codes `unauthorized` (401), `bad_request`, `invalid_project`, `invalid_account`, `invalid_prompt`, `invalid_name` (400), `not_found` (404), `too_many_sessions` (409), `body_too_large` (413), `start_failed`, `internal` (500).

## Hooks and state

Each session gets its own settings file with a command hook for SessionStart, UserPromptSubmit, PreToolUse, PostToolUse, Notification, Stop and SessionEnd. The command is `<runner> hook <uuid>`: it reads the hook JSON from stdin and appends one line (time, event, tool, text) to `sessions/<uuid>.jsonl` under a file lock. No network. Text is short: for Stop the last assistant message (if the hook input has it), for tools at most 200 characters of the command or path, never the transcript. The hook always exits 0, so it can never block Claude Code.

State: Notification or Stop gives `waiting`; PreToolUse, PostToolUse or UserPromptSubmit gives `running`; SessionEnd, a stop through the API or a vanished tmux session gives `stopped`; before any such event `starting`.

## Security

- The key is compared by SHA-256 with `CryptographicOperations.FixedTimeEquals`; nothing else of cryptography is written here (C-13).
- Project and account are kebab-case names of an existing folder directly under their root; `..`, slashes and links leaving the root are refused.
- Prompt at most 8000 characters without NUL; name at most 80 characters without control characters; body at most 16 KiB; at most 8 sessions run at once.
- Every program (tmux, claude) is started with an argument list, never a shell string. The prompt follows `--`, so it can never act as an option.

## Checked and not checked

Tested with a fake engine in real tmux. Not checked against the real `claude`: the `--` before the prompt, and `--remote-control` together with `--settings`.

The Stop hook input has no text of the answer (checked in Claude Code 2.1.346), only `transcript_path`; the runner reads the last assistant text from the end of that file (at most 256 KiB, anything unexpected gives an empty text). The transcript's shape is not documented, so this may need a change after a Claude Code update; the page then shows an empty last text, nothing breaks.
