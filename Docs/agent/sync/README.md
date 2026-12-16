# Server sync contract (v1)

Copy of the contract the server publishes in `rekordbot-server` (`docs/sync-protocol.md` and `contracts/agent-v1.openapi.json`). The sync client is written against these files.

- `sync-protocol.md`: authentication, change feed, track fetch, audio download with integrity, results.
- `agent-v1.openapi.json`: machine-readable contract.

When the server changes the contract, update both files here in the same change as the client.
