"""The emulator's control socket as HTTP on 127.0.0.1 for the Windows app.  Stdlib only; runs in WSL.

Uses only upstream's public surface: cic.control.Client (the socket protocol) and `python -m cic run`."""
import argparse
import contextlib
import ftplib
import glob
import json
import os
import re
import secrets
import signal
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import paths
from cic import control
from cic.keys import KEY_NAMES

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from files import Files, Refused, splash as files_splash  # noqa: E402
import stick  # noqa: E402
from install import Install  # noqa: E402
import overview  # noqa: E402


TAIL = 65536            # how much of a log the first read takes


def running(var, name):
    """whether a session of this unit has its control socket under `var` (control.locate knows only our own)"""
    for sock in glob.glob(os.path.join(var, 'ctl', glob.escape(name) + '-*.sock')):
        m = re.fullmatch(re.escape(name) + r'-(\d+)\.sock', os.path.basename(sock))
        if m:
            try:
                os.kill(int(m.group(1)), 0)
                return True
            except OSError:
                pass
    return False


def alive(pid):
    """still running: a zombie is not"""
    try:
        with open('/proc/%d/stat' % pid) as f:
            return f.read().rsplit(')', 1)[1].split()[0] != 'Z'
    except OSError:
        return False


def family(pid):
    """pid and everything it started (QEMU, relays), also what left its process group"""
    children = {}
    for stat in glob.glob('/proc/[0-9]*/stat'):
        try:
            with open(stat) as f:
                parent = int(f.read().rsplit(')', 1)[1].split()[1])
        except OSError:
            continue
        children.setdefault(parent, []).append(int(stat.split('/')[2]))
    found = [pid]
    for p in found:                                       # grows while it is walked
        found += children.get(p, [])
    return found


class Job(threading.Thread):
    """work of our own that shows as a task: poll() and label, as status() reads them"""
    def __init__(self, work, say):
        super().__init__(daemon=True)
        self.work, self.say, self.code = work, say, None
        self.start()

    @property
    def label(self):
        return 'install plugin, restarting the unit' if self.work.phase == 'restarting' else 'install plugin'

    def run(self):
        try:
            self.code = 0 if self.work.run() else 1
        except (Exception, SystemExit) as e:          # FTP, the console, the folder: whatever it is, it is shown
            self.say('FAILED: %s' % e)
            self.code = 1

    def poll(self):
        return self.code


class Agent:
    def __init__(self, unit, start_cmd, run_dir, home=None, more_vars=()):
        self.unit, self.start_cmd, self.run_dir = unit, start_cmd, run_dir
        # home: the var whose units are always listed; more_vars: globs of other var folders, listed while running
        self.home, self.more_vars = home or paths.VAR, more_vars
        self.proc = None                                  # the `cic run` we started, until its socket appears
        self.kills = 0                                    # force stops so far
        self.lock = threading.Lock()                      # one start/stop at a time
        self.logs_files = {}                              # name -> guest path, from the command line only
        self.guest_logs, self.guest_thread = {}, None     # what the guest files gained, not sent yet; the FTP reader
        self.stick_ready, self.given = False, set()       # USB devices given to the unit: stick.py runs the car's software for them
        self.stick_lock, self.stick_at, self.stick_error = threading.Lock(), 0, ''

        self.tasks, self.task = {}, None                  # name -> shell command (command line only); (name, process)

    def client(self):
        try:
            return control.Client.for_unit(self.unit)
        except SystemExit:
            raise Refused(503, 'the emulator is not running')

    def send(self, line, timeout=60):
        try:
            r = self.client().send(line, timeout)
        except OSError as e:
            raise Refused(503, 'the emulator does not answer: %s' % e)
        if r.startswith('ERR') or not r:
            raise Refused(409, r or 'no reply from the emulator')
        return r

    def press(self, line):
        """input: the server acts at once but answers after its pauses, so only an immediate ERR is waited for"""
        try:
            self.send(line, 0.1)
        except Refused as e:
            if not isinstance(e.__context__, TimeoutError):
                raise

    def sh(self, cmd):
        try:
            return self.client().send('sh ' + cmd, 90)
        except OSError as e:
            raise Refused(503, 'the emulator does not answer: %s' % e)

    def shell(self, body):
        """one guest command, in its own shell without input: a syntax error or a waiting command cannot wedge the console"""
        cmd = body.get('cmd')
        ok = isinstance(cmd, str) and cmd.strip() and cmd.isascii() and cmd.isprintable()
        line = "ksh -c '%s' </dev/null" % cmd.replace("'", "'\\''") if ok else ''
        if not ok or len(line) > 220:      # the console takes ~255 and the end marker needs its share; a cut line waits for its quote
            raise Refused(400, 'cmd: one line of ASCII, at most 200 characters (a quote counts as four)')
        return {'output': self.sh(line)}

    def health(self, body):
        """on request only: every look types on the unit's console.  No free disk space: the guest has no df."""
        try:
            run = json.loads(self.send('status', 30))
        except ValueError:
            raise Refused(503, 'the emulator does not answer')
        mem = re.search(r'FreeMem:(\S+)', self.sh('pidin info'))
        debug = self.sh('ls -l /mnt/hbdebug /mnt/hbdebug/core')
        return {'resets': run.get('resets', 0), 'reboots': len(run.get('reboots') or []), 'free_mem': mem.group(1) if mem else '?',
                'processes': self.sh('pidin -f aN').replace('\r', '').rstrip(),
                'dumps': [l.strip() for l in debug.splitlines() if l.strip().endswith('.core') or 'PidinRESET' in l]}

    def units(self):
        """every unit of the home folder, and the running ones of other var folders (test copies)"""
        out, seen = [], set()
        others = sorted(v for pattern in self.more_vars for v in glob.glob(pattern))
        for var in [self.home] + others:
            foreign = os.path.realpath(var) != os.path.realpath(self.home)
            units = os.path.join(var, 'units')
            for name in sorted(os.listdir(units)) if os.path.isdir(units) else []:
                try:
                    with open(os.path.join(units, name, 'unit.json')) as f:
                        profile = json.load(f).get('profile') or paths.DEFAULT_PROFILE
                except (OSError, ValueError):
                    continue
                live = running(var, name)
                if name in seen or (foreign and not live):
                    continue
                seen.add(name)
                out.append({'name': name, 'profile': profile, 'running': live, 'var': var if foreign else ''})
        return {'units': out}

    def status(self):
        s = {'state': 'stopped', 'unit': self.unit, 'hmi_ready': False}
        if os.path.exists(self.no_combox()):
            s['combox'] = False                            # the choice for the next start
        if self.start_apps() is not None:
            s['start_apps'] = self.start_apps()
        code = self.proc.poll() if self.proc else None
        try:
            run = json.loads(self.send('status', 30))
            s['hmi_ready'] = bool(run.get('hmi_ready'))
            s['state'] = 'running'
            if run.get('apps'):
                s['apps'] = True
            up = self.uptime()
            if up is not None:
                s['uptime'] = up
            port = (run.get('aa') or {}).get('audio_port')
            if port:
                s['audio'] = port                          # audiosink.py: the unit's sound, for the app
            if not s['hmi_ready']:
                self.stick_ready = False                   # (re)booting: what was in RAM is gone
            elif self.given and not self.stick_ready and time.time() > self.stick_at:
                self.stick_at = time.time() + 20           # a failed try (network still coming up) is repeated
                threading.Thread(target=self.stick_start, daemon=True).start()
            if self.stick_error:
                s['note'] = self.stick_error
        except (Refused, ValueError) as e:
            session = not (isinstance(e, Refused) and isinstance(e.__context__, SystemExit))
            if self.proc and code is None and not session:
                s['state'] = 'starting'
            elif session:
                s['state'] = 'hung'                        # there is a session, it does not answer: can be stopped
            elif code:
                s['error'] = self.log_tail()
        if self.task:
            done = self.task[1].poll()
            s['task'] = {'name': getattr(self.task[1], 'label', self.task[0]), 'state': 'running' if done is None else 'ok' if done == 0 else 'failed'}
        return s

    def stick_start(self):
        """'' or why the unit cannot run a stick"""
        with self.stick_lock:
            try:
                if not self.stick_ready:
                    if stick.setup(self.unit_meta().get('profile') or paths.DEFAULT_PROFILE, self.sh, self.open_ftp):
                        stick.replug(sorted(self.given), lambda line: self.send(line, 30), time.sleep)
                self.stick_ready, self.stick_error = True, ''
            except Exception as e:                           # FTP, the console, the flash: whatever it is, it is shown
                self.stick_error = 'USB stick: %s (its menu will not appear)' % e
            return self.stick_error

    def unit_meta(self):
        try:
            with open(os.path.join(paths.VAR, 'units', self.unit, 'unit.json')) as f:
                return json.load(f)
        except (OSError, ValueError):
            return {}

    def uptime(self):
        """seconds since the unit's session began (unit.json), None for a unit without its own disks"""
        start = self.unit_meta().get('session_start')
        return max(int(time.time() - start), 0) if isinstance(start, (int, float)) else None

    def connect(self, body):
        """the running unit's ports on 127.0.0.1.  Never the password: it stays in target.env"""
        try:
            run = json.loads(self.send('status', 30))
        except ValueError:
            raise Refused(503, 'the emulator does not answer')
        ports = run.get('ports') or {}
        env_file, env = os.path.join(paths.VAR, 'units', self.unit, 'target.env'), {}
        try:
            with open(env_file) as f:
                env = dict(l.rstrip('\n').split('=', 1) for l in f if '=' in l and not l.startswith(('#', 'CIC_PASS')))
        except OSError:
            env_file = ''
        ssh = ''
        if run.get('apps') and env.get('CIC_SSH_KEY') and ports.get('ssh'):
            ssh = 'ssh -i %s -o IdentitiesOnly=yes -o UserKnownHostsFile=%s -p %d root@127.0.0.1' % (env['CIC_SSH_KEY'], env.get('CIC_KNOWN_HOSTS'), ports['ssh'])
        return {'ports': ports, 'ssh': ssh, 'env': env_file}

    def coding(self, files, body):
        return files.coding(self.unit_meta().get('profile') or paths.DEFAULT_PROFILE)

    def splash(self):
        return files_splash(self.unit_meta().get('profile') or paths.DEFAULT_PROFILE)

    def reset(self, body):
        """IOC reset: the unit reboots, its disks keep their state.  The server answers only when the menu is back"""
        self.press('reset')

    def phone(self, body):
        """the Combox's simulated phone (emulator/combox_bt.py): '' = what it has seen"""
        what, number, song = body.get('what', ''), body.get('number'), body.get('file')
        if what not in ('', 'ring', 'hangup', 'play', 'pause'):
            raise Refused(400, 'what: ring, hangup, play, pause or empty')
        line = what
        if what == 'ring':
            if not (isinstance(number, str) and re.fullmatch(r'\+?[0-9*#]{1,24}', number)):
                raise Refused(400, 'number: digits, with + in front if you like')
            line = 'ring ' + number
        elif what == 'play' and song:
            if not (isinstance(song, str) and song.isprintable()):
                raise Refused(400, 'file: a path')
            drive = re.fullmatch(r'([A-Za-z]):\\(.*)', song)            # picked in Windows, read in WSL
            line = 'play ' + ('/mnt/%s/%s' % (drive.group(1).lower(), drive.group(2).replace('\\', '/')) if drive else song)
        return {'events': self.send(('phone ' + line).strip(), 60)}

    def wireless(self, body):
        """the CIC's own Wi-Fi and Bluetooth on the USB stick (car/wifi, car/bluetooth): what runs, make it visible, the network's name"""
        what = body.get('what', 'status')
        if what == 'status':
            runs = [l.strip() for l in self.sh('pidin -f aN').splitlines() if 'cicwlan' in l or 'cicbt' in l]      # the guest has no grep
            counters = self.sh('cat /dev/shmem/cicwlan.status 2>/dev/null').replace('\r', '').strip()
            return {'text': '\n'.join(runs + [counters]).strip() or 'neither Wi-Fi nor Bluetooth runs (Status app on the unit)'}
        if what == 'visible':
            r = self.sh('slay -f -s usr1 cicbt; echo slay-$?').replace('\r', '')
            if 'slay-1' not in r:                                 # slay answers with the number of processes it signalled
                raise Refused(409, 'Bluetooth does not run: give the stick to the unit, then switch Bluetooth on in the Status app on its screen')
            return {'text': 'visible for 3 minutes: search for "BMW CIC" on the phone, then confirm the code on the unit\'s screen'}
        if what == 'network':
            return {'text': self.sh('cat /mnt/hbuser/cicapps/apps/wifi/wifi.conf').replace('\r', '').strip()}
        raise Refused(400, 'what: status, visible or network')

    def phone_out(self, body):
        r = self.send('aa disconnect', 30)
        if r.startswith('ERR'):
            raise Refused(409, r[4:])

    def log_tail(self):
        try:
            with open(os.path.join(paths.VAR, 'workbench-run.log'), 'rb') as f:
                f.seek(max(f.seek(0, 2) - 1500, 0))
                return 'the emulator did not start:\n' + '\n'.join(f.read().decode('utf-8', 'replace').splitlines()[-6:])
        except OSError:
            return 'the emulator did not start'

    def run(self, body):
        cmd = self.tasks.get(body.get('task'))
        if not cmd:
            raise Refused(400, 'task: one of ' + ', '.join(self.tasks))
        with self.lock:
            if self.task and self.task[1].poll() is None:
                raise Refused(409, '%s is still running' % self.task[0])
            os.makedirs(paths.VAR, exist_ok=True)
            with open(os.path.join(paths.VAR, 'workbench-task.log'), 'wb') as log:
                self.task = body['task'], subprocess.Popen(['bash', '-c', cmd], cwd=paths.ROOT, env=dict(os.environ, CIC_UNIT=self.unit),
                                                           stdin=subprocess.DEVNULL, stdout=log,
                                                           stderr=log, start_new_session=True)

    def install_log(self):
        return os.path.join(paths.VAR, 'workbench-install-%s.log' % self.unit)

    def unit_boot(self):
        """(resets so far, takes input) of the running unit"""
        try:
            run = json.loads(self.send('status', 30))
        except (Refused, ValueError):
            return 0, False
        return run.get('resets', 0), bool(run.get('hmi_ready'))

    def install(self, body):
        """run a stick folder's copie_scr.sh on the running unit (install.py); progress and result are the 'install' log"""
        with self.lock:
            if self.task and self.task[1].poll() is None:
                raise Refused(409, '%s is still running' % self.task[0])
            if not self.unit_boot()[1]:
                raise Refused(409, 'the unit is not ready')
            os.makedirs(paths.VAR, exist_ok=True)

            def say(line, mode='a'):
                with open(self.install_log(), mode, encoding='utf-8') as f:
                    f.write(line + '\n')

            work = Install(body.get('folder'), self.sh, self.open_ftp, self.unit_boot, say)
            say('install from %s on unit %s' % (body['folder'], self.unit), 'w')
            self.task = 'install plugin', Job(work, say)

    def plugins(self):
        """what is installed, from the unit's disks"""
        ftp = self.open_ftp()
        try:
            import stage
            return {'text': overview.plugins(ftp, stage)}
        finally:
            ftp.close()

    def debug_bundle(self, body):
        """one zip for a problem report.  Each part is taken when the unit can give it: a unit that hangs or loops still gets
        the PC's logs"""
        texts, ftp, stage = {}, None, None

        def part(name, get):
            try:
                texts[name] = get()
            except (Refused, OSError, EOFError, SystemExit, ValueError, ftplib.Error) as e:
                texts[name] = 'not available: %s' % e
        part('status.json', self.status)
        if texts['status.json'].get('hmi_ready'):
            part('screen.png', self.screen)
            part('health.json', lambda: self.health({}))
            part('sloginfo.txt', lambda: self.sh('sloginfo'))
            part('plugins.txt', lambda: self.plugins()['text'])
            try:
                ftp = self.open_ftp()
                import stage
            except (Refused, OSError, EOFError, SystemExit, ftplib.Error):
                pass
        local = [os.path.join(paths.VAR, 'workbench-run.log'), self.install_log(), os.path.join(paths.VAR, 'workbench-task.log')]
        local += sorted(glob.glob(os.path.join(paths.VAR, 'runs', 'run', '*', 'qemu.log')), key=os.path.getmtime)[-1:]
        try:
            path = overview.bundle(os.path.join(paths.VAR, 'debug'), self.unit, texts, local, ftp, stage)
        finally:
            if ftp:
                ftp.close()
        return {'path': path}

    def open_ftp(self):
        """the emulated unit's FTP server (quiet: nothing is typed on its console); never a car's"""
        os.environ['CIC_TARGET'] = 'emu:' + self.unit
        sys.path[:0] = [p for p in (paths.CAR_INSTALLER, paths.CAR_TOOLS) if p not in sys.path]
        import cictarget
        import stage
        tc = cictarget.config()
        if tc.get('CIC_HOST') != '127.0.0.1' or tc.get('CIC_TARGET_KIND') != 'emu':
            raise Refused(409, 'the FTP target is not the emulator')
        return stage.ftp(tc)

    def logs(self, body):
        """what each log gained since the offsets the app sends"""
        offsets = body.get('offsets')
        offsets = offsets if isinstance(offsets, dict) else {}
        seen = lambda name: offsets.get(name) if isinstance(offsets.get(name), int) and offsets[name] >= 0 else None
        out = {}
        try:
            out['console'] = self.console_new(seen('console'))
        except (Refused, OSError, ValueError):
            pass                                          # no unit or a busy one: the build output alone
        build = os.path.join(paths.VAR, 'workbench-task.log')
        if os.path.exists(build):
            out['build'] = local_new(build, seen('build'))
        if os.path.exists(self.install_log()):
            out['install'] = local_new(self.install_log(), seen('install'))
        emulator = os.path.join(paths.VAR, 'workbench-run.log')            # what `cic run` prints, when we started it
        if os.path.exists(emulator):
            out['emulator'] = local_new(emulator, seen('emulator'))
        if self.logs_files and 'console' in out and self.status()['hmi_ready']:      # FTP retries for 20 s while booting
            # FTP can take minutes: it never holds up this reply, its text goes out with a later one
            while self.guest_logs:
                name, got = self.guest_logs.popitem()
                out[name] = got
            if not (self.guest_thread and self.guest_thread.is_alive()):
                offsets = {n: out[n]['offset'] if n in out else seen(n) for n in self.logs_files}
                self.guest_thread = threading.Thread(target=self.read_guest_logs, args=(offsets,), daemon=True)
                self.guest_thread.start()
        return {'sources': out}

    def read_guest_logs(self, offsets):
        try:
            ftp = self.open_ftp()
            try:
                for name, path in self.logs_files.items():
                    self.guest_logs[name] = file_new(ftp, path, offsets[name])
            finally:
                ftp.close()
        except (SystemExit, Refused, OSError, EOFError, ftplib.Error, ValueError):
            pass                                          # still booting, or no ftpd: the console log alone

    def console_new(self, offset):
        size = int(self.send('console-size', 30))
        reset = offset is not None and offset > size
        if offset is None or reset:
            offset = max(size - TAIL, 0)
        text = self.client().send('console-from %d' % offset, 30) if offset < size else ''
        # the reply drops trailing newlines; the offset counts what arrived, so they come with the next read
        return {'text': text, 'offset': offset + len(text), 'reset': reset}

    def screen(self):
        with open(self.send('shot workbench'), 'rb') as f:
            return f.read()

    def no_combox(self):
        """the marker file of "start this unit without the simulated Combox" """
        return os.path.join(paths.VAR, 'workbench-no-combox-' + self.unit)

    def combox(self, body):
        """with or without the simulated Combox, from the next start on; remembered per unit"""
        on = body.get('on')
        if not isinstance(on, bool):
            raise Refused(400, 'on: true or false')
        if on:
            with contextlib.suppress(FileNotFoundError):
                os.remove(self.no_combox())
        else:
            os.makedirs(paths.VAR, exist_ok=True)
            open(self.no_combox(), 'w').close()

    def apps_choice(self):
        return os.path.join(paths.VAR, 'workbench-apps-' + self.unit)

    def start_apps(self):
        """this unit's choice: with the app platform or without; None: as the command line says"""
        try:
            with open(self.apps_choice()) as f:
                return f.read() == '1'
        except OSError:
            return None

    def apps(self, body):
        """with or without the app platform, from the next start on; remembered per unit"""
        on = body.get('on')
        if not isinstance(on, bool):
            raise Refused(400, 'on: true or false')
        os.makedirs(paths.VAR, exist_ok=True)
        with open(self.apps_choice(), 'w') as f:
            f.write('1' if on else '0')

    def start(self, body):
        usb = body.get('usb')
        if usb is not None and not (isinstance(usb, str) and re.fullmatch('[0-9a-f]{4}:[0-9a-f]{4}(,[0-9a-f]{4}:[0-9a-f]{4}){0,5}', usb)):
            raise Refused(400, 'usb: vid:pid in hex')
        if os.path.realpath(paths.VAR) != os.path.realpath(self.home):
            raise Refused(409, 'this unit belongs to another folder (%s): start it from there' % paths.VAR)
        with self.lock:
            if self.status()['state'] != 'stopped':
                raise Refused(409, 'the unit is already running')
            os.makedirs(paths.VAR, exist_ok=True)
            env = dict(os.environ, PYTHONPATH=os.path.join(self.run_dir, 'emulator'), **({'CIC_USB': usb} if usb else {}))
            if os.path.exists(self.no_combox()):
                env['CIC_COMBOX'] = '0'                       # emulator/cic/features/combox.py
            cmd, apps = self.start_cmd, self.start_apps()
            if apps is not None:
                cmd = [c for c in cmd if c != '--enable-apps'] + (['--enable-apps'] if apps else [])
            with open(os.path.join(paths.VAR, 'workbench-run.log'), 'ab') as log:
                # own session: the emulator keeps running when the app and this agent close
                self.proc = subprocess.Popen(cmd, cwd=self.run_dir, stdin=subprocess.DEVNULL, stdout=log, stderr=log,
                                             env=env, start_new_session=True)
            self.given, self.stick_ready, self.stick_error, self.stick_at = set(usb.split(',') if usb else []), False, '', 0

    def debug(self, body):
        what = body.get('what')
        if what not in ('where', 'gdb on', 'gdb off', 'rootvol on', 'rootvol off', 'rootvol show'):
            raise Refused(400, 'what: where, gdb on, gdb off, rootvol on, rootvol off or rootvol show')
        r = self.send(what, 90)
        if r.startswith('ERR'):
            raise Refused(409, r[4:])
        return {'output': r}

    def usb(self, body):
        action, ident = body.get('action'), body.get('id')
        if action not in ('add', 'del') or not (isinstance(ident, str) and re.fullmatch('[0-9a-f]{4}:[0-9a-f]{4}', ident)):
            raise Refused(400, 'usb: action add or del, id vid:pid in hex')
        if action == 'add':
            try:                                             # before the device: its insertion is what starts the stick
                run = json.loads(self.send('status', 30))
            except ValueError:
                run = {}
            if run.get('hmi_ready'):
                self.stick_start()                           # a failure does not stop the device: status() says why
        r = self.send('usb %s %s' % (action, ident), 30)
        if r.startswith('ERR'):
            raise Refused(409, r[4:])
        (self.given.add if action == 'add' else self.given.discard)(ident)

    def stop(self, body):
        """sync first: an emulator stopped with unwritten guest data truncates files"""
        with self.lock:
            kills = self.kills
            if body.get('force') is not True:
                try:
                    done = self.client().send('sh sync; echo sync-$?', 90)      # a hung guest returns no marker, not an error
                except OSError:
                    done = ''
                if 'sync-0' not in done or done.startswith('ERR'):
                    if self.kills != kills:
                        return                            # force stopped while we waited
                    raise Refused(409, 'sync failed, the unit was not stopped')
            self.send('quit', 30)

    def session_pids(self):
        """the unit's emulator processes: who owns its control socket, and the one we started that has none yet"""
        pids = {self.proc.pid} if self.proc and self.proc.poll() is None else set()
        for sock in glob.glob(os.path.join(paths.CTL, glob.escape(self.unit) + '-*.sock')):
            m = re.fullmatch(re.escape(self.unit) + r'-(\d+)\.sock', os.path.basename(sock))
            try:
                with open('/proc/%s/cmdline' % m.group(1), 'rb') as f:
                    if b'cic' in f.read() and alive(int(m.group(1))):      # a stale socket's pid may be anybody's by now
                        pids.add(int(m.group(1)))
            except (AttributeError, OSError):
                pass
        return pids - {os.getpid()}

    def kill(self, body):
        """force stop: ends the emulator's processes without asking the guest, so a stuck unit cannot hold it up.  Nothing is synced.
        No lock: stop() holds it while it waits for the guest"""
        roots = self.session_pids()
        if not roots:
            raise Refused(409, 'the unit is not running')
        tree = [p for root in roots for p in family(root)]

        def send(pids, sig):
            for p in pids:
                try:
                    os.kill(p, sig)
                except OSError:
                    pass

        self.kills += 1
        send(roots, signal.SIGTERM)                       # `cic run` then stops QEMU and releases the unit itself
        end = time.time() + 5
        while time.time() < end and any(map(alive, tree)):
            time.sleep(0.2)
        send(filter(alive, tree), signal.SIGKILL)
        for sock in glob.glob(os.path.join(paths.CTL, glob.escape(self.unit) + '-*.sock')):
            m = re.fullmatch(re.escape(self.unit) + r'-(\d+)\.sock', os.path.basename(sock))
            if m and int(m.group(1)) in roots:
                try:
                    os.unlink(sock)
                except OSError:
                    pass
        if self.proc:
            self.proc.wait(5)
            self.proc = None                              # its exit code is our doing, not a failed start

    def key(self, body):
        self.press('key ' + _name(body))

    def hold(self, body):
        secs = body.get('secs')
        if not isinstance(secs, (int, float)) or not 0 < secs <= 10:
            raise Refused(400, 'secs: 0 to 10')
        self.press('hold %s %s' % (_name(body), secs))

    def button(self, body):
        """steering wheel and favourite buttons: held `secs`, so like a key answered before the server is done"""
        name, secs = body.get('name'), body.get('secs', 0.2)
        if not (isinstance(name, str) and re.fullmatch('voice|phone|fav[1-8]', name)):
            raise Refused(400, 'name: voice, phone or fav1..fav8')
        if not isinstance(secs, (int, float)) or not 0 < secs <= 10:
            raise Refused(400, 'secs: 0 to 10')
        self.press('button %s %s' % (name, secs))

    def volume(self, body):
        if isinstance(body.get('mute'), bool):
            self.press('volume mute%d' % body['mute'])
            return
        n = body.get('n')
        if not isinstance(n, int) or not 0 < abs(n) <= 20:
            raise Refused(400, 'n: 1 to 20 steps, negative is quieter')
        self.press('volume %d' % n)

    def rot(self, body):
        n = body.get('n')
        if not isinstance(n, int) or not 0 < abs(n) <= 20:
            raise Refused(400, 'n: 1 to 20 detents, negative turns left')
        self.press('rot %d' % n)


def file_new(ftp, path, offset):
    """the bytes of a guest file after `offset`"""
    listing = []
    try:
        ftp.retrlines('LIST ' + os.path.dirname(path), listing.append)
    except ftplib.error_perm:
        pass
    line = next((l.split() for l in listing if l.split()[-1:] == [os.path.basename(path)]), None)
    size = int(line[-5]) if line else 0                      # "... SIZE Mon DD HH:MM name"
    reset = offset is not None and offset > size
    if offset is None or reset:
        offset = max(size - TAIL, 0)
    data = []
    if offset < size:
        ftp.retrbinary('RETR ' + path, data.append, rest=offset)
    data = b''.join(data)
    return {'text': data.decode('utf-8', 'replace'), 'offset': offset + len(data), 'reset': reset}


def local_new(path, offset):
    """file_new for a file of our own"""
    with open(path, 'rb') as f:
        size = f.seek(0, 2)
        reset = offset is not None and offset > size
        if offset is None or reset:
            offset = max(size - TAIL, 0)
        f.seek(offset)
        data = f.read()
    return {'text': data.decode('utf-8', 'replace'), 'offset': offset + len(data), 'reset': reset}


def _name(body):
    if body.get('name') not in KEY_NAMES:           # also keeps newlines out of the line protocol
        raise Refused(400, 'name: one of ' + ' '.join(KEY_NAMES))
    return body['name']


def make_server(unit, token, start_cmd, run_dir, logs_files=None, tasks=None, home=None, more_vars=()):
    agent = Agent(unit, start_cmd, run_dir, home, more_vars)
    agent.logs_files = dict(logs_files or {})
    agent.tasks = dict(tasks or {})
    files = Files(lambda: agent.open_ftp(), agent.sh)
    gets = {'/units': agent.units, '/status': agent.status, '/screen': agent.screen, '/splash': agent.splash}
    posts = {'/start': agent.start, '/stop': agent.stop, '/kill': agent.kill, '/key': agent.key, '/hold': agent.hold, '/rot': agent.rot, '/volume': agent.volume, '/button': agent.button, '/connect': agent.connect, '/coding': lambda body: agent.coding(files, body), '/reset': agent.reset, '/aa/disconnect': agent.phone_out, '/phone': agent.phone, '/wireless': agent.wireless, '/usb': agent.usb, '/combox': agent.combox, '/apps': agent.apps, '/debug': agent.debug, '/logs': agent.logs, '/run': agent.run, '/install': agent.install, '/sh': agent.shell, '/health': agent.health, '/bundle': agent.debug_bundle, '/plugins': lambda body: agent.plugins(),
             '/files/list': files.list, '/files/read': files.read, '/files/write': files.write, '/files/delete': files.delete}

    class Handler(BaseHTTPRequestHandler):
        def reply(self, code, data, kind='application/json'):
            body = data if kind != 'application/json' else json.dumps(data).encode()
            self.send_response(code)
            self.send_header('Content-Type', kind)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def handle_route(self, routes, post):
            try:
                if not secrets.compare_digest(self.headers.get('X-Token', '').encode('latin1'), token.encode()):
                    raise Refused(401, 'bad token')
                fn = routes.get(self.path)
                if not fn:
                    raise Refused(404, 'no such path')
                if not post:
                    r = fn()
                else:
                    try:
                        body = json.loads(self.rfile.read(min(int(self.headers.get('Content-Length', 0)), 24 * 1024 * 1024 if self.path == '/files/write' else 4096)) or b'{}')
                        assert isinstance(body, dict)
                    except (ValueError, AssertionError):
                        raise Refused(400, 'body: a JSON object')
                    r = fn(body)
                if isinstance(r, bytes):
                    self.reply(200, r, 'image/png')
                else:
                    self.reply(200, r or {})
            except Refused as e:
                self.reply(e.code, {'error': str(e)})
            except OSError as e:
                self.reply(503, {'error': str(e)})

        def do_GET(self):
            self.handle_route(gets, False)

        def do_POST(self):
            self.handle_route(posts, True)

        def log_message(self, *a):
            pass

    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    server.agent = agent
    return server


def main():
    a = argparse.ArgumentParser()
    a.add_argument('--unit', default='car')
    a.add_argument('--profile', default=paths.DEFAULT_PROFILE)
    a.add_argument('--apps', action='store_true')
    a.add_argument('--run-dir', default=paths.ROOT, help='checkout `cic run` starts from')
    a.add_argument('--log', action='append', default=[], metavar='NAME=GUESTPATH', help='a guest log file to follow')
    a.add_argument('--task', action='append', default=[], metavar='NAME=COMMAND', help='a shell command the app can start')
    o = a.parse_args()
    logs = dict(l.split('=', 1) for l in o.log)
    logs.setdefault('mtp', '/dev/shmem/mtp.log')            # the MOST messages between the HMI and our fakes
    # the apps' logs also without --apps: a unit may be switched to apps in the app; a file that is not there shows nothing
    logs.setdefault('apps', '/mnt/hbuser/cicapps/log/cicsup.log')
    logs.setdefault('aa', '/mnt/hbuser/cicapps/apps/aa/logs/naad.log')
    logs.setdefault('wifi', '/mnt/hbuser/cicapps/log/wifi.log')
    logs.setdefault('bluetooth', '/mnt/hbuser/cicapps/log/bt.log')
    cmd = [sys.executable, '-m', 'cic', 'run', o.unit, '--profile', o.profile, '--headless'] + (['--enable-apps'] if o.apps else [])
    token = secrets.token_hex(16)
    server = make_server(o.unit, token, cmd, os.path.abspath(os.path.expanduser(o.run_dir)), logs, dict(t.split('=', 1) for t in o.task),
                         os.path.expanduser('~/cic-var'), [os.path.expanduser('~/*/var')])
    print(json.dumps({'port': server.server_port, 'token': token}), flush=True)

    def until_app_closes():                          # the app holds our stdin open
        sys.stdin.read()
        server.shutdown()
    threading.Thread(target=until_app_closes, daemon=True).start()
    server.serve_forever()


if __name__ == '__main__':
    main()
