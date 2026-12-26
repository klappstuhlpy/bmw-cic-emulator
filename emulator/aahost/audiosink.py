#!/usr/bin/env python3
"""emulator/aahost/audiosink.py LISTEN_PORT PCM_PORT LOG -- the sound of the emulated audio DSP (emulator/guest/fakes/dspipc, dra300.0).

QEMU's audio cic-hostpipe chardev connects to LISTEN_PORT; what arrives are the player's buffers as the DSP would get them: pseudo
packs (32 B header, WAVE or one AAC-LC access unit, padded to 4) with zeros in between.  Every client of PCM_PORT (the Workbench)
gets the sound as 16-bit little-endian, 48000 Hz, stereo.  Anything else than that goes through ffmpeg.  The guest sets the pace.
The pipe's reader never waits for a decoder or a client (QEMU writes it synchronously)."""
import os, queue, shutil, socket, subprocess, sys, threading

OUT = ('s16le', 48000, 2)


def adts(rate_index, n):
    """the 7-byte header ffmpeg needs before a raw AAC-LC stereo access unit of n bytes"""
    size = n + 7
    return bytes((0xff, 0xf1, 1 << 6 | rate_index << 2, 2 << 6 | size >> 11, size >> 3 & 0xff, (size & 7) << 5 | 0x1f, 0xfc))


def packs(buf):
    """([((codec, rate, channels), payload)], the unfinished rest) of the bytes of the audio pipe"""
    out, i = [], 0
    while True:
        k = buf.find(b'\x00\x00\x01\xba', i)
        if k < 0:
            return out, buf[max(i, len(buf) - 3):]
        if len(buf) - k < 32:
            return out, buf[k:]
        h = buf[k:k + 32]
        n = int.from_bytes(h[6:10], 'big')
        if n > 1 << 16:                                          # not a pack header
            i = k + 4
            continue
        if len(buf) - k - 32 < n:
            return out, buf[k:]
        data = buf[k + 32:k + 32 + n]
        i = k + 32 + (n + 3 & ~3)
        if h[14] == 0x50:
            codec = {8: 'u8', 16: 's16le', 24: 's24le', 32: 's32le'}.get(h[19])
            rate = int.from_bytes(h[20:24], 'big')
            if codec and h[18] in (1, 2) and 8000 <= rate <= 48000:
                out.append(((codec, rate, h[18]), data))
        elif h[14] == 0x44 and h[16] in (3, 4):
            out.append((('aac', 48000 if h[16] == 3 else 44100, 2), adts(h[16], n) + data))


def main(listen_port, pcm_port, logf):
    ff = os.environ.get('CIC_FFMPEG') or shutil.which('ffmpeg') or '/opt/homebrew/bin/ffmpeg'
    clients = []                                                 # one queue of PCM chunks per client

    def log(m):
        with open(logf, 'a') as f:
            f.write(m + '\n')

    def put(q, b):
        try:
            q.put_nowait(b)
        except queue.Full:                                       # a client or the decoder behind: what does not fit is lost
            pass

    def broadcast(b):
        for q in list(clients):
            put(q, b)

    def serve(c):
        q = queue.Queue(64)
        clients.append(q)
        try:
            while True:
                c.sendall(q.get())
        except OSError:
            pass
        finally:
            clients.remove(q)
            c.close()

    def listen(port):
        s = socket.socket()
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind(('127.0.0.1', port))
        s.listen(4)
        return s

    def accept(s):
        while True:
            threading.Thread(target=serve, args=(s.accept()[0],), daemon=True).start()

    def from_ffmpeg(p):
        rest = b''
        while True:
            b = p.stdout.read(65536)                             # unbuffered: what is there
            if not b:
                return
            b = rest + b
            n = len(b) & ~3                                      # whole stereo frames only
            broadcast(b[:n])
            rest = b[n:]

    def decode(q):
        fmt = p = None
        while True:
            f, data = q.get()
            if f != fmt or (p and p.poll() is not None):
                if p:
                    p.kill(); p.wait(); p = None
                fmt = f
                log('sound: %s %d Hz %d ch' % f)
                if f != OUT:
                    src = ['-f', 'aac'] if f[0] == 'aac' else ['-f', f[0], '-ar', str(f[1]), '-ac', str(f[2])]
                    try:
                        p = subprocess.Popen([ff, '-hide_banner', '-loglevel', 'error', '-probesize', '32', '-analyzeduration', '0'] + src +
                                             ['-i', 'pipe:0', '-f', 's16le', '-ar', '48000', '-ac', '2', '-flush_packets', '1', 'pipe:1'],
                                             stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=open(logf + '.ffmpeg', 'a'), bufsize=0)
                    except OSError as e:
                        log('ffmpeg does not start: %s' % e)
                        continue
                    threading.Thread(target=from_ffmpeg, args=(p,), daemon=True).start()
            if f == OUT:
                broadcast(data[:len(data) & ~3])
            elif p:
                try:
                    p.stdin.write(data)
                except OSError:
                    pass

    pipe, out = listen(listen_port), listen(pcm_port)
    q = queue.Queue(512)
    threading.Thread(target=accept, args=(out,), daemon=True).start()
    threading.Thread(target=decode, args=(q,), daemon=True).start()
    log('up: pipe %d, sound %d' % (listen_port, pcm_port))
    while True:
        c, _ = pipe.accept()
        buf = b''
        while True:
            try:
                b = c.recv(65536)
            except OSError:
                break
            if not b:
                break
            got, buf = packs(buf + b)
            for item in got:
                put(q, item)
        c.close()


if __name__ == '__main__':
    main(int(sys.argv[1]), int(sys.argv[2]), sys.argv[3])
