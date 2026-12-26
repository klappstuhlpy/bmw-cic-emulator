import importlib.util
import os
import unittest

spec = importlib.util.spec_from_file_location('audiosink', os.path.join(os.path.dirname(__file__), '..', '..', 'emulator', 'aahost', 'audiosink.py'))
audiosink = importlib.util.module_from_spec(spec)
spec.loader.exec_module(audiosink)


def pack(kind, data, codec):
    h = bytearray(32)
    h[2:6] = b'\x01\xba\x80\x00'
    h[6:10] = len(data).to_bytes(4, 'big')
    h[14] = kind
    h[16:24] = codec
    return bytes(h) + data + bytes(-len(data) % 4)


WAVE = pack(0x50, b'\x01\x02\x03\x04\x05\x06', b'\x00\x01\x02\x10' + (44100).to_bytes(4, 'big'))
AAC = pack(0x44, b'\x21\x00\x49', b'\x03' + bytes(7))


class Packs(unittest.TestCase):
    def test_both_kinds_between_zeros(self):
        got, rest = audiosink.packs(bytes(8) + WAVE + bytes(40) + AAC)
        self.assertEqual(got[0], (('s16le', 44100, 2), b'\x01\x02\x03\x04\x05\x06'))
        self.assertEqual(got[1][0], ('aac', 48000, 2))
        self.assertEqual(got[1][1], audiosink.adts(3, 3) + b'\x21\x00\x49')
        self.assertLess(len(rest), 4)

    def test_cut_anywhere(self):
        data = WAVE + AAC + WAVE
        for cut in range(len(data)):
            a, rest = audiosink.packs(data[:cut])
            b, _ = audiosink.packs(rest + data[cut:])
            self.assertEqual(len(a + b), 3, cut)

    def test_adts_length(self):
        h = audiosink.adts(4, 500)
        self.assertEqual((h[3] & 3) << 11 | h[4] << 3 | h[5] >> 5, 507)


if __name__ == '__main__':
    unittest.main()
