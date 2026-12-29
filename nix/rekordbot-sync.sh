#!@shell@
# rekordbot-agent --sync, configured by environment variables. Arguments come last, so they win.
set -eu

# They select the hot-cue workflow, which --sync refuses.
unset REKORDBOT_DATABASE_PATH REKORDBOT_FILE_GLOB

# Same path as the CLI default. .NET drops the folder when ~/.local/share does not exist yet, which
# would make the state (and the single-run lock next to it) depend on the working directory.
if [ -z "${REKORDBOT_SYNC_STATE-}" ]; then
  export REKORDBOT_SYNC_STATE="${XDG_DATA_HOME:-$HOME/.local/share}/rekordbot-agent/sync-state.json"
fi

if [ -n "${REKORDBOT_SYNC_DB-}" ]; then
  set -- "--db=$REKORDBOT_SYNC_DB" "$@"
fi
if [ -n "${REKORDBOT_AGENT_TOKEN_FILE-}" ]; then
  set -- "--agent-token-file=$REKORDBOT_AGENT_TOKEN_FILE" "$@"
fi

exec @agent@ --sync "$@"
