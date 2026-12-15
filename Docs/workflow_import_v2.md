# Workflow import 2.0 - phases 2 to 4

This import mode applies metadata and preparation status to one existing Rekordbox
content row, and can synchronize explicit Hot Cues. It does not run Beatport,
Soundcharts, Demucs, legacy cue generation, or ANLZ writes.

Use a dry run against a copied database first:

```powershell
CueGen.Console.exe --import workflow.json --database copied-master.db --dryrun
```

To calculate the workflow Hot Cues and Memory Cues directly from Rekordbox phrase
and beatgrid analysis, use the explicit batch mode and an explicit track glob:

```powershell
CueGen.Console.exe --workflow-hotcues --glob "C:\Music\Set\*.mp3" --database copied-master.db --dryrun
```

The JSON report lists every selected track, proposed cue, rule evidence, warning,
status, and database diff. Review it, close Rekordbox, then repeat without
`--dryrun` to write. The command reads ANLZ files but never modifies them, and it
does not run network metadata lookup or stem separation.

Whenever an import or workflow Hot Cue run changes metadata, tags, cues, or
managed playlist membership, RekordBot atomically assigns the My Tag
`Status/À vérifier`. The dry-run diff reports this status before any write. An
identical second run produces an empty diff and does not rewrite the status. The
existing marker remains until a person reviews and replaces or removes it.

### Argument-free executable with environment variables

The packaged Windows executable can enable this mode without command-line
arguments. Define both required variables once:

```powershell
[Environment]::SetEnvironmentVariable(
  "REKORDBOT_DATABASE_PATH",
  "D:\PIONEER\Master\master.db",
  "User")
[Environment]::SetEnvironmentVariable(
  "REKORDBOT_FILE_GLOB",
  "D:/Musique2/v2/test-rekordbot/*.flac",
  "User")
```

Open a new terminal, close Rekordbox, and run:

```powershell
.\RekordBot.exe
```

When both path variables exist, RekordBot automatically selects the deterministic
workflow Hot Cue and Memory Cue mode. Command-line options still override
environment values.
Optional variables are:

- `REKORDBOT_DRY_RUN`: `true`, `false`, `1`, or `0`.
- `REKORDBOT_TAXONOMY_PATH`: optional workflow 2.0 taxonomy JSON path.

Set `REKORDBOT_DRY_RUN=true` for the first launch, review the report, then change
it to `false` for writing. Real writes still require Rekordbox to be closed and
always create a verified database backup.

Remove `--dryrun` only after reviewing the JSON result. The normal CLI safety
checks require Rekordbox to be closed and create a verified database backup before
opening a write transaction.

The runtime contract is documented by `workflow_import_v2.schema.json`. Allowed
statuses, mood/color mappings, genres, year/origin patterns, and situations come
from the embedded `workflow_taxonomy_v2.json`. Supply a reviewed replacement with
`--taxonomy path-to-taxonomy.json` when the library uses a different allowed tag
list.

Example:

```json
{
  "schema_version": "2.0",
  "track": {
    "path": "C:\\Music\\Artist - Track.mp3",
    "isrc": "FRABC2600001",
    "title": "Track",
    "artist": "Artist"
  },
  "status": "Hot Cues",
  "mood": {"color": "Red", "label": "\u00c9nergie"},
  "energy": 5,
  "my_tags": {
    "genres": ["House", "Techno"],
    "year_origin": ["2024", "90FR"],
    "situations": ["Main Floor", "Peak Time"]
  },
  "beatgrid_verified": false,
  "quantize_verified": false,
  "hot_cues": [],
  "desired_playlists": [
    "Preparation/Hot Cues",
    "Mood/\u00c9nergie",
    "Energy/5",
    "Genre/House",
    "Genre/Techno",
    "Ann\u00e9e/2024",
    "Ann\u00e9e/90FR",
    "Situation/Main Floor",
    "Situation/Peak Time"
  ]
}
```

The path must resolve to exactly one existing `djmdContent` row. Every supplied
identity verifier must match. The metadata import synchronizes only the `Status`,
`Genre`, `Annee` (stored as the Unicode Rekordbox label), and `Situation`
associations for that track. Other My Tag categories and all global tag
definitions are preserved.

### Rekordbox Genre column (opt-in)

`--write-genre` (with `--import`, `--airtable-sync` or `--workflow-hotcues`) also
writes the first entry of `my_tags.genres` to the track's Rekordbox Genre column
(`djmdContent.GenreID` → `djmdGenre`). The full list stays in the `Genre` My Tags.
An existing genre with exactly that name is reused; otherwise one `djmdGenre` row is
added. Genre rows are never renamed or deleted. A different existing genre on the
track is replaced, and the dry run shows it as a `genre` change. An absent or empty
list leaves the column alone. A missing `djmdGenre` table or `GenreID` column, or two
genres with the same name, stop the import before any write. The change runs in the
same transaction as rating and color and sends the track to `À vérifier`. It is off
by default because it is not yet verified on Rekordbox 7
(`Docs/agent/09_rekordbox7_spike.md`, manual step 4).

`status` is the next preparation step. Progressive documents may omit
`beatgrid_verified`, `quantize_verified`, and `hot_cues`. A document with
`status: "Hot Cues"` may carry a partial cue set while the track is still being
prepared. `À vérifier` is an output-only RekordBot marker, not an accepted value
of the workflow 2.0 import contract. A request that only changes the workflow
step does not add the review marker.

Use `status: null` only to request READY. READY requires complete mood, energy,
grouped tags with at least one genre, `beatgrid_verified: true`,
`quantize_verified: true`, and canonical Hot Cues A, B, C, D, E, and H. A, D,
and E must have `phrase_start_verified: true`. H must verify either a phrase
start or a downbeat loop start (`loop_start_verified: true`). B must have
`vocal_section_verified: true`; optional F requires the same evidence flag. C is an exact 32-beat offset before D. If any
invariant fails, validation
stops before opening a transaction and the existing `Hot Cues` status remains.

## Canonical Hot Cues

| Slot | Name | Color | Rekordbox kind |
|---|---|---|---:|
| A | `INTRO` | Yellow | 1 |
| B | `VOCAL` | Pink | 2 |
| C | `DROP -32` | Green | 3 |
| D | `DROP 1` | Red | 5 |
| E | `BREAKDOWN` | Purple | 6 |
| F | `VOCAL PRINCIPAL` | Pink | 7 |
| G | `VOCAL / HOOK` | Pink | 8 |
| H | `LOOP` | Orange | 9 |

The deterministic generator applies these rules:

- A is the first beat of the first phrase.
- B marks the first vocal appearance, including quiet or short introductory phrases.
  On the existing `_vocal` stem envelope, height must be at least 2.0 for at least
  400 ms of active samples across a phrase spanning at least 500 ms. Silent gaps
  up to 200 ms join words; isolated shorter stem residuals are rejected. B snaps
  to the nearest bar start (beat 1, earlier bar in a tie). In 4/4, one bar is
  one measure of four beats. Evidence retains the onset before snapping.
- F optionally marks a later sung section lasting strictly more than two
  measures (8 beats). Vocal samples of height at least 2.0 join across pauses
  of at most two beats. The section must also contain prominence evidence:
  four consecutive beats with mean height at least 2.0, or three out of four
  within the first bar of a new phrase, with window mean at least 2.0 and
  first beat mean at least 1.0. Short strong passages are skipped so they cannot
  hide a later long section. An immediately preceding quiet section lasting
  over 8 beats is included when it is in the same phrase and separated by no
  more than one bar. This recovers weak sung lead-ins without treating every
  isolated stem residual as a main vocal.
  F snaps to the nearest phrase change or 16-beat block boundary counted from
  each phrase start, with the earlier boundary winning a tie. It is omitted
  when the first appearance B already starts that main section or both cues
  snap to the same position. Evidence retains the unsnapped section onset.
  The vocal stem envelope cannot distinguish a melody from a voice reliably.
- D is the first Chorus immediately preceded by Up, or the first Chorus as fallback.
- C is exactly 32 beats before D and is omitted when D has fewer than 32
  preceding beats. Its position is independent of B, and its contract evidence
  is `drop_offset_beats: 32`.
- E is the first Down after D, or the first Bridge after D as fallback.
  If neither exists after D, E uses the first Down anywhere in the track,
  including before D. It stays absent when none of these candidates exists.
- H first searches the final Outro, then the first Intro, then all remaining
  phrases. Within each region, any qualifying 16-beat loop takes priority over
  an 8-beat loop. Loops remain downbeat-to-downbeat and inside one phrase.
  Outro and body loops require mean waveform height at least 2.0, boundary
  mean absolute difference at most 2.0 over ±100 ms, and repetition difference
  at most 1.0. Repetition compares 16 envelope samples per beat against an
  adjacent complete cycle, or the two loop halves when no complete cycle fits.
  Within the preferred length the lowest boundary/repetition score wins, then
  the earlier position.
  Intro loops use a complete adjacent cycle, no vocal beat with mean height
  at least 2.0, a forward attack difference at most 2.0 over 100 ms, full-cycle
  sample difference at most 2.0 and beat-mean difference at most 1.0. They
  prefer the earliest suitable downbeat within the preferred length. Forward
  attacks avoid comparing a track-start fade-in against unrelated pre-roll.
  H is omitted if no region qualifies; its loop never activates automatically.
  Envelope checks do not guarantee melodic continuity by ear. G is not
  assigned automatically.

For vocal/loop calibration on an already reviewed library, add
`--preserve-workflow-placements`. B, F and H use the new rules; existing other
managed Hot Cue positions are retained and Memory Cues are not synchronized.
Missing managed roles can still be added, including E from the first-Down fallback.
This preserves manual timing edits and FIN loop metadata even when Rekordbox
has since adjusted the beatgrid or waveform analysis. Normal generation still
calculates the complete workflow cue set. Dry-run and transactional writes
apply to both modes.

The `_vocal` stem must already exist as an analyzed Rekordbox content row. The
batch reads its preserved `PWV3` envelope only; it never runs Demucs or mutates
stem audio or ANLZ files. Missing or unreadable vocal analysis leaves B absent,
adds a warning, and keeps the track in `Hot Cues`. Rows whose file name ends in
`_vocal` or `_instrumental` are excluded from batch selection even when the glob
matches them.

H requires `loop_beats` equal to 8 or 16. Other slots do not accept a loop.
H can use `loop_start_verified: true` when the loop begins on a downbeat inside
a phrase rather than exactly at its start, including Intro and body fallbacks. This optional evidence field
is accepted only for H; existing phrase-start evidence remains supported.
Positions are non-negative milliseconds and must not exceed the track duration.

The batch command writes every safely generated partial set, but READY is granted
only when mood, energy, tags, readable beatgrid, Quantize, and all six required
slots are complete. Otherwise it keeps the earliest incomplete status in this
order: `Mood`, `Energy`, `Tags`, `Hot Cues`. `DisableQuantize == 0` is the only
database value currently treated as verified; other values produce the
`quantize_unverified` warning and prevent READY.

When `hot_cues` is present, RekordBot synchronizes only rows carrying its managed
UUID prefix. Manual cues and manual memory cues are preserved. If a manual cue
already occupies a requested slot, the import fails before mutation instead of
overwriting it. After a cue change, `djmdCue`, the complete JSON cue list in
`contentCue.Cues`, and `contentCue.rb_cue_count` are updated in the same
transaction.

## Generated Memory Cues

The deterministic batch generator also synchronizes up to 10 Memory Cues per
track. It preserves unrelated manual Memory Cues and applies these rules:

- `VOCAL MANUEL` is created on the first beat when absent. Move it manually to
  the desired vocal or pressure-rise point; later runs preserve its position.
- Consecutive phrases of the same type form one block. Internal cues count
  backward from the block end every 32 beats and never land on a block boundary.
- Names combine the phrase abbreviation and distance: `IN`, `VE`, `BR`, `CH`,
  `BU`, `BD`, or `OUT`, followed by `-32`, `-64`, and so on.
- `FIN` is the cleanest four-beat, downbeat-to-downbeat loop found within the
  final 128 beats. RekordBot compares the detailed ANLZ waveform envelope around
  both boundaries, rejects loops whose mean waveform height is below the audible
  threshold, and omits `FIN` with a warning when no candidate passes both tests.
  Its placement rules are unchanged by the H repetition checks.
- `VOCAL MANUEL`, an eligible `FIN`, and all manual cues consume capacity first. Remaining
  candidates prioritize every `-32`, then every `-64`, and so on; equal
  distances use chronological order.
- A manual cue exactly on an automatic target covers that target, so no duplicate
  is created.

Rekordbox orders Memory Cues chronologically. Automatic cues before
`VOCAL MANUEL` are intentionally retained, so `VOCAL MANUEL` is not guaranteed
to be selected automatically when the track loads.

All workflow-generated loops, including Hot Cue H and Memory Cue FIN, are saved
with `ActiveLoop = 0`: playback does not automatically activate them.
To disable activation on existing RekordBot-owned loops without moving any cue,
use the separate maintenance command:

```powershell
CueGen.Console.exe --deactivate-generated-loops --workflow-hotcues- --database copied-master.db --dryrun
```

Remove `--dryrun` after reviewing the result and closing Rekordbox. The operation
updates the cue rows and their aggregate JSON in one transaction, preserves
manual loops, positions, loop lengths, tags and playlists, and is idempotent.
`--workflow-hotcues-` overrides automatic workflow selection from environment
variables. The maintenance mode cannot be combined with import, workflow cue
generation or Airtable synchronization.

## Managed playlists

`desired_playlists` is optional so phase 2/3 documents remain compatible. Once a
workflow starts managing playlists for a track, include it in every later import
for that track. RekordBot treats the list as the complete desired membership set.

Paths are relative to a managed top-level `RekordBot` folder and have exactly two
segments. The required plan is derived from the fields in the same document:

- `Preparation/<status>` or `Preparation/READY`: exactly one membership.
- `Mood/<label>` when mood is present.
- `Energy/<rating>` when energy is present.
- `Genre/<tag>`, `Ann\u00e9e/<tag>`, and `Situation/<tag>` for every grouped tag.

When `desired_playlists` is present, validation rejects missing, extra, duplicate,
or non-canonical paths. Preparation memberships are therefore mutually exclusive,
while all classification memberships can overlap.

RekordBot creates only normal playlists and folders carrying its managed UUID
prefix. A user-created item colliding with a requested `RekordBot` path stops the
import before the transaction. Other folders, playlists, memberships, and their
track order are preserved. Playlist definitions are retained when they become
empty; only the imported track's managed memberships are synchronized.

Playlist writes require the Rekordbox `djmdPlaylist` and `djmdSongPlaylist` tables.
If either table is unavailable or incompatible, the import fails explicitly and
does not fall back to claiming success. Mood, rating, My Tags, cues, playlists,
and aggregate cue JSON are committed in one transaction, so a playlist failure
rolls back the whole track.

## Isolated Rekordbox UI verification

The automated tests use a disposable copy of `test.db`; they do not open a live
Rekordbox library. Before release, complete this manual check in an isolated
Rekordbox profile:

1. Keep the production library closed and retain its verified backup.
2. Import the fixture tracks into the isolated profile, then close Rekordbox.
3. Run one dry-run and one real import against the isolated `master.db` copy.
4. Reopen only the isolated profile.
5. Verify one preparation membership per track, overlapping mood/energy/tag
   classifications, stable track order, and no change to user playlists.
6. Repeat the same import and verify that the UI shows no duplicate folder,
   playlist, or track membership.

Do not treat automated SQLite assertions as proof that a new Rekordbox version
renders or synchronizes the rows correctly. A schema/UI mismatch is a release
blocker, not permission to test against the production database.
