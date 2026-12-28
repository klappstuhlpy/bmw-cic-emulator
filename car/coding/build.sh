#!/bin/sh
# car/coding/build.sh -- build codewrite for QNX 6.3.2 SH4 (SDK container): one file for the emulated units and the car.
# The result is in the repository, so only a change of codewrite.c needs this: commit codewrite and SHA256SUMS with it
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
. "$HERE/../../emulator/paths.sh"
docker run --rm --platform linux/386 --entrypoint sh -v "$SDK:/sdk:ro" -v "$HERE:/w" bmw-cic-sh4-sdk:qnx632 -c '
set -eu
sh /usr/local/bin/setup-sdk.sh >/dev/null 2>&1
export PATH="$QNX_HOST/usr/bin:$PATH"
cd /w
sh-unknown-nto-qnx6.3.0-gcc -m4 -O2 -std=gnu99 -Wall -s -o codewrite codewrite.c
sh-unknown-nto-qnx6.3.0-nm -D codewrite | grep " U " || true
ls -l codewrite
'
cd "$HERE"
python3 -I -c "import hashlib; [print(hashlib.sha256(open(f, 'rb').read()).hexdigest(), '', f) for f in ('codewrite', 'codewrite.c')]" > SHA256SUMS
