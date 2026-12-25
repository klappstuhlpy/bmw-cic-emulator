"""The file explorer's rules, against a fake of the guest's ftpd."""
import base64
import ftplib
import glob
import os
import unittest

import test_agent as base                    # sets the import path; its TestCase is not collected a second time


class Ftp(base.FakeFtp):
    limit = None                                    # a full disk: longer files are cut off
    links = {}                                      # link path -> target

    def retrlines(self, cmd, cb):
        super().retrlines(cmd, cb)
        for p, to in self.links.items():
            if os.path.dirname(p) == cmd.split(' ', 1)[1]:
                cb('lrwxrwxrwx  1 root  %d Dec 25 00:02 %s -> %s' % (len(to), os.path.basename(p), to))

    def storbinary(self, cmd, f):
        self.files[cmd.split(' ', 1)[1]] = f.read()[:self.limit]

    def delete(self, path):
        if path not in self.files:
            raise ftplib.error_perm('550 no such file')
        del self.files[path]


class FilesTest(unittest.TestCase):
    unit, call = base.AgentTest.unit, base.AgentTest.call

    def setUp(self):
        base.AgentTest.setUp(self)
        self.unit()
        self.ftp = Ftp({'/d/a.txt': b'old\n', '/d/b.bin': b'\0\1', '/d/mfi/identity.pk8': b'secret', '/mnt/EFS_RO/x': b'flash'})
        self.http.agent.open_ftp = lambda: self.ftp

    def op(self, op, path, **kw):
        return self.call('/files/' + op, dict(kw, path=path))

    def write(self, path, data, **kw):
        return self.op('write', path, data=base64.b64encode(data).decode(), **kw)

    def backups(self):
        return [p for p in glob.glob(os.path.join(self.dir, 'workbench-backup', '**'), recursive=True) if os.path.isfile(p)]

    def test_list(self):
        code, r = self.op('list', '/d')
        self.assertEqual(code, 200)
        self.assertIn({'name': 'a.txt', 'dir': False, 'size': 4}, r['entries'])

    def test_read_text_and_binary(self):
        self.assertEqual(self.op('read', '/d/a.txt')[1]['text'], 'old\n')
        r = self.op('read', '/d/b.bin')[1]
        self.assertIsNone(r['text'])
        self.assertEqual(base64.b64decode(r['data']), b'\0\1')

    def test_keys_and_passwords_are_never_read_or_touched(self):
        for p in ('/d/mfi/identity.pk8', '/etc/shadow', '/x/certificate.p7b', '/etc/ssh/ssh_host_rsa_key'):
            for op in ('read', 'write', 'delete'):
                self.assertEqual(self.op(op, p, data='', confirm=True)[0], 403, (op, p))
        self.assertEqual(self.ftp.files['/d/mfi/identity.pk8'], b'secret')

    def test_bad_paths(self):
        for p in ('relative', '/d/../etc', '/d/a b', "/d/'x", '/d/x\nquit', '/dev/fs0p1'):
            self.assertIn(self.write(p, b'x', confirm=True)[0], (400, 403), p)

    def test_other_spellings_do_not_get_past_the_rules(self):
        for p in ('//dev/fs0p1', '/./dev/fs0p1', '/dev'):
            self.assertEqual(self.write(p, b'x', confirm=True)[0], 403, p)
        for p in ('/etc/shadow/.', '/d/mfi/./identity.pk8', '/d//mfi/identity.pk8/'):
            self.assertEqual(self.op('read', p)[0], 403, p)
        for p in ('//mnt/EFS_RO/x', '/mnt/./EFS_RO/x', '/mnt//HBpersistence/x'):
            self.assertEqual(self.write(p, b'x')[0], 428, p)
        self.assertEqual(self.ftp.files['/mnt/EFS_RO/x'], b'flash')

    def test_links_in_a_path_are_not_followed(self):
        self.ftp.links = {'/d/flash': '/mnt/EFS_RO', '/d/s': '/etc/shadow'}
        for p in ('/d/flash/x', '/d/s'):
            for op in ('read', 'write', 'delete'):
                code, r = self.op(op, p, data='', confirm=True)
                self.assertEqual(code, 403, (op, p, r))
        self.assertEqual(self.session.guest.cmds.count('sync; echo sync-$?'), 4)      # only the refused changes' own syncs

    def test_write_keeps_the_old_file_and_syncs(self):
        self.assertEqual(self.write('/d/a.txt', b'new content\n')[0], 200)
        self.assertEqual(self.ftp.files['/d/a.txt'], b'new content\n')
        self.assertEqual([open(p, 'rb').read() for p in self.backups()], [b'old\n'])
        self.assertIn('sync; echo sync-$?', self.session.guest.cmds)

    def test_short_write_restores_the_old_file(self):
        self.ftp.limit = 4
        code, r = self.write('/d/a.txt', b'much longer than the disk has room for')
        self.assertEqual(code, 409, r)
        self.assertEqual(self.ftp.files['/d/a.txt'], b'old\n')

    def test_flash_needs_confirmation_and_is_read_only_again_after(self):
        self.assertEqual(self.write('/mnt/EFS_RO/x', b'y')[0], 428)
        self.assertEqual((self.ftp.files['/mnt/EFS_RO/x'], self.session.guest.cmds), (b'flash', []))
        self.session.guest.answers = {'mount -uw': 'rw-0'}
        self.assertEqual(self.write('/mnt/EFS_RO/x', b'y', confirm=True)[0], 200)
        self.assertTrue(self.session.guest.cmds[0].startswith('mount -uw /mnt/EFS_RO'))
        self.assertIn('mount -ur /mnt/EFS_RO', self.session.guest.cmds[-1])

    def test_delete_needs_confirmation_and_keeps_a_copy(self):
        self.assertEqual(self.op('delete', '/d/a.txt')[0], 428)
        self.assertIn('/d/a.txt', self.ftp.files)
        self.assertEqual(self.op('delete', '/d/a.txt', confirm=True)[0], 200)
        self.assertNotIn('/d/a.txt', self.ftp.files)
        self.assertEqual(len(self.backups()), 1)


if __name__ == '__main__':
    unittest.main()
