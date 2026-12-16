# Danger zones

## Sync recovery

Use one canonical database path and one server. Close Rekordbox before writes: process checks are not a lock. A running or uncertain process, busy database or SQLite sidecar defers work. Never delete sidecars to bypass this. Rerun after clean shutdown; pending revisions are retried even on an empty feed. Failed tracks do not undo earlier commits. Newer revisions supersede pending work.

Keep the adjacent `.sync-<server hash>.json` with its database. Stop on corruption or lock contention; check for another agent and recover a known-good matching state rather than editing the cursor. The database and journal commit separately: interrupted attempts recompute the diff; unacknowledged results resend with the same operation ID. For a skipped deletion, `404 track_not_found` ends retries immediately. For other `404 track_not_found` or `404 revision_not_found` reports, restart checks the feed before retiring the report: a newer revision must supersede it or a complete reset snapshot must omit the track. Otherwise the report stays queued. Local tracks are never deleted by sync. A crash after commit may therefore produce a no-difference skip. Before restoring, preserve both current files, verify the backup independently and reconcile journal state with the restored snapshot; a newer journal can suppress needed replay.

## Credentials and tracked local configuration

Paths: `CueGen/Config.cs`, `CueGen/Generator.cs`, `.env`, `appveyor.yml`, and `CueGen/key.snk`.

Why sensitive: source defaults include plaintext service credentials, `.env` is tracked/staged, CI contains encrypted tokens, and the signing key may be sensitive.

What can break: account compromise, secret leakage in commits/logs/packages, and unauthorized API use.

Before editing: do not print or copy values. Rotate exposed credentials, remove plaintext defaults, stop tracking `.env`, add a deny rule, and use environment/secret-store injection. Confirm whether `key.snk` is intended to be public.

Validation: secret scan the Git history and working tree with approved tooling; verify the app starts with missing optional credentials and that logs contain no secret values.

## Live Rekordbox database

Paths: `CueGen/Generator.cs`, database models under `CueGen/`, and `CueGen.Console/Program.cs`.

Why sensitive: the application opens SQLCipher `master.db` read/write and directly changes cue, content, color, and My Tag tables.

What can break: library corruption, lost cues/tags, inconsistent local USNs, Rekordbox sync problems, or concurrent writes while Rekordbox is open.

Before editing: use a copied fixture database, verify Rekordbox is closed, retain automatic backup, and define transaction/rollback scope.

Validation: run unit/integration tests against a copy, compare row counts and foreign keys, reopen the copy in an isolated Rekordbox test environment, and verify idempotency.

## ANLZ binary files

Paths: `CueGen/Analysis/`, `CueGen/Content.cs`, `CueGen/StemSeparator.cs`, `Docs/Anlz.md`.

Why sensitive: formats are partially reverse engineered, big-endian, and contain unknown sections/bytes.

What can break: beatgrids, waveforms, phrases, cues, and player compatibility.

Before editing: preserve unknown data, lengths, order, and endianness. Do not overwrite the only copy of a `.DAT` or `.EXT` file.

Validation: deserialize/serialize round trips on fixtures, byte-level comparison where expected, existing `BeatGridTest`/`PhraseTest`, and testing in an isolated Rekordbox library.

## Stem processing

Path: `CueGen/StemSeparator.cs`.

Why sensitive: invokes an external process; deletes/replaces stem audio; overwrites analysis files; deletes/recreates cues, content-cue rows, and My Tags.

What can break: media files, stem analysis, metadata, cue ownership, and database consistency. The configured output directory is created, but stems are written beside source audio. FLAC stem path detection also compares an extension without its dot.

Before editing: isolate it from normal import, add explicit dry-run/preflight, use recoverable file replacement, validate resolved paths, and back up both database and analysis files.

Validation: dedicated temporary-directory tests for MP3 and FLAC, failure injection around Demucs/file moves/transactions, and rollback verification.

## Dry-run and exit status

Paths: `CueGen/Generator.cs`, `CueGen/StemSeparator.cs`, `CueGen.Console/Program.cs`.

Why sensitive: dry-run guards many database calls but does not prevent all stem/file writes. `Generator.Generate()` returns an error flag, while the caller interprets a false return as failure.

What can break: a supposed dry run can mutate files/data, and automation can receive an inverted success code.

Before editing: define a single result contract and central mutation boundary.

Validation: snapshot filesystem/database before and after dry-run; assert exit 0 on success and non-zero on failure.

## Forced Beatport access

Paths: `CueGen/Generator.cs`, `CueGen/BeatportClient.cs`.

Why sensitive: the track loop enables Beatport regardless of configuration and constructs the client with embedded credentials. Network/auth/search failures can block ordinary cue generation.

What can break: offline execution, rate limits, privacy, deterministic tests, and all processing when authentication fails.

Before editing: remove the forced condition and move metadata resolution upstream or behind explicit configuration.

Validation: full generation must work offline with metadata updates disabled; mocked tests cover success, no result, ambiguity, and API failure.

## Generated cue ownership and slot assignment

Path: `CueGen/Generator.cs`.

Why sensitive: generated cues are deleted by UUID prefix, while overwrite mode can delete all cues. Hot slots are assigned sequentially and skip one numeric kind without modeling A-H roles.

What can break: user-created cues or the workflow-required A/C/E mapping.

Before editing: distinguish managed/user cues, accept explicit slots, reject collisions, and make overwrite policy explicit.

Validation: preserve unrelated cues; upsert A/C/E idempotently; reject duplicate/out-of-range slots; verify names and colors.

## Working tree and reproducibility

Paths: repository root, untracked C# files, staged `.env`, `MusicTests/`, and IDE/build artifacts.

Why sensitive: local source is required by tracked code but not committed, and unrelated user work is present.

What can break: clean-clone compilation and accidental loss of current work.

Before editing: inspect `git status --short`, never reset/clean, decide which source belongs in version control, and keep secret/media changes out of commits.

Validation: build and test a clean clone after the source set is reconciled.

## Rekordbox 7 write path

Paths: `CueGen/workflow/rekordbox_workflow_repository.cs`, `CueGen/Content.cs` (`SetBeats`), playlist writes.

Why sensitive: the owner's library is Rekordbox 7.2.20 under Wine, while the write path was built for Rekordbox 6. `rb_local_usn` is computed per table and never bumps `agentRegistry.localUpdateCount`; `masterPlaylists6.xml` is never updated; `SetBeats` overwrites the only `.DAT` in place and ignores `PQT2` in `.EXT`; `.2EX` files are untested.

What can break: Rekordbox sync/USN consistency, playlist visibility, beatgrids, and device export.

Before editing: read `Docs/agent/09_rekordbox7_spike.md` and run `--rekordbox-report` on a copied database.

Validation: tests on fixtures for each change, then the owner's manual steps in `09_rekordbox7_spike.md` on a throwaway track with a tar backup.
