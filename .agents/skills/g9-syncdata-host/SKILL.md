---
name: g9-syncdata-host
description: Using G9SyncData in an app and its server - adopting it, designing tables and subscriptions, write order, refusals, scheduling, device health, end-to-end tests, hosting, PostgreSQL, upgrades, migrating from Dotmim.Sync, troubleshooting. Use when an app syncs through G9SyncData.
---

# G9SyncData in an app (using the library)

Read `AGENTS.md` first, then this router, then **only** the references your task names. References live in
`.agents/skills/g9-syncdata-host/references/`. The library's own internals (protocol, engine, store, decisions):
`.agents/skills/g9-syncdata/SKILL.md`. Everything here is generic: write your app's own names in your app's repository.

## Pick the job

| Job | Read |
|---|---|
| Add G9SyncData to an app and its server | `adopt.md`, then `contract-design.md` |
| A new synced table, column, subscription or scope | `contract-design.md`, then `app-e2e.md` |
| A new write path or bulk action on a writable table | `contract-design.md` "The batch-boundary review" |
| Show refused changes, "send again", "take the server's version" | `refusals.md` |
| Decide when syncs run, pokes, progressive UI, a map fed by sync | `scheduling.md` |
| Copied databases, full disks, damaged files, slow first downloads | `device-health.md` |
| Test a sync change end to end | `app-e2e.md` |
| Run the server in production: settings, limits, restores, logs | `hosting.md` |
| Prepare PostgreSQL, choose a capture mode, WAL operations | `postgresql-setup.md`, `postgresql-operations.md`, `postgresql-environment.md` |
| Move to a new library version | `upgrade.md` |
| Take a table or subscription out of the model (retire its capture) | `upgrade.md` "Removing a table" |
| Leave Dotmim.Sync | `migrate-from-dotmim.md` |
| Something misbehaves | `troubleshooting.md` |

## Pick the topic

| Topic | Reference |
|---|---|
| Packages and the one version, server and device registration, first runs, decisions, checklist | `adopt.md` |
| Declared types, NOT NULL, ids, dates, indexes, server-owned columns, parameters, scopes through rows, write order | `contract-design.md` |
| How the server finds refusals, what the app shows, the two ways out, re-arming, hooks that must not throw | `refusals.md` |
| The gate, refresh and upload schedulers, exclusive sessions, pokes, slices, change-feed consumers, hub tokens | `scheduling.md` |
| Incarnation marker, busy timeouts, foreign triggers, disk full, corrupt files, old queues, unclaimed rows | `device-health.md` |
| The consumer's suite: rule, scenarios, contract tests, running, coverage | `app-e2e.md` |
| Signing keys, admission vs pool, LongPolling and limits, snapshot files, start-up checks, restored copies, signals | `hosting.md` |
| What G9SyncData needs from PostgreSQL, settings, roles, WAL vs triggers, from scratch | `postgresql-setup.md` |
| WAL at runtime, monitoring, risks, what Ops prepares, the runbook | `postgresql-operations.md` |
| Preparing an existing server and its image (PostGIS, data volumes, incomplete restores) | `postgresql-environment.md` |
| Version bumps, restore caches, private feeds, source mode, who changes the library | `upgrade.md` |
| Concept mapping, the cut-over in order, its traps, retiring the old capture on devices | `migrate-from-dotmim.md` |
| Symptom → cause → fix | `troubleshooting.md` |

## Keep it true

A lesson about USING the library (true for any app) goes here, next to the rule it changes; a lesson about the library
itself goes to `g9-syncdata`. Then `node scripts/skills.mjs`. Every report ends with a `Knowledge:` line.
