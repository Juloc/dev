# Decisions

1. Dev builds no chat client: Claude Code's Remote Control already lets the phone steer every chat, so dev only switches it on and links to it (2026-12-11).
2. Heavy jobs move to the PC by themselves; Claude chats can also run there over the desktop app's SSH sessions, by the owner's choice (2026-12-11).
3. Building starts now, beside the 1.0 apps, because other chats build those (the owner, 2026-12-11).
4. The app runs as its own small stack on the Docker VM, so it still shows the dev container when that one is stuck (the owner, 2026-12-11).
5. The PC is woken automatically when the queue is long; switching it off stays the owner's (the owner, 2026-12-11).
6. The skeleton has no self sign-up: the first account is made with the setup code, and the only role is administrator (plan section 6, base AUTH-11).
