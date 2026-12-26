/* cpfeed.c -- EMULATOR test: plays an Annex-B H.264 file (access unit delimiters) into /cpl_live, the ring CarPlay's cicaalive
 * reads, with the plugin's own ring and avcC code (bmw-cic-mmi cpl/src/cic/dsp_ring.c, dsp_h264.c).  No iPhone needed.
 * usage: cpfeed FILE.h264 [seconds]   (loops the file at 30 fps) */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include "dsp_h264.h"
#include "dsp_ring.h"

static unsigned char f[4 << 20], au_out[1 << 20], avcc[DSP_VRING_CFGMAX];

static size_t next_aud(size_t i, size_t n)         /* offset of the next 00 00 00 01 09, else n */
{
    for (; i + 5 <= n; i++) if (!memcmp(f + i, "\0\0\0\1\11", 5)) return i;
    return n;
}

int main(int argc, char **argv)
{
    dsp_vring_hdr *r; FILE *in; size_t n, a, b; int secs = argc > 2 ? atoi(argv[2]) : 60, k = 0, sent = 0, configured = 0;
    if (argc < 2 || !(in = fopen(argv[1], "rb"))) { fprintf(stderr, "usage: cpfeed FILE.h264 [seconds]\n"); return 2; }
    n = fread(f, 1, sizeof f, in); fclose(in);
    if (next_aud(0, n) != 0 || n == sizeof f) { fprintf(stderr, "cpfeed: not an Annex-B stream with AUDs, or over 4 MiB\n"); return 2; }
    if (!(r = dsp_vring_map(DSP_VRING_NAME))) { perror("cpfeed: ring"); return 1; }
    r->cfg_len = 0;
    for (a = 0; k < secs * 30; k++, usleep(33000)) {
        struct dsp_au au;
        b = next_aud(a + 5, n);
        if (dsp_au_to_length4(f + a, b - a, au_out, sizeof au_out, &au)) { fprintf(stderr, "cpfeed: bad access unit\n"); return 1; }
        if (au.sps && au.pps) {
            struct dsp_sps s; size_t c = dsp_avcc_build(au.sps, au.sps_len, au.pps, au.pps_len, avcc, sizeof avcc);
            if (c && (r->cfg_len != c || memcmp(r->cfg, avcc, c)) && !dsp_sps_parse(au.sps, au.sps_len, &s)) {
                r->width = s.width; r->height = s.height; dsp_vring_set_config(r, avcc, c); configured = 1;
            }
        }
        /* a reader that just attached, or a drop, starts again at the file's first picture (an IDR) */
        if (r->want_idr) { r->want_idr = 0; if (a) { a = 0; continue; } }
        if (au.vcl && configured) {
            r->frames_in++;
            if (r->reader_pid && !dsp_vring_put(r, au_out, au.out_len, au.idr, dsp_now_us())) sent++;
        }
        a = b < n ? b : 0;
    }
    printf("cpfeed: %d pictures to the ring\n", sent);
    r->cfg_len = 0; r->cfg_gen++;
    return sent ? 0 : 1;
}
