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

    extraArgs = mkOption {
      type = types.listOf types.str;
      default = [ ];
      example = [ "--sync-retain=10" ];
      description = "Extra command line arguments. They are readable by every local account: no secret here.";
    };

    timer = {
      enable = mkEnableOption "running the sync periodically";

      interval = mkOption {
        type = types.str;
        default = "15min";
        description = "Delay between the end of a run and the next one, as a systemd time span.";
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
    ];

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
        ExecStart = "${lib.getExe' cfg.package "rekordbot-sync"} ${utils.escapeSystemdExecArgs cfg.extraArgs}";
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
      };
    };
  };
}
