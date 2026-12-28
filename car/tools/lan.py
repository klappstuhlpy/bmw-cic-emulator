"""TCP connections to a CIC, for every tool that talks to one: plain Python sockets, nothing else to install.

macOS can keep a program off the cable (System Settings, Privacy & Security, Local Network): Homebrew's Python then gets "No route to
host" while Apple's own programs reach the unit in the same second.  Only then, and only on a Mac, the connection goes through the
/usr/bin/nc that every Mac has."""
import errno
import os
import socket
import subprocess
import sys
import threading

NC = '/usr/bin/nc'


def _kept_off(e: OSError) -> bool:
    return sys.platform == 'darwin' and e.errno == errno.EHOSTUNREACH and os.path.exists(NC)


def connect(host: str, port: int, secs: float = 5) -> socket.socket:
    """a connection, made within SECS; reading from it then waits without a limit.  OSError when there is none.  Through nc a failure
    shows only as an end of the data"""
    try:
        s = socket.create_connection((host, int(port)), secs)
        s.settimeout(None)
        s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        return s
    except OSError as e:
        if not _kept_off(e):
            raise
    ours, theirs = socket.socketpair()
    with theirs:
        p = subprocess.Popen([NC, '-G', '%g' % secs, host, str(port)], stdin=theirs, stdout=theirs, stderr=subprocess.DEVNULL, start_new_session=True)
    threading.Thread(target=p.wait, daemon=True).start()        # it ends when our side is closed
    return ours


def answers(host: str, port: int, secs: float = 2) -> bool:
    """whether something listens there; nothing is sent"""
    try:
        socket.create_connection((host, int(port)), secs).close()
        return True
    except OSError as e:
        if not _kept_off(e):
            return False
    try:
        return subprocess.run([NC, '-G', '%g' % secs, '-z', host, str(port)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                              stderr=subprocess.DEVNULL, timeout=secs + 3).returncode == 0
    except (subprocess.TimeoutExpired, OSError):
        return False
