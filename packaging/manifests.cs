#!/usr/bin/env dotnet
// Установщик, скилл и формула Homebrew по архивам из artifacts/release: mise run release:manifests. Устройство: lib/Manifests.cs.
#:include lib/Manifests.cs
#:include ../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, """
        mise run release:manifests -- [ПАРАМЕТРЫ]

          --release ПАПКА    где лежат архивы, по умолчанию artifacts/release
          --url-base АДРЕС   адрес папки, где будут лежать архивы
          --label СЛОВО      что стоит в именах архивов вместо версии, например nightly
        """, ["--release", "--url-base", "--label"]);
    var release = Path.GetFullPath(options["--release"] ?? Host.At("artifacts/release"));
    Manifests.Generate(release, Path.Combine(release, "manifests"), options["--label"] ?? Manifests.Version, options["--url-base"]?.TrimEnd('/'), Manifests.CommitTime());
});
