# 086 Make restore work in a fresh worktree without ./nupkg

As the factory, I want dotnet restore to work in a fresh Times worktree, so that the first Times job that runs in its own worktree does not fail before it builds anything.

Category: ci

## What

In a fresh worktree of develop (git worktree add), run the restore, build and tests from CLAUDE.md and see whether they fail because nuget.config names the local source ./nupkg, a git-ignored folder that a new worktree does not have. If they do, fix it without weakening the supply-chain guard in nuget.config: the package ID Times may still only come from the local folder. If they do not, record that in CLAUDE.md.

## Why

factory#74 (job 506) gives each project job its own worktree once it is released. Ignored files are not copied there. Nobody has tried the restore of Times in one, so the first Times job could stop on it.

## Notes

Proposed by job 506, ux review round 1, nit 2. Do this before the first Times job on the released factory#74.
