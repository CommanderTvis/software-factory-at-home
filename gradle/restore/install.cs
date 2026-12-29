#!/usr/bin/env dotnet
// Ставит в папку лаборатории всё, что закреплено в tools.json: Gradle с services.gradle.org и JDK Eclipse Temurin (Linux x64) из его выпусков на GitHub.
//   mise run gradle:restore:install
// Сумма SHA-256 сверяется до распаковки. Готовая папка появляется целиком, поэтому прерванную установку можно просто повторить.
#:property PublishAot=false
#:include lib/Tools.cs

return Host.Script(() =>
{
    Tools.Install(_ => true);
});
