# Dev Linux

The one working container of the App Builder (PLAN section 5): Debian 13, .NET 10, Node 26 (LTS), git, gh, headless Chromium, rootless Docker, and the coding CLIs `claude` and `codex` with exact versions. Files: `linux/` (Dockerfile, entrypoint, `devq`, example `compose.yml`, `test.sh`).

**Build** (on the Docker host, one heavy job, low priority):
`nice -n 10 docker build -t dev-linux:0.1.0 linux/`
Build args: `DEV_USER` (default `dev`), `CLAUDE_CODE_VERSION`, `CODEX_VERSION`. Versions are looked up live before a build (C-17).

**Run:** `docker compose -f linux/compose.yml up -d`. The home volume must hold `~/.ssh/authorized_keys`; ssh takes keys only, no password, no root. No port is published; the page reaches the container over the internal network.

**Test:** `sh linux/test.sh <container>` prints the tool versions, checks the rootless daemon (`docker info` as the user) and sshd, and stops at the first failure.

**Removed against the old dev image:** desktop (Xfce), xrdp, Xorg, audio, gnome-keyring, Claude Desktop, VS Code, the ChatGPT desktop app, the JulOS desktop-agent packages, and the password tool. The App Builder page and Remote Control replace the desktop and RDP (plan version 2).

**Open:** the example network is `internal` (no way out). Git/GitHub and the CLIs' sign-in need an outside route; this is decided with the stack step.

## Tried (2026-12-12, inside the old dev container)

Built (5.1 GB) and started with the start options of `compose.yml`; `linux/test.sh` found dotnet 10.0.405, node 26.15.0, gh, git, Chromium 156 (headless, with its own sandbox), Claude Code 2.1.346, Codex 0.177.3 and sshd. **The inner rootless Docker did not start there** (`newuidmap: write to uid_map failed`), because the trial ran inside a container that is itself rootless: a nested user namespace gets no uid range. On the Docker host the same setup works in the old dev container (probe of 2026-11-26), so this is checked again in the trial on the host (step 1, with the owner's yes). The resource limits are also only visible on the host.
