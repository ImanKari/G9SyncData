# G9SyncData — agent instructions

Any agent, any tool (Claude Code, Codex, Cursor, Copilot, Gemini…). The knowledge is two skills in the Agent Skills format
(Claude Code reads their generated copies in `.claude/skills/`). Load the one for your task, then read only the references
its rows name:

- `.agents/skills/g9-syncdata/SKILL.md` — working ON the library: engine, protocol, stores, tests, releases.
- `.agents/skills/g9-syncdata-host/SKILL.md` — USING it: adopting it in an app, the contract, refusals, hosting, upgrades.

G9SyncData is a redistributable family: twelve NuGet packages and two npm packages (`@g9tm/syncdata`,
`@g9tm/syncdata-lynx`) released together under ONE version. Every public type, option, hub method name, DTO member, error
code, event id, frame byte and SQL object is public API and wire format.

## Always

- **NativeAOT is a requirement.** Every `src/` library builds warning-free with AOT and trim analyzers; no reflection
  (`references/aot.md`). The build is a seam: never import a parent `Directory.Build.props` (ADR-0002).
- **Two clients, one change.** A change to either client lands on the .NET client AND the TypeScript/Lynx twin in `js/` in
  the same change, with tests on both sides and `js/packages/syncdata/PARITY.md` (`references/typescript-lynx.md`).
- **Test what you changed** and its side effects (`references/testing.md`); integration tests only against a DISPOSABLE
  PostgreSQL. Never point a test, sample or benchmark at a shared or production database; never print or store a password.
- **More than one computer works on this repository: pull first, push last.** Before you read or change anything:
  `git status`, then `git pull --rebase` (a change or a commit that is not yours: look at it, never throw it away).
  Commit and push every finished piece before you report; unfinished work goes to a pushed `wip/<topic>` branch and is
  named in the report. Nothing stays on one computer only: the next chat may start on the other.
- **Work on `main`**, no branch, no pull request. Commit as soon as a change is verified, with a message another agent can
  follow; `git pull --rebase` before every push. A change to shipped code ships in a release (`references/release.md`);
  knowledge, tests or tooling alone need none. GitHub is a read-only mirror.
- **The boundary:** this library names no product, company, customer, person, server, domain, private address, vault
  item or key of anyone who uses it. Placeholders only (`example.com`, `com.example.app`, `<token>`); a real consumer is
  "the reference app". `scripts/skills.mjs` checks every tracked file.
- **The knowledge is part of the task:** correct what turned out wrong, add what the next agent needs next to the rule it
  changes (a decision row, a lesson row), delete what went stale, then `node scripts/skills.mjs`.
- Every report ends with `Knowledge: changed <files>` or `Knowledge: nothing, because <reason>`.

## The structure stays cheap

`scripts/skills.mjs` enforces it: a `SKILL.md` is a router of at most 1,500 tokens with a description of at most 300
characters; a reference is one topic, at most 220 lines and 5,000 tokens, with a `## Contents` list over 100 lines; this
file at most 70 lines. Split a file instead of raising a limit. History goes to `CHANGELOG.md`, never into a reference.
People read `README.md` (packed into every NuGet package) and `README.fa.md`.

## Commands

```powershell
dotnet build G9SyncData.slnx                                  # must be clean: warnings are errors
dotnet test tests/G9SyncData.Tests                            # no database
$env:G9SYNC_TEST_PG = "<a disposable PostgreSQL 13+>"; dotnet test tests/G9SyncData.IntegrationTests
node scripts/skills.mjs                                       # the knowledge checks (and the .claude/skills copies)
```

```bash
cd js && npm ci && npm run verify     # skills, versions, typecheck, tests, Lynx sandbox, build, Lynx runtime gate
```

Environment: .NET SDK 10.0.1xx+ (`global.json` rolls forward), Node.js 22.12+, JDK 17+ and Gradle for the Lynx module's
Android checks, the Visual Studio C++ tools for NativeAOT on Windows (`references/build.md`).
