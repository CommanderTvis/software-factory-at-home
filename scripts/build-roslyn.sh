#!/bin/sh
# Временно: этим именем шаг зовут profiling и fuzz. Удалить вместе с последним вызовом, сам шаг: scripts/build.cs.
exec dotnet run --file "$(dirname "$0")/build.cs" -- roslyn "$@"
