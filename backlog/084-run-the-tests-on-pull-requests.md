# 084 Run the tests on pull requests

As the user, I want the tests run on every pull request, so that a pull request can be merged on a green check.

Category: ci

## What

Run the same build and test jobs as on develop for pull requests into develop and main, on every platform they cover. Pull requests from forks get no secrets and a read-only token. Give the final check one fixed name, so that it can be required.

## Why

The tests run only after a merge today.

## Notes

One identical workflow for both factories and every project, planned on 2026-11-29 for the week of 1 December.
