"""A USB stick in the emulated unit, as in the car: the car's own vdev-medialaunch mounts it (devb-umass) and its
proc_scriptlauncher decodes and runs the stick's copie_scr.sh.  The emulator image holds none of these, so they are copied
from the profile's car flash into the running unit's RAM when a device is first given to it; a reboot drops them.

EMULATOR ONLY: on the car /fs/usb0 is linked by CicHighEceUsaSecond, which does not run here; a small loop does it."""
import io

from files import Refused, car_files

CAR = ('sbin/devb-umass', 'usr/bin/vdev-medialaunch', 'usr/bin/proc_scriptlauncher', 'usr/lib/fs-dos.so',
       'etc/config/umass-enum-en5-in-car.cfg')

# waitfor takes fractions of a second, sleep does not
SCRIPT = '''cd /dev/shmem
/mnt/EFS_RO/opt/bin/chmod 755 devb-umass vdev-medialaunch proc_scriptlauncher fs-dos.so
ln -sP /dev/shmem/umass-enum-en5-in-car.cfg /etc/config/umass-enum.cfg
[ -d /HBpersistence ] || ln -sP /mnt/HBpersistence /HBpersistence
export PATH=/dev/shmem:$PATH LD_LIBRARY_PATH=/dev/shmem:/usr/lib:/lib:/lib/dll:/proc/boot
/usr/bin/waitfor /dev/io-usb/io-usb 60 || exit 1
/dev/shmem/vdev-medialaunch </dev/null >/dev/null 2>&1 &
/usr/bin/waitfor /dev/medialauncher 20 || exit 1
/dev/shmem/proc_scriptlauncher </dev/null >/dev/null 2>&1 &
SL=$!
/mnt/EFS_RO/bin/sleep 8      # it has to have asked for the events before it is held; a second is not enough here
# the launcher runs the stick the moment it hears of the mount: it is held until /fs/usb0 is there (it hears of it then)
(kill -STOP $SL
while :; do
    m=
    for d in /mnt/umass*; do [ -d "$d" ] && m=$d; break; done
    if [ -n "$m" ]; then
        [ -d /fs/usb0 ] || { rm -f /fs/usb0; ln -sP "$m" /fs/usb0; last=$m; kill -CONT $SL; }
    elif [ -L /fs/usb0 ]; then
        rm -f /fs/usb0
        # held again only once it has heard of the removal, which is after a still running stick script has ended
        until sloginfo | /mnt/EFS_RO/opt/bin/grep -q "REM_USB_MSD_$last"; do
            for d in /mnt/umass*; do [ -d "$d" ] && break 2; done
            /mnt/EFS_RO/bin/sleep 1
        done
        /mnt/EFS_RO/bin/sleep 2
        for d in /mnt/umass*; do [ -d "$d" ] || kill -STOP $SL; break; done
    fi
    /usr/bin/waitfor /dev/usb-poll 0.2 2>/dev/null
done) </dev/null >/dev/null 2>&1 &
echo USB-STICK-UP
'''


def setup(profile, sh, open_ftp):
    """start the stack in the running unit and say True; False when it is there already.  `sh` runs a guest command, `open_ftp` as in Files"""
    if 'MEDIA-YES' in sh('[ -e /dev/medialauncher ] && echo MEDIA-""YES'):
        return False
    found = car_files(profile, CAR)
    missing = [p for p in CAR if p not in found]
    if missing:
        raise Refused(409, 'the car flash of profile %s lacks %s' % (profile, ', '.join(missing)))
    ftp = open_ftp()
    try:
        for path, data in list(found.items()) + [('usbstick.sh', SCRIPT.encode())]:
            ftp.storbinary('STOR /dev/shmem/' + path.rsplit('/', 1)[-1], io.BytesIO(data))
    finally:
        ftp.close()
    out = sh('ksh /dev/shmem/usbstick.sh </dev/null')
    if 'USB-STICK-UP' not in out:
        raise Refused(409, 'the unit could not start its USB stick software: ' + out[-300:])
    return True


def replug(idents, send, pause):
    """devices that were there before the software: pulled and plugged in again, so the unit sees a stick arrive"""
    for ident in idents:
        send('usb del %s' % ident)
    if idents:
        pause(8)                  # the unit has to see them go, and the launcher to be held again
    for ident in idents:
        send('usb add %s' % ident)
