# Runs the user service in throwaway VMs, against a loopback server and a junk file as database.
{ module }:

let
  base = { pkgs, ... }: {
    imports = [ module ];
    users.users = {
      dj = { isNormalUser = true; uid = 1000; linger = true; };
      other = { isNormalUser = true; uid = 1001; linger = true; };
    };
    systemd.services.fake-server = {
      wantedBy = [ "multi-user.target" ];
      serviceConfig = {
        StateDirectory = "fake";
        WorkingDirectory = "/var/lib/fake";
        ExecStart = "${pkgs.python3}/bin/python3 ${./fake-server.py}";
      };
    };
    # The sync looks for a process of this name.
    systemd.services.fake-rekordbox.serviceConfig.ExecStart = "${pkgs.writeShellScriptBin "rekordbox" ''
      while :; do sleep 1; done
    ''}/bin/rekordbox";
  };
  enabled = {
    imports = [ base ];
    services.rekordbot-sync = {
      enable = true;
      user = "dj";
      serverUrl = "http://127.0.0.1:8000";
      tokenFile = "/home/dj/token";
      database = "/home/dj/copy of 100%/master.db";
      pathMaps = [ "Z:=/" ];
      audioDir = "/home/dj/new music";
    };
  };
in
{
  name = "rekordbot-sync";
  globalTimeout = 600;

  nodes = {
    off = base;
    manual = enabled;
    timed = {
      imports = [ enabled ];
      services.rekordbot-sync.timer = { enable = true; interval = "3s"; };
      # The module's 10s would be too slow for this interval.
      systemd.user.timers.rekordbot-sync.timerConfig.AccuracySec = "1s";
    };
  };

  testScript = ''
    import json
    import secrets
    import shlex

    TOKEN = "rbt_" + secrets.token_hex(16)
    DB = "/home/dj/copy of 100%/master.db"
    ENV = f"REKORDBOT_SERVER_URL=http://127.0.0.1:8000 REKORDBOT_AGENT_TOKEN_FILE=/home/dj/token REKORDBOT_SYNC_DB='{DB}'"


    def as_user(command, user="dj"):
        uid = {"dj": 1000, "other": 1001}[user]
        return f"su - {user} -c {shlex.quote(f'export XDG_RUNTIME_DIR=/run/user/{uid}; {command}')}"


    def show(machine, prop):
        return machine.succeed(as_user(f"systemctl --user show -P {prop} rekordbot-sync.service")).strip()


    def requests(machine):
        return machine.succeed("cat /var/lib/fake/requests 2>/dev/null || true").splitlines()


    def prepare(machine):
        machine.wait_for_unit("user@1000.service")
        machine.wait_for_open_port(8000)
        machine.succeed(as_user(f"umask 077; mkdir -p '/home/dj/copy of 100%'; echo {TOKEN} > token; head -c 4096 /dev/zero | tr '\\0' x > '{DB}'"))


    def database(machine):
        # Content hash, and the folder listing: no backup, no sidecar.
        return machine.succeed(f"sha256sum '{DB}'; ls -A '/home/dj/copy of 100%'")


    # The unit's own command. systemd unloads a finished unit, so the exit status is read from here or,
    # on the timer machine, from the unit the timer keeps loaded.
    SYNC = "eval \"$(systemctl --user cat rekordbot-sync | sed -n 's/^ExecStart=//p')\""

    start_all()

    with subtest("off by default"):
        off.wait_for_unit("user@1000.service")
        for unit in ["service", "timer"]:
            off.fail(as_user(f"systemctl --user cat rekordbot-sync.{unit}"))

    prepare(manual)
    before = database(manual)

    with subtest("enabled without timer: nothing runs by itself"):
        manual.fail(as_user("systemctl --user cat rekordbot-sync.timer"))
        assert requests(manual) == []

    with subtest("another account cannot run it"):
        manual.wait_for_unit("user@1001.service")
        manual.execute(as_user("systemctl --user start rekordbot-sync", "other"))
        assert requests(manual) == []

    with subtest("empty feed, authenticated with the token file"):
        manual.succeed(as_user("systemctl --user start rekordbot-sync"))
        # A run also reports presence: syncing when it starts, idle when it ends (the 60s sender
        # never fires in a run this short).
        first, changes, retries, last = requests(manual)
        assert [changes, retries] == [
            f"GET /api/v1/sync/changes Bearer {TOKEN}",
            f"GET /api/v1/sync/retries Bearer {TOKEN}",
        ], requests(manual)
        prefix = f"POST /api/v1/sync/heartbeat Bearer {TOKEN} "
        assert first.startswith(prefix) and last.startswith(prefix), requests(manual)
        first, last = (json.loads(r[len(prefix):]) for r in (first, last))
        run_id = first["run_id"]
        assert first == {"state": "syncing", "run_id": run_id, "sequence": 1}, first
        assert last == {"state": "idle", "run_id": run_id, "sequence": 2}, last
        assert database(manual) == before

    with subtest("Rekordbox open: deferred, not failed"):
        manual.succeed("touch /var/lib/fake/pending", "systemctl start fake-rekordbox")
        manual.succeed(as_user("systemctl --user start rekordbot-sync"))
        manual.fail(as_user("systemctl --user is-failed rekordbot-sync"))
        status, output = manual.execute(as_user(f"{ENV} {SYNC}"))
        assert status == 3, output
        manual.succeed("journalctl --no-pager | grep rekordbox_running")
        assert database(manual) == before
        assert not any("sync/results" in r for r in requests(manual))
        # The wait itself is reported to the server as waiting_rekordbox.
        manual.succeed("grep waiting_rekordbox /var/lib/fake/requests")
        manual.succeed("systemctl stop fake-rekordbox")

    with subtest("a real error fails the unit"):
        manual.fail(as_user("systemctl --user start rekordbot-sync"))
        assert show(manual, "ExecMainStatus") == "1"
        assert show(manual, "Result") == "exit-code"
        assert database(manual) == before

    with subtest("one run at a time, token never exposed"):
        # The deferred track is still queued in the state: start afresh.
        # Four delayed requests must fit in the 60 s wait below (heartbeats give up after 5 s).
        manual.succeed("rm -r /home/dj/.local/share/rekordbot-agent", "rm /var/lib/fake/pending", "echo 10 > /var/lib/fake/delay")
        count = len(requests(manual))
        manual.succeed(as_user("systemctl --user start --no-block rekordbot-sync"))
        manual.wait_until_succeeds(f"test $(wc -l < /var/lib/fake/requests) -gt {count}")
        manual.succeed(as_user("systemctl --user start --no-block rekordbot-sync"))
        assert manual.succeed("pgrep -fc '[C]ueGen.Console.dll'").strip() == "1"
        status, output = manual.execute(as_user(f"{ENV} {SYNC} 2>&1"))
        assert status == 1 and "already running" in output, output
        for path in ["cmdline", "environ"]:
            manual.fail(f"cat /proc/$(pgrep -f '[C]ueGen.Console.dll')/{path} | tr '\\0' '\\n' | grep -F {TOKEN}")
        manual.wait_until_succeeds(as_user("test $(systemctl --user show -P ActiveState rekordbot-sync) = inactive"), timeout=60)
        # Start heartbeat, change feed, retry list, end heartbeat.
        assert len(requests(manual)) == count + 4
        manual.fail(as_user(f"systemctl --user cat rekordbot-sync | grep -F {TOKEN}"))
        manual.fail(as_user(f"systemctl --user show rekordbot-sync | grep -F {TOKEN}"))
        manual.succeed("journalctl --sync")
        manual.fail(f"journalctl --no-pager -o cat _UID=1000 | grep -F {TOKEN}")

    with subtest("the timer keeps going after a deferred run"):
        prepare(timed)
        timed.succeed("touch /var/lib/fake/pending", "systemctl start fake-rekordbox")
        timed.succeed("journalctl --sync")
        timed.wait_until_succeeds("test $(journalctl --no-pager | grep -c 'deferred_reason.*rekordbox_running') -ge 2", timeout=120)
        timed.succeed(as_user("systemctl --user is-active rekordbot-sync.timer"))
        timed.wait_until_succeeds(as_user("test $(systemctl --user show -P ExecMainStatus rekordbot-sync) = 3"), timeout=30)
        assert show(timed, "Result") == "success"
  '';
}
