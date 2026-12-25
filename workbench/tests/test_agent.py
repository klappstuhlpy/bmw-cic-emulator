"""The agent against upstream's real control server, so a protocol change upstream fails here."""
import json
import os
import shutil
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

PNG = b'\x89PNG\r\n\x1a\nfake'


class FakeGuest:
    ks = True

    def __init__(self, png):
        self.sent, self.cmds, self.png, self.sh_fails = [], [], png, False

    def write_key_bytes(self, b):
        self.sent.append(b)

    def shot(self, name):
        return self.png[:-4] + '.ppm'

    def gsh(self, cmd, secs=60):
        self.cmds.append(cmd)
        if self.sh_fails:
            return ''                       # what gsh returns when the guest hangs
        return 'sync-0'


class FakeSession:
    def __init__(self, png):
        self.guest, self.quits = FakeGuest(png), 0
        self.quit_seen = threading.Event()

    def status(self, ready):
        return {'hmi_ready': ready}

    def quit(self):
        self.quits += 1
        self.quit_seen.set()


class AgentTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, True)
        ctl = mock.patch.object(paths, 'CTL', self.dir)
        ctl.start()
        self.addCleanup(ctl.stop)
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

    def call(self, path, body=None, token='secret'):
        req = urllib.request.Request('http://127.0.0.1:%d%s' % (self.http.server_port, path),
                                     None if body is None else json.dumps(body).encode(), {'X-Token': token})
        try:
            with urllib.request.urlopen(req, timeout=10) as r:
                data = r.read()
                return r.status, data if r.headers['Content-Type'] == 'image/png' else json.loads(data)
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read())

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

    def test_bad_input_is_400_and_nothing_is_sent(self):
        self.unit()
        for path, body in (('/key', {'name': 'x\nquit'}), ('/key', {}), ('/rot', {'n': 21}), ('/rot', {'n': 0}),
                           ('/rot', {'n': '1'}), ('/hold', {'name': 'MENU', 'secs': 11})):
            self.assertEqual(self.call(path, body)[0], 400, (path, body))
        self.assertEqual(self.session.guest.sent, [])
        self.assertEqual(self.session.quits, 0)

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

    def test_start_when_running_is_409(self):
        self.unit()
        self.assertEqual(self.call('/start', {})[0], 409)


if __name__ == '__main__':
    unittest.main()
