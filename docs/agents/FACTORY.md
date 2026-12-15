# Factory definition of done — rekordbot-agent

Factory agents (Planning, Building, Self-review) follow this file. There is no UI and no Preview: the proof is tests and, for database work, a copied fixture.

## Hard rules

- Never touch the owner's real Rekordbox database, Wine prefix or music library. Tests use fixtures under `CueGen.Test` or databases generated in a temp directory.
- Never read, print or commit secrets (`.env`, tokens). The server token is configuration, never code.
- Every new mutation honors dry-run and has a clear transaction boundary. Add tests for idempotency, rollback and preservation of user data (playlists, tracks not managed by the agent).
- Do not run Wine or Rekordbox. Wine checks are manual, done by the owner.
- Read `Docs/agent/07_danger_zones.md` before any database, ANLZ, audio or cue change.

## Gates (run from `nix develop`)

1. `dotnet build -c Release` has no new warning.
2. `dotnet test CueGen.Test/CueGen.Test.csproj` passes entirely.
3. Any behavior change has a test that fails without the change.
4. Docs under `Docs/agent/` that the change makes wrong are updated in the same PR.

## Building

Run the gates on the final head, then post in the hand-off: the commands run, the test totals, and what each new test proves. Do not open the PR; Self-review does.

## Self-review

Independently of the builder, at the pushed head: rerun the gates, read the diff against `Docs/agent/07_danger_zones.md`, and check that writes are dry-run aware, transactional and idempotent. Request changes for a failing gate, an untested mutation, or a write that could touch data outside the managed scope. If a required check could not run, report `incomplete`, never `approve`.

## Out of scope for agents

Checking behavior inside a real Rekordbox 7 under Wine. Write the exact manual steps for the owner in the PR body instead.
