#!/bin/sh
# Start the workbench agent (in WSL), or with --test run its tests.
cd "$(dirname "$0")/../.." || exit 1
export CIC_VAR="${CIC_VAR:-$HOME/cic-var}" PYTHONPATH="$PWD/emulator"
PY="${CIC_PYTHON:-$HOME/cic-venv/bin/python}"
[ -x "$PY" ] || PY=python3
if [ "$1" = --test ]; then exec "$PY" -m unittest discover -s workbench/tests -v; fi
exec "$PY" workbench/agent/cic_agent.py "$@"
