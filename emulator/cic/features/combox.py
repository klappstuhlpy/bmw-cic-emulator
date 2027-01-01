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


# The device list (NetworkMaster 02.00 0xA01) without a phone module, for a unit coded for a Combox and run without it: something in the CIC stands
# in for the Combox and needs to see the car's list.  Such a stand-in hooks the HMI well after the boot (20 s and more), and nobody answers when it
# asks, so the list goes out again later.
DEVICES = ('hex 00 3C 02 00 01 00 02 00 0A 01 0C 00 01 01 E5 01 01 02 E5 0F 01 03 E5 02 01 04 05 00 01 05 D1 02 01 06 C9 00 01 07 CF 01 01 08 10 01 '
           '01 09 6F 01 01 0A 82 00 01 0B E1 00 01 0C 03 00')
DEVICES_AFTER = (0, 30, 90)        # seconds after the HMI is ready


def switched_off() -> bool:
    return os.environ.get('CIC_COMBOX') == '0'


def missing() -> str:
    """why there is no Combox to start; '' = there is"""
    import combox
    if switched_off():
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

    def watch(self, guest, server):
        threading.Thread(target=self._watch, args=(guest, server), daemon=True).start()

    def _watch(self, guest, server):
        while not self.over and b'CIC-COMBOX ' not in guest.console:
            time.sleep(0.2)
        if self.over or b'CIC-COMBOX coded' not in guest.console:
            return
        if self.lack:
            console.say('This car is coded for a Combox (telephone, Bluetooth), but it is left out: %s' % self.lack)
            if switched_off():
                self.list_devices(server)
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

    def list_devices(self, server, pause: float = 1):
        """DEVICES to the HMI each time it is ready: after the boot and after every reset"""
        boot, due = None, []
        while not self.over:
            if server.is_ready():
                if len(server.s.guest.resets) != boot:
                    boot, due = len(server.s.guest.resets), [time.monotonic() + s for s in DEVICES_AFTER]
                if due and time.monotonic() >= due[0]:
                    due.pop(0)
                    server.run('inj ' + DEVICES)
            time.sleep(pause)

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
