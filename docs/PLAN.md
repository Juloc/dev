# Dev: plan (version 2, 2026-12-12)

State: plan. Step 0 (the empty app on base 2.0.0-dev.68) is built and merged. Version 1 of this plan was a page for load and queue next to the old dev container. The owner replaced it: Dev becomes **the workshop of JulOS**, where apps of the family are made and changed on a page, without a command line. Load, queue and PC stay, as parts of the workshop (owner, 2026-12-12: "gleich mit"). Open questions are in section 10.

## 1. What Dev is

Dev is a small Linux of its own (a container with the tools, no desktop, no RDP) plus a page in JulOS. On the page the owner says **"build me an app that can do this and that"**. Then an agent:

1. **asks** what must be settled, as forms with choices (the owner's way, C-01), as deep and as technical as the chosen mode says;
2. **shows the plan** as steps in JulOS style, and the owner approves it with a button;
3. **builds step by step**, every step visible: what it does now, its progress, its check, its pictures;
4. **shows the app running**: a preview in a dev browser window, phone and wide, light and dark;
5. keeps **versions** (one per step), so the owner can compare them and go back;
6. **installs and updates** the app on the home server through docker-app, after the owner presses the button.

The same works for an app that exists ("add a weekly view to Calendar"). The family's rules (base, kit, agent rules) are built into the agent's tools and skills. So the agent always follows the same flow and knows how things are wanted.

The terminal stays as a fallback in a JulOS window. Nobody has to use it.

## 2. The engine: Claude Code with our own tools

Checked in the official Claude Code docs on 2026-12-11 and 2026-12-12:

- **The Claude Code CLI is the same agent as the Code tab of the desktop app**, with the same built-in tools. Skills (`~/.claude/skills`), MCP servers (own tools), hooks, subagents and slash commands all work in it.
- **The Agent SDK** gives the cleanest stream of events (text, tool calls, permission requests, questions). But it is documented **with an API key** (paid per use). Anthropic does not let third parties offer the claude.ai login in SDK products. The docs do not say whether one's own login may drive one's own private UI.
- **Remote Control** works only for `claude` started by a person (CLI or desktop) with the claude.ai login. It does not work for SDK sessions.

Proposal (question 1): **Dev runs the normal `claude` CLI in the Dev Linux, signed in with the owner's own login.** It gives the CLI **our own MCP server `werkstatt`** plus **skills**. The page does not parse a terminal. It shows what the agent reports through our tools and hooks:

| Our tool (MCP `werkstatt`) | What the agent does with it | What the page shows |
|---|---|---|
| `ask(questions, mode)` | asks the owner and waits for the answer | a form card with choices, recommendation first |
| `plan_set(steps)`, `step_update(id, state, note)` | writes the plan, moves a step | the plan as a line of steps: waiting, running, check, done, red |
| `progress(text)` | one short line of what it does now | the live line under the running step |
| `check_run()` | runs `check.sh` through the queue | the check's result and failing lines |
| `preview_start()`, `screenshot(path, size, theme)` | starts the app in a preview container, takes pictures | the preview window, the step's pictures |
| `version_save(message)` | commits the step on the app's branch | a new version in the list |
| `install_request()`, `update_request()` | asks docker-app to install or update | a button for the owner; nothing happens without it |
| `kit_lookup(part)`, `rule_lookup(id)` | reads the base's catalogue and rules by index | nothing (keeps the agent on the family's way, cheap in tokens) |

Hooks (`PreToolUse`, `PostToolUse`, `Stop`, `Notification`) add the plain activity (which file, which command) and the state "waiting for you". Skills hold the flow: `neue-app` (questions, plan, steps), `slice` (build one step, check, pictures), `review`, `release`. They come from agent-rules and the base.

The owner's `claude` login stays in the Dev Linux; the page never sees it. Because it is the normal CLI, **Remote Control** stays on too, so the same session can be steered from the Claude app on the phone.

## 3. Modes

Two settings per job. They are chosen at the start and can be changed later:

- **How exact:** quick (few questions, sensible defaults), normal, thorough (every open point is asked, a review after each step).
- **How technical:** plain (questions about what the app does and how it looks), technical (also data, interfaces, security).

They decide how many questions the skills ask, whether a review runs (Opus checks, Sonnet builds, C-20), and how much detail the plan shows.

## 4. The flow on the page

```
Idee --> Fragen --> Plan --> Bauen (Schritt fuer Schritt) --> Vorschau --> Installieren / Aktualisieren
           ^          |            |                            |
           +---- Antwort / Aenderung des Plans <----------------+
```

- **Projekte**: every app of the family and every new one, with its state (idea, planned, building, running on the server, update ready).
- **Neue App**: one text field ("Was soll die App können?") and the two modes.
- **Projekt-Seite**: the line of steps on top; the running step with its live line, its check and its pictures; the questions as cards; versions; the preview button.
- **Vorschau**: a desk window with the running app (phone and wide frame, light and dark), from the preview container.
- **Maschine**: load, queue, PC (from plan version 1, section 7).
- Everything comes from the base kit, in the family's look, and works on the phone (375 px).

## 5. Parts

| Part | Where | What |
|---|---|---|
| Dev app (page) | own small stack on the Docker VM (owner, 2026-12-11) | the workshop pages; owner only |
| Dev Linux | one container (owner, 2026-12-12: one for everything); replaces the old dev container after a trial (owner, 2026-12-12) | Debian, dotnet, node, Chromium, git, gh, rootless Docker, `claude`; no desktop, no RDP |
| `werkstatt-runner` | in the Dev Linux | starts and stops `claude` sessions per project (in tmux, with `--remote-control`), serves our MCP tools and the hook endpoint, talks to the page over one link with a key |
| preview containers | rootless Docker in the Dev Linux | the app under work, behind the page's proxy, only for the owner's session |
| queue (`heavy.sh` v2) | Dev Linux, sends jobs to the PC | as in plan version 1 (section 7) |
| docker-app | as now | nothing new is built there: Dev asks its install door |

The page reaches the runner over the internal network between the two stacks. The runner never opens a port to the outside.

## 6. Security

- **Every API needs a session.** Dev is an owner-only admin app (one administrator, second factor, the base's history).
- **Risky steps are confirmed by their own button** (owner, 2026-12-11): approving the plan, install, update, release (a release still needs the owner's yes, C-04), stop all, delete a project.
- **The agent works inside the Dev Linux only.** It has rootless Docker there and no socket of the Docker VM. It reaches the outside only through git/GitHub (a token limited to the family's repositories) and through our tools. Install and update go through docker-app's door, which asks the owner.
- **The agent's permissions:** no "skip permissions". An allow list covers the family's commands (`check.sh`, `git` on its own branch, `docker compose -p probe-*`). Everything else is asked on the page.
- **No secrets in prompts, repos or the page** (C-06, C-07). The `claude` login, the GitHub token and the PC key stay in the Dev Linux. The page keeps only the runner key, in the base's secret store.

## 7. Machine: load, queue, PC (from version 1)

- **Load and queue:** CPU, RAM and disk of the Dev Linux; the jobs (running, waiting, where); stop one, stop all.
- **No job starves:** a job that waited 20 minutes takes the next free slot (docs/LESSONS.md).
- **PC:** heavy jobs (builds, tests, browsers) go to the Windows PC when it is on (WSL2, Docker Engine, ssh with a key that only the Dev Linux has). They go back to the server when the PC is off or goes away. When the queue is long, the PC is woken automatically through Rechner / the JulOS agent (owner, 2026-12-11). Switching it off stays the owner's.
- **Claude on the PC too** (owner, 2026-12-11): the runner can start a `claude` session in the PC's WSL over ssh. The page shows it like any other session.

## 8. Where the line is

| Thing | Who | Dev |
|---|---|---|
| Steering a session from the phone | Claude Code Remote Control | keeps it on and links to it |
| Terminal and desktop windows | remote app | a terminal into the Dev Linux as fallback |
| Containers and stacks of the server, install, update | docker-app | asks its door and shows the answer |
| Machine care, wake, power | Rechner | asks for a wake |
| Desk, windows, store, sign-in | JulOS and base | is one more app in it |

## 9. Steps to 1.0

Each step runs on its own branch, built by Sonnet, reviewed by Opus (C-20), checked and looked at (C-10).

0. **Empty app on base 2.0** (done).
1. **Dev Linux image**: from the dev container's image, without desktop and RDP, plus `claude`. A trial next to the old container.
2. **Runner**: start and stop a `claude` session per project, hooks to the page, the link with its key.
3. **MCP `werkstatt`, part 1**: `ask`, `plan_set`, `step_update`, `progress`; the Projekt page with plan, live line and question cards; skill `neue-app` with the two modes.
4. **Build loop**: `check_run`, `version_save`, `screenshot`; skill `slice`; versions on the page.
5. **Preview**: preview containers behind the page's proxy, the preview window.
6. **Machine, engines and accounts**: load, queue (`heavy.sh` v2), sending jobs to the PC, wake; Claude and Codex accounts, the `ai` gateway for small jobs, the lead agent's `step_assign`; switching by hand (automatic only after the terms are checked).
7. **Install and update** through docker-app.
8. **Move** from the old dev container (owner's yes), review, README, release 1.0 (owner's yes).

## 10. The owner's answers (2026-12-12)

1. **Engine:** the normal `claude` CLI with the owner's Max login and our tools and skills.
2. **First version:** new apps and changes to the family's existing apps.
3. **Name:** "App Builder" (building new apps and editing apps).
4. **Move:** the Claude desktop app stays in the old container until the App Builder can do everything; then the move, with the owner's yes.

## 11. People, accounts and git (owner, 2026-12-12)

- **Only the administrator builds** for now. Other people (for example the owner's wife) come later; a second role and their own Claude accounts are planned then, not now.
- **Several Claude accounts of the owner:** the App Builder keeps one sign-in per account (one `CLAUDE_CONFIG_DIR` each in the Dev Linux; the logins never leave it). The page shows each account with its use (`get_usage`-like numbers where Claude Code reports them) and switches **by hand** with one button; a running session finishes on its account, new sessions take the chosen one. **Automatic switching** (for example when an account reaches its limit) is wanted by the owner; whether that fits Anthropic's terms is not checked yet and is checked before it is built (step 6).
- **Where an app's code lives**, chosen per app:
  - **GitHub public:** checks and image builds run in GitHub Actions, not on the home server.
  - **GitHub private:** checks run locally through the queue (server or PC); the page shows the load.
  - **Only local:** no GitHub; the repository lives in the Dev Linux, checks run locally, the App Builder backs it up.
  - **Later: an own git server** at home (the owner, 2026-12-12); not part of 1.0.

## 12. Engines, accounts and the lead agent (owner, 2026-12-12)

The owner has several accounts: Claude (more than one), ChatGPT/Codex, OpenRouter (free models). The App Builder uses all of them.

- **Engines** (one runner each in the Dev Linux, all shown the same way on the page through our MCP tools and hooks):
  - **Claude Code** (`claude`) with one sign-in per Claude account (`CLAUDE_CONFIG_DIR` each);
  - **Codex CLI** (`codex`) with one sign-in per ChatGPT account (`CODEX_HOME` each); MCP tools work in Codex too (to be checked against its docs before step 6);
  - **OpenRouter free models and API models through the `ai` app** (the family's AI gateway already has OpenAI, Anthropic, the ChatGPT sign-in and OpenRouter with free models marked). The App Builder holds no provider key; it gets a gateway key like every app. Used for small jobs (texts, translations, summaries of a step, the first sort of questions), and as a coding engine only if Codex CLI or Claude Code can talk to the gateway (to be checked; no new program without the owner's yes, C-13).
- **The lead agent** (Opus on a Claude account) plans, asks and reviews; it gives each step to a builder: an engine plus an account plus a model (Sonnet builds, C-20; a free model for docs and texts; Codex as a second builder). The step card on the page names engine, account and model. The lead agent's tool for this is `step_assign(step, engine, account, model)`; the owner can change it per step.
- **Accounts page:** every account with its engine, its state (signed in, limit reached, resets at), its use where the engine reports it; buttons: sign in (the owner signs in himself in the Dev Linux, C-07), switch, pause.
- **Switching:** by hand always. **Automatically** when the lead agent hands steps to different accounts by plan, and when an account is down. Rotating accounts only to get around a usage limit may break Anthropic's or OpenAI's terms; this is checked before the automatic part is built, and the owner decides then.

## 13. Extras as throwaway containers (owner, 2026-12-12)

The Dev Linux is one Docker container and stays small: only the tools every project needs (git, dotnet, node, Chromium, the coding CLIs, rootless Docker). Anything else a job needs for a while (Ollama, a translation server, image or video tools, a database of another kind) is **not** put into the image. The agent starts it as a container in the rootless Docker of the Dev Linux, marked with its project and job (`agent.chat` label, C-08), shown on the Machine page, and removed when the job ends or by the owner's button. Heavy models (Ollama with a large model) run on the PC with its NVIDIA card when it is on; the Intel graphics of the server are too weak for that. An extra that every project keeps needing moves into the image with a version.

## 14. Tools stay up to date without a new image (owner, 2026-12-12)

The coding tools must be updatable in the app, automatically if possible, without building a new image.

- **What the image carries:** only Debian, Chromium, the Docker engine and what needs root to install. It changes rarely (security updates: a daily `apt-get upgrade` inside the running Dev Linux; a new image only for a new Debian).
- **What lives in a tools volume** (`/opt/tools`, one folder per tool and version, a link `current` per tool): Claude Code (its native install keeps versions side by side already), Codex CLI (npm with its prefix in the volume), Node, the .NET SDK (Microsoft's install script into the volume), gh. The image only puts `/opt/tools/*/current/bin` on the PATH; on the first start the runner fills the volume.
- **The updater** (part of the runner): looks up the newest version of each tool once a night (npm, the vendor's release feed; C-17), installs it into a new version folder beside the old one, runs a short self-test (`--version`, one real call where it costs nothing), then moves `current`. A session that runs keeps its version until it ends; new sessions take the new one. When the self-test fails, `current` stays where it was and the page says why.
- **On the page (Machine, "Werkzeuge"):** each tool with its version, the newest one, the last check; buttons "Jetzt aktualisieren" and "Zurück zur vorigen Version"; a switch "automatisch" per tool (default on for Claude Code and Codex, off for .NET, whose major version an app's `global.json` pins).
- **Step 1's image changes for this:** the CLIs move out of the image into the tools volume (part of step 6, "Machine"); until then the image's pinned versions are used. Claude Code's own auto-updater stays off (`DISABLE_AUTOUPDATER=1`), so only the App Builder's updater changes versions and can go back.
