/* popup-reader.c -- test reader that does what a volume popup does on the car: find the process CicHighEceUsaRoot, check the ELF
 * header words of its software version, scan its private read/write memory for the volume and sound objects by class pointer and
 * id, and poll them every 50 ms.  Read-only.  Mappings with PROT_NOCACHE are never read (reported to crash a real CIC).
 *
 *   popup-reader TEXT_SIZE DATA_VADDR VPTR_VOLUME VPTR_SOUND [SECONDS]     prints a line at every change                         */
#include <devctl.h>
#include <dirent.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/procfs.h>
#include <unistd.h>

#define CHUNK 0x8000
#define ID    0x00010017u

static uint32_t want[4];

static int rd(int fd, uint32_t va, void *p, int n)
{
    return lseek(fd, (off_t)va, SEEK_SET) == (off_t)va && read(fd, p, n) == n;
}

static int find_root(void)
{
    DIR *d = opendir("/proc");
    struct dirent *e;
    struct { procfs_debuginfo i; char path[256]; } m;
    char p[64];
    int fd;
    while (d && (e = readdir(d))) {
        const char *s;
        if (e->d_name[0] < '0' || e->d_name[0] > '9') continue;
        snprintf(p, sizeof p, "/proc/%s/as", e->d_name);
        if ((fd = open(p, O_RDONLY)) < 0) continue;
        memset(&m, 0, sizeof m);
        if (devctl(fd, DCMD_PROC_MAPDEBUG_BASE, &m, sizeof m, 0) == 0 &&
            (s = strstr(m.i.path, "CicHighEceUsaRoot")) && !s[17]) { closedir(d); return fd; }
        close(fd);
    }
    if (d) closedir(d);
    return -1;
}

static int scan(int fd, uint32_t *vol, uint32_t *snd)
{
    static procfs_mapinfo map[512];
    static uint32_t buf[CHUNK / 4];
    int n = 0, i;
    *vol = *snd = 0;
    if (devctl(fd, DCMD_PROC_MAPINFO, map, sizeof map, &n)) return 0;
    for (i = 0; i < n && i < 512; i++) {
        uint32_t a = (uint32_t)map[i].vaddr, end = a + (uint32_t)map[i].size;
        if (!(map[i].flags & PROT_READ) || !(map[i].flags & PROT_WRITE) || (map[i].flags & PROT_NOCACHE) ||
            (map[i].flags & MAP_TYPE) != MAP_PRIVATE) continue;
        for (; a < end; a += CHUNK) {
            int len = end - a < CHUNK ? end - a : CHUNK, w;
            if (!rd(fd, a, buf, len)) continue;
            for (w = 0; w < len / 4; w++) {
                char obj[0x64];
                if (buf[w] != want[2] && buf[w] != want[3]) continue;
                if (!rd(fd, a + 4 * w, obj, sizeof obj) || *(uint32_t *)(obj + 8) != ID) continue;
                if (buf[w] == want[2] && !strncmp(obj + 0x3c, "Pers", 5)) *vol = a + 4 * w;
                if (buf[w] == want[3]) *snd = a + 4 * w;
            }
        }
    }
    return *vol && *snd;
}

int main(int argc, char **argv)
{
    uint32_t vol = 0, snd = 0, hdr[2], vp, state;
    uint16_t level;
    uint8_t live;
    int fd, i, t, secs = argc > 5 ? atoi(argv[5]) : 600, last = -1;

    if (argc < 5) { fprintf(stderr, "usage: %s TEXT_SIZE DATA_VADDR VPTR_VOLUME VPTR_SOUND [SECONDS]\n", argv[0]); return 2; }
    for (i = 0; i < 4; i++) want[i] = strtoul(argv[i + 1], 0, 16);
    setvbuf(stdout, 0, _IOLBF, 0);
    if ((fd = find_root()) < 0) { puts("POPUP no CicHighEceUsaRoot"); return 1; }
    if (!rd(fd, 0x08040084, &hdr[0], 4) || !rd(fd, 0x0804009c, &hdr[1], 4) || hdr[0] != want[0] || hdr[1] != want[1]) {
        printf("POPUP wrong version: %08x %08x\n", (unsigned)hdr[0], (unsigned)hdr[1]);
        return 1;
    }
    for (t = 0; t < secs * 20; t++, usleep(50000)) {
        if (!vol || t % 400 == 0 || !rd(fd, vol, &vp, 4) || vp != want[2]) {
            if (!scan(fd, &vol, &snd)) { vol = 0; if (t % 100 == 0) puts("POPUP objects not found"); continue; }
            if (t == 0) printf("POPUP found volume %08x sound %08x\n", (unsigned)vol, (unsigned)snd);
        }
        if (!rd(fd, vol + 0x54, &level, 2) || !rd(fd, snd + 0x4c, &state, 4) || !rd(fd, snd + 0x60, &live, 1) || level > 62) continue;
        if (last != (level | live << 16 | (state == 4) << 24)) {
            last = level | live << 16 | (state == 4) << 24;
            printf("POPUP volume %u live %u%s\n", level, live, state == 4 ? " muted" : "");
        }
    }
    return 0;
}
