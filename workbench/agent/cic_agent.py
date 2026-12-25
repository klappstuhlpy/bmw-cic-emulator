"""The emulator's control socket as HTTP on 127.0.0.1 for the Windows app.  Stdlib only; runs in WSL.

Uses only upstream's public surface: cic.control.Client (the socket protocol) and `python -m cic run`."""
import argparse
import json
import os
import secrets
import subprocess
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import paths
from cic import control
from cic.keys import KEY_NAMES


class Refused(Exception):
    def __init__(self, code, msg):
        super().__init__(msg)
        self.code = code


class Agent:
    def __init__(self, unit, start_cmd, run_dir):
        self.unit, self.start_cmd, self.run_dir = unit, start_cmd, run_dir
        self.proc = None                                  # the `cic run` we started, until its socket appears
        self.lock = threading.Lock()                      # one start/stop at a time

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

    def status(self):
        s = {'state': 'stopped', 'unit': self.unit, 'hmi_ready': False}
        code = self.proc.poll() if self.proc else None
        try:
            s['hmi_ready'] = bool(json.loads(self.send('status', 30)).get('hmi_ready'))
            s['state'] = 'running'
        except (Refused, ValueError) as e:
            if self.proc and code is None:
                s['state'] = 'starting'
            elif not (isinstance(e, Refused) and isinstance(e.__context__, SystemExit)):
                s['state'] = 'hung'                        # there is a session, it does not answer
            elif code:
                s['error'] = self.log_tail()
        return s

    def log_tail(self):
        try:
            with open(os.path.join(paths.VAR, 'workbench-run.log'), 'rb') as f:
                f.seek(max(f.seek(0, 2) - 1500, 0))
                return 'the emulator did not start:\n' + '\n'.join(f.read().decode('utf-8', 'replace').splitlines()[-6:])
        except OSError:
            return 'the emulator did not start'

    def screen(self):
        with open(self.send('shot workbench'), 'rb') as f:
            return f.read()

    def start(self, body):
        with self.lock:
            if self.status()['state'] != 'stopped':
                raise Refused(409, 'the unit is already running')
            os.makedirs(paths.VAR, exist_ok=True)
            with open(os.path.join(paths.VAR, 'workbench-run.log'), 'ab') as log:
                # own session: the emulator keeps running when the app and this agent close
                self.proc = subprocess.Popen(self.start_cmd, cwd=self.run_dir, stdin=subprocess.DEVNULL, stdout=log, stderr=log,
                                             env=dict(os.environ, PYTHONPATH=os.path.join(self.run_dir, 'emulator')), start_new_session=True)

    def stop(self, body):
        """sync first: an emulator stopped with unwritten guest data truncates files"""
        with self.lock:
            if body.get('force') is not True:
                try:
                    done = self.client().send('sh sync; echo sync-$?', 90)      # a hung guest returns no marker, not an error
                except OSError:
                    done = ''
                if 'sync-0' not in done or done.startswith('ERR'):
                    raise Refused(409, 'sync failed, the unit was not stopped')
            self.send('quit', 30)

    def key(self, body):
        self.press('key ' + _name(body))

    def hold(self, body):
        secs = body.get('secs')
        if not isinstance(secs, (int, float)) or not 0 < secs <= 10:
            raise Refused(400, 'secs: 0 to 10')
        self.press('hold %s %s' % (_name(body), secs))

    def rot(self, body):
        n = body.get('n')
        if not isinstance(n, int) or not 0 < abs(n) <= 20:
            raise Refused(400, 'n: 1 to 20 detents, negative turns left')
        self.press('rot %d' % n)


def _name(body):
    if body.get('name') not in KEY_NAMES:           # also keeps newlines out of the line protocol
        raise Refused(400, 'name: one of ' + ' '.join(KEY_NAMES))
    return body['name']


def make_server(unit, token, start_cmd, run_dir):
    agent = Agent(unit, start_cmd, run_dir)
    gets = {'/status': agent.status, '/screen': agent.screen}
    posts = {'/start': agent.start, '/stop': agent.stop, '/key': agent.key, '/hold': agent.hold, '/rot': agent.rot}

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
                        body = json.loads(self.rfile.read(min(int(self.headers.get('Content-Length', 0)), 4096)) or b'{}')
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
    o = a.parse_args()
    cmd = [sys.executable, '-m', 'cic', 'run', o.unit, '--profile', o.profile, '--headless'] + (['--enable-apps'] if o.apps else [])
    token = secrets.token_hex(16)
    server = make_server(o.unit, token, cmd, os.path.abspath(os.path.expanduser(o.run_dir)))
    print(json.dumps({'port': server.server_port, 'token': token}), flush=True)

    def until_app_closes():                          # the app holds our stdin open
        sys.stdin.read()
        server.shutdown()
    threading.Thread(target=until_app_closes, daemon=True).start()
    server.serve_forever()


if __name__ == '__main__':
    main()
