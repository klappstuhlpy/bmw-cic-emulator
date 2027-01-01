# CIC Workbench

A native Windows app for working with an **emulated BMW CIC head unit** (the iDrive computer of many 2009 to 2017 BMWs).
Start the unit, see its screen, drive it with your keyboard, read its logs, browse and edit its files, run your builds
and look inside it, all from one window.

It works on the emulator only. **Nothing here talks to a car.**

This is a fork of [isaacrivas10/bmw-cic-emulator](https://github.com/isaacrivas10/bmw-cic-emulator). The emulator itself
is upstream's work; see [the upstream README](../README.md). This fork adds the Workbench, the changes that let the
emulator run on Linux (and therefore in Windows' WSL), and a few emulator fixes (see the end of this page).

## Screenshots

### CIC Workbench

The Windows app of this fork, running test units; the coding view shows sample data.

| | |
|---|---|
| ![Workbench main window](../docs/img/workbench-main.png)<br>Unit screen, controls and logs | ![Workbench while a unit boots](../docs/img/workbench-boot.png)<br>A unit booting |
| ![Workbench coding tab](../docs/img/workbench-coding.png)<br>Coding (read only) | ![Workbench connect tab](../docs/img/workbench-connect.png)<br>SSH, FTP and telnet ports |

### The emulated unit

The example car (`f13-us`) running in the emulator with `--enable-apps`.

| | |
|---|---|
| ![Main menu](../docs/img/main-menu.png)<br>Main menu | ![Radio menu](../docs/img/radio.png)<br>Radio |
| ![CD/Multimedia menu with the Apps entry](../docs/img/apps-entry.png)<br>The added "Apps" entry | ![List of installed apps](../docs/img/apps-list.png)<br>The installed apps |
| ![Status app](../docs/img/status-app.png)<br>Status app: platform, apps and log | |

## Words used here

| Word | Meaning |
|---|---|
| CIC | BMW's head unit: the computer behind the iDrive screen. It runs QNX 6.3.2 on an SH-4 processor. |
| HMI | The unit's user interface program (menus, radio, navigation pages). |
| Unit | One emulated CIC with its own disks. It keeps its files between starts. |
| Profile | The firmware a unit runs. `f13-us` ships with upstream; you can import your own. |
| Apps | Upstream's app platform, an extra "Apps" menu on the unit. Off unless you switch it on. |
| Guest | The system running inside the emulator, as opposed to Windows or WSL. |
| Flash (`/mnt/EFS_RO`, `/mnt/HBpersistence`) | The unit's permanent memory, normally read-only. |
| Agent | The small program in WSL that the Windows app talks to. |

## What you need

- Windows 10 or 11 with WSL2 (tested with Windows 11 and Ubuntu)
- The .NET 9 SDK on Windows
- The emulator working inside WSL: follow the [upstream quick start](../README.md#quick-start) there. You need Python 3.12
  or newer, Docker, the QNX 6.3.2 SDK (not included) and, for the QEMU build, the GTK 3 and libslirp development packages.
- A Python environment at `~/cic-venv` in WSL with the emulator installed (`pip install -e .`)

## Start it

    dotnet run --project workbench/app

The app starts its agent in WSL by itself. Press **Start**; a boot takes about a minute.
Closing the app leaves the emulator running; open it again and it reconnects. **Stop** shuts the unit down.
The **Combox** box (on by default, remembered per unit) starts a unit coded for a Combox with or without the
simulated one, from its next start; untick it to test a plugin that plays the Combox itself, like BlueCIC. Without
it the unit is sent the car's device list after every boot and reset (three times in the first 90 s).
The **Apps** box (per unit; until ticked or unticked, `apps` in `local.json`) does the same for the app platform.
A task in `local.json` gets the unit on show as `$CIC_UNIT`.

## The window

### Units
The unit box lists the units in `~/cic-var`. A running unit from another var folder (`~/*/var`, for example a test copy)
appears too; it can be watched and stopped from here but only started from where it belongs.

### Screen and controls
The CIC's screen is at the top and keeps its own shape when you resize the window. Below it are the controls, with the
keyboard key written under each button. Buttons that cannot work in the unit's
current state are greyed out; controls work once the unit is **ready**.

| Control | Key | What it does |
|---|---|---|
| ◀ ▲ ▼ ▶ | arrow keys | push the iDrive knob in a direction |
| ⟲ turn / turn ⟳ | `Q` / `E` (also `,` / `.`) | turn the knob left or right; holding the key repeats |
| ● press | `Enter` | press the knob (select) |
| ● long | `Esc` | long press of the knob |
| MENU, BACK, OPTION, RADIO, CD, NAV, TEL | `1` to `7` | the buttons around the knob |
| hold BACK | `Backspace` or `Delete` | BACK held long |
| voice, phone | `V`, `P` | the steering wheel buttons |
| ★ 1 to ★ 8 | `F1` to `F8` | the favourite buttons; right click holds one 3 s (stores) |
| mouse wheel on the screen | | turns the knob |

Start / restart is `Ctrl+R`, stop `Ctrl+Shift+R`, **Screenshot** (saved to `Pictures\CIC Workbench`) `Ctrl+S`.
Right click gives the long form: MENU, BACK and the other hard buttons are held 2 s, a turn button turns 5 steps.
A USB stick given to a running unit behaves as in the car: the app puts the car's own stick software (from the profile's flash) into the unit, which mounts the stick and runs its `copie_scr.sh` (an installer's menu appears after about half a minute; steer it with the iDrive knob). A reboot drops that software; it is put back automatically.

While a unit boots and its screen is still black, the app shows the car's own boot picture, read at run time from the profile's flash (never stored in the repo or on the PC); without one, a drawn wordmark. The volume fader at the right is at 0 dB in the middle; above it the sound is amplified (clipped at full scale), double-click returns to 0 dB.
**Tools…** > **Coding** shows what the running unit is coded to (read only, read once in the background when the unit is ready;
**Refresh** reads again), the **Connect** tab its ports and the commands to connect
(ssh needs the app platform). The bar at the bottom shows the uptime and how often the screen changes.
The `⋯` menu has copy screen, reset, unplug phone, **Start all** and **Stop all**. In **Files…** you can drop files onto the window to upload them.

If the keys do nothing, a text field has the keyboard: click the CIC screen.

### State and buttons at the top

| State | Meaning |
|---|---|
| stopped | no unit is running |
| starting | the emulator was launched and is not reachable yet |
| booting | the emulator runs, the unit's interface is still loading |
| ready | the menu is up; files, shell and health are available |
| not answering | the emulator is there but does not reply |

- **Start / Stop / Restart**: Stop first tells the unit to write its files to disk. If that fails, you are asked before it
  is stopped anyway.
- **Task buttons** (only if you configure them): your own commands, for example build and push. Output appears in the
  `build` log.
- If the emulator fails to start, the status line shows the last lines of its output.

### USB…
Gives a USB device of this PC to the unit, for example a Bluetooth/Wi-Fi dongle or a USB stick, and gives it back.
The list shows each device's name (drives with letter, label and size) and where it is now.
Needs [usbipd-win](https://github.com/dorssel/usbipd-win) 4 or newer. The first time, Windows asks for administrator
rights to share the device. Keyboards, mice and hubs are refused. A drive is allowed with a warning: the unit, and any
installer it runs from the stick, can write to it. While a device is with the unit, Windows cannot use it:
**Return to Windows** when you are done. A running unit gets the device at once, a stopped one at its next start.

### Logs
Open **Logs** to follow, live:
- `console`: everything the unit prints on its console
- `build`: the output of your task buttons
- `apps`: the app supervisor's log (with apps switched on)
- `emulator`: what `cic run` prints; `mtp`: the MOST messages; `aa` (with apps): the Android Auto service;
  `wifi` and `bluetooth` (with apps): the stick's drivers
- your own guest log files, if you list them in the settings

**Time** shows when each line reached the app; **Copy**, **Save…** and **Clear** act on the log on show.

Type in **Filter** to show only matching lines. Logs are only read while the panel is open.

### Files…
A file browser for the running unit: open a folder, double-click a file, edit it, **Save**. You can also **Download**,
**Upload here…** and **Delete**. It shows text files in the editor; binary files can be downloaded or deleted.

Protections:
- Key and password files are never shown or changed (recognised by name and folder).
- Writing to the flash, and deleting anything, asks first.
- Every change first copies the old file to `~/cic-var/workbench-backup` in WSL.
- If a file arrives incomplete (disk full), the old one is put back.
- Links are refused, so a rule cannot be bypassed by another path, and devices are never written.
- Files up to 4 MB can be opened.

### Tools…
**Shell** runs one command on the unit and shows the output (about 200 characters, no interactive programs, `cd` does not
carry over to the next command). It is a full root shell on the emulated unit and will show anything you ask for,
including key files.

**Health** (press **Refresh**) shows:
- resets and reboots since the start (more than 0 means something on the unit crashed or restarted)
- free memory
- crash dump files (`.core`) and reset logs
- the running processes

Free disk space is not shown: the unit has no tool for it.

**Debug** shows where the unit's processor spends its time (useful when it hangs), and opens or closes QEMU's gdb stub
on a socket only your WSL user can open (`target remote <path>` in gdb there). The same from a terminal: `cic ctl where`, `cic ctl gdb on|off`.

**Phone** works the two kinds of phone a unit can have:
- The **simulated phone** of a unit coded for a Combox: call the car, hang up, play and pause music (also a file of yours).
  Pair it once on the unit's screen, then answer and dial there. It needs the Combox image (`cic image build`).
- The **Wi-Fi and Bluetooth stick** (TP-Link Archer T2UB Nano) with your real phone: give it to the unit with **USB…**,
  switch Wi-Fi and Bluetooth on in the unit's Status app, then **Make Bluetooth visible** and confirm the code on the
  unit's screen. The tab also shows what runs and the Wi-Fi's name and password. See
  [Wi-Fi and Bluetooth](../docs/wifi-bluetooth.md).

### Routes
A route is a recorded series of key presses, useful for getting back to the screen you are working on.
Type a name, press **● Record**, press the keys, press **■ Save**. **▶ Play** repeats them with the same pauses (at most
5 seconds each). A route plays from whatever screen is showing, so start it with `MENU`.

## Settings

Copy `workbench/local.example.json` to `workbench/local.json` (it stays on your computer).

| Setting | Meaning | Default |
|---|---|---|
| `distro` | WSL distribution | `Ubuntu` |
| `unit` | name of the emulated unit | `car` |
| `profile` | firmware it runs | `f13-us` |
| `apps` | switch on upstream's app platform | `false` |
| `runDir` | start the emulator from another checkout, such as one inside WSL | this repository |
| `logs` | guest files to follow, `{"name": "/path/on/unit.log"}` | none |
| `tasks` | buttons, `{"name": "command run in WSL"}` | none |

Example:

```json
{ "unit": "car", "apps": true,
  "logs": { "mine": "/mnt/hbuser/mine.log" },
  "tasks": { "Build": "make -C ~/myplugin" } }
```

## How it works

```
Windows   CIC Workbench (C#, WPF)
             |  HTTP on 127.0.0.1 with a secret token made at each start
WSL       agent (Python, standard library only)
             |  the emulator's control socket and the unit's FTP server
          QEMU running the CIC
```

The agent uses only what upstream already offers, so upstream updates keep working.

## Staying up to date with upstream

    bash workbench/sync-upstream.sh

`main` mirrors upstream. The Workbench lives on `workbench`, the default branch. The script updates `main`, merges it into
`workbench` and runs the tests. Outside `workbench/` and `.github/`, this fork also changes a few emulator files: Linux
support, [a real USB device and CarPlay's picture](../README.md#a-real-usb-device-and-carplays-picture), USB plug and pull
while running, the debug commands, two drawing fixes (the display driver honours the plane mask on fills without blend;
QEMU patch 0040 keeps a faded fill from turning the screen see-through) and `qemu/build.sh` on paths with spaces.
Rebuild after updating: `cic qemu build` and `cic image build`.

## Firmware and license

This fork adds no firmware and no car data. It carries along the example firmware profile that upstream ships.

License: [PolyForm Noncommercial 1.0.0](../LICENSE.md), the same as upstream. Not affiliated with or endorsed by BMW.
