#!/usr/bin/env python3
"""test.py UNIT CICAALIVE -- CarPlay's picture chain in a RUNNING emulated unit (started with --enable-apps), no iPhone:
synthetic 1280x480 H.264 -> cpfeed -> /cpl_live -> CarPlay's cicaalive -> fake video DSP -> host decoder -> CIC panel.
CICAALIVE: the plugin build's cicaalive. Needs build.sh run first. PASS = the panel shows the test pattern."""
import hashlib, os, subprocess, sys, tempfile, time

HERE = os.path.dirname(os.path.abspath(__file__))
EMU = os.path.abspath(os.path.join(HERE, '..', '..', '..', '..'))
unit, cicaalive = sys.argv[1], sys.argv[2]
os.environ['CIC_TARGET'] = 'emu:' + unit
sys.path[:0] = [EMU + '/emulator', EMU + '/car/installer', EMU + '/car/tools']
import cictarget, stage
from cic import screen

def ctl(*a):
    return subprocess.run([sys.executable, '-m', 'cic', 'ctl', '--unit', unit, *a], check=True, capture_output=True, text=True,
                          env=dict(os.environ, PYTHONPATH=EMU + '/emulator')).stdout.strip()

tmp = tempfile.mkdtemp()
clip = tmp + '/clip.h264'
ff = os.environ.get('CIC_FFMPEG') or 'ffmpeg'
# four flat quadrants: red, green / blue, white -- told apart on the panel, and lost if the picture is cut instead of squeezed
subprocess.run([ff, '-loglevel', 'error', '-f', 'lavfi', '-i', 'color=red:s=640x240:r=30', '-f', 'lavfi', '-i', 'color=lime:s=640x240:r=30',
                '-f', 'lavfi', '-i', 'color=blue:s=640x240:r=30', '-f', 'lavfi', '-i', 'color=white:s=640x240:r=30', '-filter_complex',
                '[0][1]hstack[a];[2][3]hstack[b];[a][b]vstack', '-t', '2', '-pix_fmt', 'yuv420p', '-c:v', 'libx264', '-profile:v', 'baseline',
                '-g', '15', '-x264-params', 'aud=1', '-f', 'h264', clip], check=True)
tc = cictarget.config()
assert tc.get('CIC_TARGET_KIND') == 'emu', 'not the emulator: stop'
ftp = stage.ftp(tc)
stage.mkd_tree(ftp, ['/mnt/hbdebug/cppic'])
files = [('cpfeed', open(HERE + '/build/cpfeed', 'rb').read(), 0o755), ('cicaalive', open(cicaalive, 'rb').read(), 0o755),
         ('clip.h264', open(clip, 'rb').read(), 0o644),
         ('dev-dspipc', open(EMU + '/emulator/guest/fakes/dspipc/build/fake-dspipc', 'rb').read(), 0o755)]
for n, _, _ in files:
    try:
        ftp.delete('/mnt/hbdebug/cppic/' + n)
    except stage.ftplib.error_perm:
        pass
stage.put_files(ftp, [('/mnt/hbdebug/cppic/' + n, d, m) for n, d, m in files])
D = '/mnt/hbdebug/cppic'
# this unit's image may hold an older DSP stand-in: the one just built replaces it for this run.  The flag file makes it take
# 1280 wide pictures, as the car does with the c64avc image dspload links.
ctl('sh', 'touch /mnt/hbdebug/dsp-c64avc; slay -f cicaalive cpfeed dev-dspipc; %s/dev-dspipc > /dev/shmem/cppic-dsp.log & waitfor /dev/dspipc/dm642.0/ctrl 10' % D)
try:
    ctl('sh', '%s/cpfeed %s/clip.h264 40 > /dev/shmem/cpfeed.log & sleep 1; LD_LIBRARY_PATH=/lib:$LD_LIBRARY_PATH %s/cicaalive live /dev/shmem/cicaalive.log > /dev/shmem/cica.out 2>&1 & sleep 1' % (D, D, D))
    time.sleep(15)
    shot = ctl('shot', 'carplay-pic').split()[-1]
    ppm = shot[:-4] + '.ppm'
    w, h, a = screen.read_ppm(ppm)
    def px(x, y):
        return tuple(c > 128 for c in a[(y * w + x) * 3:(y * w + x) * 3 + 3])
    got = [px(w // 4, h // 4), px(3 * w // 4, h // 4), px(w // 4, 3 * h // 4), px(3 * w // 4, 3 * h // 4)]
    ok = got == [(True, False, False), (False, True, False), (False, False, True), (True, True, True)]
    print('screenshot', shot)
    print('PASS' if ok else 'FAIL: quadrant colours %s' % got)
    if not ok:
        print(ctl('sh', 'cat /dev/shmem/cpfeed.log /dev/shmem/cica.out /dev/shmem/cicaalive.log /dev/shmem/cppic-dsp.log'))
finally:
    ctl('sh', 'slay -f cicaalive cpfeed; rm /mnt/hbdebug/dsp-c64avc')
sys.exit(0 if ok else 1)
