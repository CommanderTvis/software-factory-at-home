{
  # Файл проекта, который закрепляет инструменты в Nix. Добавьте его в корень репозитория или дополните свой flake.nix
  # строками devShells и inputs.sfah. Адрес sfah появится при публикации.
  description = "A project that builds C# with Software Factory at Home";

  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixpkgs-unstable";
    sfah.url = "github:OWNER/REPO?dir=packaging/nix";
    sfah.inputs.nixpkgs.follows = "nixpkgs";
  };

  outputs =
    { self, nixpkgs, sfah }:
    let
      forEach = nixpkgs.lib.genAttrs [
        "x86_64-linux"
        "aarch64-linux"
        "aarch64-darwin"
      ];
    in
    {
      # Стоковый SDK без sfah: для сравнения, `nix build .#dotnet`.
      packages = forEach (system: {
        dotnet = nixpkgs.legacyPackages.${system}.dotnetCorePackages.sdk_11_0;
      });

      devShells = forEach (system:
        let
          pkgs = nixpkgs.legacyPackages.${system};
        in
        {
          default = pkgs.mkShell {
            packages = [
              pkgs.dotnetCorePackages.sdk_11_0
              sfah.packages.${system}.default
            ];
            # Папка с программой dotnet из sfah первой в PATH. Строку печатает сама программа, поэтому eval.
            shellHook = ''
              eval "$(sfah front)"
            '';
          };
        });
    };
}
