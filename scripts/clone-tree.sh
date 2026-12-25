#!/usr/bin/env bash
# Копирует исходники проекта без obj и bin: получается папка, которая для sfah неотличима от нового worktree.
set -euo pipefail
source=$1 target=$2
rm -rf "$target"
mkdir -p "$target"
rsync -a --exclude obj --exclude bin --exclude .git --exclude node_modules "$source/" "$target/"
echo "gitdir: $source/.git" > "$target/.git"
