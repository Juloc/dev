# State

Plan version 2 (docs/PLAN.md): Dev is the workshop of JulOS; the owner's answers in sections 10 and 11; no question open. **Step 0 is done and merged into `dev`**: the app skeleton from the base's `dev` branch (`scripts/new-app.sh dev --head --accent 180`), **base 2.0.0-dev.69**. Five empty pages (Übersicht, Warteschlange, Umgebungen, Chats, PC) and the base's settings; one administrator, no self sign-up (decision 6); `Embeddable = true` for the JulOS desk window; the hub sign-in comes from `install.json` like Todo and Remote. `base/tools/check.sh` green (516 views, 0 faults); the pictures at 375 and 1440 px, light and dark, looked at.

Not checked: the app as a JulOS desk window and the hub sign-in live (nothing is deployed). Known: on a phone the fifth place (PC) sits at the edge of the bottom bar; all places use the list icon for now.

Next: the answers to section 10, then step 1, the Dev Linux image.

Step 1 (Dev Linux image, `linux/`): built and tried inside the old dev container; all tools there, the inner Docker can only be tested on the host (docs/LINUX.md). Next: the trial on the host, with the owner's yes.

Step 2a (`runner/Dev.Runner`, docs/RUNNER.md): the `werkstatt-runner` starts and stops `claude` sessions in tmux and collects hook events; tested with a fake engine, not yet with the real `claude`. Next: step 2b, the page side.
