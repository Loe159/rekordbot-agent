{
  config,
  lib,
  utils,
  ...
}:

let
  cfg = config.services.rekordbot-sync;
  inherit (lib) mkEnableOption mkOption types;
  # systemd expands % in Environment=.
  escape = lib.replaceStrings [ "%" ] [ "%%" ];
  isAbsolute = lib.hasPrefix "/";
  # The local directories that pathMaps gives a drive, without their trailing slash.
  mappedDirs = map (entry: lib.removeSuffix "/" (lib.trim (lib.last (lib.splitString "=" entry)))) (
    lib.filter (lib.hasInfix "=") (lib.concatMap (lib.splitString ";") cfg.pathMaps)
  );
  audioDirHasDrive = lib.any (dir: lib.hasPrefix "${dir}/" "${cfg.audioDir}/") mappedDirs;
  # extraArgs can replace the folder or add drives: pathMaps alone no longer tells.
  extraArgsDecide = lib.any (
    arg: lib.hasPrefix "--path-map" arg || lib.hasPrefix "--audio-dir" arg
  ) cfg.extraArgs;
in
{
  options.services.rekordbot-sync = {
    enable = mkEnableOption "the Rekordbot sync user service, started by hand unless the timer is enabled";

    package = mkOption {
      type = types.package;
      description = "The rekordbot-agent package.";
    };

    user = mkOption {
      type = types.str;
      description = "The only account whose user manager runs the sync: the owner of the Rekordbox database.";
    };

    serverUrl = mkOption {
      type = types.str;
      example = "https://rekordbot.example";
      description = "Rekordbot server URL.";
    };

    tokenFile = mkOption {
      type = types.str;
      example = "/home/dj/.config/rekordbot/token";
      description = ''
        Absolute path of a file holding the agent token, readable by the user only. It is read when the
        sync runs. A file in the Nix store is refused, because every local account can read the store.
      '';
    };

    database = mkOption {
      type = types.str;
      example = "/home/dj/copy/master.db";
      description = "Absolute path of the Rekordbox database.";
    };

    stateFile = mkOption {
      type = types.nullOr types.str;
      default = null;
      description = "Absolute path of the sync state file. By default, `rekordbot-agent/sync-state.json` in the user's data directory.";
    };

    pathMaps = mkOption {
      type = types.listOf types.str;
      default = [ ];
      example = [ "Z:=/" ];
      description = "Mappings from Rekordbox (Wine) paths to local paths.";
    };

    audioDir = mkOption {
      type = types.nullOr types.str;
      default = null;
      example = "/home/dj/Music/rekordbot";
      description = ''
        Absolute path of a folder where the sync downloads the validated tracks that are not in Rekordbox
        yet, and writes `rekordbot-import.xml`, the list to import them from. Nothing is downloaded by
        default. The list only holds tracks that Rekordbox can reach: `pathMaps` needs a drive that leads
        to this folder.
      '';
    };

    extraArgs = mkOption {
      type = types.listOf types.str;
      default = [ ];
      example = [ "--sync-retain=10" ];
      description = ''
        Extra command line arguments. They come last, so they win over the other options. They are readable
        by every local account: no secret here.
      '';
    };

    timer = {
      enable = mkEnableOption "running the sync periodically";

      interval = mkOption {
        type = types.str;
        default = "1min";
        description = ''
          Delay between the end of a run and the next one, as a systemd time span. The server shows an agent
          as offline after 180 seconds without activity: keep the delay well below that.
        '';
      };
    };
  };

  config = lib.mkIf cfg.enable {
    assertions = [
      {
        assertion = isAbsolute cfg.tokenFile && !lib.hasPrefix builtins.storeDir cfg.tokenFile;
        message = "services.rekordbot-sync.tokenFile must be an absolute path outside the Nix store.";
      }
      {
        assertion = isAbsolute cfg.database;
        message = "services.rekordbot-sync.database must be an absolute path.";
      }
      {
        assertion = cfg.stateFile == null || isAbsolute cfg.stateFile;
        message = "services.rekordbot-sync.stateFile must be an absolute path.";
      }
      {
        assertion =
          cfg.audioDir == null
          || (isAbsolute cfg.audioDir && !lib.hasPrefix builtins.storeDir cfg.audioDir);
        message = "services.rekordbot-sync.audioDir must be an absolute path outside the Nix store.";
      }
    ];

    warnings = lib.optional (cfg.audioDir != null && !audioDirHasDrive && !extraArgsDecide) ''
      services.rekordbot-sync.audioDir: no drive in services.rekordbot-sync.pathMaps leads to this folder.
      Tracks will be downloaded, but the import list for Rekordbox will be empty. Under Wine, "Z:=/" is usual.
    '';

    systemd.user.services.rekordbot-sync = {
      description = "Rekordbot sync";
      unitConfig.ConditionUser = cfg.user;
      # A system switch must not interrupt a running sync.
      restartIfChanged = false;
      environment = lib.mapAttrs (_: escape) (
        {
          REKORDBOT_SERVER_URL = cfg.serverUrl;
          REKORDBOT_AGENT_TOKEN_FILE = cfg.tokenFile;
          REKORDBOT_SYNC_DB = cfg.database;
        }
        // lib.optionalAttrs (cfg.stateFile != null) { REKORDBOT_SYNC_STATE = cfg.stateFile; }
        // lib.optionalAttrs (cfg.pathMaps != [ ]) {
          REKORDBOT_PATH_MAP = lib.concatStringsSep ";" cfg.pathMaps;
        }
      );
      serviceConfig = {
        # systemd never runs two instances of a oneshot unit.
        Type = "oneshot";
        ExecStart = "${lib.getExe' cfg.package "rekordbot-sync"} ${
          utils.escapeSystemdExecArgs (
            lib.optional (cfg.audioDir != null) "--audio-dir=${cfg.audioDir}" ++ cfg.extraArgs
          )
        }";
        # Work left for the next run, for example because Rekordbox is open.
        SuccessExitStatus = 3;
        # The CLI loads .env from its working directory: use one that only the service has.
        StateDirectory = "rekordbot-sync";
        WorkingDirectory = "%S/rekordbot-sync";
        NoNewPrivileges = true;
        # No ProtectProc or PrivatePIDs: they would hide a running Rekordbox from the sync.
      };
    };

    systemd.user.timers.rekordbot-sync = lib.mkIf cfg.timer.enable {
      description = "Periodic Rekordbot sync";
      wantedBy = [ "timers.target" ];
      unitConfig.ConditionUser = cfg.user;
      timerConfig = {
        OnStartupSec = cfg.timer.interval;
        OnUnitInactiveSec = cfg.timer.interval;
        # systemd may otherwise fire up to a minute late.
        AccuracySec = lib.mkDefault "10s";
      };
    };
  };
}
