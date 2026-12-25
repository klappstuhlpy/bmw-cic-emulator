# CIC Workbench

A Windows app that starts and stops the emulated CIC, shows its screen and drives it.
Emulator only: nothing here talks to a car.

## Parts
- `agent/` small Python program in WSL: the emulator's control socket as HTTP on 127.0.0.1, with a token.
- `app/` WPF app (.NET 9); starts the agent itself through `wsl.exe`.

## Run
You need the emulator working in WSL (upstream README), its venv at `~/cic-venv`, and the .NET 9 SDK on Windows.

    dotnet run --project workbench/app

Settings: copy `local.example.json` to `local.json` (not committed).
- `logs`: guest files to follow in the Logs panel, e.g. `{"mine": "/mnt/hbuser/mine.log"}`; the console log is always there.
- `tasks`: your own build and push commands, run in WSL, shown as buttons, output in the `build` log,
  e.g. `{"Build": "make -C ~/mine"}`.

## Files
`Files…` lists, edits, uploads, downloads and deletes files on the running unit (text files in the editor).
Keys and password files are never shown or changed. Flash writes and deletes ask first. Every change keeps
the old file in `~/cic-var/workbench-backup`, and a write that comes out short is undone.

## Shell, health, routes
`Shell, health…` runs one guest command at a time (one line of about 200 characters, no input; `cd` does not carry over) and,
on `Refresh`, shows resets, free memory, crash dumps and processes. The guest has no `df`, so no free disk space.
The shell is a root shell on the emulated unit: it shows whatever you ask for, key files included.

Routes: type a name, `● Record`, press keys, `■ Save`; `▶ Play` repeats them with the same pauses (at most 5 s),
from whatever screen is showing, so start a route with `MENU`. Saved in `workbench/routes.json` (not committed).

## Update from upstream
    bash workbench/sync-upstream.sh

`main` is an exact mirror of upstream; our work is on `workbench`. Outside `workbench/` and `.github/`
only `emulator/qemu/build.sh` and `emulator/cic/qemu.py` differ.
