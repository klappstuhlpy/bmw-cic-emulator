"""Run a plugin's USB stick folder on the running EMULATED unit, as the car runs a stick.

On the car, proc_scriptlauncher XOR-decodes the stick's copie_scr.sh and runs it with ksh; the script finds its files under
/fs/usb0 and writes its reports there.  Here the folder is copied to the unit's HDD, /fs/usb0 is linked to the copy and the
decoded script runs from RAM.  A script that restarts the unit really restarts it (features/watchdog.py).  The folder on this
PC is only read, never written."""
import ftplib
import importlib.util
import io
import os
import stat
import subprocess
import time

import paths

from files import Refused, stage

STICK = '/mnt/hbdebug/wbstick'               # the copy on the unit; ours, replaced by every install
MAX_BYTES, MAX_FILES = 200 << 20, 2000       # a stick, not somebody's whole drive
TAIL, REPORT_FILES, REPORT_BYTES = 20000, 20, 100000     # what comes back: a script can write files of any size
BOOT_LOOP = 4                                             # resets after one restart: it will not come back
RUN_LIMIT = 15 * 60                          # s: an installer's menu counts down about a minute, then it writes

# the car's program folders: the console shell has fewer, and stick scripts call chmod, grep, codingtool...
WRAPPER = '''export PATH=$PATH:/bin:/usr/bin:/sbin:/usr/sbin:/proc/boot:/mnt/EFS_RO/bin:/mnt/EFS_RO/usr/bin:/mnt/EFS_RO/opt/bin
chmod -R 755 %s
rm -f /fs/usb0 /dev/shmem/stick.rc
ln -sP %s /fs/usb0
ksh /dev/shmem/copie_scr.sh </dev/null >/dev/shmem/stick.log 2>&1
echo $? >/dev/shmem/stick.rc
''' % (STICK, STICK)


def decode(data):
    spec = importlib.util.spec_from_file_location('cic_encode', os.path.join(paths.CAR_USB, 'encode.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.transform(data)


def linux_path(folder):
    """a Windows folder as WSL sees it"""
    if os.path.isdir(folder):
        return folder
    return subprocess.run(['wslpath', '-u', folder], capture_output=True, text=True).stdout.strip()


def read_file(root, path, limit):
    """the bytes of a plain file under `root`, at most limit + 1.  A stick may come from a stranger: a link in it must not carry
    files of this PC into the unit"""
    plain(root, path, stat.S_ISREG)
    with os.fdopen(os.open(path, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0)), 'rb') as f:
        return f.read(limit + 1)


def plain(root, path, kind):
    """refuses links (and Windows junctions, which WSL shows as links), devices and anything that leads out of the folder"""
    if not kind(os.lstat(path).st_mode) or os.path.realpath(path) != os.path.join(root, os.path.relpath(path, root)):
        raise Refused(400, 'folder: %s is a link or not a plain file or folder' % os.path.relpath(path, root))


def read_stick(folder):
    """(sub folders, {relative path: content}, decoded script); Refused when the car would not run this folder"""
    root = linux_path(folder) if isinstance(folder, str) and folder else ''
    if not os.path.isdir(root):
        raise Refused(400, 'folder: not found (a drive WSL has not mounted? copy the stick to a folder on C:)')
    root = os.path.realpath(root)
    if not os.path.lexists(os.path.join(root, 'copie_scr.sh')):
        raise Refused(400, 'no copie_scr.sh in this folder: choose the folder that is the top of the stick')
    dirs, files, total = [], {}, 0
    for base, sub, names in os.walk(root):
        sub[:] = sorted(d for d in sub if d != 'System Volume Information')
        rel = os.path.relpath(base, root).replace(os.sep, '/')
        rel = '' if rel == '.' else rel + '/'
        for d in sub:
            plain(root, os.path.join(base, d), stat.S_ISDIR)
            dirs.append(rel + d)
        for n in sorted(names):
            data = read_file(root, os.path.join(base, n), MAX_BYTES - total)
            files[rel + n] = data
            total += len(data)
            if total > MAX_BYTES or len(files) > MAX_FILES:
                raise Refused(400, 'folder: more than %d MB or %d files, this is not a stick' % (MAX_BYTES >> 20, MAX_FILES))
    script = decode(files['copie_scr.sh'])
    if not script.startswith(b'#'):
        raise Refused(400, 'copie_scr.sh is not encoded: the car would not run it (car/usb/encode.py encodes it)')
    return dirs, files, script


class TooLong(Exception):
    pass


def tail(ftp, path, size):
    """(at most the last TAIL bytes of a guest file, whether the connection is still usable).  Cut during the transfer: a file
    that is longer than its listing said ends it"""
    got = bytearray()

    def take(block):
        got.extend(block)
        if len(got) > TAIL:
            raise TooLong
    try:
        ftp.retrbinary('RETR ' + path, take, rest=max(size - TAIL, 0) or None)
    except TooLong:
        return bytes(got[:TAIL]), False
    except ftplib.error_perm:
        pass
    return bytes(got), True


class Install:
    """one run.  `sh` runs a guest command, `open_ftp` as in Files, `unit` gives (reboots, ready) of the running unit,
    `say` takes one line of progress"""
    def __init__(self, folder, sh, open_ftp, unit, say, pause=time.sleep):
        self.dirs, self.files, self.script = read_stick(folder)
        self.sh, self.open_ftp, self.unit, self.say, self.pause = sh, open_ftp, unit, say, pause
        self.phase = 'copying'

    def run(self):
        """True when the script ended with exit code 0, or restarted the unit and the unit came back"""
        if 'REAL-YES' in self.sh('[ -e /fs/usb0 ] && [ ! -L /fs/usb0 ] && echo REAL-""YES'):
            raise Refused(409, 'a real stick is mounted in the unit: return it to Windows first')
        self.sh('rm -r %s 2>/dev/null; /bin/mkdir %s' % (STICK, STICK))
        self.copy()
        self.phase = 'running'
        self.say('running copie_scr.sh; a menu on the unit is steered with the knob buttons')
        before = self.unit()[0]
        self.sh('ksh /dev/shmem/wbstick.sh </dev/null >/dev/null 2>&1 & echo started')
        code = self.wait(before)
        if code is None:
            return self.after_reboot(before)
        self.report(['/dev/shmem/stick.log'])
        self.sh('rm -f /fs/usb0; sync')
        self.say('the script ended with exit code %s%s' % (code, '' if code == '0' else ': FAILED'))
        return code == '0'

    def copy(self):
        ftp = self.open_ftp()
        try:
            for d in self.dirs:
                ftp.mkd('%s/%s' % (STICK, d))
            for i, (rel, data) in enumerate(self.files.items(), 1):
                self.say('copying %d/%d %s' % (i, len(self.files), rel))
                ftp.storbinary('STOR %s/%s' % (STICK, rel), io.BytesIO(data))
            for name, data in (('copie_scr.sh', self.script), ('wbstick.sh', WRAPPER.encode())):
                ftp.storbinary('STOR /dev/shmem/' + name, io.BytesIO(data))
        finally:
            ftp.close()

    def wait(self, reboots):
        """the script's exit code, None when the unit restarted"""
        end = time.time() + RUN_LIMIT
        while time.time() < end:
            self.pause(3)
            if self.unit()[0] > reboots:
                return None
            try:
                words = self.sh('cat /dev/shmem/stick.rc 2>/dev/null; echo END').split()
            except Refused:                  # a unit on its way down does not answer
                continue
            if words and words[0].isdigit():
                return words[0]
        raise Refused(409, 'the script did not end within %d min (it may still run)' % (RUN_LIMIT // 60))

    def after_reboot(self, before):
        self.phase = 'restarting'
        self.say('the script restarted the unit: waiting for it to come back')
        end = time.time() + 10 * 60
        while True:
            resets, ready = self.unit()
            if ready:
                break
            if resets <= before:
                raise Refused(409, 'the unit was stopped while it restarted')
            if resets >= before + BOOT_LOOP:
                raise Refused(409, 'boot loop: the unit reset itself %d times since the script restarted it. What was installed probably '
                                   'breaks the boot; see the emulator log, and use another unit or remove it' % (resets - before))
            if time.time() > end:
                raise Refused(409, 'the unit did not come back within 10 min: see the console log')
            self.pause(5)
        self.say('the unit is ready again')
        for _ in range(30):                  # its network comes up a while after the menu
            try:
                self.report([])
                break
            except (OSError, EOFError, SystemExit):
                self.pause(5)
        return True

    def report(self, outputs):
        """what the script wrote: `outputs` and the new or changed text files on the stick"""
        ftp = self.open_ftp()
        try:
            ram = {name: size for kind, size, name in stage.ls(ftp, '/dev/shmem') if kind == '-'} if outputs else {}
            wrote = [(path, ram[path.rsplit('/', 1)[1]]) for path in outputs if path.rsplit('/', 1)[1] in ram]
            for name, size in stage.ls_tree(ftp, STICK, odd=[]):
                sent = self.files.get(name)
                if name.lower().endswith(('.txt', '.log')) and (sent is None or len(sent) != size):
                    wrote.append(('%s/%s' % (STICK, name), size))
            total = 0
            for i, (path, size) in enumerate(wrote):
                if i == REPORT_FILES or total >= REPORT_BYTES:
                    self.say('(%d more files not shown: see Files on the unit, %s)' % (len(wrote) - i, STICK))
                    break
                data, usable = tail(ftp, path, size)
                total += len(data)
                if data.strip():
                    self.say('---- %s ----\n%s' % (path.replace(STICK + '/', '').replace('/dev/shmem/', ''), data.decode('utf-8', 'replace').rstrip()))
                if not usable:
                    ftp.close()
                    ftp = self.open_ftp()
        finally:
            ftp.close()
