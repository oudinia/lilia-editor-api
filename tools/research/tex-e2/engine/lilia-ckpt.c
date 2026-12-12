/* lilia-ckpt.c: fork checkpoints at line boundaries of the main file.
   #318 E2, research only (Lilia, 8 Dec 2026, Omar). Not for production.

   Included by texk/web2c/lib/texmfmp.c (pdfTeX) and texk/web2c/luatexdir/luatex.c (LuaTeX, LuaHBTeX), and called
   at the top of input_line(). Without LILIA_CKPT_DIR in the environment it does nothing: the engine is stock.

   How it works:
   - The main line is a normal compile. Before it reads line n of the main file (so the engine's whole state depends
     only on lines 1..n-1 and the files read so far), it may fork: at the forced lines, and every LILIA_CKPT_EVERY
     lines from LILIA_CKPT_FROM. The child is a frozen checkpoint: it holds a record of every open regular file
     (descriptor, flags, offset, path) and the main file's position, and waits on the FIFO <dir>/<n>.ctl. The parent
     makes the FIFO before the fork and writes <dir>/<n>.meta ("line offset pid files") after it, then carries on.
   - "R <lay> <body>\t<ack>\n" on the FIFO: the checkpoint forks a resumer and waits for it. The resumer gives itself
     private copies of every file it had open, then returns into input_line() and reads <body> from the same byte
     offset, i.e. from line n of the edited source. With <lay> = 1 it lays new checkpoints as it goes, by the same
     rule, so the next edit further down starts from the new text. When it exits, the checkpoint writes its exit
     status to <ack>. The checkpoint stays, so it can serve the next edit. "Q\n" ends it.
   - Private copies: a file open for writing (log, .aux, .toc, .out, the PDF) gets a new file at its path holding
     the first <offset> bytes of the checkpoint's copy, renamed into place, so no one else's file is ever truncated.
     A file open for reading is reopened through /proc/self/fd at its offset, so offsets are not shared. The working
     directory is entered again by its path. Everything
     else (TeX's memory, fonts, PDF object numbers, Lua) is the fork's copy.

   Environment:
     LILIA_CKPT_DIR     where the .meta and .ctl files go (on: the main line checkpoints)
     LILIA_CKPT_FILE    path of the main file (it is recognised by device and inode)
     LILIA_CKPT_FROM    first line number that may be a checkpoint (default 1)
     LILIA_CKPT_EVERY   a checkpoint every this many lines after LILIA_CKPT_FROM (default 0: forced lines only)
     LILIA_CKPT_FORCE   comma-separated line numbers that are always checkpoints (e.g. the \begin{document} line)
     LILIA_CKPT_MAX     at most this many checkpoints per process (default 64)
     LILIA_CKPT_PRELOAD pdfTeX: read the default font map (pdftex.map, 5.6 MB) before the first checkpoint instead of
                        at the first page, so no resume pays for it (default 1). The map is the same either way, as
                        long as no unprefixed \pdfmapfile or \pdfmapline comes later (it would have replaced the
                        default map); the byte-for-byte PDF check catches that case.
*/
#ifndef LILIA_CKPT_C
#define LILIA_CKPT_C 1
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdio_ext.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

#define LCK_MAXFD 256
#define LCK_PATH 4096

struct lck_fd { int fd; int flags; off_t off; char path[LCK_PATH]; };

static int lck_state = -1;          /* -1 not read yet, 0 off, 1 main line, 2 resumer */
static const char *lck_dir;
static dev_t lck_dev;
static ino_t lck_ino;
static FILE *lck_main;
static long lck_line, lck_from = 1, lck_every, lck_max = 64, lck_count;
static int lck_preload = 1;
static long lck_force[64];
static int lck_nforce;
static struct lck_fd lck_fds[LCK_MAXFD];
static int lck_nfds;
static long lck_main_off;
static char lck_cwd[LCK_PATH];

static void lck_init(void)
{
    const char *file = getenv("LILIA_CKPT_FILE"), *v;
    struct stat st;
    lck_state = 0;
    lck_dir = getenv("LILIA_CKPT_DIR");
    if (!lck_dir || !*lck_dir || !file || stat(file, &st) != 0)
        return;
    lck_dev = st.st_dev;
    lck_ino = st.st_ino;
    if ((v = getenv("LILIA_CKPT_FROM")))
        lck_from = atol(v);
    if ((v = getenv("LILIA_CKPT_EVERY")))
        lck_every = atol(v);
    if ((v = getenv("LILIA_CKPT_PRELOAD")))
        lck_preload = atoi(v);
    if ((v = getenv("LILIA_CKPT_MAX")))
        lck_max = atol(v);
    if ((v = getenv("LILIA_CKPT_FORCE"))) {
        char *s = strdup(v), *p, *save = NULL;
        for (p = strtok_r(s, ",", &save); p && lck_nforce < 64; p = strtok_r(NULL, ",", &save))
            lck_force[lck_nforce++] = atol(p);
        free(s);
    }
    lck_state = 1;
}

/* Every open regular file, as it is now. */
static void lck_record(FILE *f)
{
    DIR *d = opendir("/proc/self/fd");
    struct dirent *e;
    int dfd;
    lck_nfds = 0;
    if (!d)
        return;
    dfd = dirfd(d);
    while ((e = readdir(d)) && lck_nfds < LCK_MAXFD) {
        struct lck_fd *r = &lck_fds[lck_nfds];
        struct stat st;
        char link[64];
        ssize_t n;
        int fd;
        if (e->d_name[0] == '.')
            continue;
        fd = atoi(e->d_name);
        if (fd <= 2 || fd == dfd || fstat(fd, &st) != 0 || !S_ISREG(st.st_mode))
            continue;
        r->fd = fd;
        r->flags = fcntl(fd, F_GETFL);
        r->off = lseek(fd, 0, SEEK_CUR);
        snprintf(link, sizeof link, "/proc/self/fd/%d", fd);
        n = readlink(link, r->path, LCK_PATH - 1);
        if (n < 0)
            continue;
        r->path[n] = 0;
        lck_nfds++;
    }
    closedir(d);
    lck_main_off = ftell(f);
    if (!getcwd(lck_cwd, sizeof lck_cwd))
        lck_cwd[0] = 0;
}

static int lck_copy_prefix(int from, int to, off_t len)
{
    static char buf[1 << 20];
    off_t in = 0;
    while (in < len) {
        ssize_t k = pread(from, buf, len - in < (off_t) sizeof buf ? (size_t) (len - in) : sizeof buf, in);
        if (k <= 0 || (write)(to, buf, (size_t) k) != k)
            return -1;
        in += k;
    }
    return 0;
}

/* In the resumer: private copies of every recorded file, then the edited body from the same offset. */
static int lck_resume(FILE *f, const char *body)
{
    int i, nfd;
    mode_t um = umask(0);
    umask(um);
    /* The working directory by its path again: the folder may have been emptied and made anew since the checkpoint
       (LuaTeX's PDF backend calls getcwd() at the end, and kpathsea looks in "."). */
    if (lck_cwd[0] && chdir(lck_cwd) != 0)
        return -1;
    for (i = 0; i < lck_nfds; i++) {
        struct lck_fd *r = &lck_fds[i];
        if (r->fd == fileno(f))
            continue;
        if ((r->flags & O_ACCMODE) != O_RDONLY) {
            char tmp[LCK_PATH + 16];
            char *del = strstr(r->path, " (deleted)");
            if (del)
                *del = 0;
            snprintf(tmp, sizeof tmp, "%s.ckXXXXXX", r->path);
            nfd = mkstemp(tmp);
            if (nfd < 0)
                return -1;
            fchmod(nfd, 0666 & ~um);
            {
                /* The descriptor is write-only: read the checkpoint's copy through a new read-only open of it. */
                char link[64];
                int src;
                snprintf(link, sizeof link, "/proc/self/fd/%d", r->fd);
                src = open(link, O_RDONLY);
                if (src < 0 || lck_copy_prefix(src, nfd, r->off) != 0 || rename(tmp, r->path) != 0)
                    return -1;
                close(src);
            }
        } else {
            char link[64];
            snprintf(link, sizeof link, "/proc/self/fd/%d", r->fd);
            nfd = open(link, O_RDONLY);
            if (nfd < 0)
                return -1;
        }
        if (dup2(nfd, r->fd) < 0)
            return -1;
        close(nfd);
        fcntl(r->fd, F_SETFL, r->flags & (O_APPEND | O_NONBLOCK));
        lseek(r->fd, r->off, SEEK_SET);
    }
    nfd = open(body, O_RDONLY);
    if (nfd < 0 || lseek(nfd, lck_main_off, SEEK_SET) != lck_main_off || dup2(nfd, fileno(f)) < 0)
        return -1;
    close(nfd);
    __fpurge(f);
    return 0;
}

/* The frozen checkpoint. Returns only in a resumer. */
static void lck_serve(FILE *f, long line)
{
    char ctl[LCK_PATH], buf[2 * LCK_PATH + 8];
    signal(SIGINT, SIG_DFL);
    snprintf(ctl, sizeof ctl, "%s/%ld.ctl", lck_dir, line);
    for (;;) {
        ssize_t n;
        int fd = open(ctl, O_RDONLY);
        if (fd < 0) {
            if (errno == EINTR)
                continue;
            _exit(113);
        }
        n = (read)(fd, buf, sizeof buf - 1);   /* web2c defines read() as a macro */
        close(fd);
        if (n <= 0)
            continue;
        buf[n] = 0;
        if (buf[0] == 'Q')
            _exit(0);
        if (buf[0] == 'R' && buf[1] == ' ' && (buf[2] == '0' || buf[2] == '1') && buf[3] == ' ') {
            int lay = buf[2] == '1';
            char *body = buf + 4, *ack = strchr(body, '\t'), *nl;
            pid_t p;
            int st = 0, a;
            if (!ack)
                continue;
            *ack++ = 0;
            if ((nl = strchr(ack, '\n')))
                *nl = 0;
            p = fork();
            if (p == 0) {
                lck_state = lay ? 1 : 2;
                lck_count = 0;
                if (lck_resume(f, body) != 0) {
                    fprintf(stderr, "lilia-ckpt: resume failed: %s\n", strerror(errno));
                    _exit(114);
                }
                return;
            }
            if (p > 0)
                waitpid(p, &st, 0);
            a = open(ack, O_WRONLY);
            if (a >= 0) {
                dprintf(a, "%d\n", p < 0 ? 115 : WIFEXITED(st) ? WEXITSTATUS(st) : 128 + WTERMSIG(st));
                close(a);
            }
        }
    }
}

/* Fork a frozen checkpoint before line <line>; the caller carries on. */
static void lck_lay(FILE *f, long line)
{
    char ctl[LCK_PATH], meta[LCK_PATH], tmp[LCK_PATH + 8];
    FILE *m;
    pid_t p;
#if defined (pdfTeX) && !defined (LILIA_CKPT_LUATEX)
    if (lck_preload && lck_count == 0 && lck_state == 1)
        fm_read_info();             /* the default map, if not read yet (it does nothing otherwise) */
#endif
    fflush(NULL);
    lck_record(f);
    snprintf(ctl, sizeof ctl, "%s/%ld.ctl", lck_dir, line);
    unlink(ctl);
    if (mkfifo(ctl, 0600) != 0)
        return;
    p = fork();
    if (p == 0) {
        lck_serve(f, line);
        return;                     /* a resumer, reading the edited body from here */
    }
    if (p < 0) {
        unlink(ctl);
        return;
    }
    snprintf(meta, sizeof meta, "%s/%ld.meta", lck_dir, line);
    snprintf(tmp, sizeof tmp, "%s.tmp", meta);
    m = fopen(tmp, "w");
    if (m) {
        fprintf(m, "%ld %ld %d %d\n", line, lck_main_off, (int) p, lck_nfds);
        fclose(m);
        rename(tmp, meta);
    }
    lck_count++;
}

static void lilia_ckpt_hook(FILE *f)
{
    int i, force = 0;
    if (lck_state == 0)
        return;
    if (lck_state < 0) {
        lck_init();
        if (lck_state == 0)
            return;
    }
    if (!lck_main) {
        struct stat st;
        if (fstat(fileno(f), &st) != 0 || st.st_dev != lck_dev || st.st_ino != lck_ino)
            return;
        lck_main = f;
    }
    if (f != lck_main)
        return;
    lck_line++;                     /* the line about to be read */
    if (lck_state != 1 || lck_line < lck_from || lck_count >= lck_max)
        return;
    for (i = 0; i < lck_nforce; i++)
        if (lck_force[i] == lck_line)
            force = 1;
    if (!force && (lck_every <= 0 || (lck_line - lck_from) % lck_every != 0))
        return;
    lck_lay(f, lck_line);
}
#endif
