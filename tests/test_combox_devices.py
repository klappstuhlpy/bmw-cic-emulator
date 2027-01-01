"""A unit run without its Combox gets the device list after every boot (cic/features/combox.py)."""
import os
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..', 'emulator'))
from cic.features import combox


class Devices(unittest.TestCase):
    def test_sent_after_each_boot(self):
        box = combox.Combox(tempfile.mkdtemp())
        guest = mock.Mock(resets=[])
        sent, looks = [], []

        def ready():
            looks.append(1)
            if len(looks) == 5:
                guest.resets.append(1.0)               # a reset: the list again
            box.over = len(looks) >= 10
            return len(looks) != 1                     # not ready at first: nothing is sent

        server = mock.Mock(is_ready=ready, run=sent.append)
        server.s.guest = guest
        with mock.patch.object(combox, 'DEVICES_AFTER', (0, 0)):
            box.list_devices(server, pause=0)
        self.assertEqual(sent, ['inj ' + combox.DEVICES] * 4)

    def test_the_line_fits_the_console_and_its_length(self):
        words = combox.DEVICES.split()[1:]
        self.assertEqual(len(words), int(words[0] + words[1], 16))       # the length counts itself
        self.assertLess(len('echo "%s" >> /dev/shmem/inj' % combox.DEVICES), 250)


if __name__ == '__main__':
    unittest.main()
