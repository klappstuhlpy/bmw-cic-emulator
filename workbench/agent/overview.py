"""What is installed on the emulated unit, and one zip of what helps to debug it.  Reads only, over the unit's FTP server.

There is no register of installed plugins: the list is what the installers leave on the disks.  Removing a plugin is left to
its own stick (run it again with "Install stick")."""
import json
import os
import re
import time
import zipfile

import paths  # noqa: F401  (puts car/installer on sys.path)
from install import tail

PLUGINS = '/mnt/EFS_RO/Hmi/data/ro/Plugins'     # HmiMain loads every folder with a manifest at boot
# (name, folder or file that shows it is there, version file or None)
INSTALLS = (
    ('CarPlay (cpl)', '/mnt/hbdebug/cpl', None),
    ('CIC to NBT volume popup', '/mnt/hbdebug/ctl', '/mnt/hbdebug/ctl/version'),
    ('Boot screen plugin', '/mnt/hbuser/bootscreen', None),
    ('App platform', '/mnt/hbuser/cicapps', None),
)
# guest files that go into the bundle when they are there
GUEST_LOGS = ('/dev/shmem/qsm501.log', '/dev/shmem/volume.log', '/dev/shmem/stick.log', '/dev/shmem/rootvol.log', '/mnt/hbdebug/ctl/boot.txt')


def size_of(ftp, stage, path):
    """size of a guest file, None when there is none; False for a folder"""
    folder, name = path.rsplit('/', 1)
    for kind, size, entry in stage.ls(ftp, folder):
        if entry == name:
            return size if kind == '-' else False
    return None


def plugins(ftp, stage):
    """the text of the Plugins tab"""
    lines = ['Plugins the iDrive loads (%s):' % PLUGINS]
    stock = ('A4AApp', 'PIM', 'TerminalUIApp')          # what a clean f25 unit has
    for kind, _, name in sorted(stage.ls(ftp, PLUGINS), key=lambda e: e[2]):
        if kind != 'd':
            continue
        files = stage.ls(ftp, '%s/%s' % (PLUGINS, name))
        names = [n for k, _, n in files if k == '-']
        manifests = [n for n in names if n.endswith('.manifest')]
        found = []
        for m in manifests[:5]:
            data, _ = tail(ftp, '%s/%s/%s' % (PLUGINS, name, m), 0)
            found += re.findall(r'<name>([^<]{1,80})</name>', data.decode('utf-8', 'replace'))[:1]
        lines.append('  %-8s %s%s   [%s]' % (name, 'stock: ' if name in stock else 'added: ', ', '.join(found) or ('no manifest: not loaded' if not manifests else '?'), ' '.join(sorted(names))))
    lines += ['', 'Installed by a stick:']
    some = False
    for label, path, version in INSTALLS:
        if size_of(ftp, stage, path) is None:
            continue
        some = True
        text = ''
        if version and size_of(ftp, stage, version) is not None:
            data, _ = tail(ftp, version, 0)
            text = ' version ' + data.decode('utf-8', 'replace').strip()[:40]
        lines.append('  %s%s   (%s)' % (label, text, path))
    if not some:
        lines.append('  nothing of the known plugins')
    lines += ['', "To remove one, run its own stick again with \"Install stick\" (its uninstall option)."]
    return '\n'.join(lines)


def bundle(folder, unit, texts, local_files, ftp, stage):
    """a zip in `folder`: texts {name: str or bytes}, PC files that exist, and the guest logs.  It can hold private data
    (coding, paired phones in logs): it stays on this PC"""
    os.makedirs(folder, exist_ok=True)
    path = os.path.join(folder, '%s-%s.zip' % (unit, time.strftime('%Y%m%d-%H%M%S')))
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED) as z:
        for name, data in texts.items():
            z.writestr(name, data if isinstance(data, (str, bytes)) else json.dumps(data, indent=1))
        for f in local_files:
            if os.path.isfile(f):
                with open(f, 'rb') as src:
                    src.seek(max(os.path.getsize(f) - (2 << 20), 0))       # the end of a long log
                    z.writestr('pc/' + os.path.basename(f), src.read())
        for guest in GUEST_LOGS:
            if ftp is None:
                break
            try:
                size = size_of(ftp, stage, guest)
                if size is None or size is False:
                    continue
                data, usable = tail(ftp, guest, size)
                if data:
                    z.writestr('unit' + guest, data)
                if not usable:
                    break
            except (OSError, EOFError):
                break
    return path
