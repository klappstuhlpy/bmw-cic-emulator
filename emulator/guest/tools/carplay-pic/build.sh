#!/bin/sh
# build.sh [bmw-cic-mmi checkout] -- cpfeed for QNX 6.3.2 SH4 into build/ (the plugin sources are only read)
# On WSL run it from a Linux-side checkout: the 32-bit compiler cannot read files under /mnt/c.
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
. "$HERE/../../../paths.sh"
MMI=${1:-$ROOT/../bmw-cic-mmi}
mkdir -p "$HERE/build"
docker run --rm --platform linux/386 --entrypoint sh \
    -v "$SDK:/sdk:ro" -v "$HERE:/w" -v "$MMI/cpl/src:/mmi:ro" bmw-cic-sh4-sdk:qnx632 -c '
set -eu
sh /usr/local/bin/setup-sdk.sh >/dev/null 2>&1
export PATH="$QNX_HOST/usr/bin:$PATH"
X=sh-unknown-nto-qnx6.3.0
$X-gcc -m4 -O2 -std=gnu99 -Wall -I/mmi/cic -o /w/build/cpfeed /w/cpfeed.c /mmi/cic/dsp_ring.c /mmi/cic/dsp_h264.c
$X-strip /w/build/cpfeed
'
ls -l "$HERE/build/cpfeed"
