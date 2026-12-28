#!/bin/sh
# emulator/guest/fakes/root/build.sh -- fake-root (Root's video displayable) + vctl (test tool: Root's /dev/videoctrl calls) for QNX 6.3.2
# SH4 (SDK container, as fakes/mtp/build.sh).  The layermanager client library is a link-only stub; the unit has the car's.
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
. "$HERE/../../../paths.sh"
docker run --rm --platform linux/386 --entrypoint sh \
    -v "$SDK:/sdk:ro" -v "$HERE:/w" bmw-cic-sh4-sdk:qnx632 -c '
set -eu
sh /usr/local/bin/setup-sdk.sh >/dev/null 2>&1
export PATH="$QNX_HOST/usr/bin:$PATH"
mkdir -p /w/build && cd /w/build
X=sh-unknown-nto-qnx6.3.0
L=libproject_qnxapp_collect_srvlayermanager_client.so
{ echo ".text"; for n in lmgrComponentConnect lmgrRegisterDisplayable lmgrShowDisplayables lmgrResizeDisplayable lmgrSetDestinationViewport; do printf ".global %s\n.type %s,@function\n%s:\n .long 0\n" $n $n $n; done; } > stub.s
$X-as -little -o stub.o stub.s; $X-ld -EL -shared -soname $L -o $L stub.o
$X-gcc -m4 -O2 -std=gnu99 -Wall -o fake-root ../fake-root.c ./$L -L$QNX_TARGET/shle/lib -L$QNX_TARGET/shle/usr/lib
$X-gcc -m4 -O2 -std=gnu99 -Wall -o vctl ../vctl.c ./$L -L$QNX_TARGET/shle/lib -L$QNX_TARGET/shle/usr/lib
# linked above 0x08040000: it maps its own page there, with the header words of the main process of the car
$X-ld --verbose | sed -n "/^===/,/^===/{/^===/d;p}" | sed "s/0x08040000/0x08100000/g" > hi.ld
$X-gcc -m4 -O2 -std=gnu99 -Wall -Wl,-T,hi.ld -o CicHighEceUsaRoot ../fake-rootvol.c
$X-gcc -m4 -O2 -std=gnu99 -Wall -o popup-reader ../popup-reader.c
$X-strip fake-root vctl CicHighEceUsaRoot popup-reader
ls -l fake-root vctl CicHighEceUsaRoot popup-reader
'
