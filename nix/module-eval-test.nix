# Evaluates the module without building a system: what is off by default and what is refused.
{
  lib,
  nixosSystem,
  module,
  runCommand,
  writeText,
}:

let
  evaluate =
    settings:
    (nixosSystem {
      modules = [
        module
        {
          nixpkgs.hostPlatform = "x86_64-linux";
          services.rekordbot-sync = settings;
        }
      ];
    }).config;
  valid = {
    enable = true;
    user = "dj";
    serverUrl = "http://127.0.0.1:1/";
    tokenFile = "/home/dj/token";
    database = "/home/dj/100% mine/master.db";
  };
  refusals =
    settings:
    lib.filter (lib.hasInfix "services.rekordbot-sync") (
      map (a: a.message) (lib.filter (a: !a.assertion) (evaluate (valid // settings)).assertions)
    );
  units = settings: {
    service = (evaluate settings).systemd.user.services ? rekordbot-sync;
    timer = (evaluate settings).systemd.user.timers ? rekordbot-sync;
  };

  failures = lib.runTests {
    testOffByDefault = {
      expr = units { };
      expected = { service = false; timer = false; };
    };
    testTimerNeedsItsOwnSwitch = {
      expr = units valid;
      expected = { service = true; timer = false; };
    };
    testValidSettings = {
      expr = refusals { };
      expected = [ ];
    };
    testStoreTokenRefused = {
      expr = lib.length (refusals { tokenFile = "${writeText "token" "not a real token"}"; });
      expected = 1;
    };
    testRelativeTokenRefused = {
      expr = lib.length (refusals { tokenFile = "token"; });
      expected = 1;
    };
    testPathLiteralTokenRefused = {
      expr = (builtins.tryEval (evaluate (valid // { tokenFile = ./module.nix; })).services.rekordbot-sync.tokenFile).success;
      expected = false;
    };
    testRelativeDatabaseRefused = {
      expr = lib.length (refusals { database = "master.db"; });
      expected = 1;
    };
    testPercentIsEscaped = {
      expr = (evaluate valid).systemd.user.services.rekordbot-sync.environment.REKORDBOT_SYNC_DB;
      expected = "/home/dj/100%% mine/master.db";
    };
  };
in
if failures == [ ] then
  runCommand "rekordbot-sync-module-eval" { } "touch $out"
else
  throw "module evaluation: ${lib.generators.toPretty { } failures}"
