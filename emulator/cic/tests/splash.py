"""The boot picture, drawn by the car's own layermanager (splashScreen= in its cfg).  The picture comes from the profile's imported flash
(fs0p2, the boot image), at run time only; CIC_SPLASH_PACK=<pack directory> applies a changed boot picture first (patched.bin of a
cic-bootscreen pack, original.bin must match this flash).  The test builds its own image (the unit image + the picture, libimg's PNG codec
and config from the car), cold boots it and takes screenshots until one shows the picture.  It does not boot the flash itself."""
import json
import os
import struct
import subprocess
import sys
import time
import zlib

import paths

from ..screen import rdiff, read_ppm
from .harness import Test

PACK_AT = 0x680000 - 0x280000        # a pack's bytes: chip offset 0x680000; fs0p2 starts at 0x280000
CAR = ('etc/splash_wide.png', 'etc/system/config/img.conf', 'lib/dll/img_codec_png.so')


def car_files(profile: str, pack: str | None) -> dict:
    sys.path.append(paths.IMAGE_BUILDER)
    import ifsinfo
    with open(os.path.join(paths.profile_data(profile), 'flash', 'fs0p2.img'), 'rb') as f:
        raw = bytearray(f.read())
    if pack:
        with open(os.path.join(pack, 'original.bin'), 'rb') as f:
            old = f.read()
        with open(os.path.join(pack, 'patched.bin'), 'rb') as f:
            new = f.read()
        if len(new) != len(old) or raw[PACK_AT:PACK_AT + len(old)] != old:
            raise RuntimeError('the pack was not made from the flash of profile %s: %s' % (profile, pack))
        raw[PACK_AT:PACK_AT + len(new)] = new
    raw = bytes(raw)
    head = ifsinfo.parse_startup_header(raw)
    image = ifsinfo.make_uncompressed(raw, head)[head['startup_size']:]
    return {e['path']: image[e['offset']:e['offset'] + e['fsize']] for e in ifsinfo.parse_imagefs(image)[1] if e.get('path') in CAR}


def png_to_ppm(png: bytes, path: str):
    """8-bit RGB, not interlaced: what the car's splash pictures are"""
    w, h, depth, colour, _, _, lace = struct.unpack('>IIBBBBB', png[16:29])
    if (depth, colour, lace) != (8, 2, 0):
        raise RuntimeError('unexpected PNG kind: depth %d colour %d interlace %d' % (depth, colour, lace))
    p, data = 8, b''
    while p + 8 <= len(png):
        n, kind = struct.unpack_from('>I4s', png, p)
        if kind == b'IDAT':
            data += png[p + 8:p + 8 + n]
        if kind == b'IEND':
            break
        p += 12 + n
    raw, line = zlib.decompress(data), 3 * w
    out, prev = bytearray(), bytearray(line)
    for y in range(h):
        kind, row = raw[y * (line + 1)], bytearray(raw[y * (line + 1) + 1:(y + 1) * (line + 1)])
        for i in range(line):
            a, b, c = row[i - 3] if i >= 3 else 0, prev[i], prev[i - 3] if i >= 3 else 0
            if kind == 1:
                row[i] = (row[i] + a) & 255
            elif kind == 2:
                row[i] = (row[i] + b) & 255
            elif kind == 3:
                row[i] = (row[i] + (a + b) // 2) & 255
            elif kind == 4:
                q = a + b - c
                row[i] = (row[i] + min((a, b, c), key=lambda v: abs(q - v))) & 255      # min keeps the first on a tie: a, b, c
        out += row
        prev = row
    with open(path, 'wb') as f:
        f.write(b'P6\n%d %d\n255\n' % (w, h) + out)


def build_image(profile: str, car: dict, out: str) -> str:
    stock = os.path.join(paths.SPECS, 'unit-%s.json' % profile)
    if not os.path.isfile(stock):
        raise RuntimeError('no %s: run `cic image build --profile %s` first' % (stock, profile))
    with open(stock) as f:
        spec = json.load(f)
    with open(os.path.join(paths.GUEST_BOOT, 'layermanager.cfg')) as f:
        cfg = f.read().rstrip() + '\nsplashScreen=/etc/splash.png\n'
    add = [('etc/splash.png', car['etc/splash_wide.png'], '0o444'), ('etc/layermanager.cfg', cfg.encode(), '0o444'),
           ('etc/system/config/img.conf', car['etc/system/config/img.conf'], '0o444'),
           ('proc/boot/img_codec_png.so', car['lib/dll/img_codec_png.so'], '0o555')]     # /lib/dll is not on the emulator's library path
    spec['files'] = [f for f in spec['files'] if f['path'] not in [a[0] for a in add]]
    for path, data, mode in add:
        src = os.path.join(out, os.path.basename(path))
        with open(src, 'wb') as f:
            f.write(data)
        spec['files'].append({'path': path, 'src': src, 'mode': mode, **({'align': 4096} if mode == '0o555' else {})})
    with open(os.path.join(out, 'spec.json'), 'w') as f:
        json.dump(spec, f, indent=1)
    ifs = os.path.join(out, 'splash.ifs')
    subprocess.run([sys.executable, os.path.join(paths.IMAGE_BUILDER, 'mkifs.py'), os.path.join(out, 'spec.json'), ifs], check=True,
                   stdout=subprocess.DEVNULL, env=dict(os.environ, CIC_PROFILE=profile))
    return ifs


def run(t: Test) -> int:
    profile = os.environ.get('CIC_PROFILE') or paths.DEFAULT_PROFILE
    pack = os.environ.get('CIC_SPLASH_PACK')
    car = car_files(profile, pack)
    found = all(n in car for n in CAR)
    t.C('the boot image has the picture, the PNG codec and its config', found, str(sorted(car)))
    if not found:
        return t.finish()
    want = os.path.join(t.out, 'want.ppm')
    png_to_ppm(car['etc/splash_wide.png'], want)
    w, h, pixels = read_ppm(want)
    lit = sum(1 for i in range(0, len(pixels), 3) if max(pixels[i:i + 3]) > 40)
    ifs = build_image(profile, car, t.out)
    best, shot = w * h, None
    with t.emu(image=ifs, profile=profile, snapshot='off', wait_ready=False) as e:
        end = time.time() + 600
        while time.time() < end and e.proc.poll() is None:
            p = e.ctl.shot('boot')
            d = rdiff(want, p) if p else -1
            if 0 <= d < best:
                best, shot = d, p
                t.result['picture'] = p
                if d <= lit // 20:
                    break
            if e.ctl.status()['boot'].get('ready_s'):       # the menu is up: the splash is over
                break
            time.sleep(0.2)
    t.C('a screenshot during the boot shows the boot picture', best <= lit // 20,
        '%d of %d lit pixels differ at best (%s)%s' % (best, lit, shot, ', pack %s' % os.path.basename(pack) if pack else ''))
    return t.finish()
