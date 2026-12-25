#!/bin/sh
# Take upstream's updates: main mirrors upstream, workbench merges main. Run inside WSL or Git Bash.
set -e
cd "$(dirname "$0")/.."
[ -z "$(git status --porcelain --untracked-files=no)" ] || { echo "uncommitted changes: commit or stash first" >&2; exit 1; }
[ "$(git branch --show-current)" = workbench ] || { echo "switch to the workbench branch first" >&2; exit 1; }
git fetch upstream
git fetch . upstream/main:main      # main only ever fast-forwards; no branch switch, so a failure leaves you here
git merge --no-edit main
if command -v wsl.exe >/dev/null && [ -z "$WSL_DISTRO_NAME" ]; then
    MSYS_NO_PATHCONV=1 wsl.exe -d "${CIC_DISTRO:-Ubuntu}" --cd "$(pwd -W)" --exec bash workbench/agent/run.sh --test
else
    bash workbench/agent/run.sh --test
fi
