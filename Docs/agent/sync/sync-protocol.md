# Agent sync protocol (v1)

The Rekordbox agent (`rekordbot-agent`) pulls validated tracks from the server and applies them to Rekordbox. Sync is one way: server → agent. The server never writes to Rekordbox and never asks the agent to delete Rekordbox rows; Rekordbox writes, backups and the "Rekordbox is open" check stay in the agent.

The machine-readable contract is `contracts/agent-v1.openapi.json`, regenerated with `PYTHONPATH=src python -m rekordbot_server.contract`; `tests/test_contract.py` fails when the served API drifts from it.

## Authentication

The agent uses a revocable agent token (`rbt_…`, created by the user at `POST /api/v1/auth/tokens`) sent as `Authorization: Bearer <token>`. Scopes:

| Route | Scope |
|---|---|
| `GET /api/v1/sync/changes`, `GET /api/v1/sync/tracks/{track_id}`, `GET /api/v1/sync/status` | `library:read` |
| `GET /api/v1/audio/{sha256}/manifest`, `GET /api/v1/audio/{sha256}` | `audio:read` |
| `POST /api/v1/sync/results` | `sync:write` |

Missing token → `401`; missing scope → `403`. In the `development` profile login is off and every request is allowed. Errors use the usual envelope `{"error": {"code", "message", "request_id", "details"}}`.

## 1. List changes

`GET /api/v1/sync/changes?cursor=<opaque>&limit=<1..500, default 100>`

The cursor is a position in the history of the `rekordbot-data` repository (a commit). Without a cursor the server lists every track at the current commit (full snapshot). With a cursor it lists only the tracks added, edited, restored or deleted since that commit.

```json
{
  "changes": [{"track_id": "trk-a", "change": "upsert", "revision": "<sha>"},
              {"track_id": "trk-old", "change": "deleted", "revision": "<sha>"}],
  "since": "<sha or null>",
  "until": "<sha>",
  "has_more": false,
  "next_cursor": "<opaque>"
}
```

- Changes are sorted by `track_id`. `revision` is the last commit touching the track at `until` (for `deleted`, the deleting commit).
- A pass is pinned to the commit current when its first page was served (`until`): edits made while paging go to the next pass.
- While `has_more` is true, request `next_cursor` for the next page. On the last page `next_cursor` is the starting point of the next pass: store it only after every change of the pass is handled.
- Replaying a cursor returns the same page, so a crashed agent resumes from the last cursor it stored.
- Renamed track files appear as a delete plus an upsert; restores appear as upserts.
- `422 invalid_cursor`: the cursor is malformed or forged. `410 cursor_expired`: its commit is unknown or no longer in history (for example a re-cloned data repository): restart without a cursor.

## 2. Fetch a track

`GET /api/v1/sync/tracks/{track_id}?revision=<sha>` (revision optional, defaults to the latest)

```json
{
  "revision": "<sha>",
  "track": { "schema_version": 2, "id": "trk-a", "audio": {"sha256": "…"}, "…": "…" },
  "audio": {"sha256": "<sha256>", "size_bytes": 123456, "content_type": "audio/mpeg", "available": true}
}
```

`audio.available` is false (and `size_bytes`, `content_type` null) when the server holds no audio for that hash. Errors: `404 track_not_found`, `404 revision_not_found` (not a commit in the data repository history), `422 invalid_track` (the stored YAML does not validate: report the track as `failed`).

## 3. Download audio with an integrity check

1. `GET /api/v1/audio/{sha256}/manifest` → `{"sha256", "size_bytes", "content_type", "url"}` (`404 audio_not_found`).
2. Download `url` (`GET /api/v1/audio/{sha256}`). It honours a single `Range` (`206`, `416` when unsatisfiable); resume an interrupted download with `Range: bytes=<received>-` and `If-Range: "<sha256>"` (the ETag).
3. Check the byte count equals `size_bytes`, then that the sha256 of the bytes equals `sha256`. On mismatch, discard the file and download again; never apply a track whose audio fails the check.

Audio never leaves the user's machines: the server and the agent are both the owner's.

## 4. Report a result

`POST /api/v1/sync/results`

```json
{"operation_id": "pc1-trk-a-<sha>", "track_id": "trk-a", "revision": "<sha>", "status": "applied"}
```

- `status`: `applied`, `skipped` (deliberately not applied, for example a track the user excluded) or `failed`. `reason` (1–1000 characters) is required for `skipped` and `failed`.
- `operation_id` (8–128 characters of `A-Z a-z 0-9 _ -`) is chosen by the agent and makes the call idempotent: the first report returns `201`, an identical replay returns `200` with the stored result, and a different body under the same id returns `409 operation_conflict`.
- `404 track_not_found`, `404 revision_not_found` for unknown tracks or revisions.
- Results are operational data (SQLite `sync_results`, with the reporting token id for audit). They are never written to the data repository.
- A write deferred because Rekordbox is open is not reported: the track stays `pending` and the agent retries later.
- Audio that could not be obtained is reported `failed` with a fixed reason (for example `Audio download failed`). The agent keeps the track and tries again on its next run without a retry request.
- Every cue in a validated revision (`hot_cues` slots A–H, `memory_cues`, `loops`) is written or the track is reported `failed` with a reason listing what could not be applied (for example `2 validated cue(s) not applied: manual_cue_conflict=1, memory_cue_limit=1`). A track is never reported `applied` while validated cues are missing. Fields written before a partial failure stay in the database; the track is retried on the next run and completes once the conflict is resolved (a manual Rekordbox cue is never changed or deleted by sync).

## 5. Sync status

`GET /api/v1/sync/status?track_id=&state=&after=<track_id>&limit=<1..500, default 100>`

```json
{
  "counts": {"pending": 1, "synced": 4, "skipped": 0, "failed": 1},
  "last_report_at": 1765900000.0,
  "tracks": [{"track_id": "trk-a", "revision": "<sha>", "state": "synced", "last_result": {"…": "…"}}]
}
```

Per track, the state comes from the latest result reported for its current revision: `applied` → `synced`, `skipped` → `skipped`, `failed` → `failed`; no result for the current revision → `pending` (a later edit therefore makes a synced track pending again). Counts cover every track; `tracks` is sorted by `track_id` and filtered by the query; page with `after` set to the last `track_id` received. `last_report_at` is a Unix timestamp in seconds. The server has no "syncing" state: it does not lease work to agents.

## Agent loop

```
cursor = stored cursor or none
loop:
  page = GET /sync/changes?cursor=…        (410 → cursor = none, restart)
  for change in page.changes:
    upsert  → GET /sync/tracks/{id}?revision=… → manifest → download + verify → apply → report
    deleted → agent policy (the server never requires a Rekordbox delete) → report
  if not page.has_more: store page.next_cursor
  cursor = page.next_cursor
```
