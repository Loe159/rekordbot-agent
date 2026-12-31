# Module map

## `CueGen.Console`

Purpose: parse command-line options, configure logging, locate and back up `master.db`, and invoke the generator.

- Main files: `CueGen.Console/Program.cs`, `CueGen.Console/ProgressBar.cs`.
- Dependencies: `CueGen`, `Mono.Options`, NLog.
- External interactions: environment variables, optional `.env`, filesystem backup, terminal output.
- Public boundary: executable arguments documented in `README.md`.
- Add similar CLI options in `Program.cs` and matching state in `CueGen/Config.cs`.

## Generator and configuration

Purpose: orchestrate all tracks and apply database/file operations.

- Main files: `CueGen/Generator.cs`, `CueGen/Config.cs`.
- Dependencies: database models, `TagFile`, ANLZ models, external clients, and `StemSeparator`.
- Public API: `Generator.Generate()`, read methods such as `GetContents()`, and `Progress<Status>`.
- Database interactions: reads and writes Rekordbox tables through `SQLiteConnection`.
- Extension point: add a validated import service beside `Generator`; do not expand the existing monolithic loop with unvalidated JSON handling.

## Rekordbox database model

Purpose: map Rekordbox SQLite rows to C# objects.

- Common fields: `CueGen/CommonTable.cs`.
- Track and relations: `Content.cs`, `Artist.cs`, `Genre.cs`, `Key.cs`.
- Cues: `Cue.cs`, `ContentCue.cs`, `CuePoint.cs`.
- My Tags: `MyTag.cs`, `SongMyTag.cs`.
- Tables used: `djmdContent`, `djmdArtist`, `djmdGenre`, `djmdKey`, `djmdCue`, `contentCue`, `djmdMyTag`, and `djmdSongMyTag`.
- Extension point: add repository methods around these existing mappings. Do not create duplicate table DTOs.

## Media tag reader

Purpose: read Mixed in Key and Serato data embedded in MP3/FLAC files.

- Main files: `TagFile.cs`, `MIKBase.cs`, `CuePointsAttachment.cs`, `EnergyAttachment.cs`, `KeyAttachment.cs`, `SeratoMarkers.cs`, `SeratoCue.cs`.
- External interaction: opens each audio file with TagLibSharp.
- Public API: `new TagFile(path)` exposes energy and candidate cue data.
- Reuse when legacy Mixed in Key input remains supported. It is not a substitute for the new workflow JSON contract.

## Rekordbox ANLZ parser

Purpose: deserialize and serialize beat grids, phrases, cues, paths, VBR data, and waveforms.

- Main files: `CueGen/Analysis/Anlz.cs`, `AnlzSection.cs`, `AnlzMagic.cs`.
- Beat/phrase files: `BeatGridSection.cs`, `AnlzBeat.cs`, `PhraseSection.cs`, `PhraseEntry.cs`.
- Cue files: `CueSection.cs`, `CueExtendedSection.cs`, `AnlzCue.cs`, `AnlzExtendedCue.cs`.
- Other sections: `PathSection.cs`, `VbrSection.cs`, `WaveformSections.cs`, `UnknownSection.cs`.
- Filesystem interaction: reads and can overwrite `.DAT` and `.EXT` files under the Rekordbox `share` directory through `Content.cs` and `StemSeparator.cs`.
- Extension point: reuse beat and phrase readers for validation; isolate all writes behind an explicit opt-in service.

## Stem separation

Purpose: run Demucs, copy audio metadata, synchronize analysis data, and copy Rekordbox rows to stems.

- Main file: `CueGen/StemSeparator.cs`.
- Dependencies: external Python/Demucs process, TagLibSharp, ANLZ parser, SQLite models.
- Side effects: creates/deletes/moves audio files, writes ANLZ files, deletes/recreates cue and My Tag rows.
- Status: experimental and high risk. It is not part of the target AI curation import path.

## Metadata clients

Purpose: query Beatport and Soundcharts.

- Files: `CueGen/BeatportClient.cs`, `SoundchartsClient.cs`, `SoundchartsModels.cs`, `Genre.cs`.
- External interactions: synchronous Beatport HTTP authentication/search and asynchronous Soundcharts requests.
- Status: these files are untracked at audit time while tracked generator code references them. They must be committed or removed before the repository can be reproduced.
- Target boundary: recording resolution belongs to the upstream workflow; RekordBot should consume resolved data rather than perform mandatory lookups.

## Server sync client

Purpose: pull validated tracks from the Rekordbot V2 server (sync protocol v1, contract in `Docs/agent/sync/`).

- Files: `CueGen/sync/` (namespace `CueGen.Sync`): `sync_client_options.cs` (`SyncClientOptions`: server URL, agent token, cursor state path), `sync_models.cs` (wire DTOs), `sync_api_exception.cs` (`SyncApiException` for the `{"error": {...}}` envelope, `AudioIntegrityException`), `sync_client.cs` (`SyncClient`: changes, track by revision, status, audio manifest, result reports with a content-derived `OperationId`, heartbeat presence), `sync_heartbeat.cs` (`SyncHeartbeat`: presence over `POST /api/v1/sync/heartbeat` — start and 60 s re-reports of `syncing`, one `idle`/`waiting_rekordbox`/`error` at the end through `Complete`, which stops the periodic sender first, 5 s timeout per heartbeat, `run_id` and `sequence` to order them, `SetActivity` to say which track's audio is downloading, fixed constant messages, every failure swallowed and a `4xx` disabling presence for the run; never used by a dry run), `sync_audio_download.cs` (resumable `.part` download verified by size and sha256 before an atomic move that never replaces a file, with a free-space check; a transfer silent for 30 s is cancelled, and cuts, `408`, `429` and `5xx` are retried up to 5 times per file with 1/2/4/8 s pauses, or once per file after a file used them all, until a download succeeds), `sync_audio_store.cs` (`SyncAudioStore`: the opt-in `--audio-dir` folder, safe names, lookup by hash, ready/retry outcomes, both reported to the server), `sync_waiting.cs` (`SyncWaitingCheck`: tells from file sizes, times and options whether the last check of a track waiting for import still holds, so an unchanged run does no work for it), `sync_import_xml.cs` (`SyncImportXml`: `rekordbot-import.xml`, the Rekordbox XML library of the tracks waiting for import), `sync_state_store.cs` (`SyncStateStore`: atomic cursor file, ignored when the server URL changes), `sync_change_feed.cs` (`SyncChangeFeed`: paged pass, cursor saved only after the whole pass, one restart on `410 cursor_expired`), `sync_journal.cs` (`SyncJournal`: per database+server journal of pending revisions, unacknowledged results and the cursor it consumed; exclusive lock, atomic save, fails closed when corrupt), `sync_apply_service.cs` (`SyncApplyService`: flush stored results, read the feed into the journal, apply pending revisions one at a time), `sync_track_mapper.cs` (`SyncTrackApplier` and `WorkflowImportService.PrepareSync`: map genres, energy, mapped tags and verified hot cues onto one existing track, reporting what could not be written), `sync_tag_mapping.cs` (`SyncTagMapping`: the versioned table resolving server `tags` onto the `Situation` or `Genre` My Tag category, plus the `ignored` values that are neither written nor reported, `sync_tag_mapping_v1.json`), `sync_apply.cs` (`SyncApply.Run`, the CLI entry point). The pre-write backup guard is `SyncWriteGuard` in `CueGen/rekordbox_safety.cs`.
- External interactions: HTTP to the configured server only; the bearer token is never sent to another origin nor logged.
- CLI: `--sync --dryrun` lists pending changes without touching Rekordbox, the cursor file, the audio cache, or server results. It also prints the planned outcome per track. Plain `--sync --db=...` applies verified genres, energy (`Rating`), mapped tags and every cue of the revision (hot cues in all slots A–H with labels/colours and hot loops, memory cues, memory loops) to existing tracks (one transaction per track, one verified backup per run, deferral while Rekordbox runs, exit code 3 when work is left, cause in `deferred_reason`). Cues that cannot be written are reported `failed` with an `unapplied` list and retried next run (`incomplete` counter). `--audio-dir=<folder>` also downloads the audio of tracks missing from Rekordbox and lists them in `rekordbot-import.xml` for "Import To Collection" (path in `import_xml`).
- Tests: `CueGen.Test/sync_*_tests.cs` with `CueGen.Test/fake_http_message_handler.cs` (no network). `sync_cli_tests.cs` runs the real CLI process on a generated SQLCipher WAL database with a loopback server.

## Tests and fixtures

Purpose: verify database reads/writes, cue generation, ANLZ parsing, filters, loops, dry-run behavior, and Energy My Tags.

- Main test: `CueGen.Test/Tests.cs`.
- Untracked stale test: `CueGen.Test/BeatportTests.cs` targets an API not present in the current `BeatportClient`.
- Fixtures: `CueGen.Test/test.db`, `content/`, `share/`, and `json/`.
- Pattern: copy the seed database per test, run the generator, normalize volatile IDs/dates, and compare golden JSON.

## Nix package and sync service

Purpose: build the CLI offline and run `--sync` as an opt-in systemd user service.

- Main files: `nix/package.nix`, `nix/deps.json` (generated NuGet lock), `nix/rekordbot-sync.sh` (environment to CLI options), `nix/module.nix` (NixOS module), exposed by `flake.nix`.
- Tests: `nix/module-eval-test.nix` (defaults and refused settings), `nix/module-test.nix` with `nix/fake-server.py` (the service in VMs).
- Usage: `06_build_test_run.md`.
