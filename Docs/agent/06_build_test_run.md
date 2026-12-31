# Build, test, and run

All commands use the repository root as working directory unless stated otherwise.

## Prerequisites

- A .NET SDK capable of building `net6.0` and `netstandard2.1` projects.
- Rekordbox 6 for real use.
- Rekordbox must be shut down before the CLI touches `master.db` (`README.md`).
- Mixed in Key is needed only for its embedded cue/energy path; phrase cues can use Rekordbox analysis alone.
- Demucs/Python is required only for the optional stem feature, but no supported installation command is documented in this repository.

The audit machine uses .NET SDK 8.0.423 from `@DEPENDENCIES_ROOT/dotnet-sdk-8`. NuGet packages are isolated under `@DEPENDENCIES_ROOT/rekordbot-nuget`. Release build and all 425 NUnit tests pass (also on Linux through `nix develop`). The build warns that `net6.0` is out of support and should be upgraded in a later phase.

## Restore

```powershell
dotnet restore
```

Source: `appveyor.yml`.

Purpose: restore NuGet packages for the solution. Use after cloning or changing package references.

Caveat: requires network/package-source access.

## Build

```powershell
dotnet build -c Release
```

Source: `appveyor.yml`.

Purpose: compile all projects in Release configuration.

## Test

```powershell
dotnet test /p:CollectCoverage=true CueGen.Test\CueGen.Test.csproj
```

Source: `appveyor.yml`.

Purpose: run NUnit tests and collect coverage.

Caveats:

- Tests copy database/audio/ANLZ fixtures into the output directory and generate JSON/database artifacts.
- `CueGen.Test/BeatportTests.cs` now verifies configuration and lazy authentication without network access.
- The tracked source references untracked C# files. Commit the reconciled source set before claiming clean-clone reproducibility.
- Do not run tests against a live Rekordbox database.

## Package library

```powershell
dotnet pack --include-symbols --include-source -c Release CueGen
```

Source: `appveyor.yml`.

Purpose: create CueGen NuGet and symbol packages under Release output folders.

## Publish console executable

```powershell
dotnet publish -r win-x64 -p:PublishSingleFile=true --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=true -c Release CueGen.Console
```

Source: `appveyor.yml`.

Purpose: produce the Windows self-contained CLI release.

The CI file also publishes `osx-x64` with the same flags. Packaging additionally requires `7z`.

## Run locally

`README.md` documents use of the published `CueGen.Console` executable and its options. From source, build the console project and run its DLL through `dotnet`:

```sh
dotnet build CueGen.Console
dotnet CueGen.Console/bin/Debug/net6.0/CueGen.Console.dll --help
```

A Release build writes to `CueGen.Console/bin/Release/net6.0/` instead. `dotnet run --project CueGen.Console -- --help` is equivalent.

`CueGen.Console.csproj` sets `UseAppHost=false` for builds without a runtime identifier, so they produce no native launcher (apphost): NixOS cannot start it (stub-ld). `dotnet publish -r <rid>` still produces the `CueGen.Console`/`CueGen.Console.exe` executable.

For any real database operation, first use `--dryrun`, pass an explicit copied database with `--database`, and verify that the selected feature actually honors dry-run. Stem operations currently do not fully honor it. `--write-genre` (Genre column, off by default) honors `--dryrun` but is unverified on Rekordbox 7; see `Docs/workflow_import_v2.md`.

## Configuration inputs

- CLI options are declared in `CueGen.Console/Program.cs`.
- Beatport username/password may be read from environment variables by `Program.cs`.
- A repository-root `.env` is loaded if present. Do not commit it.
- Soundcharts identifiers can be supplied as CLI values.
- `--sync` reads `REKORDBOT_SERVER_URL` (or `--server-url`), `REKORDBOT_AGENT_TOKEN` (or `--agent-token-file`; no option takes the token itself), and `REKORDBOT_SYNC_STATE` (or `--sync-state`, default `<LocalApplicationData>/rekordbot-agent/sync-state.json`). `--sync --dryrun` writes nothing; see "Incremental sync apply" below for plain `--sync`.
- The default database path is `%AppData%\Pioneer\rekordbox\master.db` on Windows or `$HOME/Library/Pioneer/rekordbox/master.db` on macOS.

## Rekordbox 7 / Linux

The SQLCipher native library bundled with `sqlite-net-sqlcipher` opens encrypted Rekordbox databases on Linux. To check a **copy** of a Rekordbox 6/7 database before writing to it:

```sh
dotnet build CueGen.Console
dotnet CueGen.Console/bin/Debug/net6.0/CueGen.Console.dll --db /tmp/rb7-copy/master.db --rekordbox-report
```

The command opens the database read-only, skips the backup requirement, prints table/column names, row counts, `DBVersion` and USN counters (never row values), and exits 0 when every mapped table and column exists, 2 otherwise. On Linux always pass `--db`: the default path is the macOS one. See `Docs/agent/09_rekordbox7_spike.md`.

Rekordbox under Wine stores track paths as Windows drive paths (`C:/users/<name>/Music/...`). Map each drive to a local directory with `--path-map` (repeatable) or `REKORDBOT_PATH_MAP`:

```sh
dotnet run --project CueGen.Console -- --db "$WINEPREFIX/drive_c/.../master.db" --dryrun \
  --path-map "C:=$WINEPREFIX/drive_c" --path-map "Z:=/" --import track.json
```

- Syntax: `<letter>:=<absolute directory>`, several entries separated by `;` (`REKORDBOT_PATH_MAP="C:=/home/dj/.wine/drive_c;Z:=/"`). A `--path-map` entry overrides the environment entry for the same drive.
- The map is read-only: it is applied when the import resolver, the Airtable catalog and the workflow hot-cue service look for audio files. `djmdContent.FolderPath` is never rewritten, and nothing is written into the Rekordbox directory.
- Drive letters are case-insensitive; the rest of the path keeps its case, so the Linux file must match the case stored by Rekordbox.
- Unmapped drives keep the old behaviour; the "file does not exist" error names the missing drive.
- `--glob` still matches the raw stored path (`--glob "C:/users/dj/Music/**/*.mp3"`).
- Not covered: the legacy Mixed In Key generator (`Generator`, `Content.GetTag`, `StemSeparator.UpdateStemContentEntries`) still opens `FolderPath` as stored.

## Incremental sync apply

Always try it on a **copy** first, with Rekordbox closed:

```sh
export REKORDBOT_SERVER_URL=https://rekordbot.example
dotnet CueGen.Console/bin/Release/net6.0/CueGen.Console.dll --sync --dryrun --db /tmp/rb-copy/master.db \
  --agent-token-file ~/.config/rekordbot/token --path-map "C:=$WINEPREFIX/drive_c"
dotnet CueGen.Console/bin/Release/net6.0/CueGen.Console.dll --sync --db /tmp/rb-copy/master.db \
  --agent-token-file ~/.config/rekordbot/token --path-map "C:=$WINEPREFIX/drive_c" --sync-retain=5
```

- `--sync` without `--dryrun` requires an explicit `--db`. The dry run adds a `planned` array (`would-apply`, `would-skip`, `would-fail`, `would-defer`) and opens the database read-only; it writes no journal, cursor, backup, or result.
- Scope: tracks already in Rekordbox, matched by normalized ISRC or else a unique title+artist, whose local audio sha256 equals the server's `audio.sha256`. Managed fields: genres from the taxonomy (My Tags; the Genre column only with `--write-genre`, unverified on Rekordbox 7), `musical.energy` (`Rating`), server `tags` that the mapping table resolves to a `Situation` or `Genre` My Tag (`CueGen/sync/sync_tag_mapping_v1.json`; `acid` and `breakbeat` are genres) and every cue of the validated revision: hot cues in slots A–H with their labels and colours (including hot loops from `end_ms`), memory cues, and memory loops. A cue that cannot be written (manual cue occupying the slot or position, Rekordbox's 10-memory-cue limit, position past the track end) is reported in the `unapplied` list and the track is reported `failed`, never `applied`; the written cues stay and the track is retried on the next run. Mapped tags are added to the owner's tags; only document genres replace the `Genre` category, so a track without document genres keeps its existing ones, and a tag never writes the Genre column. The values listed as `ignored` in the table (`hypnotic`, `instrumental`, `vocal`) are neither written nor reported. A value the table neither maps nor ignores is never invented: it is named in the track’s `reason` and the track is reported `skipped`. Tracks are never added to or deleted from Rekordbox; playlists are not synced.
- `--audio-dir=<folder>` (off by default, only with `--sync`, no environment variable) downloads the audio of validated tracks with no match at all in Rekordbox. An ambiguous match or different local audio is still `skipped`, not downloaded.
  - Files are named `Artist - Title [first 12 hex of sha256].ext`, checked by size and sha256 before the final name appears, resumed from their `.part` after an interruption, and never overwrite a different file. A download needs its size plus 64 MiB free.
  - A download that receives nothing for 30 s is cancelled. Cuts and temporary server errors are retried in the same run, up to 5 attempts with pauses of 1, 2, 4 and 8 s, resuming from the `.part`. After one file fails all its attempts, the next files get a single attempt until a download succeeds. The `.part` stays for the next run.
  - The run then writes `rekordbot-import.xml` in the folder: a Rekordbox XML library listing exactly the tracks still waiting (title, artist and file location; no cues, genres or playlists, which the sync applies itself). **Adding is not automatic**, because the agent never inserts a track into `master.db`:
    1. Once, in Rekordbox: Preferences > View > Layout, show *rekordbox xml* in the tree view; Preferences > Advanced > Database > rekordbox xml > Imported Library, choose the file.
    2. After a sync, open Rekordbox, refresh the *rekordbox xml* tree, select the tracks and choose *Import To Collection*. Rekordbox creates and analyses them.
    3. Quit Rekordbox and sync again: genres, energy, tags and cues are applied and the tracks leave the list.
  - On Linux the list needs a drive that leads to the folder (`--path-map Z:=/`): a track without one is left out with a warning. A dry run or a deferred run leaves the list as it was. A `rekordbot-import.xml` written by another program is never replaced. Failing to write the list only logs a warning.
  - Importing the audio file directly in Rekordbox works too. The next run with the same option applies genres and cues, even without a new server revision. An import without tags is recognised by its path, so keep `--path-map` correct (for example `Z:=/` under Wine) and leave the file in the folder.
  - JSON: `ready_to_import` counts the files waiting for you (reported to the server as `skipped`, exit code 0). `retry` counts downloads to try again (disk space, conflict, folder access, network, server; reported to the server as `failed` with a fixed reason, exit code 3). `import_xml` is the path of the list, `null` when the run did not update it or nothing ever waited (the dry run has no such key). `audio_path` gives the file; the dry run says `would-download` and requests no audio.
  - Turning the option on, off, or to another folder re-reads the whole feed once, so tracks skipped before are reconsidered.
  - Limits: if Rekordbox writes tags into the file, its sha256 changes and sync refuses it.
  - Unchanged runs: on Linux and Windows when the filesystem provides a database file identity, a waiting track is checked once, then costs nothing while nothing changes: no track request, no report, no database or audio read. Such a run sends four requests whatever the number of waiting tracks (two heartbeats, the feed, the retries). A new revision, a write to `master.db` (your import) or replacement of that database, even with the same size and modification time, a changed or missing audio file, another option (`--audio-dir`, `--path-map`, taxonomy, `--write-genre`), another agent build or a requested retry causes a full check on the next run. Without any of these it is checked again after one hour. A dry run always checks in full. If database identity is unavailable (including on macOS), or if `master.db` or the audio file is a symbolic link, every run checks in full without resending the same confirmed ready report.
  - JSON: `unchanged` counts the `ready_to_import` tracks that were not checked again; they stay in `results` and in the list. When a run has nothing new to say, the same JSON is printed on one line.
  - Not covered: failed downloads and tracks with a blocked cue (`incomplete`) are still processed on every run.
- Before the first change of a run, `master.db` is copied to `master.db.sync-backup.<timestamp>.<guid>.db`, verified by size and sha256; only the newest `--sync-retain` (default 5, minimum 1) such backups of that database are kept. A run with nothing to change makes no backup.
- Each track is written in its own transaction. Outcomes per track: `applied` (changed or already matching), `skipped` (nothing representable, no unique local match, audio mismatch, deletion), `failed` (invalid track, preflight rejected, constraint violation, or validated cues not applied). Results are reported with a deterministic `operation_id`. A partially applied track reports `failed` with the reason `N validated cue(s) not applied: …`; the JSON then also carries `incomplete` (such tracks stay queued and are retried on the next run without a new revision, but they do not count as `pending` and keep the exit code at 0) and an `unapplied` array per result (`id`, `kind`, `slot`, `position_ms`, `reason` — `manual_cue_conflict`, `memory_cue_limit` or `outside_track`). The dry run lists the same `unapplied` array on each `planned` entry.
  - `skipped` with `Partially applied. Not written: …` means some values reached Rekordbox and the agent cannot represent the rest (a tag the table neither maps nor ignores, or an unknown genre); it is not retried, and the `changed` flag still says whether the database was modified. Extend the mapping table (and bump its `version`) to write or ignore more of them: a new version re-reads the feed once, so tracks already applied are reconsidered.
- Retries: a `failed` or `skipped` track is not processed again by itself. When the owner asks the server to retry it, the next real run claims that request, processes the same revision again and reports the result with its `retry_id`. No edit of the track is needed.
  - Pending changes go first, then retries, oldest first. A retry never replaces another waiting change of the same track, and a retry the server no longer grants is left out.
  - With Rekordbox open the retry is not claimed and waits. A deferred retry stays open on the server and counts in `pending`. A failed download is reported and closes the retry, but the track stays in the journal, counts in `pending`, and the next run tries again without a new request.
  - JSON: each `planned` and `results` entry has a `retry_id`, `null` for an ordinary change. A dry run with `--db` lists the retries it would process but never claims or reports them.
  - With a server that has no retries, or cannot list them right now, the run logs a warning and handles the ordinary changes.
  - Give each machine its own agent token: the server lets the same token claim a retry twice, so a restart can resume it.
- Exit codes: 0 when nothing is left, 3 when work is left for the next run (Rekordbox running, `-wal`/`-shm`/`-journal` sidecars that cannot be recovered, busy database, or unacknowledged reports), 1 on error (bad options, server error, unreadable database). The JSON summary on stdout never contains the token.
- `deferred_reason` in the JSON says why a run deferred (`null` otherwise; the dry run also gives it per `planned` track). It is local output, never sent to the server:
  - `rekordbox_running`: a Rekordbox process is running. Quit it and run again.
  - `rekordbox_check_failed`: the process list could not be read, so Rekordbox is assumed to be running.
  - `sidecar_files`: a `-wal`, `-shm` or `-journal` file sits next to the database and may hold changes not yet in `master.db`: never delete it by hand; open and quit Rekordbox normally, then run again. A real run recovers by itself from the leftovers of a killed process (an empty `-wal` and/or a `-shm`, no `-journal`, Rekordbox closed, exclusive lock obtained): SQLite removes them and the sync goes on. A dry run cleans nothing, so it still says `sidecar_files` where a real run may proceed.
  - `database_unavailable`: the database is locked, busy, or cannot be opened for writing.
- `--rekordbox-report` and `--sync --dryrun` leave a cleanly closed database and its directory untouched: they open it as an immutable SQLite file, which creates no `-wal`/`-shm`. When a sidecar already exists they use a normal read-only open instead, so the rows in the `-wal` are read.
- State: the cursor file (`--sync-state`) plus a journal next to it, `<state>.<hash>.journal.json`, scoped to the database path and server URL.

## Nix package and sync service

x86_64-linux only. The build is offline: NuGet packages come from `nix/deps.json`, and the test suite runs inside it.

- `nix build .#default`: the package. `nix flake check -L`: the package, the module evaluation tests and the service in NixOS VMs (needs `/dev/kvm`). The VMs use a loopback server and a junk file as database; the loopback server also answers `POST /api/v1/sync/heartbeat` and records each request (with the heartbeat body) so the VM tests can assert on presence reports.
- `rekordbot-agent`: the CLI as is. `rekordbot-agent --version` prints the version and the commit it was built from.
- `rekordbot-sync` (also `nix run .`): `rekordbot-agent --sync` configured by the variables below. Its arguments come last, so they win over the variables.

| Variable | Effect |
|---|---|
| `REKORDBOT_SERVER_URL` | server URL |
| `REKORDBOT_AGENT_TOKEN_FILE` | file holding the token (`--agent-token-file`), read by the CLI only |
| `REKORDBOT_SYNC_DB` | database (`--db`) |
| `REKORDBOT_SYNC_STATE` | state file, default `${XDG_DATA_HOME:-~/.local/share}/rekordbot-agent/sync-state.json` |
| `REKORDBOT_PATH_MAP` | Wine path mappings |

`REKORDBOT_AGENT_TOKEN_FILE` and `REKORDBOT_SYNC_DB` exist only in `rekordbot-sync`. It ignores `REKORDBOT_DATABASE_PATH` and `REKORDBOT_FILE_GLOB`, which select the hot-cue workflow that `--sync` refuses.

After any NuGet change, regenerate the lock from the repository root and commit it:

```sh
nix build .#default.fetch-deps -o /tmp/fetch-deps && /tmp/fetch-deps "$PWD/nix/deps.json"
```

The flake exports `nixosModules.default`, a systemd user service and timer. Both are off by default:

```nix
services.rekordbot-sync = {
  enable = true;                                # service only, started by hand
  user = "dj";                                  # the only account that runs it
  serverUrl = "https://rekordbot.example";
  tokenFile = "/home/dj/.config/rekordbot/token"; # mode 0600, outside the Nix store
  database = "/home/dj/copy/master.db";         # start with a copy
  pathMaps = [ "Z:=/" ];
  # audioDir = "/home/dj/Music/rekordbot";      # download missing tracks here (--audio-dir)
  # extraArgs = [ "--sync-retain=10" ];         # last on the command line, so they win
  # timer.enable = true;                        # then every timer.interval (1min) after the last run
};
```

- Run once: `systemctl --user start rekordbot-sync`. Read the result: `journalctl --user -u rekordbot-sync`.
- Exit code 3 (work left for the next run) counts as success for systemd: look for `deferred_reason` in the journal. Exit code 1 marks the unit as failed; the timer still tries again.
- systemd runs one instance of the service at a time. A manual run during a service run on the same state file is refused by the sync lock, with exit code 1.
- Keep `timer.interval` well below 180 s: the server shows an agent as offline after that long without activity.
- `audioDir` must be an absolute path outside the Nix store. Evaluation warns when no `pathMaps` entry leads to it: tracks would be downloaded, but `rekordbot-import.xml` would stay empty.
- The timer runs only while the user's systemd manager does, which means during a session unless lingering is enabled.

## CI and generated outputs

- AppVeyor: `appveyor.yml`.
- Qodana: `qodana.yaml`.
- Coverage: `coverage*.xml`, ignored by `.gitignore`.
- Build output: `**/bin/`, `**/obj/`, `Release/`, package files, and publish folders.

CI does not run `nix flake check -L` yet: run it before pushing. It fails when `nix/deps.json` no longer matches the projects.
