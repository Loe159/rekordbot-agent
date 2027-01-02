# Danger zones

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

## Server sync: agent token, cursor, and audio

Paths: `CueGen/sync/`, `CueGen.Console/Program.cs` (`RunSync`).

Why sensitive: the agent token (`rbt_…`) grants library, audio, and result-reporting scopes; the cursor decides which changes are skipped; downloaded audio is later applied to Rekordbox.

What can break: token leakage through logs, exceptions, or a manifest URL on another origin; lost changes if the cursor is saved before the whole pass is handled; a corrupt or truncated file applied as a track.

Before editing: read `Docs/agent/sync/sync-protocol.md`. The token comes only from env/`.env` or `--agent-token-file`, never a command-line value, and is attached only to same-origin requests. Save the cursor only after `has_more` is false. Never promote a `.part` file before both size and sha256 match the manifest. Keep `--sync --dryrun` free of POSTs, audio requests, and state-file writes. Keep `OperationId` deterministic so retries replay instead of conflicting.

Applying (`SyncJournal`, `SyncApplyService`, `SyncTrackApplier`, `SyncWriteGuard`):

- Order is the safety net: the journal is saved before the cursor; a result is saved before it is reported; a pending revision leaves the journal only in the same save that stores its result. A crash at any point replays safely: the importer re-diffs (already matching → `applied`, no second backup) and the same `operation_id` replays (`200`).
- Deferral (Rekordbox running or unknown, SQLite sidecars, busy/locked database) is never reported to the server (the cause is only in the local JSON, `deferred_reason`); the revision stays pending and is retried even on an empty incremental feed. A newer revision of the same track replaces the pending one.
- A plain read-only open of a closed WAL database leaves `-wal`/`-shm` files behind, which the guard then takes for Rekordbox. `Generator.ConnectionString` therefore opens dry runs with `immutable=1`, but only when no sidecar exists: an immutable open ignores an existing `-wal`. Rekordbox could start during that read, so `ApplySync` checks the guard again afterwards. Never delete a sidecar to unblock a run.
- `SyncWriteGuard` recovers from empty leftovers only in a real run, with Rekordbox closed, no `-journal`, and a `-wal` that is missing or 0 bytes (a `-shm` only indexes the `-wal`). It takes an exclusive SQLite lock, repeats these checks under it, then opens and closes the database normally so that SQLite removes its own files; the process and sidecars are checked again afterwards, and the verified backup still precedes any track write. A refused lock defers with `sidecar_files`. A sidecar that appears during or after the backup always defers.
- During that recovery, never open `master.db` or a sidecar with `File`: on Linux, closing any descriptor of a file drops all the SQLite locks this process holds on it. For the same reason call `CanAccess()` and `BeforeWrite()` with no connection of ours open.
- Only a constraint violation is a track failure. Any other SQLite error (wrong key, corrupt or read-only file, I/O) aborts the run with nothing reported, so the server does not mark tracks failed for a database problem.
- Stale reports: a `404` on a stored report is retired only when the feed proves it obsolete (a newer revision of that track, or a reset snapshot that omits it); a `404 track_not_found` on a skipped deletion is final. Transient errors (5xx, network) keep the report and retry it byte for byte; `409 operation_conflict` is fatal.
- Retries requested by the owner: list them only after the feed is saved in the journal, so a newer revision always wins; skip a retry when another change of its track is pending. Claim inside the fetch step, after the guard accepted the database, one track at a time, and never in a dry run. A refused claim means no fetch, no write and no report. An open retry lives only on the server until its result is saved with `retry_id`; a follow-up (manual import, blocked cue) enters the journal in that same save, because the report closes the retry. `OperationId` includes the retry id only when there is one: two retries that fail alike are two operations, and older journals keep their ids. If the server does not accept the `retry_id` of a stored result, it is sent once more without it.
  - Known limit: a track edited between the feed pass and the end of the retry gets the old revision first; the next run applies the new one.
- Audio folder (`--audio-dir`, `SyncAudioStore`): opt-in. Downloads run after `ApplySync` has closed the database, never inside a transaction. The final move never replaces a file; an existing file with other content is a conflict to retry, found before any request. A ready or retried track stays pending in the journal; ready is reported `skipped` and a retry `failed`, with a fixed reason (never a path or an exception text, which stay in the local log). A `401`/`403` aborts the run. The journal's `audio_dir` forces a snapshot when the option changes. `rekordbot-import.xml` (`SyncImportXml`) is the only way tracks are offered to Rekordbox: never insert a `djmdContent` row, which would have no waveform or beatgrid and an unverified 7.2.20 schema. The list is written after the database is closed, replaced atomically, only when it was written by the agent, and not after a deferred run, which has not seen every waiting track. Nothing in the folder is ever deleted except a `.part` that failed verification.
- Skipping an unchanged waiting track (`SyncWaitingCheck`, journal `waiting`): a wrong skip hides a manual import, so when in doubt do the full check. The guard still runs first, so an open Rekordbox defers. The database identity and metadata are read before the work, never after. Size and mtime alone cannot distinguish a replacement database. When the OS or filesystem cannot supply identity, never use the skip; the journal can still remember the confirmed report. Any new option or input that changes how a track is matched or listed must join the fingerprint. An entry only spares work: it is dropped with a new revision, ignored for a retry or a dry run, and expires after one hour.
- Sync never deletes Rekordbox tracks, cues outside managed slots, playlists, or user tags.
- Presence (`SyncHeartbeat`, `SyncClient.Heartbeat`): every real run reports `POST /api/v1/sync/heartbeat` — `syncing` when it starts and re-sent every 60 s while it runs, `idle` at the end, `waiting_rekordbox` when deferred because Rekordbox is open, `error` on any other deferral or a failed run. Messages are fixed constants: never an exception text, path, URL, or token. Presence never fails a run: every failure is logged and ignored, and a `4xx` (bad token scope, older server) disables presence for the rest of the run. While the audio of a track downloads, `syncing` also carries `activity` (`step`, `track_id`, `revision`; never a path or a percentage), sent by the heartbeat thread so the sync does not wait for it. A dry run sends no heartbeat, and a run refused on the journal lock sends none. The heartbeat request body is deliberately status-code-only on the response: the server schema may grow.
- Presence lifecycle: end a run with `SyncHeartbeat.Complete`, once, after everything that can still fail (the report and import list included). It stops the periodic sender, cancels its request, waits for it, then sends the last state; nothing is sent afterwards. Each heartbeat gives up after 5 s (`DefaultTimeout`), so a silent server delays a run by a bounded time. A cancelled request may still reach the server: `run_id` (one per run) and `sequence` (increasing from 1) let it drop the late one. A killed process sends no last state.
- Recovery: a corrupt journal fails closed. Move it aside, run `--sync --dryrun` to inspect, then `--sync` (a missing journal starts from a full snapshot; already applied tracks re-diff as `applied`). A second concurrent run fails on the journal lock. To undo a run, close Rekordbox and copy the newest `master.db.sync-backup.*.db` back over `master.db`.

Validation: `dotnet test CueGen.Test/CueGen.Test.csproj --filter "FullyQualifiedName~Sync|FullyQualifiedName~MutationSafety"` (fake server, copied fixture database); tests assert the token never appears in `ToString()`/exception text, cursor state is byte-identical after a failed pass, and corrupt downloads leave no file.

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

Sync cues follow their own rule (`RekordboxWorkflowRepository.PlanSyncCues`/`ApplySyncCues`, used by `--sync`): sync-written cues keep the managed UUID prefix but set the top bit of its suffix (`Generator.CreateSyncCueUuid`, recognised by `IsSyncCueUuid`), so only sync-marked cues can be deleted when omitted from a revision. Sync may replace any agent-managed cue in a requested hot slot. A manual (non-managed) cue on a requested hot slot or at a memory-cue position is never touched: the cue is listed as `manual_cue_conflict` and the track is reported `failed` until the user frees the slot. Unmarked agent-managed cues are not removed during stale cleanup. For memory cues, sync reserves reusable managed rows at matching positions before filling remaining places in position order. This keeps the same cues selected when a revision exceeds capacity and is replayed.

## Working tree and reproducibility

Paths: repository root, untracked C# files, staged `.env`, `MusicTests/`, and IDE/build artifacts.

Why sensitive: local source is required by tracked code but not committed, and unrelated user work is present.

What can break: clean-clone compilation and accidental loss of current work.

Before editing: inspect `git status --short`, never reset/clean, decide which source belongs in version control, and keep secret/media changes out of commits.

Validation: build and test a clean clone after the source set is reconciled.

## Rekordbox 7 write path

Paths: `CueGen/workflow/rekordbox_workflow_repository.cs`, `CueGen/Content.cs` (`SetBeats`), playlist writes.

Why sensitive: the owner's library is Rekordbox 7.2.20 under Wine, while the write path was built for Rekordbox 6. Workflow and sync writes must take every `rb_local_usn` from `LocalUsnAllocator`, inside the transaction, and advance it for deletions too; the legacy writers (`CueGen/Generator.cs`, `CueGen/StemSeparator.cs`) still never advance `agentRegistry.localUpdateCount`; `masterPlaylists6.xml` is never updated; `SetBeats` overwrites the only `.DAT` in place and ignores `PQT2` in `.EXT`; `.2EX` files are untested.

What can break: Rekordbox sync/USN consistency, playlist visibility, beatgrids, and device export.

Before editing: read `Docs/agent/09_rekordbox7_spike.md` and run `--rekordbox-report` on a copied database.

Validation: tests on fixtures for each change, then the owner's manual steps in `09_rekordbox7_spike.md` on a throwaway track with a tar backup.

## Sync service

Paths: `nix/module.nix`, `nix/rekordbot-sync.sh`.

Why sensitive: the service writes to the owner's database without anyone watching, and it holds a server token.

What can break: hiding other processes from the service (`ProtectProc`, `PrivatePIDs`, a container) makes the sync believe Rekordbox is closed, and it would write under a running Rekordbox. Putting the token in the module's `environment`, `extraArgs` or a store path makes it readable by every local account.

Before editing: keep the service, the timer and `audioDir` off by default, and pass only the path of the token file. Keep the default timer interval well below 180 s, or the server shows the agent as offline between runs.

Validation: `nix flake check -L`. It checks the deferral with a process named `rekordbox`; only the owner can check it with Rekordbox under Wine.
