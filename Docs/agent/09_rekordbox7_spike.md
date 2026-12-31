# Rekordbox 7 spike: write capabilities (database + ANLZ)

Issue: [#5](https://github.com/Loe159/rekordbot-agent/issues/5). Target: Rekordbox 7.2.20 running under Wine on the owner's Linux machine. This document separates what is **proven by tests in this repository** from what **only the owner can verify** on a real Rekordbox 7 library (see "Owner manual steps").

No test in this repository touches a real Rekordbox database, a Wine prefix, or a music library. Fixtures are the files in `CueGen.Test/`.

## 1. Answer summary

- **The existing C# stack opens a Rekordbox SQLCipher 4 database natively on Linux, with no code change.** `Generator.ConnectionString` (`CueGen/Generator.cs`) passes the Rekordbox key through `sqlite-net-sqlcipher`; the bundled native library reports `cipher_version` 4.x on Linux. Proof: `SqlCipherDatabaseRoundTripsWithRekordboxSettingsOnThisPlatform`.
- **Whether Rekordbox 7.2.20 still uses the same key and a compatible schema is not provable here.** The fixture `CueGen.Test/test.db` is a hand-made, unencrypted subset (no `djmdProperty`, `agentRegistry`, `djmdGenre`, `djmdColor` or playlist tables). The new read-only `--rekordbox-report` command answers both on a copy of the owner's database: a wrong key fails the open with `file is not a database`; a schema gap is listed per table and column and gives exit code 2. The report also checks `djmdGenre` since the opt-in Genre column write (issue #8).
- **pyrekordbox is not needed.** It is a useful public reference for the Rekordbox 6/7 DDL, key handling and USN rules, but this agent already opens the database in .NET. Adding Python to the .NET agent would duplicate the persistence layer.
- **ANLZ parsing is lossless on the available fixtures.** Every `.DAT`/`.EXT` fixture round-trips byte for byte; unknown sections such as `PQT2` survive unchanged. Fixtures are Rekordbox 6-era files; Rekordbox 7 `.2EX` files and newer tags are unproven.
- **Recommendation: run the agent as a native Linux build** against the database files inside the Wine prefix, not as the Windows build inside Wine (section 4).

## 2. Capability matrix

"Current code" lists the write path that exists today. "Proof" is a test name in `CueGen.Test/` or an owner manual step from section 5.

| Item | Storage | Current code | Proof | Risk |
|---|---|---|---|---|
| Metadata: rating (energy), track color | `djmdContent.Rating`, `djmdContent.ColorID` | Write: `RekordboxWorkflowRepository.UpdateMetadata` (`CueGen/workflow/rekordbox_workflow_repository.cs:497`) | `MetadataUpdatePreservesColumnsUnknownToModels` (unmapped columns survive an update); manual step 4 | USN rule from public sources (section 3) |
| Metadata: title, comment, artist | `djmdContent`, `djmdArtist` | Read only in the workflow path | `--rekordbox-report` lists any mapped column missing in Rekordbox 7; manual step 3 | None written today |
| Genres (Genre column) | `djmdGenre` + `djmdContent.GenreID` | Opt-in write (`--write-genre`, issue #8): `RekordboxWorkflowRepository.EnsureGenre` / `UpdateMetadata`, model `CueGen/Genre.cs`. Off by default | `CueGen.Test/workflow_genre_tests.cs` (fixture schema, not real Rekordbox 7 DDL); manual step 4 | Rekordbox 7 `djmdGenre` columns unverified; same USN rule |
| My Tags | `djmdMyTag`, `djmdSongMyTag` | Write: `SyncCategory` (`rekordbox_workflow_repository.cs:526`) | `workflow_import_tests.cs`; manual step 4 | USN rule (section 3) |
| Hot cues | `djmdCue` rows + `contentCue` JSON cache; device copies in ANLZ `PCOB`/`PCO2` | Write DB only: `SyncHotCues` (`:285`), `ContentCue.SetCues` (`CueGen/ContentCue.cs:20`) | `workflow_hot_cue_generation_service_tests.cs`; manual step 4 | ANLZ cue copies not updated; Rekordbox 7 may expect different cue columns (report) |
| Memory cues | Same as hot cues | Write DB only: `SyncMemoryCues` (`:388`) | `workflow_memory_cue_rule_engine_tests.cs`, `workflow_hot_cue_generation_service_tests.cs`; manual step 4 | Same as hot cues |
| Loops | `djmdCue` (`OutMsec`, `ActiveLoop`, `BeatLoopSize`) | Write: cue sync, `DisableManagedAutomaticLoops` (`:211`) | `workflow_hot_cue_generation_service_tests.cs`; manual step 4 | Same as hot cues |
| Beatgrid | ANLZ `PQTZ` (`.DAT`); `PQT2` (`.EXT`, not interpreted) | `Content.GetBeats`/`SetBeats` (`CueGen/Content.cs:168`, `:183`). `SetBeats` has no caller, rewrites `.DAT` only, in place, without backup | `BeatGridEditOnlyChangesPqtzSection`, `ExtFileKeepsUnknownPqt2SectionThroughRoundTrip` | `PQT2` would disagree with an edited `PQTZ`; do not write beatgrids until fixed |
| Phrases | ANLZ `PSSI` (`.EXT`) | Read only: `WorkflowPhraseAnalysisReader.Read` (`CueGen/workflow/workflow_phrase_analysis_reader.cs:10`), `Content.GetAnlz` | `AnlzFixturesRoundTripByteForByte` | Rekordbox 6+ may mask `PSSI`; fixtures parse unmasked; verify on a Rekordbox 7 file |
| Cue color | `djmdCue.Color`, `ColorTableIndex` | Write with cue sync | `workflow_hot_cue_generation_service_tests.cs` | — |
| Add a track | Rekordbox XML library (`rekordbot-import.xml`) | Rekordbox imports it on the user's action ("Import To Collection"); no `djmdContent` insert | `sync_import_xml_tests.cs`, `sync_audio_dir_tests.cs`; sync step 6 | Not automatic; import under Wine unverified |
| Playlists | `djmdPlaylist`, `djmdSongPlaylist`; `masterPlaylists6.xml` beside `master.db` | Write DB only: `SyncPlaylists` (`:109`) | `workflow_playlist_tests.cs`; manual step 6 | `masterPlaylists6.xml` never updated; Rekordbox may not show new playlists |

## 3. Gaps and risks for Rekordbox 7

Each item needs its own follow-up with tests; none was fixed by the spike itself.

- **USN counter (fixed for the workflow and sync writers, issue #22).** `LocalUsnAllocator` (`CueGen/workflow/local_usn_allocator.cs`) takes every `rb_local_usn` from `agentRegistry.localUpdateCount` (`int_1`) and advances it in the same transaction, so a rollback restores both.
  - Rule, from pyrekordbox (`masterdb/registry.py` and `masterdb/database.py`, commit `50b4604d`): an insert or update advances the counter by one and the row takes the new value; a deletion advances it by one and no row carries the value; renumbering a playlist advances it once and all moved rows share the value.
  - Table, row or integer value missing: the write is refused (`LocalUsnUnavailableException`), including in dry-run. The counter is never created and per-table numbering is never used. `--sync` stops with exit 1, makes no backup, reports nothing and keeps the revision pending.
  - Hypotheses, not verified on a real Rekordbox: 7.2.20 follows exactly this rule, gaps in the sequence are harmless, and changing only `int_1` of the registry row is enough.
  - Not repaired: rows written by earlier versions keep their number, which may be above the counter. `--rekordbox-report` prints both values so the drift stays visible.
  - Remaining gap: the legacy writers in `CueGen/Generator.cs` and `CueGen/StemSeparator.cs` still do not advance the counter.
- **`masterPlaylists6.xml`** is not updated when playlists are created.
- **Genre column write is unverified on Rekordbox 7.** `--write-genre` inserts `djmdGenre` rows with only the mapped columns; extra Rekordbox 7 columns get their SQL defaults (same as any `Insert`). Keep it off until manual step 4 passes.
- **`Content.SetBeats`** is unused, writes `PQTZ` only, overwrites the only copy of the `.DAT` in place, and keeps no backup.
- **`.2EX` files** and any ANLZ tag introduced after the fixtures are untested.
- **Default paths outside Windows** point at macOS (`$HOME/Library/Pioneer/...` in `CueGen.Console/Program.cs` and `CueGen/Content.cs:137`, `:229`). Always pass `--db`; ANLZ files then resolve from `<db dir>/share/` first.
- **Windows paths in a Wine library.** `djmdContent.FolderPath` values will be `C:\...` or `Z:\...`. A native Linux agent must translate them before opening audio files. Done for the workflow import, Airtable catalog and workflow hot cues with `--path-map C:=$WINEPREFIX/drive_c` / `REKORDBOT_PATH_MAP` (`CueGen/workflow/workflow_path_map.cs`, issue #9); the legacy Mixed In Key generator still uses the stored path.
- **`Insert` leaves unmapped Rekordbox 7 columns at their SQL defaults.** `Update` writes only mapped columns, so updates preserve them (proved), but newly inserted rows (cues, tags, playlists) may miss values Rekordbox 7 expects.
- **Hardcoded SQLCipher key in a public repository** (`CueGen/Generator.cs`). The value is publicly known, but it must never be copied into docs, logs or tests; tests reach it only through `Generator.ConnectionString`.
- **Rekordbox process detection** (`RekordboxSafety.IsRekordboxRunning`) looks for `rekordbox`/`rekordbox.exe`. Under Wine the process name must be checked (manual step 1).

## 4. Recommendation: native Linux build

Run `rekordbot-agent` as a native Linux .NET process and point it at the files inside the Wine prefix:

```sh
--db "$WINEPREFIX/drive_c/users/$USER/AppData/Roaming/Pioneer/rekordbox/master.db"
```

Why:

- SQLCipher works natively on Linux (proved by test).
- `master.db` and `share/` are plain files in the prefix; no Windows API is needed to read them.
- Scheduling, updates and the Nix dev shell work as for any Linux service, and the agent stays out of the prefix Rekordbox runs in.

Costs: a Wine path map for audio-file access (`--path-map`, see `06_build_test_run.md`) and a Wine-aware Rekordbox process check (follow-up).

Rejected: the Windows build inside the prefix. .NET under Wine is fragile, harder to automate, and shares the prefix with Rekordbox.

## 5. Owner manual steps

1. Quit Rekordbox and confirm no Rekordbox process remains: `pgrep -fa rekordbox`. Note the process name shown, for the `IsRekordboxRunning` check.
2. Copy the library directory, including `master.db`, any `master.db-wal`/`master.db-shm`, `masterPlaylists6.xml` and `share/`:
   `cp -a "$WINEPREFIX/drive_c/users/$USER/AppData/Roaming/Pioneer/rekordbox" /tmp/rb7-copy`
3. In this repository, inside `nix develop`, build the CLI and run the read-only report on the copy:
   `dotnet build CueGen.Console`
   `dotnet CueGen.Console/bin/Debug/net6.0/CueGen.Console.dll --db /tmp/rb7-copy/master.db --rekordbox-report; echo "exit=$?"`
   Running the DLL through `dotnet` avoids the native launcher (apphost) that NixOS cannot start (stub-ld) and keeps build warnings out of the report; `dotnet run --project CueGen.Console -- …` also works. The output contains table and column names, row counts and version numbers only. Paste it and the exit code into the issue. `file is not a database` means Rekordbox 7.2.20 uses a different key.
4. Write test on one throwaway track:
   - back up the live directory: `tar -C "$WINEPREFIX/drive_c/users/$USER/AppData/Roaming/Pioneer" -czf ~/rekordbox-backup-$(date +%F).tgz rekordbox`;
   - with Rekordbox closed, run a dry-run import of one test-track document (`dotnet CueGen.Console/bin/Debug/net6.0/CueGen.Console.dll --dryrun --import <file> --db <live master.db>`), then the real import with `-b`;
   - start Rekordbox 7 and check: hot cues (slots, colors, names), memory cues, loop state, track color, rating, My Tags, playlist membership, beatgrid and phrases unchanged;
   - check that Rekordbox reports no database error and that the track still exports to USB;
   - Genre column (issue #8): repeat the dry run with `--write-genre` and check the JSON result has a `genre` change whose `After` is the first genre; run it for real, then check in Rekordbox 7 that the track's Genre column, the Genre browser filter and search show that genre, and that other tracks' genres did not change; run the same import again and check it reports no `genre` change.
5. If anything is wrong, quit Rekordbox and restore the backup: move the live `rekordbox` directory aside, then `tar -C "$WINEPREFIX/drive_c/users/$USER/AppData/Roaming/Pioneer" -xzf ~/rekordbox-backup-<date>.tgz`.
6. Report which items Rekordbox 7 showed correctly, and whether a new playlist appears without changes to `masterPlaylists6.xml`.

### Sync apply on an isolated library (owner only)

Use a throwaway Wine prefix or a synthetic library, never the real one, with Rekordbox closed.

1. With Rekordbox running, `pgrep -fa rekordbox` must list the process, and `--sync --db <copy>` must exit 3 with `"deferred": true`, `"deferred_reason": "rekordbox_running"` and no backup. This proves Wine process detection.
2. Quit Rekordbox and check that no `master.db-wal`/`-shm` remains (do not delete them, note it: `--sync` recovers from an empty `-wal` and a `-shm`, and defers with `sidecar_files` otherwise). Run `--rekordbox-report`, then `--sync --dryrun --db <copy>` and check the `planned` outcomes; `sha256sum master.db` must not change and no sidecar may appear. Then `--sync --db <copy>`: one `master.db.sync-backup.*.db` appears, and a second run reports nothing new (exit 0).
3. Open the copy in Rekordbox 7: check the My Tag genres and Hot Cues on the matched tracks, and that manual cues, playlists and other tags are unchanged. With a track that has `musical.energy` and a mapped tag, also check the star rating (`(score + 1) / 2` stars) and the `Situation` My Tag, that an `acid` tag gave an `Acid` My Tag under `Genre` next to the existing genres, and that a value the mapping table does not know left nothing behind.
4. Only if step 3 is clean: repeat once with `--write-genre` and check the Genre column; this is unverified on Rekordbox 7.
5. Report the USN values from `--rekordbox-report` before and after: `localUpdateCount` must grow with the first sync, stay unchanged after the replay, and be at least the highest USN written by the sync. Then edit one track in Rekordbox and check that the counter continues from there.
6. Adding a track, with one validated track missing from the copy: run `--sync --db <copy> --audio-dir <folder> --path-map Z:=/` and check that `import_xml` names the file. In Rekordbox, show the *rekordbox xml* tree, choose the file as Imported Library, and import that one track. Check that it opens with title, artist, waveform and beatgrid, and that existing tracks and playlists are unchanged. Quit and sync again: genres and cues are applied, the track appears once and leaves the list. Only then import more. If Rekordbox cannot open the location, note the path it shows.

## 6. Proof index

`CueGen.Test/rekordbox7_compatibility_tests.cs`:

- `SqlCipherDatabaseRoundTripsWithRekordboxSettingsOnThisPlatform`: the Rekordbox key and settings create and reopen an encrypted SQLCipher 4 database on this platform; the header is not plain SQLite; opening without the key fails.
- `AnlzFixturesRoundTripByteForByte` (one case per fixture): every `.DAT`/`.EXT` fixture deserializes and serializes to identical bytes.
- `BeatGridEditOnlyChangesPqtzSection`: editing a beat in memory persists and leaves every other section byte-identical.
- `ExtFileKeepsUnknownPqt2SectionThroughRoundTrip`: `PQT2` is kept as an unknown section and written back unchanged.
- `MetadataUpdatePreservesColumnsUnknownToModels`: `UpdateMetadata` keeps the value of a column the models do not map.

`CueGen.Test/workflow_genre_tests.cs` (opt-in Genre column write, on a fixture `djmdGenre` created from the model):

- `FlagOffLeavesGenreColumnAndTableUntouched`, `EmptyGenresLeaveGenreColumnUntouched`: without `--write-genre` or without genres nothing about the Genre column changes.
- `DryRunReportsGenreChangeAndMutatesNothing`: the dry run lists `genre` before/after and the database is byte-identical.
- `ImportWritesPrimaryGenreOnceAndIsIdempotent`: only the first genre is written, as one new row (next numeric ID, next global USN); a second import changes nothing.
- `ImportReusesExistingGenreRowByExactName`, `ChangingGenreKeepsPreviousGenreRowAndOtherTracks`: existing rows are reused by exact name and never renamed or deleted; other tracks keep their genre.
- `WriteFailureRollsBackGenreRowAndColumn`: a failure later in the track transaction leaves no new genre row and the old `GenreID`.
- `GenreWritePreservesColumnsUnknownToModels`: unmapped columns of `djmdGenre` and `djmdContent` keep their values.
- `MissingGenreTableFailsBeforeMutation`, `DuplicateGenreNamesFailBeforeMutation`: the import stops before any write.

`CueGen.Test/local_usn_tests.cs` (temporary copies of `test.db` with a hand-built `agentRegistry`):

- `EveryWrittenRowTakesTheNextGlobalValue`, `HotCuesAndTheirAggregateFollowTheCounter`: consecutive values across tables, starting after the counter.
- `DeletionAdvancesTheCounterOnce`, `RenumberedPlaylistRowsShareOneValue`: deletion and move rules.
- `RollbackRestoresTheCounterAndTheSameRepositoryResumesFromIt`, `AllocationOutsideATransactionIsRefused`: transaction boundary.
- `ImportAdvancesTheCounterOnceAndDryRunOrReplayLeaveItAlone`, `ImportWithoutCounterIsRefusedBeforeAnyWrite`: dry-run, replay and missing counter.
- `MissingUpdateCounterStopsTheRunAndKeepsTheRevisionPending` (`sync_apply_service_tests.cs`), `MissingUpdateCounterStopsTheCliWithoutWritingOrReporting` (`sync_cli_tests.cs`): sync behavior.

`CueGen.Test/rekordbox_schema_report_tests.cs` (logic of `RekordboxSchemaReport`, on hand-built schemas, not real Rekordbox 7 DDL):

- `ReportOnFixtureListsAbsentRegistryTablesAsNull`: absent registry/property tables give nulls; absent mapped tables make the database incompatible.
- `ReportReadsDbVersionAndLocalUpdateCount`: reads `djmdProperty.DBVersion` and `agentRegistry.localUpdateCount`; a complete schema is compatible.
- `ReportFlagsMissingMappedColumn`: a missing mapped column is listed and fails compatibility.
- `ReportListsExtraColumnsWithoutFailing`: unmapped columns are listed and do not fail compatibility.
- `ReportDoesNotModifyDatabase`: the database file is byte-identical after the report and no sidecar file appears.
- `ReportTextContainsNoRowValues`: row values such as titles and paths never appear in the output.
- `MaxLocalUsnExceedingLocalUpdateCountIsVisible`: both the registry counter and the per-table maximum USN are printed.

`CueGen.Test/sync_cli_tests.cs` (the real CLI process on a generated SQLCipher database in WAL mode, built from the models, not real Rekordbox 7 DDL, with a loopback server):

- `ReportLeavesDatabaseAndDirectoryUntouched`, `DryRunPlansWithoutWritingOrReporting`: database byte-identical, no new file, nothing reported.
- `ReportThenDryRunThenApplyThenReplayThenRestore`: one backup identical to the original, a replay changes nothing, the restored backup can be synced again, and playlists, manual cues, user tags and unmanaged tracks are preserved.
- `ExistingWalDefersWithItsCauseAndIsKept`: exit 3 with `sidecar_files`, no backup, the `-wal` untouched.
- `EmptyWalLeftByAStopIsRecoveredAndTheTrackApplied`: an empty `-wal` and a `-shm` no longer block a run; the backup equals the original and user data is preserved.
- `EmptyWalIsKeptByADryRun`, `EmptyWalOfADatabaseOpenInAnotherProcessDefers`: both defer with `sidecar_files` and leave the files in place.
- `FailedTrackTransactionRollsBackOnWalDatabase`: a failed track leaves no partial write.
