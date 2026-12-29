{
  lib,
  buildDotnetModule,
  dotnetCorePackages,
  runtimeShell,
  rev ? "unknown",
}:

buildDotnetModule (finalAttrs: {
  pname = "rekordbot-agent";
  version = "1.0.0";

  src = lib.fileset.toSource {
    root = ../.;
    fileset = lib.fileset.unions [
      ../CueGen
      ../CueGen.Console
      ../CueGen.Test
    ];
  };

  projectFile = "CueGen.Console/CueGen.Console.csproj";
  testProjectFile = "CueGen.Test/CueGen.Test.csproj";
  # Generated, see Docs/agent/06_build_test_run.md. Never edit by hand.
  nugetDeps = ./deps.json;

  dotnet-sdk = dotnetCorePackages.sdk_8_0;
  dotnet-runtime = dotnetCorePackages.runtime_8_0;
  # The runtime starts the DLL directly (see postInstall), so no native apphost.
  useAppHost = false;
  dotnetBuildFlags = [ "-p:SourceRevisionId=${rev}" ];
  executables = [ ];

  # The projects target net6.0: let the .NET 8 runtime run them.
  env.DOTNET_ROLL_FORWARD = "Major";
  doCheck = true;

  postInstall = ''
    rm -f $out/lib/rekordbot-agent/CueGen.Console
    makeWrapper ${finalAttrs.dotnet-runtime}/bin/dotnet $out/bin/rekordbot-agent \
      --add-flags $out/lib/rekordbot-agent/CueGen.Console.dll \
      --set DOTNET_ROLL_FORWARD Major \
      --prefix LD_LIBRARY_PATH : ${lib.makeLibraryPath [ finalAttrs.dotnet-sdk.icu ]}

    substitute ${./rekordbot-sync.sh} $out/bin/rekordbot-sync \
      --replace-fail @shell@ ${runtimeShell} \
      --replace-fail @agent@ $out/bin/rekordbot-agent
    chmod +x $out/bin/rekordbot-sync
  '';

  doInstallCheck = true;
  installCheckPhase = ''
    runHook preInstallCheck
    $out/bin/rekordbot-agent --version | grep -F -- ${lib.escapeShellArg rev}
    $out/bin/rekordbot-sync --version | grep -F -- ${lib.escapeShellArg rev}
    runHook postInstallCheck
  '';

  meta = {
    description = "Applies validated Rekordbot tracks to a Rekordbox database";
    homepage = "https://github.com/Loe159/rekordbot-agent";
    license = lib.licenses.mit;
    mainProgram = "rekordbot-sync";
    platforms = [ "x86_64-linux" ];
  };
})
