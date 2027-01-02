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
  warnings =
    settings:
    lib.length (
      lib.filter (lib.hasInfix "services.rekordbot-sync") (evaluate (valid // settings)).warnings
    );
  execStart =
    settings:
    (evaluate (valid // settings)).systemd.user.services.rekordbot-sync.serviceConfig.ExecStart;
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
    # The server shows an agent as offline after 180 s without activity.
    testTimerRunsEveryMinute = {
      expr = {
        inherit ((evaluate (valid // { timer.enable = true; })).systemd.user.timers.rekordbot-sync.timerConfig)
          OnStartupSec
          OnUnitInactiveSec
          AccuracySec
          ;
      };
      expected = {
        OnStartupSec = "1min";
        OnUnitInactiveSec = "1min";
        AccuracySec = "10s";
      };
    };
    testNoAudioDirByDefault = {
      expr = lib.hasInfix "--audio-dir" (execStart { });
      expected = false;
    };
    # The CLI keeps the last --audio-dir.
    testExtraArgsWinOverAudioDir = {
      expr = lib.hasSuffix ''"--audio-dir=/home/dj/100%% new" "--audio-dir=/home/dj/other"'' (execStart {
        audioDir = "/home/dj/100% new";
        extraArgs = [ "--audio-dir=/home/dj/other" ];
      });
      expected = true;
    };
    testRelativeAudioDirRefused = {
      expr = lib.length (refusals { audioDir = "new"; });
      expected = 1;
    };
    testStoreAudioDirRefused = {
      expr = lib.length (refusals { audioDir = "${builtins.storeDir}/new"; });
      expected = 1;
    };
    testAudioDirWithoutDriveWarns = {
      expr = map warnings [
        { }
        { audioDir = "/home/dj/new"; }
        { audioDir = "/home/dj/new"; pathMaps = [ "C:=/home/dj/ne" ]; }
        { audioDir = "/home/dj/new"; pathMaps = [ "Z:=/" ]; }
        { audioDir = "/home/dj/new"; pathMaps = [ "C:=/other;D:=/home/dj/new/" ]; }
        { audioDir = "/home/dj/new"; extraArgs = [ "--path-map=Z:=/" ]; }
      ];
      expected = [ 0 1 1 0 0 0 ];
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
