"""The agent against upstream's real control server, so a protocol change upstream fails here."""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import urllib.error
import urllib.request
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..', 'agent'))
import paths  # noqa: E402
from cic import control  # noqa: E402

import cic_agent  # noqa: E402
import files  # noqa: E402

PNG = b'\x89PNG\r\n\x1a\nfake'


class FakeGuest:
    ks, bringups = True, 0

    def __init__(self, png):
        self.sent, self.cmds, self.png, self.sh_fails, self.answers = [], [], png, False, {}

    def type(self, cmd):
        self.__dict__.setdefault('typed', []).append(cmd)

    def write_key_bytes(self, b):
        self.sent.append(b)

    def shot(self, name):
        return self.png[:-4] + '.ppm'

    def gsh(self, cmd, secs=60):
        self.cmds.append(cmd)
        if self.sh_fails:
            return ''                       # what gsh returns when the guest hangs
        return next((v for k, v in self.answers.items() if k in cmd), 'sync-0')


class FakeSession:
    def __init__(self, png):
        self.guest, self.quits = FakeGuest(png), 0
        self.quit_seen = threading.Event()

    def status(self, ready):
        return {'hmi_ready': ready}

    def quit(self):
        self.quits += 1
        self.quit_seen.set()


class FakeFtp:
    """the guest's ftpd, as far as the agent uses it: LIST and RETR with a restart offset"""
    def __init__(self, files):
        self.files = files

    def retrlines(self, cmd, cb):
        d = cmd.split(' ', 1)[1]
        for p, data in self.files.items():
            if os.path.dirname(p) == d:
                cb('-rw-r--r--  1 root  %d Dec 25 00:02 %s' % (len(data), os.path.basename(p)))

    def retrbinary(self, cmd, cb, rest=None):
        cb(self.files[cmd.split(' ', 1)[1]][rest or 0:])

    def close(self):
        pass


class AgentTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, True)
        ctl = mock.patch.object(paths, 'CTL', self.dir)
        ctl.start()
        self.addCleanup(ctl.stop)
        var = mock.patch.object(paths, 'VAR', self.dir)        # never the real unit's logs
        var.start()
        self.addCleanup(var.stop)
        png = os.path.join(self.dir, 'shot.png')
        with open(png, 'wb') as f:
            f.write(PNG)
        self.session = FakeSession(png)
        self.http = cic_agent.make_server('t', 'secret', ['false'], self.dir)
        threading.Thread(target=self.http.serve_forever, daemon=True).start()
        self.addCleanup(self.http.server_close)
        self.addCleanup(self.http.shutdown)

    def unit(self, ready=True):
        srv = control.Server(self.session, control.socket_path('t'))
        if ready:
            srv.ready.set()
        self.addCleanup(srv.close)
        return srv

    def call(self, path, body=None, token='secret'):
        req = urllib.request.Request('http://127.0.0.1:%d%s' % (self.http.server_port, path),
                                     None if body is None else json.dumps(body).encode(), {'X-Token': token})
        try:
            with urllib.request.urlopen(req, timeout=10) as r:
                data = r.read()
                return r.status, data if r.headers['Content-Type'] == 'image/png' else json.loads(data)
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read())

    def test_units_of_other_folders_are_listed_only_while_running(self):
        home, other = os.path.join(self.dir, 'home'), os.path.join(self.dir, 'x', 'var')
        for var, name in ((home, 'car'), (other, 'idle'), (other, 'live'), (other, 'car')):
            os.makedirs(os.path.join(var, 'units', name))
            with open(os.path.join(var, 'units', name, 'unit.json'), 'w') as f:
                f.write('{}')
        os.makedirs(os.path.join(other, 'ctl'))
        open(os.path.join(other, 'ctl', 'live-%d.sock' % os.getpid()), 'w').close()
        agent = cic_agent.Agent('t', ['false'], self.dir, home, [os.path.join(self.dir, '*', 'var')])
        self.assertEqual([(u['name'], u['var'], u['running']) for u in agent.units()['units']],
                         [('car', '', False), ('live', other, True)])

    def test_start_refuses_a_unit_of_another_folder(self):
        agent = cic_agent.Agent('t', ['false'], self.dir, os.path.join(self.dir, 'elsewhere'))
        with self.assertRaises(cic_agent.Refused):
            agent.start({})

    def test_kill_ends_a_stuck_unit_and_its_children(self):
        stuck = ("import signal, subprocess, sys, time; signal.signal(signal.SIGTERM, signal.SIG_IGN); "
                 "p = subprocess.Popen(['sleep', '60']); print(p.pid, flush=True); time.sleep(60)  # cic")
        p = subprocess.Popen([sys.executable, '-c', stuck], stdout=subprocess.PIPE)
        self.addCleanup(p.stdout.close)
        child = int(p.stdout.readline())
        sock = os.path.join(self.dir, 't-%d.sock' % p.pid)
        open(sock, 'w').close()
        self.assertEqual(self.call('/kill', {})[0], 200)
        p.wait(5)
        self.assertFalse(cic_agent.alive(child))
        self.assertFalse(os.path.exists(sock))
        self.assertEqual(self.call('/kill', {})[0], 409)     # nothing left to stop

    def test_missing_token_is_401(self):
        self.unit()
        self.assertEqual(self.call('/status', token='')[0], 401)
        self.assertEqual(self.call('/key', {'name': 'MENU'}, token='x')[0], 401)
        self.assertEqual(self.session.guest.sent, [])

    def test_status_stopped_when_no_socket(self):
        self.assertEqual(self.call('/status'), (200, {'state': 'stopped', 'unit': 't', 'hmi_ready': False}))
        self.assertEqual(self.call('/screen')[0], 503)
        self.assertEqual(self.call('/key', {'name': 'MENU'})[0], 503)

    def test_status_running(self):
        self.unit()
        self.assertEqual(self.call('/status')[1], {'state': 'running', 'unit': 't', 'hmi_ready': True})

    def test_screen_returns_the_png_bytes(self):
        self.unit()
        self.assertEqual(self.call('/screen'), (200, PNG))

    def test_key_reaches_guest(self):
        self.unit()
        self.assertEqual(self.call('/key', {'name': 'MENU'})[0], 200)
        self.assertTrue(self.session.guest.sent)

    def test_input_answers_at_once(self):
        """the emulator replies only after its own pauses (0.4 s per detent); the app must not wait for them"""
        self.unit()
        start = time.time()
        self.assertEqual(self.call('/rot', {'n': 3})[0], 200)
        self.assertEqual(self.call('/key', {'name': 'MENU'})[0], 200)
        self.assertLess(time.time() - start, 0.6)
        time.sleep(1.5)
        self.assertEqual(len(self.session.guest.sent), 3 + 2)        # nothing lost: 3 detents, key down and up

    def test_wheel_and_favourite_buttons(self):
        self.unit()
        self.assertEqual(self.call('/button', {'name': 'fav3', 'secs': 0.1})[0], 200)
        time.sleep(1.5)                                          # the server types them with pauses
        self.assertEqual(len(self.session.guest.typed), 4)       # finger on it, pressed, released, finger off
        for bad in ({'name': 'fav9'}, {'name': 'voice\nquit'}, {'name': 'voice', 'secs': 60}):
            self.assertEqual(self.call('/button', bad)[0], 400)

    def test_volume_knob(self):
        self.unit()
        self.assertEqual(self.call('/volume', {'n': -6})[0], 200)
        time.sleep(1.5)
        sent = [t.split('"')[1].split()[9:] for t in self.session.guest.typed if 'inj' in t]     # 'hex' + header: from the function on
        self.assertEqual(sent, [['0C', '01', '0C', '00', '01', '04'], ['0C', '01', '0C', '00', '00', '00'],
                                ['0C', '01', '0C', '00', '01', '02'], ['0C', '01', '0C', '00', '00', '00']])
        for bad in ({'n': 0}, {'n': 21}, {'n': '1'}):
            self.assertEqual(self.call('/volume', bad)[0], 400)

    def test_volume_stand_in(self):
        srv = self.unit()
        self.assertEqual(self.call('/volume', {'mute': True})[0], 200)         # on by default: cic.sh started the stand-in
        self.assertEqual(srv.run('rootvol off'), 'ok')
        self.assertNotEqual(self.call('/volume', {'mute': True})[0], 200)      # off: nothing follows mute
        self.assertIn('popup-reader 466444', srv.run('rootvol on'))
        self.assertEqual(self.call('/volume', {'mute': True})[0], 200)
        self.assertEqual(self.call('/volume', {'n': -3})[0], 200)
        typed = ''.join(self.session.guest.typed)
        self.assertIn('/usr/bin/CicHighEceUsaRoot 466444 84a7444 83f346c 842fb80', typed)
        self.assertIn('echo mute1 >> /dev/shmem/rootvol', typed)
        self.assertIn('echo -3 >> /dev/shmem/rootvol', typed)

    def test_coding_values_follow_byte_and_mask(self):
        listing = "HMI 1 0x38 REMOTE_HMI [('0x1', '-'), ('0x0', 'nicht_aktiv')]\nnoise\nHMI 9 0x1 PAST_THE_END [('0x1', '-')]"
        got = files.features(listing, {'HMI': bytes([0, 0x08])})
        self.assertEqual([(f['name'], f['value'], f['alias']) for f in got], [('REMOTE_HMI', 1, 'aktiv')])

    def test_connect_never_gives_the_password(self):
        self.unit()
        self.session.status = lambda ready: {'hmi_ready': ready, 'ports': {'ssh': 52022}, 'apps': True}
        d = os.path.join(self.dir, 'units', 't')
        os.makedirs(d)
        with open(os.path.join(d, 'target.env'), 'w') as f:
            f.write('CIC_PASS=hunter2\nCIC_SSH_KEY=/k\nCIC_KNOWN_HOSTS=/h\n')
        code, r = self.call('/connect', {})
        self.assertEqual((code, r['ssh'].split()[0]), (200, 'ssh'))
        self.assertNotIn('hunter2', json.dumps(r))

    def test_bad_input_is_400_and_nothing_is_sent(self):
        self.unit()
        for path, body in (('/key', {'name': 'x\nquit'}), ('/key', {}), ('/rot', {'n': 21}), ('/rot', {'n': 0}),
                           ('/rot', {'n': '1'}), ('/hold', {'name': 'MENU', 'secs': 11})):
            self.assertEqual(self.call(path, body)[0], 400, (path, body))
        self.assertEqual(self.session.guest.sent, [])
        self.assertEqual(self.session.quits, 0)

    def test_phone_and_wireless(self):
        self.unit()
        self.session.combox = mock.Mock()
        self.session.combox.phone.return_value = 'ringing'
        self.assertEqual(self.call('/phone', {'what': 'ring', 'number': '+4930123'}), (200, {'events': 'ringing'}))
        self.session.combox.phone.assert_called_with('ring +4930123')
        self.assertEqual(self.call('/phone', {'what': 'play', 'file': 'C:\\m\\a b.mp3'})[0], 200)
        self.session.combox.phone.assert_called_with('play /mnt/c/m/a b.mp3')
        for body in ({'what': 'quit'}, {'what': 'ring', 'number': '1;reboot'}, {'what': 'play', 'file': 'a\nquit'}):
            self.assertEqual(self.call('/phone', body)[0], 400, body)
        self.session.guest.answers = {'pidin': ' 1 HmiMain\r\n 2 apps/bt/cicbt', 'cicwlan.status': ''}
        self.assertEqual(self.call('/wireless', {'what': 'status'}), (200, {'text': '2 apps/bt/cicbt'}))
        self.session.guest.answers = {'slay': 'slay-0'}
        self.assertEqual(self.call('/wireless', {'what': 'visible'})[0], 409)
        self.session.guest.answers = {'slay': 'slay-1'}
        self.assertEqual(self.call('/wireless', {'what': 'visible'})[0], 200)
        self.assertEqual(self.call('/wireless', {'what': 'x'})[0], 400)

    def test_key_before_hmi_ready_is_409(self):
        self.unit(ready=False)
        self.assertEqual(self.call('/key', {'name': 'MENU'})[0], 409)

    def test_stop_syncs_then_quits(self):
        self.unit()
        self.assertEqual(self.call('/stop', {})[0], 200)
        self.assertEqual(self.session.guest.cmds, ['sync; echo sync-$?'])
        self.assertTrue(self.session.quit_seen.wait(5))

    def test_stop_keeps_unit_when_sync_fails(self):
        self.unit()
        self.session.guest.sh_fails = True
        self.assertEqual(self.call('/stop', {})[0], 409)
        self.assertEqual(self.session.quits, 0)
        self.assertEqual(self.call('/stop', {'force': True})[0], 200)
        self.assertTrue(self.session.quit_seen.wait(5))

    def test_failed_start_says_why(self):
        self.http.agent.start_cmd = ['sh', '-c', 'echo boot image missing >&2; exit 1']
        with mock.patch.object(paths, 'VAR', self.dir):
            self.assertEqual(self.call('/start', {})[0], 200)
            self.http.agent.proc.wait(5)
            s = self.call('/status')[1]
        self.assertEqual(s['state'], 'stopped')
        self.assertIn('boot image missing', s['error'])

    def test_unit_that_does_not_answer_is_hung_not_stopped(self):
        self.unit()
        self.session.status = lambda ready: 1 / 0
        self.assertEqual(self.call('/status')[1]['state'], 'hung')
        self.assertEqual(self.call('/start', {})[0], 409)

    def logs(self, offsets):
        for _ in range(2):      # guest files are read in the background: the second reply has them
            if self.http.agent.guest_thread:
                self.http.agent.guest_thread.join(5)
            code, r = self.call('/logs', {'offsets': offsets})
            self.assertEqual(code, 200, r)
        return r['sources']

    def test_logs_return_only_what_is_new(self):
        self.unit()
        files = {'/d/a.log': b'one\n'}
        self.http.agent.logs_files = {'plugin': '/d/a.log', 'gone': '/d/none.log'}
        self.http.agent.open_ftp = lambda: FakeFtp(files)
        self.session.guest.console = bytearray(b'boot\r\nready\r\n')
        first = self.logs({})
        self.assertEqual(first['plugin']['text'], 'one\n')
        self.assertIn('ready', first['console']['text'])
        self.assertEqual(first['gone'], {'text': '', 'offset': 0, 'reset': False})
        files['/d/a.log'] += b'two\n'
        self.session.guest.console += b'more\r\n'
        second = self.logs({n: s['offset'] for n, s in first.items()})
        self.assertEqual(second['plugin'], {'text': 'two\n', 'offset': 8, 'reset': False})
        self.assertEqual(second['console']['text'].strip(), 'more')

    def test_shortened_log_starts_over(self):
        self.unit()
        self.session.guest.console = bytearray()
        self.http.agent.logs_files = {'plugin': '/d/a.log'}
        self.http.agent.open_ftp = lambda: FakeFtp({'/d/a.log': b'new\n'})
        self.assertEqual(self.logs({'plugin': 500})['plugin'], {'text': 'new\n', 'offset': 4, 'reset': True})

    def test_console_still_comes_when_ftp_fails(self):
        self.unit()
        self.session.guest.console = bytearray(b'hello\n')
        self.http.agent.logs_files = {'plugin': '/d/a.log'}

        def refuse():
            raise SystemExit('no FTP connection')
        self.http.agent.open_ftp = refuse
        r = self.logs({})
        self.assertEqual(list(r), ['console'])

    def wait_task(self):
        for _ in range(100):
            task = self.call('/status')[1]['task']
            if task['state'] != 'running':
                return task
            time.sleep(0.1)
        self.fail('task did not end')

    def test_a_task_knows_its_unit(self):
        agent = cic_agent.Agent('t', ['false'], self.dir)
        agent.tasks = {'who': 'echo unit=$CIC_UNIT'}
        agent.run({'task': 'who'})
        agent.task[1].wait(10)
        with open(os.path.join(self.dir, 'workbench-task.log')) as f:
            self.assertEqual(f.read(), 'unit=t\n')

    def test_task_runs_without_a_unit_and_its_output_is_the_build_log(self):
        self.http.agent.tasks = {'hi': 'echo hello', 'bad': 'echo nope; exit 3', 'slow': 'sleep 2'}
        with mock.patch.object(paths, 'VAR', self.dir):
            self.assertEqual(self.call('/run', {'task': 'hi'})[0], 200)
            self.assertEqual(self.wait_task(), {'name': 'hi', 'state': 'ok'})
            self.assertEqual(self.logs({})['build']['text'], 'hello\n')
            self.assertEqual(self.call('/run', {'task': 'bad'})[0], 200)
            self.assertEqual(self.wait_task()['state'], 'failed')
            self.assertEqual(self.call('/run', {'task': 'rm -rf /'})[0], 400)        # only names from the command line
            self.assertEqual(self.call('/run', {'task': 'slow'})[0], 200)
            self.assertEqual(self.call('/run', {'task': 'hi'})[0], 409)

    def test_combox_choice_is_remembered_and_reaches_the_start(self):
        def started_with():
            with mock.patch.object(cic_agent.subprocess, 'Popen') as popen:
                popen.return_value.poll.return_value = 0
                self.assertEqual(self.call('/start', {})[0], 200)
            return popen.call_args.kwargs['env'].get('CIC_COMBOX')
        with mock.patch.dict(os.environ):
            os.environ.pop('CIC_COMBOX', None)
            self.assertNotIn('combox', self.call('/status')[1])
            self.assertIsNone(started_with())
            self.assertEqual(self.call('/combox', {'on': False})[0], 200)
            self.assertFalse(self.call('/status')[1]['combox'])
            self.assertEqual(started_with(), '0')
            self.assertEqual(self.call('/combox', {'on': True})[0], 200)
            self.assertIsNone(started_with())
            self.assertEqual(self.call('/combox', {'on': 'no'})[0], 400)

    def test_apps_choice_is_remembered_and_changes_the_start_command(self):
        def started(command):
            agent = cic_agent.Agent('t', command, self.dir)
            with mock.patch.object(cic_agent.subprocess, 'Popen') as popen:
                popen.return_value.poll.return_value = 0
                agent.start({})
            return popen.call_args.args[0]
        self.assertEqual(started(['cic', '--enable-apps']), ['cic', '--enable-apps'])     # no choice: as the command line says
        self.assertNotIn('start_apps', self.call('/status')[1])
        self.assertEqual(self.call('/apps', {'on': False})[0], 200)
        self.assertIs(self.call('/status')[1]['start_apps'], False)
        self.assertEqual(started(['cic', '--enable-apps']), ['cic'])
        self.assertEqual(self.call('/apps', {'on': True})[0], 200)
        self.assertEqual(started(['cic']), ['cic', '--enable-apps'])
        self.assertEqual(self.call('/apps', {})[0], 400)

    def test_start_when_running_is_409(self):
        self.unit()
        self.assertEqual(self.call('/start', {})[0], 409)



class StickTest(unittest.TestCase):
    """the USB stick software of the car is pushed into the unit once"""

    def test_setup_pushes_once(self):
        stored, ran = [], []

        class Ftp:
            def storbinary(self, cmd, f):
                stored.append(cmd.split('/')[-1])

            def close(self):
                pass

        def sh(cmd, up=False):
            ran.append(cmd)
            if cmd.startswith('['):
                return 'MEDIA-YES' if up else ''
            return 'USB-STICK-UP'

        with mock.patch.object(cic_agent.stick, 'car_files', lambda profile, names: {n: b'x' for n in names}):
            self.assertTrue(cic_agent.stick.setup('p', sh, Ftp))
            self.assertEqual(len(stored), len(cic_agent.stick.CAR) + 1)
            self.assertEqual(ran[-1], 'ksh /dev/shmem/usbstick.sh </dev/null')
            del stored[:]
            self.assertFalse(cic_agent.stick.setup('p', lambda c: sh(c, True), Ftp))
            sent = []
            cic_agent.stick.replug(['aaaa:0001'], sent.append, lambda s: sent.append('pause'))
            self.assertEqual(sent, ['usb del aaaa:0001', 'pause', 'usb add aaaa:0001'])
            self.assertEqual(stored, [])
            with self.assertRaises(cic_agent.Refused):
                cic_agent.stick.setup('p', lambda c: '', Ftp)


class ShellHealthTest(unittest.TestCase):
    setUp, unit, call = AgentTest.setUp, AgentTest.unit, AgentTest.call

    def test_shell_runs_one_command_in_its_own_shell(self):
        """a subshell with no input: a syntax error or a waiting command cannot wedge the unit's console"""
        self.unit()
        self.session.guest.answers['pidin'] = 'out'
        self.assertEqual(self.call('/sh', {'cmd': "echo it's; pidin"}), (200, {'output': 'out'}))
        self.assertEqual(self.session.guest.cmds, ["ksh -c 'echo it'\\''s; pidin' </dev/null"])

    def test_shell_refuses_what_the_console_line_cannot_carry(self):
        self.unit()
        for cmd in ('', '  ', 'a\nquit', 'x' * 201, None, 5, 'echo ' + "'" * 60, 'echo \u20ac'):    # quotes grow fourfold when wrapped
            self.assertEqual(self.call('/sh', {'cmd': cmd})[0], 400, cmd)
        self.assertEqual(self.session.guest.cmds, [])

    def test_health(self):
        self.unit()
        self.session.status = lambda ready: {'hmi_ready': ready, 'resets': 1, 'reboots': []}
        self.session.guest.answers.update({
            'pidin info': 'CPU:SH  Release:6.3.2  FreeMem:152Mb/256Mb BootTime:x\nProcessor1: SH4',
            'pidin -f aN': '     pid name\n       1 procnto\n  593943 sr/Hmi/bin/HmiMain',
            'ls -l': 'ls: No such file or directory (/mnt/hbdebug/core)\n-rw-r--r--  1 root root 292000 Dec 25 00:02 HmiMain.core\n'
                     '-rw-r--r--  1 root root 10 Dec 25 00:02 data01'})
        code, h = self.call('/health', {})
        self.assertEqual(code, 200)
        self.assertEqual((h['resets'], h['reboots'], h['free_mem']), (1, 0, '152Mb/256Mb'))
        self.assertEqual(h['processes'], '     pid name\n       1 procnto\n  593943 sr/Hmi/bin/HmiMain')
        self.assertEqual(h['dumps'], ['-rw-r--r--  1 root root 292000 Dec 25 00:02 HmiMain.core'])


if __name__ == '__main__':
    unittest.main()
