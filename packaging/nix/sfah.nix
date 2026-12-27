# Программа sfah из архива релиза: bin/sfah и libexec рядом, как в install.sh. Воркеры остаются при ней, поэтому путь к ним не меняется.
{
  lib,
  stdenv,
  autoPatchelfHook,
  release,
}:

stdenv.mkDerivation {
  pname = "sfah";
  version = "0.1.0";
  src = release;

  nativeBuildInputs = lib.optional stdenv.hostPlatform.isLinux autoPatchelfHook;
  buildInputs = lib.optional stdenv.hostPlatform.isLinux stdenv.cc.cc.lib;

  dontConfigure = true;
  dontBuild = true;

  installPhase = ''
    runHook preInstall
    mkdir -p $out
    cp -r bin libexec $out/
    chmod +x $out/bin/sfah
    runHook postInstall
  '';

  meta = {
    description = "One compile daemon for the whole machine, with a cache shared by all git worktrees";
    homepage = "https://sfah.invalid/";
    mainProgram = "sfah";
    platforms = [
      "x86_64-linux"
      "aarch64-linux"
      "aarch64-darwin"
    ];
  };
}
