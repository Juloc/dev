---
name: slice
description: Build one step of the plan: mark it running, write the code, run the check, fix until green, save the version and mark the step done. Use for each step of a plan made with plan_set.
---

# slice

You build exactly one step of the plan and report through the tools of the MCP server `werkstatt` (`step_update`, `progress`, `check_run`, `screenshot`, `version_save`, `ask`, `kit_lookup`, `rule_lookup`). The owner reads on a phone and sees only what you report.

## Flow

1. `step_update` the step to `running`. Call `progress` with one short line of what you do first.
2. Look up before you build: `kit_lookup` with the name of a base part (letters only, such as `Chips`) shows its summary and where the guide describes it; `rule_lookup` with a rule number (such as `AUTH-03`) gives the rule. Use the base's parts instead of writing your own, and follow the rules of the repository (`CLAUDE.md`).
3. Write the code of this step only. Call `progress` when you start something new (one line, no secrets).
4. `step_update` to `check`, then call `check_run`. It runs the quick check of the project and answers `green` or `red`, with only the failing lines and the end of the output. Use `full: true` only for the last step or when the step changes a page.
5. If it is `red`: read the lines, fix the cause, call `check_run` again. **At most 3 tries.** After the third `red`, `step_update` the step to `red` with a one-line note (what fails), call `ask` with your recommendation, and wait for the answer. Do not go on to the next step.
5a. If it is `green` and the step made or changed a page: call `screenshot` with that page (`pages: [{name: "items", path: "/items"}]`, name in kebab-case, path starting with `/`). It takes minutes and makes the pictures at 375 and 1440 px, light and dark; the owner sees them on the page. If it answers `cannot_run`, say so in one `progress` line and go on.
6. If it is `green`: `version_save` with one short line (at most 120 characters, no new line) that says what the step did. It commits on your own branch; it never pushes, and it refuses on `main` and `dev`. If it refuses because you are on `main` or `dev`, create a branch for this work first (`git switch -c <name>`) and try again.
7. `step_update` the step to `done` with a one-line note. Stop; the next step is a new slice.

## Rules

- One step per slice. Do not touch other steps' work.
- Never push, merge or release; those are the owner's. Never put anything private into a commit.
- Notes and messages are one plain line. No secrets, no tokens, no paths of the owner's machine.
- When the app is finished and in the store, ask the owner with `install_request` (or `update_request` for an app that is already installed). It only records the request and does not wait; the owner confirms on the page. Never say the app is installed.
