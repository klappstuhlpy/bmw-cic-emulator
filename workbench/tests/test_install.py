"""Stick installer: what a folder must hold, what reaches the unit, and a guest reboot."""
import ftplib
import os
import tempfile
import threading
import unittest
from unittest import mock

import test_agent as base                    # sets the import path; its TestCase is not collected a second time

import install
from cic.features import watchdog
from files import Refused

SCRIPT = b'#!/bin/ksh\necho hello >/fs/usb0/REPORT.TXT\n'


class Ftp(base.FakeFtp):
    def mkd(self, path):
        pass

    def retrbinary(self, cmd, cb, rest=None):
        if cmd.split(' ', 1)[1] not in self.files:
            raise ftplib.error_perm('550 no such file')
        super().retrbinary(cmd, cb, rest=rest)

    def storbinary(self, cmd, f):
        self.files[cmd.split(' ', 1)[1]] = f.read()


def stick(files):
    d = tempfile.mkdtemp()
    for name, data in files.items():
        os.makedirs(os.path.dirname(os.path.join(d, name)), exist_ok=True)
        with open(os.path.join(d, name), 'wb') as f:
            f.write(data)
    return d


class InstallTest(unittest.TestCase):
    def setUp(self):
        self.folder = stick({'copie_scr.sh': install.decode(SCRIPT), 'CPL/plugin.so': b'so'})     # the XOR is its own reverse
        self.ftp, self.said, self.cmds, self.boot = Ftp({}), [], [], [(0, True)]

    def run_install(self, rc):
        def sh(cmd):
            self.cmds.append(cmd)
            return rc + '\nEND\n' if 'stick.rc' in cmd else ''
        unit = lambda: self.boot.pop(0) if len(self.boot) > 1 else self.boot[0]
        return install.Install(self.folder, sh, lambda: self.ftp, unit, self.said.append, pause=lambda s: None).run()

    def test_the_folder_is_copied_and_the_decoded_script_runs(self):
        self.assertTrue(self.run_install('0'))
        self.assertEqual(self.ftp.files['/mnt/hbdebug/wbstick/CPL/plugin.so'], b'so')
        self.assertEqual(self.ftp.files['/dev/shmem/copie_scr.sh'], SCRIPT)
        self.assertIn(b'ln -sP /mnt/hbdebug/wbstick /fs/usb0', self.ftp.files['/dev/shmem/wbstick.sh'])
        self.assertTrue(any('wbstick.sh </dev/null' in c for c in self.cmds))

    def test_an_exit_code_is_a_failure(self):
        self.assertFalse(self.run_install('80'))
        self.assertIn('FAILED', self.said[-1])

    def test_a_restart_is_waited_out(self):
        self.boot = [(0, True), (1, False), (1, False), (1, True)]
        self.assertTrue(self.run_install(''))
        self.assertIn('the unit is ready again', self.said)

    def test_refused_folders(self):
        for folder in ('', '/nonexistent', stick({'x': b''}), stick({'copie_scr.sh': SCRIPT})):     # plain text: the car would not run it
            with self.assertRaises(Refused):
                install.read_stick(folder)

    def test_links_out_of_the_folder_are_refused(self):
        secret = stick({'key': b'private', 'sub/x': b''})
        for name, target in (('CPL/leak', os.path.join(secret, 'key')), ('linked', os.path.join(secret, 'sub')), ('gone', '/nonexistent')):
            folder = stick({'copie_scr.sh': install.decode(SCRIPT), 'CPL/plugin.so': b'so'})
            try:
                os.symlink(target, os.path.join(folder, name))
            except OSError:
                self.skipTest('no symlinks here')
            with self.assertRaises(Refused):
                install.read_stick(folder)

    def test_the_size_cap_counts_what_is_read(self):
        with mock.patch.object(install, 'MAX_BYTES', len(SCRIPT) + 3):
            install.read_stick(stick({'copie_scr.sh': install.decode(SCRIPT)}))
            with self.assertRaises(Refused):
                install.read_stick(stick({'copie_scr.sh': install.decode(SCRIPT), 'big': b'12345678'}))

    def test_a_huge_report_is_cut_while_it_is_read(self):
        inst = install.Install(self.folder, lambda c: '', lambda: self.ftp, None, self.said.append)
        for i in range(30):
            self.ftp.files['/mnt/hbdebug/wbstick/R%02d.TXT' % i] = b'x' * 10 * install.TAIL
        inst.report([])
        self.assertLess(sum(map(len, self.said)), install.REPORT_BYTES + 2 * install.TAIL)
        self.assertIn('more files not shown', self.said[-1])

    def test_a_boot_loop_and_a_stopped_unit_end_the_wait(self):
        for boots, word in (((5, False), 'boot loop'), ((0, False), 'stopped')):
            inst = install.Install(self.folder, lambda c: '', lambda: self.ftp, lambda: boots, self.said.append, pause=lambda s: None)
            with self.assertRaisesRegex(Exception, word):
                inst.after_reboot(0)

    def test_overview_and_bundle(self):
        import zipfile
        import overview
        tree = {overview.PLUGINS: [('d', 0, 'CTL')], overview.PLUGINS + '/CTL': [('-', 40, 'PopupVol.manifest')],
                '/mnt/hbdebug': [('d', 0, 'ctl')], '/mnt/hbdebug/ctl': [('-', 4, 'version')], '/dev/shmem': [('-', 3, 'rootvol.log')]}
        stage = mock.Mock(ls=lambda ftp, path: tree.get(path, []))
        self.ftp.files.update({overview.PLUGINS + '/CTL/PopupVol.manifest': b'<name>PopupVol</name>', '/mnt/hbdebug/ctl/version': b'1.1\n',
                               '/dev/shmem/rootvol.log': b'up\n'})
        text = overview.plugins(self.ftp, stage)
        self.assertIn('CTL      added: PopupVol', text)
        self.assertIn('volume popup version 1.1', text)
        path = overview.bundle(tempfile.mkdtemp(), 'u', {'plugins.txt': text}, ['/nonexistent'], self.ftp, stage)
        self.assertEqual(sorted(zipfile.ZipFile(path).namelist()), ['plugins.txt', 'unit/dev/shmem/rootvol.log'])


class RebootTest(unittest.TestCase):
    def test_the_watchdog_write_resets_the_unit(self):
        log = os.path.join(tempfile.mkdtemp(), 'qemu.log')
        open(log, 'wb').close()
        seen, stop = threading.Event(), threading.Event()
        guest = mock.Mock(resetting=False)
        guest.q.poll = lambda: 0 if stop.is_set() else None
        with mock.patch.object(watchdog, 'reset', lambda g, why: seen.set()):
            watchdog.watch_reboot(guest, log)
            with open(log, 'ab') as f:
                f.write(b'sh7785: unimplemented on-chip write32 @0xffcc0004 = 0xa5000040\n')
            self.assertFalse(seen.wait(1.2))
            with open(log, 'ab') as f:
                f.write(b'sh7785: ' + watchdog.REBOOT + b'\n')
            self.assertTrue(seen.wait(3))
        stop.set()


if __name__ == '__main__':
    unittest.main()
