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

## Update from upstream
    bash workbench/sync-upstream.sh

`main` is an exact mirror of upstream; our work is on `workbench`. Outside `workbench/` and `.github/`
only `emulator/qemu/build.sh` and `emulator/cic/qemu.py` differ.
