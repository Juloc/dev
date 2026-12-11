# Dev: plan

State: plan, nothing built. The owner's answers of 2026-12-11 are in section 8; building starts now, beside the 1.0 apps, which other chats build.

## 1. What the app is for

Today all Claude chats work in one dev container on the home server (5 cores, 12 GB). Builds, tests and headless browsers of many chats run at the same time, the load climbs far above the core count, and the owner reaches the work only through a full remote desktop. A fast Windows PC exists but is off most of the time because of its power use.

`dev` is a small admin app of the family (on base, owner only) that:

1. **Shows the load and the queue** of the dev machine: CPU, RAM, disk of the dev container, the heavy-job queue (running, waiting, where), and one stop-all button.
2. **Moves heavy jobs to the Windows PC by itself** when the PC is on, wakes it when the queue is long (if allowed), and falls back to the server when it is off or goes away.
3. **Runs one environment per project**: the project's running parts (its app, its database, its probe containers) as one unit that can be started and stopped, on a shared tool image (dotnet, node, Chromium, Docker client), each with its own limits.
4. **Shows which Claude chat works on what**: project, branch, state (working, waiting for an answer, done), its last report, its memory.
5. **Leads to the work from the phone**: to the chat in the Claude app (Remote Control), to a terminal or desktop window in JulOS (remote app).

It is not a new IDE and not a second Docker manager.

## 2. What exists already, and where the line is

| What | Who does it | What dev does |
|---|---|---|
| Steering a Claude chat from the phone (messages, approvals, questions, push notices) | **Claude Code Remote Control** with the Claude mobile app (see 3) | nothing of its own; it switches it on and links to it |
| Terminal and desktop in the browser, as JulOS desk windows, also on the phone | **remote** app (RDP/VNC/SSH, connections in the JulOS vault); JulOS "program sessions" start a command instead of a shell | adds one remote connection per environment ("terminal in env X" = SSH to the dev container with the command `dev enter X`); builds no terminal |
| Containers and stacks of the Docker VM, their load and log, start/stop | **docker-app** | shows only what runs *inside* the dev container (inner Docker); the dev container as a whole stays docker-app's |
| Machine care: packages, kernel, reboot, power off, the JulOS agent, waking a machine | **Rechner** (machine app, planned; the JulOS agent becomes its agent) | asks Rechner (through the JulOS agent door) to wake the PC; never sends power commands itself |
| The list of machines and the agent link | **JulOS** hosts door and agent door | reads the PC's state through the hosts door (scope `hosts`) |
| The dev container image, its nightly build and the owner's `switch` | **dev-container** folder (private) | adds the job runner and the status hook to that image; does not take over the image build |
| The heavy-job script `heavy.sh` and `stop-all.sh` | **agent-rules** tools | `heavy.sh` becomes the client of the dev queue with the same call; `stop-all.sh` stays the fallback when the app is down |

## 3. Using the work from the phone: what Claude Code already offers

Checked in the official Claude Code docs on 2026-12-11 (remote-control, mobile, desktop, claude-code-on-the-web, headless):

- **Remote Control.** A session in the desktop app (`/remote-control`) or a `claude remote-control` server is reachable from the Claude iOS/Android app and claude.ai/code. The phone sends messages, answers questions, approves permission prompts and attaches files. Only outbound HTTPS, no open port. The machine must stay on; the desktop app has a setting to switch Remote Control on for every session.
- **New sessions from the phone on the own machine.** `claude remote-control --spawn worktree` lets the phone start new sessions on the server, each in its own git worktree.
- **Push notices.** "Push when actions required" and "Push when Claude decides" (needs Remote Control and the app's notification permission).
- **Desktop SSH sessions.** The desktop app can run a Claude session on another machine over SSH (Linux, macOS, Windows). That is the documented way for Claude to work directly on the PC.
- **Not offered:** moving a running local session to another machine (only cloud to terminal); waking a machine.

So dev builds **no chat client**. It switches Remote Control on for the dev container's desktop app (a one-time setting of the owner) and links each chat in its list to the Claude app. What Claude does not show, dev adds: which project and branch, which jobs that chat has in the queue and where they run, its memory, and its last report in one line.

## 4. Parts

```
 phone / JulOS desk                                       Windows PC (sometimes on)
        |                                                 +-----------------------+
        v                                                 | WSL2 Debian           |
 +-------------+  key, internal net  +------------------+ | ssh (key only)        |
 | dev app     |-------------------->| dev-gate         | | Docker Engine         |
 | (base, own  |                     | (in dev container,| | tools = dev image's  |
 |  stack)     |<--------------------|  fixed verbs)     | | versions              |
 +-------------+   state, queue,     +------------------+ +-----------------------+
        |          chats               |  inner Docker  ^           ^
        | hosts / agent door           |  (rootless)    |  rsync +  |
        v                              v                |  ssh      |
 JulOS --> Rechner agent --(wake)--> PC    envs, jobs   +-----------+
                                                         devq (heavy.sh v2)
```

### 4.1 dev app (the page)

A base app, owner only (one account, the administrator), in the family's look from the kit. Pages:

- **Übersicht**: load now (CPU, RAM, disk, load per core of the dev container), the PC (off, waking, on, busy), the queue in short, chats that wait for an answer. One button **Alles anhalten**.
- **Warteschlange**: running and waiting jobs with chat, project, command, place (server or PC), time; stop one job; the history of the last day with exit code and log link.
- **Umgebungen**: one row per project: state, RAM, CPU, ports, start, stop, open the app, open a terminal (remote link), limits.
- **Chats**: one row per Claude chat in the dev container: title, project, branch, state, last report, memory, its jobs; a link to the chat in the Claude app.
- **PC**: state, the last wake, the rules (auto-wake on or off, when to let it sleep again), the test button "Job auf dem PC probieren".
- **Settings**: the gate key, the PC link, limits.

### 4.2 dev-gate (in the dev container)

A small program in the dev container, started by the container's init, reachable only on the internal network between the dev container and the dev app. It answers the app with a handful of **fixed verbs** and never runs a command the app sends:

- read: load, disk, queue, envs, chats, job logs (only from the queue's own log folder);
- act: stop a job (by its queue id, only jobs of the queue), start or stop an env (by its name, only envs it made), stop all (the same as `stop-all.sh --yes`).

It uses the **inner, rootless Docker** of the dev container only. It never sees the Docker VM's socket. Requests carry a key that the app keeps in base's secret store; the gate keeps only its hash.

### 4.3 devq: the queue (heavy.sh v2)

`heavy.sh <command>` stays the one call for every chat, so no brief and no project script changes. Inside it becomes a client of the queue:

1. It registers the job (chat session id, worktree, command) with the gate's queue (a folder and a lock file, as now, so it works with the app down).
2. **No job starves.** The CPU limit alone is not enough: on 2026-12-11 the load stayed at 15 to 40 on 5 cores for over an hour, and a check never got a slot (docs/LESSONS.md). A job that has waited 20 minutes takes the next free slot whatever the CPU says, and jobs start in the order they came.
3. The queue picks the place: **the PC** if it is on and has a free slot, else **the server** (2 slots, CPU below 70 %, as now). Jobs that need the server (they talk to the live stacks, or they say `--here`) stay on the server.
4. **On the PC**: `rsync` the worktree (without `bin/`, `obj/`, `node_modules/`, which the PC keeps per project) to a per-worktree folder in WSL, run the same command over `ssh` with `nice`, stream the output to the log file in the worktree (C-25 stays true), copy back what the command wrote into the worktree's result folders (screenshots, test results), return the exit code.
5. **Fallback**: if the PC goes away during a job (no answer for 30 s), the job is run again on the server, and the log says so. If the PC is off and more than N jobs wait longer than M minutes, the queue asks for a wake (if auto-wake is on) and still runs on the server meanwhile; whichever slot is free first takes the next job.

Claude itself stays on the server: a chat costs little CPU; the builds, tests and browsers are the load. For work that should run on the PC as a whole, the owner opens a desktop SSH session to the PC in the Claude desktop app (see 3); dev does not move sessions.

### 4.4 Environments

An environment is one Compose project `env-<repo>` in the inner Docker, labelled `dev.env=<repo>`, made from the repo's own `compose.yml` plus a small override from dev (limits, the shared tool image for helpers, the network). Start, stop, limits (CPU, RAM) per env; a stopped env frees its RAM. Probe containers of a chat keep the `agent.chat` label (C-08) and are shown under their env. The tool image `dev-tools` has dotnet, node, Chromium and the Docker client in the versions of the dev image; it is built with the dev image, not separately.

### 4.5 Chat status hook

A Claude Code hook (`SessionStart`, `Stop`, `Notification`; documented hook events) in agent-rules writes one small JSON per session to a status folder: session id, title, cwd, branch, state, time, the first 300 characters of the last answer. The gate reads that folder; the app shows it. No reading of Claude's own transcript files (their format is not documented and changes).

### 4.6 The PC

- **WSL2 with Debian and Docker Engine inside** (no Docker Desktop), the same tool versions as the dev image, set up by one script in this repo (`pc/setup-wsl.sh`, dry run by default, the owner types every password himself).
- **The link**: ssh with a key that only the dev container has, to a non-admin WSL user; the Windows firewall lets ssh in only from the home server; nothing else is open.
- **Waking**: Wake-on-LAN needs a broadcast on the LAN, which a bridged container cannot send. The JulOS agent on the Docker VM (host mode) can; Rechner gets a verb "wake" for a machine, and dev asks for it through the agent door. Until Rechner has it, there is no auto-wake: the owner switches the PC on, and dev uses it as soon as ssh answers.
- **Sleeping again**: after X minutes without a job on the PC, dev shows "PC kann schlafen"; it never shuts the PC down itself (that stays the owner's or Rechner's).

## 5. What runs where

| Part | Where | Why |
|---|---|---|
| dev app | own small stack on the Docker VM (about 100 MB RAM), behind the proxy, in JulOS | it must show the dev container exactly when that one is stuck; question 2 |
| dev-gate, devq, hook | inside the dev container (part of its image) | they work on the chats' files and the inner Docker |
| environments | inner Docker of the dev container | inside the dev limits; the other stacks stay safe |
| heavy jobs | PC when on, else dev container | |
| wake | JulOS agent on the Docker VM, asked through Rechner / agent door | only a host on the LAN can send the packet |

## 6. Security

- **Every API needs a session** of the base sign-in; the app is an owner-only admin app (one administrator, second factor, the base's security history).
- **Risky steps are confirmed by their own button** (the owner's rule of 2026-12-11): stop all, stop an env, wake the PC, stop a job. Each leaves a line in the history.
- **Docker access is minimal.** The app container has no Docker socket at all. The gate uses only the rootless inner Docker of the dev container, through fixed verbs and only on things it labelled itself. The Docker VM's socket stays untouched (as decided for the dev container).
- **No command from the network.** The gate and the PC run only the queue's own jobs, which a chat started in the dev container; the app can stop, never start a command.
- **The PC link** is an ssh key that exists only in the dev container's home, a non-admin WSL user, and a firewall rule for the server only. No password is stored or typed by a chat (C-07).
- **Nothing private in this repo** (C-06): no addresses, host names or keys; the PC's address and the keys live in the app's settings and in the dev container's home.

## 7. Steps to 1.0

Each step is a slice on its own branch, built by Sonnet, reviewed by Opus (C-20), looked at on 375 px and wide, light and dark (C-10).

0. **Repository from the base** (`scripts/new-app.sh dev`, newest base release looked up live), owner-only setup, empty pages.
1. **Gate, read only**: load, disk, inner Docker, the queue as `heavy.sh` writes it today; the Übersicht page.
2. **devq on the server**: `heavy.sh` as queue client (same call), job ids, logs, stop one job, stop all; the Warteschlange page. Old `heavy.sh` behaviour stays when the gate is down.
3. **Chat status hook** and the Chats page with the Remote Control link.
4. **PC jobs**: `pc/setup-wsl.sh`, ssh + rsync runner, fallback to the server, the PC page. Without wake. (Can start earlier as a script, question 1.)
5. **Environments**: Compose override, start/stop, limits, the remote connection per env.
6. **Wake** through Rechner, once Rechner has the verb.
7. **Review, README, release 1.0** (owner's yes).

Each step needs a new image of the dev container for its in-container parts; the owner switches images himself (dev-container decision of 2026-12-06).

## 8. The owner's answers (2026-12-11)

1. **Start now**, beside the 1.0 apps (other chats build those).
2. **Own small stack** on the Docker VM.
3. **Wake the PC automatically** when the queue is long (through Rechner / the JulOS agent); switching it off stays the owner's.
4. **Claude chats on the PC too**: besides the heavy jobs, the owner can run Claude sessions directly on the PC over the desktop app's SSH sessions (section 3). The PC setup script therefore also installs Claude Code in WSL and an ssh login for the desktop app; the PC page lists those sessions' state through the same status hook, sent back over the job link.
