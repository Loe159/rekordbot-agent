# Build, test, and run

All commands use the repository root as working directory unless stated otherwise.

## Incremental apply (explicit network access)

Configure `REKORDBOT_SERVER_URL` (HTTPS origin only; HTTP allowed on loopback) and `REKORDBOT_TOKEN` (Bearer token value, not the header) privately in the environment. From `nix develop` after `dotnet build CueGen.Console`:

```sh
dotnet CueGen.Console/bin/Debug/net6.0/CueGen.Console.dll --sync-apply --db "$COPY" --dryrun --sync-retain 5
```

Dry-run reads the feed and eligible tracks without saving state, posting results or creating backups. Remove `--dryrun` only on a compatible isolated copy with Rekordbox closed. Before the first change per run the agent verifies a timestamped adjacent `.sync-backup.` copy and retains five by default (positive `--sync-retain N`). See 07_danger_zones.md for recovery.

Use `--path-map` for local paths. Only unique existing tracks with matching audio hashes qualify. Sync maps supported genres and verified hot cues, not playlists, deletions or arbitrary metadata. `--write-genre` additionally opts into the Genre column at execution time; changing flags does not replay completed revisions. The shared #13 transport subset covers changes, pinned tracks and results only, not status or audio downloads.

## Prerequisites

- A .NET SDK capable of building `net6.0` and `netstandard2.1` projects.
- Rekordbox 6 for real use.
- Rekordbox must be shut down before the CLI touches `master.db` (`README.md`).
- Mixed in Key is needed only for its embedded cue/energy path; phrase cues can use Rekordbox analysis alone.
- Demucs/Python is required only for the optional stem feature, but no supported installation command is documented in this repository.

The audit machine uses .NET SDK 8.0.423 from `@DEPENDENCIES_ROOT/dotnet-sdk-8`. NuGet packages are isolated under `@DEPENDENCIES_ROOT/rekordbot-nuget`. Release build and all 228 NUnit tests pass (also on Linux through `nix develop`). The build warns that `net6.0` is out of support and should be upgraded in a later phase.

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

## CI and generated outputs

- AppVeyor: `appveyor.yml`.
- Qodana: `qodana.yaml`.
- Coverage: `coverage*.xml`, ignored by `.gitignore`.
- Build output: `**/bin/`, `**/obj/`, `Release/`, package files, and publish folders.
