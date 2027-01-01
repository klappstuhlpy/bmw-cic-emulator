"""The Combox asks about a connection that already failed (a refused pairing): the chip answers an error, it does not die."""
import os
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..', 'emulator'))
try:
    import combox_bt
except ImportError:
    combox_bt = None


@unittest.skipIf(combox_bt is None, 'needs Bumble')
class GoneConnection(unittest.TestCase):
    def test_commands_for_a_gone_connection(self):
        chip = mock.Mock()
        chip.find_classic_connection_by_handle.return_value = None
        for op in (0x0411, 0x0413, 0x041d):
            combox_bt.Chip.on_hci_command_packet(chip, mock.Mock(op_code=op, parameters=b'\0\0\0'))
            chip.status.assert_called_with(op, combox_bt.Err.UNKNOWN_CONNECTION_IDENTIFIER_ERROR)
        chip.do_041d.assert_not_called()


if __name__ == '__main__':
    unittest.main()
