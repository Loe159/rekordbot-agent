{
  description = "rekordbot-agent dev shell (Factory agents and local development)";

  inputs.nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";

  outputs = { self, nixpkgs }:
    let
      system = "x86_64-linux";
      pkgs = nixpkgs.legacyPackages.${system};
    in {
      devShells.${system}.default = pkgs.mkShell {
        packages = with pkgs; [ dotnetCorePackages.sdk_8_0 git sqlite ];
        # The projects still target net6.0: let the .NET 8 runtime run them.
        DOTNET_ROLL_FORWARD = "Major";
        DOTNET_CLI_TELEMETRY_OPTOUT = "1";
        DOTNET_NOLOGO = "1";
      };
    };
}
