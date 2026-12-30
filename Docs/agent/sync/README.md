# Server sync contract (v1)

Copy of the contract the server publishes in `rekordbot-server` (`docs/sync-protocol.md` and `contracts/agent-v1.openapi.json`). The sync client is written against these files.

- `sync-protocol.md`: authentication, change feed, track fetch, audio download with integrity, results.
- `agent-v1.openapi.json`: machine-readable contract.

When the server changes the contract, update both files here in the same change as the client:

1. On the `rekordbot-server` checkout, regenerate the snapshot: `PYTHONPATH=src python -m rekordbot_server.contract` (rewrites `contracts/agent-v1.openapi.json`; `tests/test_contract.py` checks it).
2. Copy `contracts/agent-v1.openapi.json` over `agent-v1.openapi.json` here.
3. Merge the server's `docs/sync-protocol.md` into `sync-protocol.md` here — keep this copy's agent-only notes (for example the rule that every cue in a validated revision is written or the track is reported `failed`), don't overwrite them.
4. Check the refreshed copy for anything private before committing (this repository is public; the server is not).

Known staleness: the copy here predates `POST /api/v1/sync/heartbeat` (agent presence: states `idle`, `syncing`, `waiting_rekordbox`, `error`, optional 1–1000 character `message`, optional `run_id` of 32 lowercase hex characters with a `sequence` from 1, optional `activity` with `step` `downloading_audio`, `track_id` and `revision`, only with `syncing`). The skipped reason `Audio file ready, import it in Rekordbox` is part of the contract: the server counts it apart, so do not reword it. The client (`SyncClient.Heartbeat`) is written against the states documented in the server's public protocol issue; refreshing the copy is a manual owner step until the refreshed contract can be published here.
