---
name: reflect
description: End-of-session review. Lists what went wrong or took too long, proposes the smallest skill or CLAUDE.md edit that would have prevented it, and waits for approval.
disable-model-invocation: true
---
1. List what went wrong or took too long this session, each with evidence (command, error, or number of retries).
2. For each, propose the smallest edit to a skill or CLAUDE.md that would have prevented it. Show it as a diff.
3. Update docs/progress.md; append new decisions and gotchas to docs/decisions.md and docs/known-issues.md.
4. Stop and wait for the user's OK. Apply only the edits they approve.
