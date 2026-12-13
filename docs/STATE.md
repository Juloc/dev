# State

Plan version 2 (docs/PLAN.md): Dev is the workshop of JulOS; the owner's answers in sections 10 and 11; no question open. **Step 0 is done and merged into `dev`**: the app skeleton from the base's `dev` branch (`scripts/new-app.sh dev --head --accent 180`), **base 2.0.0-dev.71** (now base 2.0.0, see below). Five empty pages (Übersicht, Warteschlange, Umgebungen, Chats, PC) and the base's settings; one administrator, no self sign-up (decision 6); `Embeddable = true` for the JulOS desk window; the hub sign-in comes from `install.json` like Todo and Remote. `base/tools/check.sh` green (516 views, 0 faults); the pictures at 375 and 1440 px, light and dark, looked at.

Not checked: the app as a JulOS desk window and the hub sign-in live (nothing is deployed). Known: on a phone the fifth place (PC) sits at the edge of the bottom bar; all places use the list icon for now.


Step 1 (Dev Linux image, `linux/`): built and tried inside the old dev container; all tools there, the inner Docker can only be tested on the host (docs/LINUX.md). Next: the trial on the host, with the owner's yes.

Step 2a (`runner/Dev.Runner`, docs/RUNNER.md): the `werkstatt-runner` starts and stops `claude` sessions in tmux and collects hook events; tested with a fake engine, not yet with the real `claude`. 
Step 2b (merged into `dev`, review fixed: address change needs step-up, link-local and metadata addresses refused): the page side. The runner has `GET /v1/projects`; the app has the settings area "Runner" (address and key, key made by the app and shown once, step-up), `Integrations/Runner/` (client: 5 s, 256 KiB cap, no redirect), `Service/Sessions/` (list, start, stop, events) and the pages `/chats` (list), `/chats/new`, `/chats/{id}` (events and Stop). Without a runner the pages show their empty state with a link to the settings. Not checked: against a real runner and a real `claude`. Next: step 3, the MCP tools `werkstatt` part 1 and the Projekt page (PLAN section 9); a first real run of runner, page and `claude` together in the trial on the host.
Step 3a (branch `step-3a-mcp`): the runner serves the MCP server `werkstatt` (`ask`, `plan_set`, `step_update`, `progress`) at `/mcp/<session>` (loopback only, token per session), has `GET /v1/sessions/{id}/work` and `POST /v1/sessions/{id}/answers`, and hands the skill `neue-app` to its sessions (docs/RUNNER.md). The app side: `RunnerClient.WorkAsync/AnswerAsync`, services `Service/Work/` (`GetWork`, `AnswerQuestion`, both permission `dev.runner` like the sessions), no pages yet. Not checked: against the real `claude`; the runner tests ran with a stand-in for tmux (tmux is not installed on the build machine).

Base 2.0.0 (13 Dec): the copy in `base/` is the release v2.0.0; full check green after step 3a merged.

SDK engine (merged): second engine `runner/engine-sdk/` (Agent SDK 0.3.346, account `api-guthaben`, budget per session); tested with stubs only, never with a real key or the real SDK run.

Step 4 (branch `step-4-loop`): the MCP server `werkstatt` has `check_run`, `version_save`, `kit_lookup`, `rule_lookup`; the skill `slice`; the work view lists the last 20 checks and 50 versions, `GetWork` too (docs/RUNNER.md). No page change. Not checked: against the real `devq`/`check.sh` and the real `claude` (tests use a stub check and a temporary git repository). `preview_start` and `screenshot` are step 5.

Step 6a (branch `step-6a-tools`): the runner keeps the coding tools in a tools folder with version folders and `current`, updates them nightly and on request (checksum, self-test, way back), API `/v1/tools`; the app has `Service/Tools/` (no page). Not done: the session PATH from version folders is not wired in; not checked against the real vendors (docs/RUNNER.md, Tools).

Full check after merging the SDK engine, step 4 and step 6a (13 Dec): build, tests and walkthrough green; red only on CODE-06 (decision above). Runner tests: 125 green, 6 EndToEnd tests skipped on a machine without tmux (they say so in the result).

Step 5a (branch of the chief): the tool `screenshot` of the MCP server `werkstatt` makes the pictures through the base's picture mode and stores them per session; the work view lists them, the runner serves one png, the app has `RunnerClient.ShotAsync` and the service `GetShot` (no page). Not checked: against the real walkthrough (tests use a stub). Live preview is step 5b.

Step 7a (store door): services `ListStoreApps`, `InstallApp`, `UpdateApp`, `UninstallApp`, `GetInstallJob` (`Service/Store/`) and the client `Integrations/DockerApp/`; setting `dockerapp.url`, permission `dev.store`; no page yet. Not checked: against the real docker app (tests use an in-memory handler).

Install requests: the MCP tools `install_request` and `update_request` only record a request (at most 5 open per session); the work view lists them, `POST /v1/sessions/{id}/requests/{requestId}` settles one, and the app service `SettleInstallRequest` (`dev.store`) starts the install or update through `StoreInstaller` before it marks the request confirmed (no page yet). Not checked: against a real runner and docker app.

Paused 13 Dec 17:10 until midnight (usage limit). Review wave done: confirmed findings in docs/reviews/2026-12-13-FIXES.md. Builders stopped with uncommitted work in their worktrees (nothing tested, nothing merged): live work updates (.claude/worktrees/agent-adb1ab843b3fcb8dd), app services and pages fixes (agent-a97de8108dc06d787), app integrations fixes (agent-a281299fdec0b6172), tools updater fixes (agent-a8db03130f1be653f, barely started). Not started: runner core and SDK security fixes (wait for the live-work merge, same files); runner agent-tools fixes. The API key file for the SDK engine must not be created until core 2 and SDK 1-3 are fixed.
