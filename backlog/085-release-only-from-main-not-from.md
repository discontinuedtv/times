# 085 Release only from main, not from a pushed tag

As the user, I want releases made only from a commit on main, so that there is one way to release.

Category: ci

## What

Remove the `v*` tag trigger from the release workflow. The release on main creates the tag itself, so check that signing, the version and the updater still work without it, and update the docs.

## Why

A pushed tag can make a release that never went through a pull request into main.

## Notes

One identical workflow for both factories and every project, planned on 2026-11-29 for the week of 1 December.
