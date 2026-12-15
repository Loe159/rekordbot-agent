# rekordbot-agent instructions

rekordbot-agent (formerly RekordBot, a CueGen fork) is a .NET CLI that reads audio/Rekordbox analysis and writes cues and metadata directly to a Rekordbox 6 database.

## Before coding

1. Read `Docs/agent/00_overview.md` and `Docs/agent/01_modules.md`.
2. Reuse the catalog in `Docs/agent/04_reuse_catalog.md` before creating a model, parser, mapping, or utility.
3. Read conventions in `Docs/agent/03_coding_patterns.md`.
4. Read `Docs/agent/07_danger_zones.md` before any database, ANLZ, audio, credential, or cue change.
5. For the AI workflow, follow `Docs/agent/08_workflow_adaptation.md`; do not implement against the incompatible schema 1.0.

## Mandatory rules

- Preserve the dirty working tree and all unrelated user changes.
- Never read, print, copy, or commit secret values. Do not inspect `.env`.
- Never test against a live Rekordbox database. Use a copied fixture.
- Keep Rekordbox closed for real database operations and retain a verified backup.
- Make every new mutation honor dry-run and use a clear transaction boundary.
- Keep network and stem processing opt-in and outside the AI import path.
- Add tests for idempotency, rollback, and preservation of user data.

## Commands

- Enter the toolchain: `nix develop` (.NET SDK 8, `DOTNET_ROLL_FORWARD=Major` so the net6.0 tests run)
- Restore: `dotnet restore`
- Build: `dotnet build -c Release`
<<<<<<< HEAD
- Test: `dotnet test CueGen.Test/CueGen.Test.csproj` (191 tests, passes on Linux)
=======
- Test: `dotnet test CueGen.Test/CueGen.Test.csproj` (164 tests, passes on Linux)
>>>>>>> 0921f05 (Add opt-in Rekordbox Genre column write (--write-genre))

See `Docs/agent/06_build_test_run.md` for environment variables and caveats.

## Rekordbot V2 role

This repo is the PC agent of the Rekordbot V2 platform (server: `rekordbot-server`, data: `rekordbot-data`). It pulls validated tracks from the server and applies them to Rekordbox. The owner runs Rekordbox 7.2.20 under Wine (its database lives in the Wine prefix), while the existing code targets Rekordbox 6, so Rekordbox 7 support starts with a spike. Factory work follows `docs/agents/FACTORY.md`.
