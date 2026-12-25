"""The unit's files for the app, over the emulated FTP server.  Rules: keys and password files are never read or
changed; flash writes need the app's confirmation; every change keeps the old file in CIC_VAR/workbench-backup."""
import base64
import ftplib
import io
import os
import re
import sys
import time

import paths

sys.path[:0] = [p for p in (paths.CAR_INSTALLER, paths.CAR_TOOLS) if p not in sys.path]
import stage  # noqa: E402

READ_MAX = 4 * 1024 * 1024
PATH_RX = re.compile(r'/[A-Za-z0-9_./+@-]*')                 # also goes into guest shell commands: nothing to quote
SECRET_RX = re.compile(r'(/mfi/|\.(pk8|p7b|p12|pem|key)$|_key$|/(shadow|passwd)$|/ssh_host_)', re.I)
PROTECTED = ('/mnt/EFS_RO', '/mnt/HBpersistence')            # flash: ask first


class Refused(Exception):
    def __init__(self, code, msg):
        super().__init__(msg)
        self.code = code


def check(path, change=False):
    if not isinstance(path, str) or not PATH_RX.fullmatch(path) or '..' in path.split('/'):
        raise Refused(400, 'path: absolute, without spaces or special characters')
    # one spelling per file before any rule looks at it: no //, /./ or trailing slash
    path = '/' + '/'.join(p for p in path.split('/') if p not in ('', '.'))
    if change and (path == '/dev' or path.startswith('/dev/') and not path.startswith('/dev/shmem/')):
        raise Refused(403, 'devices are not written from here')
    return path


def no_links(ftp, path):
    """the rules judge the path as written, so no part of it may lead somewhere else"""
    parts = path.split('/')[1:]
    for i, name in enumerate(parts):
        if any(kind == 'l' and n.split(' -> ')[0] == name for kind, _, n in stage.ls(ftp, '/' + '/'.join(parts[:i]))):
            raise Refused(403, '%s is a link: open the real path' % ('/' + '/'.join(parts[:i + 1])))


def size_of(ftp, path):
    """size of a file, None when there is none"""
    d, name = os.path.split(path)
    return next((size for kind, size, n in stage.ls(ftp, d) if n == name and kind == '-'), None)


def fetch(ftp, path):
    size = size_of(ftp, path)
    if size is None:
        return None
    if size > READ_MAX:
        raise Refused(409, 'larger than 4 MB')
    data = []
    ftp.retrbinary('RETR ' + path, data.append)
    return b''.join(data)


def keep(path, data):
    target = os.path.join(paths.VAR, 'workbench-backup', '%s-%03d' % (time.strftime('%Y%m%d-%H%M%S'), time.time() % 1 * 1000)) + path
    os.makedirs(os.path.dirname(target), exist_ok=True)
    with open(target, 'wb') as f:
        f.write(data)
    return target


def put(ftp, path, data):
    try:
        ftp.storbinary('STOR ' + path, io.BytesIO(data))
    except ftplib.error_perm:                                # a running program cannot be overwritten, only replaced
        ftp.delete(path)
        ftp.storbinary('STOR ' + path, io.BytesIO(data))


class Files:
    def __init__(self, open_ftp, sh):
        self.open_ftp, self.sh = open_ftp, sh               # sh(command) -> output of the guest shell

    def _with_ftp(self, fn):
        ftp = None
        try:
            ftp = self.open_ftp()
            return fn(ftp)
        except SystemExit as e:
            raise Refused(503, str(e).split('.')[0])
        except (EOFError, ftplib.Error) as e:
            raise Refused(409, str(e))
        finally:
            if ftp:
                ftp.close()

    def list(self, body):
        path = check(body.get('path'))
        entries = self._with_ftp(lambda f: stage.ls(f, path))
        return {'entries': [{'name': n, 'dir': k == 'd', 'size': s} for k, s, n in sorted(entries, key=lambda e: (e[0] != 'd', e[2])) if k != '?']}

    def read(self, body):
        path = check(body.get('path'))
        if SECRET_RX.search(path):
            raise Refused(403, 'keys and password files are never shown')
        def get(ftp):
            no_links(ftp, path)
            return fetch(ftp, path)
        data = self._with_ftp(get)
        if data is None:
            raise Refused(409, 'no such file')
        try:
            text = None if b'\0' in data else data.decode('utf-8')
        except UnicodeDecodeError:
            text = None
        return {'text': text, 'data': base64.b64encode(data).decode()}

    def write(self, body):
        try:
            data = base64.b64decode(body.get('data'), validate=True)
        except (TypeError, ValueError):
            raise Refused(400, 'data: base64')
        self._change(body, data)

    def delete(self, body):
        self._change(body, None)

    def _change(self, body, data):
        path = check(body.get('path'), change=True)
        if SECRET_RX.search(path):
            raise Refused(403, 'keys and password files are not changed from here')
        flash = path.startswith(PROTECTED)
        if body.get('confirm') is not True and (data is None or flash):
            raise Refused(428, ('Delete %s?' if data is None else '%s is on the flash. Write it?') % path)

        def change(ftp):
            no_links(ftp, path)
            old = fetch(ftp, path)
            saved = keep(path, old) if old is not None else None
            if data is None:
                if old is None:
                    raise Refused(409, 'no such file')
                ftp.delete(path)
                return
            put(ftp, path, data)
            got = size_of(ftp, path)
            if got != len(data):
                if old is None:
                    ftp.delete(path)
                else:
                    put(ftp, path, old)
                restored = 'the old file is back' if old is None or size_of(ftp, path) == len(old) else 'RESTORE FAILED, copy: %s' % saved
                raise Refused(409, 'only %s of %d bytes arrived (disk full?); %s' % (got, len(data), restored))

        mount = '/mnt/EFS_RO' if path.startswith('/mnt/EFS_RO') else None
        if mount and 'rw-0' not in self.sh('mount -uw %s; echo rw-$?' % mount):
            raise Refused(409, 'the flash could not be made writable')
        try:
            self._with_ftp(change)
        finally:
            done = self.sh('sync; mount -ur %s; echo sync-$?' % mount if mount else 'sync; echo sync-$?')
        if 'sync-0' not in done:
            raise Refused(409, 'written, but sync failed: do not stop the unit hard')
