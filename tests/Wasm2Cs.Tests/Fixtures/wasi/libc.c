// A guest of the WASI tests: it uses wasi-libc as programs do and prints what it saw.
// Rebuild libc.wasm with scripts/build-wasi-fixture.sh.
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/random.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

static int cmp(const void *a, const void *b) { return strcmp(*(char *const *)a, *(char *const *)b); }

int main(int argc, char **argv) {
    printf("argc=%d", argc);
    for (int i = 1; i < argc; i++) printf(" [%s]", argv[i]);
    printf("\n");
    const char *v = getenv("GREETING");
    printf("GREETING=%s\n", v ? v : "(none)");

    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    printf("realtime after 2020: %d\n", ts.tv_sec > 1577836800);
    unsigned char rnd[16];
    printf("getentropy: %d\n", getentropy(rnd, sizeof rnd));

    char line[128];
    if (fgets(line, sizeof line, stdin)) printf("stdin: %s", line);

    // Files in the preopened directory /work.
    FILE *f = fopen("/work/a.txt", "w");
    if (!f) { printf("fopen: %s\n", strerror(errno)); return 1; }
    fprintf(f, "line one\nline two\n");
    fclose(f);
    f = fopen("/work/a.txt", "a");
    fputs("line three\n", f);
    fclose(f);
    f = fopen("/work/a.txt", "r");
    int lines = 0;
    while (fgets(line, sizeof line, f)) lines++;
    fseek(f, 5, SEEK_SET);
    printf("lines=%d at5=%c\n", lines, fgetc(f));
    fclose(f);

    struct stat st;
    stat("/work/a.txt", &st);
    printf("size=%lld reg=%d\n", (long long)st.st_size, S_ISREG(st.st_mode));

    mkdir("/work/dir", 0755);
    rename("/work/a.txt", "/work/dir/b.txt");
    printf("old gone: %d\n", access("/work/a.txt", F_OK) != 0 && errno == ENOENT);
    symlink("dir/b.txt", "/work/link");
    char target[64] = {0};
    readlink("/work/link", target, sizeof target - 1);
    printf("readlink=%s\n", target);
    int fd = open("/work/link", O_RDONLY);
    char buf[9] = {0};
    read(fd, buf, 8);
    close(fd);
    printf("through link=%s\n", buf);

    DIR *d = opendir("/work");
    char *names[16];
    int n = 0;
    struct dirent *e;
    while ((e = readdir(d)) && n < 16) names[n++] = strdup(e->d_name);
    closedir(d);
    qsort(names, n, sizeof names[0], cmp);
    printf("ls /work:");
    for (int i = 0; i < n; i++) printf(" %s", names[i]);
    printf("\n");

    printf("escape: %d\n", open("/work/../../etc/passwd", O_RDONLY) < 0);
    printf("outside preopens: %d\n", fopen("/etc/passwd", "r") == NULL);
    printf("rmdir non-empty: %d\n", rmdir("/work/dir") != 0 && errno == ENOTEMPTY);
    unlink("/work/link");
    unlink("/work/dir/b.txt");
    printf("rmdir: %d\n", rmdir("/work/dir"));

    fprintf(stderr, "to stderr\n");
    fflush(stdout);
    return 3;
}
