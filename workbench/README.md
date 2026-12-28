# CIC Workbench: developer notes

What the app does and how to use it: [the front page](../.github/README.md).

- `agent/`: Python (standard library), runs in WSL. `cic_agent.py` serves the emulator as HTTP; `files.py` holds the file rules, `stick.py` puts the car's USB stick software into a running unit.
- `app/`: WPF, .NET 9. `Usb.cs` gives a USB device to the unit (USB... button; needs usbipd-win). `KeyMap.cs` is the one table of keys, buttons and captions. `BootView.cs` draws the boot picture, `Coding.cs` caches the coding, `LogBuffer.cs` holds the log lines.
- `tests/`: agent tests against upstream's real control server, so a protocol change upstream fails here.

Run the tests (in WSL) and the app's self-test (on Windows):

    bash workbench/agent/run.sh --test
    dotnet build workbench/app && workbench/app/bin/Debug/net9.0-windows/Workbench.exe --selftest
