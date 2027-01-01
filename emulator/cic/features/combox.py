"""The Combox beside the CIC: its own software in an emulator of its own (emulator/combox.py), in the background.  It is there when the CIC is coded for
one (PHONE_TYPE = combox): fake-mtp reads the unit's coding and says so on the console.  The two are joined by a QEMU byte pipe
(emulator/guest/fakes/most-link.h)."""
import importlib.util
import os
import socket
import threading
import time

from .. import console
from ..qemu import free_ports


def missing() -> str:
    """why there is no Combox to start; '' = there is"""
    import combox
    if os.environ.get('CIC_COMBOX') == '0':
        return 'switched off (CIC_COMBOX=0): something in the CIC stands in for it'
    if not os.path.isfile(combox.IMAGE):
        return 'its image is not built: cic image build'
    if not importlib.util.find_spec('bumble'):
        return "its Bluetooth chip needs Bumble: pip install 'bumble==0.0.236'"
    return ''


def tee(port: int, log: str) -> int:
    """the Combox's end of the network through us: every whole line, with its time and who said it, into the file log.  The port for the Combox"""
    server = socket.create_server(('127.0.0.1', 0))
    lock = threading.Lock()

    def pump(a, b, who, f):
        rest = b''
        try:
            while data := a.recv(65536):
                b.sendall(data)
                *lines, rest = (rest + data).split(b'\n')
                with lock:
                    for line in lines:
                        f.write('%.3f %s %s\n' % (time.monotonic(), who, line.decode('ascii', 'replace')))
        except OSError:
            pass
        for s in (a, b):
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    def serve():
        f = open(log, 'a', buffering=1)
        while True:
            combox, _ = server.accept()
            try:
                cic = socket.create_connection(('127.0.0.1', port))
            except OSError:
                combox.close()                                   # QEMU connects again by itself
                continue
            threading.Thread(target=pump, args=(cic, combox, 'CIC', f), daemon=True).start()
            threading.Thread(target=pump, args=(combox, cic, 'BOX', f), daemon=True).start()

    threading.Thread(target=serve, daemon=True).start()
    return server.getsockname()[1]


class Combox:
    def __init__(self, out: str, heard: bool = False):
        self.heard = heard                                       # its sound goes where the CIC's goes with a window
        self.out, self.port, self.machine, self.over = os.path.join(out, 'combox'), free_ports(1)[0], None, False
        self.lack = missing()
        self.lock = threading.Lock()

    def qemu_args(self) -> list[str]:
        return [] if self.lack else ['-chardev', 'socket,id=combox,host=127.0.0.1,port=%d,server=on,wait=off' % self.port,
                                     '-device', 'cic-hostpipe,chardev=combox,addr=0x06000000']

    def watch(self, guest):
        threading.Thread(target=self._watch, args=(guest,), daemon=True).start()

    def _watch(self, guest):
        while not self.over and b'CIC-COMBOX ' not in guest.console:
            time.sleep(0.2)
        if self.over or b'CIC-COMBOX coded' not in guest.console:
            return
        if self.lack:
            console.say('This car is coded for a Combox (telephone, Bluetooth), but it is left out: %s' % self.lack)
            return
        import combox
        with self.lock:
            if self.over:
                return
            os.makedirs(self.out, exist_ok=True)
            self.machine = combox.Combox(self.out, tee(self.port, os.path.join(self.out, 'most.log')), heard=self.heard)
        if self.machine.boot():
            console.say('Combox started in the background (log: %s).' % self.out)
        elif not self.over:
            console.warn('the Combox did not start: %s/console.log' % self.out)

    def phone(self, what: str) -> str:
        phone = self.machine and self.machine.bt.phone
        if not phone:
            return 'ERR the Combox is not up (yet)'
        word, _, number = what.partition(' ')
        if word == 'ring' and number and phone.ag and not phone.call:
            self.machine.bt.do(lambda p: p.ring(number.strip()))
        elif word == 'hangup' and phone.call:
            self.machine.bt.do(lambda p: p.hang_up())
        elif word in ('play', 'pause'):
            try:
                if not phone.music.source:
                    return 'ERR its music is not connected to the car'
                if number:
                    import combox_bt
                    new = combox_bt.song(os.path.expanduser(number.strip()))
                    self.machine.bt.do(lambda p: p.music.choose(new))
                else:
                    self.machine.bt.do(lambda p: p.music.play(word == 'play'))
            except ValueError as e:
                return 'ERR %s' % e
        elif word:
            return 'ERR phone [ring NUMBER | hangup | play [FILE] | pause]: %s' % ('a call is on' if phone.call else 'no call' if phone.ag else 'it is not connected to the car')
        return '\n'.join(phone.events) or 'nothing yet'

    def stop(self):
        with self.lock:
            self.over = True
            if self.machine:
                self.machine.stop()
