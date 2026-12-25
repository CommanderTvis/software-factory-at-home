#!/usr/bin/env bash
# Собирает готовый к запуску sfah: artifacts/dist/bin/sfah и воркеры в artifacts/dist/libexec/sfah/workers.
set -euo pipefail
cd "$(dirname "$0")/.."

cargo build --release
scripts/build-worker.sh
dist=artifacts/dist
rm -rf "$dist"
mkdir -p "$dist/bin" "$dist/libexec/sfah"
cp target/release/sfah "$dist/bin/"
cp -R artifacts/workers "$dist/libexec/sfah/workers"
echo "готово: $dist/bin/sfah"
