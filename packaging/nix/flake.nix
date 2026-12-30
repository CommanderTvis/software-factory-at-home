{
  description = "Software Factory at Home: the dotnet stand-in from the release archive, for Nix projects";

  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixpkgs-unstable";
    # Архивы релиза, по одному на платформу. Адреса появятся при публикации; до неё это заглушки, и проверка packaging/nix-check.cs подменяет их.
    release-linux-x64 = {
      url = "https://sfah.invalid/sfah-0.1.0-linux-x64.tar.gz";
      flake = false;
    };
    release-linux-arm64 = {
      url = "https://sfah.invalid/sfah-0.1.0-linux-arm64.tar.gz";
      flake = false;
    };
    release-macos-arm64 = {
      url = "https://sfah.invalid/sfah-0.1.0-macos-arm64.tar.gz";
      flake = false;
    };
    release-macos-x64 = {
      url = "https://sfah.invalid/sfah-0.1.0-macos-x64.tar.gz";
      flake = false;
    };
  };

  outputs =
    { self, nixpkgs, ... }@inputs:
    let
      releases = {
        x86_64-linux = inputs.release-linux-x64;
        aarch64-linux = inputs.release-linux-arm64;
        aarch64-darwin = inputs.release-macos-arm64;
        x86_64-darwin = inputs.release-macos-x64;
      };
      forEach = f: nixpkgs.lib.genAttrs (builtins.attrNames releases) (system: f system nixpkgs.legacyPackages.${system});
    in
    {
      packages = forEach (
        system: pkgs: {
          default = pkgs.callPackage ./sfah.nix { release = releases.${system}; };
        }
      );

      # sfah в pkgs: проект может взять его оверлеем вместо packages.
      overlays.default = final: prev: {
        sfah = self.packages.${final.stdenv.hostPlatform.system}.default;
      };
    };
}
