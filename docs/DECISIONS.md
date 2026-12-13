# Decisions

1. Dev builds no chat client: Claude Code's Remote Control already lets the phone steer every chat, so dev only switches it on and links to it (2026-12-11).
2. Heavy jobs move to the PC by themselves; Claude chats can also run there over the desktop app's SSH sessions, by the owner's choice (2026-12-11).
3. Building starts now, beside the 1.0 apps, because other chats build those (the owner, 2026-12-11).
4. The app runs as its own small stack on the Docker VM, so it still shows the dev container when that one is stuck (the owner, 2026-12-11).
5. The PC is woken automatically when the queue is long; switching it off stays the owner's (the owner, 2026-12-11).
6. The skeleton has no self sign-up: the first account is made with the setup code, and the only role is administrator (plan section 6, base AUTH-11). Linked to JulOS through `install.json`, the base asks no setup code and sends `/sign-in` to JulOS (base 2.0.0-dev.63, as Todo does).
7. Step 0 is built on the base's `dev` branch (2.0.0-dev.68, made with `new-app.sh --head`), not on v1.4.0, because the family's apps and the JulOS desk run on 2.0 and there is no 2.0 tag yet. `Embeddable = true` lets JulOS show Dev as a desk window, as Todo and Remote do (2026-12-11).
8. Dev is the workshop of JulOS: an agent asks, plans, builds, previews, installs and updates apps on a page, without a command line; load, queue and PC are parts of it (the owner, 2026-12-12). Plan version 1 is replaced.
9. Dev is one small Linux without desktop and RDP, and it replaces the old dev container after a trial (the owner, 2026-12-12).
10. The engine is the normal `claude` CLI with the owner's own login plus our MCP tools and skills, not the Agent SDK, because the SDK needs a paid API key and loses Remote Control (the owner, 2026-12-12).
11. The app is called "App Builder"; editing existing apps is for the administrator, making new apps also for other people of the household (the owner, 2026-12-12).
12. Public apps are checked and built in GitHub Actions, private apps locally through the queue (the owner, 2026-12-12).
13. Only the administrator builds in 1.0; other people come later (the owner, 2026-12-12).
14. The owner's several Claude accounts are switched by hand in 1.0; automatic switching waits until Anthropic's terms are checked, because switching to dodge a limit may break them (2026-12-12).
15. An app's code lives on GitHub (public: checks in Actions; private: checks local) or only locally; an own git server comes later (the owner, 2026-12-12).
16. The App Builder uses Claude Code and Codex CLI with several accounts each and the family's `ai` gateway (OpenRouter free models, API models) for small jobs; a lead agent assigns each step to an engine, account and model, because the owner has several accounts and the cheap ones should do the simple work (the owner, 2026-12-12).
17. The runner is one small program with no package: tmux sessions per project, hook events appended to a file per session, state derived from them; every program starts with an argument list (step 2a, 2026-12-12).
18. The runner lives in `runner/`, outside `src/`, because it is a small program of the Dev Linux and not a base app: the app rules of the base (the layers of SVC-01) do not fit it; it keeps the rest that fits (CODE-05 TimeProvider, no packages, tests) (2026-12-12).
19. The runner key is made by the app (32 random bytes, base64url), kept sealed by the base's secret box in the setting `runner.key` and shown once with its SHA-256 for the runner; the runner address is the setting `runner.url`. Making a key is a step with a step-up whose own button is the confirmation (step 2b, 2026-12-12).
20. The services that talk to the runner are Execute services and every page that calls one declares a `[Budget]` with the reason (PERF-02); the only permission is `dev.runner`, which only the administrator holds. Stopping or starting a session needs no step-up: its own button is the confirmation (owner's rule of 2026-12-11) (step 2b).
21. Claude Code, Codex, Node, .NET and gh live in a tools volume with version folders and are updated by the runner (nightly, self-test, way back) and on the page, not by a new image (the owner, 2026-12-12).
22. The runner's second engine is the official Node package `@anthropic-ai/claude-agent-sdk`, pinned exactly to 0.3.346 in `runner/engine-sdk/`, so builds can run on the API credit (key file) instead of a Claude account; the owner approved the package on 2026-12-13 (C-13).
23. An update of a tool answers `202` at once and runs on in the runner, because a download takes longer than the page's 5 s call; the page polls the list (`updating`). The nightly job runs `tools update <tool>` as its own process through `devq`, so the heavy part queues like every other heavy job (C-08); a lock file per tool keeps it and a click apart (step 6a, 2026-12-13).
