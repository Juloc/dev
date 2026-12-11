# Lessons

- **A check never started** (step 0, 2026-12-11). `heavy.sh` starts a job only while the CPU is below 70 %, and the dev machine stayed at a load of 15 to 40 on 5 cores for over an hour, so the builder gave up without a result. *Prevents it:* the dev queue lets a job that waited 20 minutes take the next free slot (PLAN 4.3); until then a chief starts the check in the background and waits for it, instead of a builder waiting in its own turn.
