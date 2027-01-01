"""The relay between CIC and Combox passes every byte and logs whole lines with who said them."""
import os
import socket
import sys
import tempfile
import time
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..', 'emulator'))
from cic.features import combox


class Tee(unittest.TestCase):
    def test_both_ways(self):
        cic = socket.create_server(('127.0.0.1', 0))
        log = os.path.join(tempfile.mkdtemp(), 'most.log')
        box = socket.create_connection(('127.0.0.1', combox.tee(cic.getsockname()[1], log)))
        unit, _ = cic.accept()
        box.sendall(b'G 0040')
        box.sendall(b'1\n')
        got = b''
        while not got.endswith(b'\n'):
            got += unit.recv(100)
        self.assertEqual(got, b'G 00401\n')
        unit.sendall(b'H\n')
        self.assertEqual(box.recv(100), b'H\n')
        time.sleep(0.2)
        with open(log) as f:
            self.assertEqual([l.split(' ', 1)[1] for l in f], ['BOX G 00401\n', 'CIC H\n'])


if __name__ == '__main__':
    unittest.main()
