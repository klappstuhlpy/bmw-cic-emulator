# Coding the CIC

Coding is the CIC's configuration: which menus, options and equipment it shows and expects. `cic car coding` reads it by feature name
and changes it, on your car or on an emulated unit. No firmware is flashed.

## Setup

For a car you need Python 3.12+, the OBD-to-ENET cable, the ignition on, and the unit's FTP and telnet login. No Docker, QNX SDK or ssh.

```sh
python3 -m venv .venv && .venv/bin/pip install -e . && . .venv/bin/activate
cp car/tools/cic.env.example car/tools/cic.env      # fill in CIC_USER and CIC_PASS
```

Every command needs `--target`: `car`, or `emu:NAME` for a running emulated unit (`cic unit list`).

## Interactive session

```sh
cic car coding --target car
```

| Key | Does |
|---|---|
| type | search by name |
| ↑ ↓, Page Up/Down | move |
| Tab | next block (HMI, ExBox, Audio_System, ...) |
| Enter | show the settings of a feature; Enter again chooses one |
| Ctrl+S | show your changes; Enter goes on to save them |
| Esc | back, clear the search, or leave |
| Ctrl+C | leave without saving |

## Read

```sh
cic car coding read --target car                          # everything
cic car coding read --target car night beam               # names containing "night" or "beam"
cic car coding read --target car --block Audio_System     # one block
cic car coding read --target car --save private/my-coding # also keep the raw files (private/ is gitignored)
cic car coding read --target car --vs private/my-coding   # only what differs from those files
```

## Set

```sh
cic car coding set --target car HIGH_BEAM_ASSISTANT=aktiv
cic car coding set --target car NIGHTVISION_1=1 COUNTRY=ece     # several at once, by number or by name
```

The names are BMW's own, in German: `aktiv` is on, `nicht_aktiv` is off. A wrong value is refused and the possible ones are listed.

Saving shows the changes, asks, backs up all six coding files on your computer, writes only the bytes that change, and reads them back.
**Restart the CIC to see a change:** it reads its coding only when it starts.

## Go back

Backups are in `private/coding-backups/<time>/` (car) and `var/runs/coding-backups/<time>/` (emulated units). Compare with one, then set
the old values again:

```sh
cic car coding read --target car --vs private/coding-backups/<time>
cic car coding set --target car FEATURE=OLD_VALUE ...
```

## Try it on the emulator

The emulator needs Docker and the QNX SDK: [getting-started.md](getting-started.md).

```sh
cic run lab                         # "lab" is a name of your choice, created when new
cic car coding --target emu:lab     # in another terminal, once the menu is up
```

Quit the unit (F12) and run it again to see the change; `--fresh` resets it. To use your own car's coding, import the car as a profile
([firmware.md](firmware.md)).

## Limits

- Only the CIC: other control units keep their own coding.
- 642 features are known. 13 are longer than one byte (`MODELL`, `DIM_CURVE_*`, `TEMP_THRESHOLD*`, ...) and cannot be set.
- BMW's coding signature on the unit is not updated. The CIC does not check it.

## When it does not work

| Message | What to do |
|---|---|
| `no FTP connection` | check the cable and the ignition. On a Mac, allow your terminal under System Settings, Privacy & Security, Local Network |
| `telnet: no login` | telnet starts some time after the HMI menu: wait and try again. Reading works without it |
| `Writing the coding did not finish` | some bytes may have changed: look with `read` before you restart the unit |

How coding is stored and written: [research/CODING-WRITE-PATH.md](research/CODING-WRITE-PATH.md).
