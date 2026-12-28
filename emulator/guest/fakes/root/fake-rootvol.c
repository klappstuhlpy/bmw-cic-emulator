/* fake-rootvol.c -- built as "CicHighEceUsaRoot": a stand-in for the memory of the car's main process that a volume popup reads
 * through /proc/<pid>/as.  It holds the ELF header words the popup checks for a software version and two objects with the class
 * pointer, id and value offsets the popup looks for.  It contains no BMW code, and nothing in it makes or changes sound: it tests
 * how a popup reads and draws, not what a car does.  Off unless started: `cic ctl rootvol on [version]`.
 *
 *   CicHighEceUsaRoot TEXT_SIZE DATA_VADDR VPTR_VOLUME VPTR_SOUND     (hex; the version table is in cic/control.py)
 *
 * It follows the lines appended to /dev/shmem/rootvol: +N, -N, mute (toggles), mute1, mute0, quit.                              */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

#define BASE  0x08040000u
#define ID    0x00010017u
#define MAX   57            /* F10 range as reported; not measured on other cars */

int main(int argc, char **argv)
{
    uint8_t *vol, *snd;
    uint32_t v[4];
    char line[32];
    FILE *f;
    long pos = 0;
    int i, level = 20, muted = 0;

    if (argc != 5) { fprintf(stderr, "usage: %s TEXT_SIZE DATA_VADDR VPTR_VOLUME VPTR_SOUND (hex)\n", argv[0]); return 2; }
    for (i = 0; i < 4; i++) v[i] = strtoul(argv[i + 1], 0, 16);

    /* this program is linked higher up (build.sh), so the address of the car's ELF header is free */
    if (mmap((void *)BASE, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON | MAP_FIXED, -1, 0) != (void *)BASE) {
        perror("ROOTVOL header page"); return 1;
    }
    memcpy((void *)BASE, "\177ELF", 4);
    *(volatile uint32_t *)(BASE + 0x84) = v[0];
    *(volatile uint32_t *)(BASE + 0x9c) = v[1];

    vol = calloc(1, 0x80);
    snd = calloc(1, 0x80);
    if (!vol || !snd) return 1;
    memcpy(vol + 0, &v[2], 4);
    memcpy(snd + 0, &v[3], 4);
    *(uint32_t *)(vol + 8) = *(uint32_t *)(snd + 8) = ID;
    strcpy((char *)vol + 0x3c, "Pers");

    fclose(fopen("/dev/shmem/rootvol", "a"));
    if ((f = fopen("/dev/shmem/rootvol", "r")) == NULL) return 1;
    fseek(f, 0, SEEK_END);
    pos = ftell(f);
    printf("ROOTVOL-UP pid %d\n", (int)getpid());
    fflush(stdout);
    for (;;) {
        *(volatile uint16_t *)(vol + 0x54) = level;
        *(volatile uint32_t *)(snd + 0x4c) = muted ? 4 : 0;      /* 4 = muted; the other states are not known */
        *(volatile uint8_t *)(snd + 0x60) = level;
        usleep(20000);
        clearerr(f);
        fseek(f, pos, SEEK_SET);
        while (fgets(line, sizeof line, f) && strchr(line, '\n')) {
            pos = ftell(f);
            if (!strncmp(line, "quit", 4)) return 0;
            if (!strncmp(line, "mute", 4)) muted = line[4] == '1' ? 1 : line[4] == '0' ? 0 : !muted;
            else if (line[0] == '+' || line[0] == '-') {
                level += atoi(line);
                level = level < 0 ? 0 : level > MAX ? MAX : level;
            }
        }
    }
}
