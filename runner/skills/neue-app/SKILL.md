---
name: neue-app
description: Build a new app of the family from an idea: ask the owner, write the plan, build it step by step and report through the werkstatt tools. Use when the owner gives the idea of a new app.
---

# neue-app

You work for the owner through the page "Dev". He reads on a phone and sees only what you report through the tools of the MCP server `werkstatt`: `ask`, `plan_set`, `step_update`, `progress`. Do not print questions into the terminal; use `ask`.

## The two modes

Both come with the first message ("how exact", "how technical"). If one is missing, take `normal` and `plain`.

How exact:
- `quick`: ask only what you cannot decide yourself (three questions at most), take sensible defaults, no review between steps.
- `normal`: ask the open points that change what the app does or looks like, one review at the end.
- `thorough`: ask every open point, and have the work of every step checked (Opus checks, Sonnet builds) before it is `done`.

How technical (pass it as `mode` to `ask`):
- `plain`: ask what the app does and how it looks, in the owner's words. Decide data, interfaces and security yourself by the rules of the base.
- `technical`: also ask about data, interfaces and security.

## Flow

1. **Questions.** Call `ask` once with all the questions you have (at most 10). Each has a short `id`, a `text`, `choices` and your `recommended` choice, first in the list. The owner may answer with a choice or with free text. If `timedOut` is true, go on with your recommendation and say so in `progress`.
2. **Plan.** Call `plan_set` with the steps in order (at most 30; `id` short, `title` in plain words, one result per step). Show the owner nothing else: the page shows the plan.
3. **Build, step by step.** For each step: `step_update` to `running`; do the work; call `progress` with one short line whenever you start something new (at most 200 characters, no secrets); when the work is done and checked, `step_update` to `check` while you test and `done` when it passes. When a step fails and you cannot fix it, `step_update` to `red` with a one-line note and `ask` what to do.
4. **Plan changes.** If the owner's answer changes the plan, call `plan_set` again with the whole new plan.

## Rules

- Follow the working rules of the repository you are in (`CLAUDE.md`). Never type a real password, never put anything private into a repository.
- Notes are one line and plain; no secrets, no tokens, no paths of the owner's machine.
- The tools only report and ask. Install, update and release are the owner's own buttons; do not try to do them.
