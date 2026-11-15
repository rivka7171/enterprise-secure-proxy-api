# AI usage declaration

## Tools

- Claude Code (VS Code extension), model Claude Sonnet 5.5 (`claude-sonnet-5-5`). It wrote most of the code, tests and documents in this repository, working in stages that the author approved one by one.
- Read-only review agents run through Claude Code: a security reviewer over the whole code base, instructed to report only verified findings with a failing scenario.

## What the AI was used for

1. Listing risks to design against, and writing a specification, plan and task list (working material, not delivered).
2. Implementing the tasks one at a time: failing test first, code, green.
3. A security review and a later code review of the finished code. The defects they found are in `DEFECT-REPORT.md`, each reproduced by a failing test before the fix.
4. A slim-down pass that removed unused code and working files, followed by a requirement-by-requirement check against the assignment.
5. Drafting this declaration, `README.md`, `DESIGN-NOTES.md` and `DEFECT-REPORT.md`.

## How the output was checked

- The tests cover the 17 scenarios of the assignment and every fixed defect. Every rejection test asserts that the mock destination received nothing.
- `dotnet build`, `dotnet test` and `dotnet format --verify-no-changes` pass.
- Defects the AI introduced or missed were found by tests or by the reviews and fixed at the root cause. The `$` regex anchors (first row of `DEFECT-REPORT.md`) were a bug in the AI's own earlier work.
- The author approved each stage after a summary, decided the open questions (no base repository was supplied, so nothing was invented for the defect report), and is responsible for the submitted solution.
