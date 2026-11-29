# 083 Checkpoint: open the Context note without blocking input

As a Times user who turned on context-note, I want the checkpoint to open the Context note without holding up the input, so that a slow or hanging `context` never stalls my session.

Category: security
Severity: low

## What

In src/Times/App.cs (the checkpoint booking, around line 4059), the `context item <n> --open` call for a today checkpoint runs synchronously on the input loop and can block for up to 10 s (`ProcessContextCli.Timeout`). Run it in the background (fire and forget, still bounded by the timeout), so the booking line and the prompt return at once; keep the yellow hint when Context is missing, shown without breaking the prompt. Update the ContextNote tests in AppTests.cs (FakeContextCli) for the new timing, and the End-of-day/checkpoint text in Times/CLAUDE.md and MANUAL.md if they describe the wait.

## Why

Review-security in job 500 found that a hanging or malicious `context` on PATH can stall each today checkpoint for up to 10 s. It is bounded and only applies with the setting on, but every stall freezes the session's input; left as is, a broken Context install makes checkpoints feel like a hang.

## Notes

Proposed by job 500-checkpoint-context-note (`factory/jobs/500-checkpoint-context-note.d9b940aef8c149309e17cf1883fa9908/`), review-security nit 1, left by the builder as out of scope.
