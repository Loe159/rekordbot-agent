{
  description = "rekordbot-agent: package, opt-in sync service and dev shell";

  inputs.nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";

  outputs = { self, nixpkgs }:
    let
      system = "x86_64-linux";
      pkgs = nixpkgs.legacyPackages.${system};
      package = self.packages.${system}.default;
    in {
      packages.${system}.default = pkgs.callPackage ./nix/package.nix {
        rev = self.rev or self.dirtyRev or "unknown";
      };

      apps.${system}.default = {
        type = "app";
        program = "${package}/bin/rekordbot-sync";
        meta.description = "Sync validated Rekordbot tracks to a Rekordbox database";
      };

      nixosModules.default = { lib, ... }: {
        imports = [ ./nix/module.nix ];
        services.rekordbot-sync.package = lib.mkDefault package;
      };

      checks.${system} = {
        inherit package;
        module-eval = pkgs.callPackage ./nix/module-eval-test.nix {
          inherit (nixpkgs.lib) nixosSystem;
          module = self.nixosModules.default;
        };
        module = pkgs.testers.runNixOSTest (import ./nix/module-test.nix {
          module = self.nixosModules.default;
        });
      };

      devShells.${system}.default = pkgs.mkShell {
        packages = with pkgs; [ dotnetCorePackages.sdk_8_0 git sqlite ];
        # The projects still target net6.0: let the .NET 8 runtime run them.
        DOTNET_ROLL_FORWARD = "Major";
        DOTNET_CLI_TELEMETRY_OPTOUT = "1";
        DOTNET_NOLOGO = "1";
      };
    };
}
