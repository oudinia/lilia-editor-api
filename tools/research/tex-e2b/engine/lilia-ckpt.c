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

#define LCK_S __attribute__((section("lilia_state")))   /* E2b: kept out of the state digest */

static int lck_state LCK_S = -1;          /* -1 not read yet, 0 off, 1 main line, 2 resumer */
static const char *lck_dir LCK_S;
static dev_t lck_dev LCK_S;
static ino_t lck_ino LCK_S;
static FILE *lck_main LCK_S;
static long lck_line LCK_S, lck_from LCK_S = 1, lck_every LCK_S, lck_max LCK_S = 64, lck_count LCK_S;
static int lck_preload LCK_S = 1;
static long lck_force[64] LCK_S;
static int lck_nforce LCK_S;
static struct lck_fd lck_fds[LCK_MAXFD] LCK_S;
static int lck_nfds LCK_S;
static long lck_main_off LCK_S;
static char lck_cwd[LCK_PATH] LCK_S;
static int lck_e2b LCK_S;          /* LILIA_CKPT_E2B: canonical free lists and a state digest at every checkpoint line */
static long lck_try_from LCK_S;    /* an answering resumer: from this line on, hand off when the state matches */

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
    if ((v = getenv("LILIA_CKPT_E2B")))
        lck_e2b = atoi(v);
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
    static char buf[1 << 20] LCK_S;
    off_t in = 0;
    while (in < len) {
        ssize_t k = pread(from, buf, len - in < (off_t) sizeof buf ? (size_t) (len - in) : sizeof buf, in);
        if (k <= 0 || (write)(to, buf, (size_t) k) != k)
            return -1;
        in += k;
    }
    return 0;
}

#if defined (pdfTeX) && !defined (LILIA_CKPT_LUATEX)
#define LCK_E2B 1
/* ---- E2b (pdfTeX only): reuse the old run's pages once the new run's state matches the old run's. ----

   Canonical free lists. TeX's state after an edit holds the same data as the old run's, but at other addresses: the
   edited paragraph took a different number of nodes, so every later allocation landed elsewhere. At every checkpoint
   line (forced or every-k, whether a checkpoint is laid or not, in the main line and in every resumer alike) the free
   lists are put in address order and the free words zeroed: the one-word stack, and the variable-size ring after
   merging neighbours (get_node(2^30), as INITEX's sort_avail). From then on, both runs allocate alike whenever their
   live data are alike, and two equal states are equal byte for byte.

   The digest. A hash of the state that the rest of the run can depend on: mem's two used regions, eqtb, the hash
   table, the stacks up to their pointers, the string pool, the font arrays, the PDF writer's arrays (object table
   without the byte offsets, buffers up to their pointers), and the program's .data and .bss without the PDF byte
   offset variables, a few growable arrays' pointers and this file's own section. The byte check against cold is the
   judge of whether the list is complete. */
#include <malloc.h>
typedef unsigned long long lck_u64;
extern char __data_start[], _edata[], __bss_start[], _end[];
extern char __start_lilia_state[], __stop_lilia_state[];
#define LCK_NULL (-268435455L)

static int lck_cmp_hw(const void *a, const void *b)
{
    halfword x = *(const halfword *) a, y = *(const halfword *) b;
    return x < y ? -1 : x > y;
}

static void lck_canon(void)
{
    memoryword *m = zmem;
    halfword p, *v;
    long n = 0, i;
    for (p = avail; p != LCK_NULL; p = m[p].hh.v.RH)
        n++;
    if (n > 0 && (v = malloc(n * sizeof *v))) {
        for (i = 0, p = avail; p != LCK_NULL; p = m[p].hh.v.RH)
            v[i++] = p;
        qsort(v, n, sizeof *v, lck_cmp_hw);
        for (i = 0; i < n; i++) {
            m[v[i]].hh.v.LH = 0;
            m[v[i]].hh.v.RH = i + 1 < n ? v[i + 1] : LCK_NULL;
        }
        avail = v[0];
        free(v);
    }
    getnode(1073741824L);           /* merges adjacent free areas */
    n = 0;
    p = rover;
    do {
        n++;
        p = m[p + 1].hh.v.RH;
    } while (p != rover);
    if (!(v = malloc(n * sizeof *v)))
        return;
    i = 0;
    p = rover;
    do {
        v[i++] = p;
        p = m[p + 1].hh.v.RH;
    } while (p != rover);
    qsort(v, n, sizeof *v, lck_cmp_hw);
    for (i = 0; i < n; i++) {
        halfword q = v[i], size = m[q].hh.v.LH;
        m[q + 1].hh.v.LH = v[(i + n - 1) % n];
        m[q + 1].hh.v.RH = v[(i + 1) % n];
        if (size > 2)
            memset(&m[q + 2], 0, (size_t) (size - 2) * sizeof(memoryword));
    }
    rover = v[0];
    free(v);
}

static lck_u64 lck_h(lck_u64 h, const void *p, size_t n)
{
    const unsigned char *c = p;
    lck_u64 w;
    while (n >= 8) {
        memcpy(&w, c, 8);
        h = (h ^ w) * 0x9E3779B97F4A7C15ULL;
        h ^= h >> 29;
        c += 8;
        n -= 8;
    }
    while (n--)
        h = (h ^ *c++) * 0x100000001B3ULL;
    return h;
}

struct lck_ex { char *a; size_t n; };
static int lck_cmp_ex(const void *a, const void *b)
{
    const struct lck_ex *x = a, *y = b;
    return x->a < y->a ? -1 : x->a > y->a;
}

/* Hash [a, b) without the excluded ranges; with <log>, one line per 4 KB piece (for finding what differs). */
static lck_u64 lck_h_ex(lck_u64 h, char *a, char *b, struct lck_ex *ex, int nex, FILE *log, const char *name)
{
    int i;
    char *c = a;
    for (i = 0; i <= nex; i++) {
        char *stop = i < nex ? ex[i].a : b;
        if (stop > b)
            stop = b;
        while (c < stop) {
            uintptr_t g = log ? 64 : 4096;
            char *e = c + g - ((uintptr_t) c & (g - 1));
            if (e > stop)
                e = stop;
            if (log) {
                fprintf(log, "piece %s %lx %llx\n", name, (unsigned long) (c - a), lck_h(0, c, (size_t) (e - c)));
            }
            h = lck_h(h, c, (size_t) (e - c));
            c = e;
        }
        if (i < nex && ex[i].a + ex[i].n > c)
            c = ex[i].a + ex[i].n;
    }
    return h;
}

/* The digest, with one line per region into <out> (and 4 KB pieces of .data/.bss if LILIA_CKPT_PIECES is set). */
static lck_u64 lck_digest(FILE *out)
{
    lck_u64 tot = 0, h;
    long k;
    static struct lck_ex ex[32] LCK_S;
    int nex = 0;
    FILE *pieces = getenv("LILIA_CKPT_PIECES") ? out : NULL;
#define LCK_R(name, ptr, count) do { h = lck_h(0x1234567ULL, (const void *) (ptr), (size_t) (count) * sizeof(*(ptr))); \
        if (out) fprintf(out, "region %s %llx\n", name, h); tot = lck_h(tot, &h, 8); } while (0)
#define LCK_X(var) do { ex[nex].a = (char *) &(var); ex[nex].n = sizeof(var); nex++; } while (0)
    LCK_R("mem_lo", zmem + membot, lomemmax - membot + 1);
    LCK_R("mem_hi", zmem + himemmin, memend - himemmin + 1);
    LCK_R("eqtb", zeqtb, eqtbtop);
    LCK_R("hash", hash + 514, hashtop - 514 + 1);
    LCK_R("save", savestack, saveptr);
    LCK_R("nest", nest, nestptr);
    LCK_R("input", inputstack, inputptr);
    LCK_R("param", paramstack, paramptr);
    LCK_R("buffer", buffer, first);
    LCK_R("linestack", linestack, inopen + 1);
    LCK_R("srcname", sourcefilenamestack, inopen + 1);
    LCK_R("fullsrcname", fullsourcefilenamestack, inopen + 1);
    LCK_R("eofseen", eofseen, inopen + 1);
    LCK_R("grpstack", grpstack, inopen + 1);
    LCK_R("ifstack", ifstack, inopen + 1);
    LCK_R("strpool", strpool, poolptr);
    LCK_R("strstart", strstart, strptr + 1);
    LCK_R("fontinfo", fontinfo, fmemptr);
#define LCK_F(a) LCK_R(#a, a, fontptr + 1)
    LCK_F(fontcheck); LCK_F(fontsize); LCK_F(fontdsize); LCK_F(fontparams); LCK_F(fontname); LCK_F(fontarea);
    LCK_F(fontbc); LCK_F(fontec); LCK_F(fontglue); LCK_F(fontused); LCK_F(hyphenchar); LCK_F(skewchar);
    LCK_F(bcharlabel); LCK_F(fontbchar); LCK_F(fontfalsebchar); LCK_F(charbase); LCK_F(widthbase);
    LCK_F(heightbase); LCK_F(depthbase); LCK_F(italicbase); LCK_F(ligkernbase); LCK_F(kernbase); LCK_F(extenbase);
    LCK_F(parambase); LCK_F(pdffonttype); LCK_F(pdffontattr); LCK_F(pdffontnobuiltintounicode); LCK_F(pdfcharused);
    LCK_F(pdffontsize); LCK_F(pdffontnum); LCK_F(pdffontmap); LCK_F(vfpacketbase); LCK_F(vfdefaultfont);
    LCK_F(vflocalfontnum); LCK_F(vfefnts); LCK_F(vfifnts); LCK_F(pdffontblink); LCK_F(pdffontelink);
    LCK_F(pdffonthasspacechar); LCK_F(pdffontstretch); LCK_F(pdffontshrink); LCK_F(pdffontstep);
    LCK_F(pdffontexpandratio); LCK_F(pdffontautoexpand); LCK_F(pdffontlpbase); LCK_F(pdffontrpbase);
    LCK_F(pdffontefbase); LCK_F(pdffontknbsbase); LCK_F(pdffontstbsbase); LCK_F(pdffontshbsbase);
    LCK_F(pdffontknbcbase); LCK_F(pdffontknacbase);
#undef LCK_F
    h = 0x7654321ULL;               /* the object table, without the byte offsets of written objects */
    for (k = 0; k <= objptr; k++) {
        objentry e = objtab[k];
        if (e.int3 == -1 && e.int2 > -1)
            e.int2 = -7;
        h = lck_h(h, &e.int0, sizeof e.int0);
        h = lck_h(h, &e.int1, sizeof e.int1);
        h = lck_h(h, &e.int2, sizeof e.int2);
        h = lck_h(h, &e.int3, sizeof e.int3);
        h = lck_h(h, &e.int4, sizeof e.int4);
    }
    if (out)
        fprintf(out, "region objtab %llx\n", h);
    tot = lck_h(tot, &h, 8);
    LCK_R("pdfmem", pdfmem, pdfmemptr);
    if (pdfosmode) {
        LCK_R("pdfosbuf", pdfosbuf, pdfptr);
        LCK_R("pdfopbuf", pdfopbuf, pdfopptr);
    } else {
        LCK_R("pdfopbuf", pdfopbuf, pdfptr);
        LCK_R("pdfosbuf", pdfosbuf, pdfosptr);
    }
    if (pdfoscurobjnum != 0) {
        LCK_R("pdfosobjnum", pdfosobjnum, pdfosobjidx + 1);
        LCK_R("pdfosobjoff", pdfosobjoff, pdfosobjidx + 1);
    }
    LCK_R("destnames", destnames, pdfdestnamesptr);
    LCK_R("hyphword", hyphword, hyphsize + 1);
    LCK_R("hyphlist", hyphlist, hyphsize + 1);
    LCK_R("hyphlink", hyphlink, hyphsize + 1);
#undef LCK_R
    /* .data and .bss, without: the PDF byte offsets, the pointers of arrays that grow by realloc (their contents are
       above), the name buffer (reallocated for every file name), and this file's own section. */
    LCK_X(pdfgone); LCK_X(pdfsaveoffset); LCK_X(pdfstreamlengthoffset);
    LCK_X(objtab); LCK_X(pdfmem); LCK_X(destnames); LCK_X(pdfosbuf); LCK_X(pdfopbuf); LCK_X(pdfbuf);
    LCK_X(pdfosobjnum); LCK_X(pdfosobjoff); LCK_X(nameoffile);
#undef LCK_X
    ex[nex].a = __start_lilia_state;
    ex[nex].n = (size_t) (__stop_lilia_state - __start_lilia_state);
    nex++;
    qsort(ex, nex, sizeof ex[0], lck_cmp_ex);
    h = lck_h_ex(0x55ULL, __data_start, _edata, ex, nex, pieces, "data");
    if (out)
        fprintf(out, "region data %llx\n", h);
    tot = lck_h(tot, &h, 8);
    h = lck_h_ex(0x66ULL, __bss_start, _end, ex, nex, pieces, "bss");
    if (out)
        fprintf(out, "region bss %llx\n", h);
    tot = lck_h(tot, &h, 8);
    return tot;
}

/* The state file of line <line>: its digest, the PDF writer's position, the main file's offset, and the open files
   with their offsets (after fflush and lck_record). Written as <dir>/<line>.dig by a run that lays the checkpoint,
   or as <dir>/handoff by an answering resumer whose digest matched. */
static int lck_write_state(const char *path, long line, int with_objs)
{
    char tmp[LCK_PATH + 8];
    FILE *o;
    long k;
    int i;
    lck_u64 d;
    snprintf(tmp, sizeof tmp, "%s.tmp", path);
    if (!(o = fopen(tmp, "w")))
        return -1;
    fprintf(o, "line %ld\n", line);
    d = lck_digest(o);
    fprintf(o, "digest %llx\n", d);
    /* The main stream's unflushed bytes: pdfptr, or pdfopptr while the object-stream buffer is switched in. */
    fprintf(o, "pdf %lld %ld %ld %ld\n", (long long) pdfgone, (long) (pdfosmode ? pdfopptr : pdfptr), (long) objptr,
            lck_main_off);
    for (i = 0; i < lck_nfds; i++)
        fprintf(o, "fd %lld %d %s\n", (long long) lck_fds[i].off, lck_fds[i].flags, lck_fds[i].path);
    if (with_objs)
        for (k = 1; k <= objptr; k++)
            if (objtab[k].int3 == -1 && objtab[k].int2 > -1)
                fprintf(o, "obj %ld %lld\n", k, (long long) objtab[k].int2);
    if (fclose(o) != 0 || rename(tmp, path) != 0)
        return -1;
    return 0;
}

struct lck_st { long line, ptr, objptr, mainoff; long long gone; char digest[40]; int nfd;
                struct { long long off; int flags; char path[LCK_PATH]; } *fd; long long *obj; };

static int lck_read_state(const char *path, struct lck_st *s)
{
    FILE *f = fopen(path, "r");
    static char l[LCK_PATH + 64] LCK_S;
    memset(s, 0, sizeof *s);
    if (!f)
        return -1;
    s->fd = calloc(LCK_MAXFD, sizeof *s->fd);
    while (fgets(l, sizeof l, f)) {
        char *nl = strchr(l, '\n');
        if (nl)
            *nl = 0;
        if (!strncmp(l, "line ", 5))
            s->line = atol(l + 5);
        else if (!strncmp(l, "digest ", 7))
            snprintf(s->digest, sizeof s->digest, "%s", l + 7);
        else if (!strncmp(l, "pdf ", 4)) {
            sscanf(l + 4, "%lld %ld %ld %ld", &s->gone, &s->ptr, &s->objptr, &s->mainoff);
            s->obj = malloc((size_t) (s->objptr + 1) * sizeof *s->obj);
            for (long k = 0; k <= s->objptr; k++)
                s->obj[k] = -1;
        } else if (!strncmp(l, "fd ", 3) && s->nfd < LCK_MAXFD) {
            int pos = 0;
            if (sscanf(l + 3, "%lld %d %n", &s->fd[s->nfd].off, &s->fd[s->nfd].flags, &pos) >= 2 && pos > 0) {
                snprintf(s->fd[s->nfd].path, LCK_PATH, "%s", l + 3 + pos);
                s->nfd++;
            }
        } else if (!strncmp(l, "obj ", 4) && s->obj) {
            long k;
            long long off;
            if (sscanf(l + 4, "%ld %lld", &k, &off) == 2 && k >= 0 && k <= s->objptr)
                s->obj[k] = off;
        }
    }
    fclose(f);
    return 0;
}

static void lck_strip_deleted(char *p)
{
    char *del = strstr(p, " (deleted)");
    if (del)
        *del = 0;
}

static long long lck_fd_off(struct lck_st *s, const char *path, int *found)
{
    int i;
    for (i = 0; i < s->nfd; i++) {
        char p[LCK_PATH];
        snprintf(p, sizeof p, "%s", s->fd[i].path);
        lck_strip_deleted(p);
        if (!strcmp(p, path)) {
            *found = 1;
            return s->fd[i].off;
        }
    }
    *found = 0;
    return 0;
}

/* In a resumer of the \end{document} checkpoint (or any later one): the answering run stopped at line <n> with a
   state equal to the old run's there (<dir>/handoff, against <dir>/<n>.dig). Each output file becomes the new run's
   bytes up to line n, then this checkpoint's own bytes from the old run's line-n offset on; the PDF writer's offsets
   move by the difference (objects written before line n take the new run's offsets); the main file is the edited
   one at this line's offset in it. Then TeX carries on from here: the rest of the old run is reused as it is. */
static int lck_transplant(FILE *f, const char *handoff, const char *body)
{
    struct lck_st nw, od;
    char dig[LCK_PATH + 32];
    long long delta, old_off, k;
    int i, nfd;
    mode_t um = umask(0);
    umask(um);
    if (lck_read_state(handoff, &nw) != 0 || !nw.obj)
        return -1;
    snprintf(dig, sizeof dig, "%s/%ld.dig", lck_dir, nw.line);
    if (lck_read_state(dig, &od) != 0 || strcmp(od.digest, nw.digest) != 0 || od.ptr != nw.ptr || od.objptr != nw.objptr)
        return -2;
    if (lck_cwd[0] && chdir(lck_cwd) != 0)
        return -3;
    /* Every output file open at line n must still be open here (none closed in between). */
    for (i = 0; i < nw.nfd; i++) {
        int j, ok = 0;
        char p[LCK_PATH];
        if ((nw.fd[i].flags & O_ACCMODE) == O_RDONLY)
            continue;
        snprintf(p, sizeof p, "%s", nw.fd[i].path);
        lck_strip_deleted(p);
        for (j = 0; j < lck_nfds; j++) {
            char q[LCK_PATH];
            snprintf(q, sizeof q, "%s", lck_fds[j].path);
            lck_strip_deleted(q);
            if (!strcmp(p, q) && (lck_fds[j].flags & O_ACCMODE) != O_RDONLY)
                ok = 1;
        }
        if (!ok)
            return -4;
    }
    for (i = 0; i < lck_nfds; i++) {
        struct lck_fd *r = &lck_fds[i];
        if (r->fd == fileno(f))
            continue;
        if ((r->flags & O_ACCMODE) != O_RDONLY) {
            char tmp[LCK_PATH + 16], link[64];
            int fo, fn, src, newfile;
            long long oo, no;
            off_t end;
            lck_strip_deleted(r->path);
            oo = lck_fd_off(&od, r->path, &fo);
            no = lck_fd_off(&nw, r->path, &fn);
            if (fo != fn)
                return -5;
            snprintf(tmp, sizeof tmp, "%s.ckXXXXXX", r->path);
            nfd = mkstemp(tmp);
            if (nfd < 0)
                return -6;
            fchmod(nfd, 0666 & ~um);
            if (fn) {
                newfile = open(r->path, O_RDONLY);       /* the answering run's file, up to line n */
                if (newfile < 0 || lck_copy_prefix(newfile, nfd, (off_t) no) != 0)
                    return -7;
                close(newfile);
            } else
                oo = no = 0;
            snprintf(link, sizeof link, "/proc/self/fd/%d", r->fd);
            src = open(link, O_RDONLY);
            if (src < 0)
                return -8;
            {
                static char buf[1 << 20] LCK_S;
                off_t in = (off_t) oo;
                while (in < r->off) {
                    ssize_t got = pread(src, buf, r->off - in < (off_t) sizeof buf ? (size_t) (r->off - in) : sizeof buf, in);
                    if (got <= 0 || (write)(nfd, buf, (size_t) got) != got)
                        return -9;
                    in += got;
                }
            }
            close(src);
            if (rename(tmp, r->path) != 0)
                return -10;
            end = (off_t) (no + (r->off - oo));
            if (dup2(nfd, r->fd) < 0)
                return -11;
            close(nfd);
            fcntl(r->fd, F_SETFL, r->flags & (O_APPEND | O_NONBLOCK));
            lseek(r->fd, end, SEEK_SET);
        } else {
            char link[64];
            snprintf(link, sizeof link, "/proc/self/fd/%d", r->fd);
            nfd = open(link, O_RDONLY);
            if (nfd < 0 || dup2(nfd, r->fd) < 0)
                return -12;
            close(nfd);
            fcntl(r->fd, F_SETFL, r->flags & (O_APPEND | O_NONBLOCK));
            lseek(r->fd, r->off, SEEK_SET);
        }
    }
    /* The PDF writer: everything written after line n moves by delta; what was written before takes the new offsets. */
    delta = nw.gone - od.gone;
    old_off = od.gone + od.ptr;
    for (k = 1; k <= objptr; k++)
        if (objtab[k].int3 == -1 && objtab[k].int2 > -1) {
            if (objtab[k].int2 < old_off) {
                if (k > nw.objptr || nw.obj[k] < 0) {
                    fprintf(stderr, "lilia-ckpt: object %lld at %lld (old line-%ld offset %lld, objptr %ld/%ld, new %lld)\n",
                            k, (long long) objtab[k].int2, nw.line, old_off, (long) objptr, nw.objptr,
                            k <= nw.objptr ? nw.obj[k] : -99LL);
                    return -13;
                }
                objtab[k].int2 = nw.obj[k];
            } else
                objtab[k].int2 += delta;
        }
    pdfgone += delta;
    nfd = open(body, O_RDONLY);
    k = nw.mainoff + (lck_main_off - od.mainoff);
    if (nfd < 0 || lseek(nfd, (off_t) k, SEEK_SET) != (off_t) k || dup2(nfd, fileno(f)) < 0)
        return -14;
    close(nfd);
    __fpurge(f);
    return 0;
}
#endif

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

/* E2b measurement: "D <path>\t<ack>\n" writes this checkpoint's writable memory to <path> (the non-zero 4 KB pages
   of every rw mapping, as an 8-byte address and the page) and /proc/self/maps to <path>.maps, then acks 0. Only
   the stack and the syscalls are used, so the dump itself changes nothing but lck_dump's own frame. */
static int lck_dump(const char *path)
{
    char maps[1 << 18], mp[LCK_PATH + 8];
    static const char zero[4096];
    ssize_t n = 0, k;
    int fd = open("/proc/self/maps", O_RDONLY), out, mo;
    char *l, *save = NULL;
    if (fd < 0)
        return -1;
    while (n < (ssize_t) sizeof maps - 1 && (k = (read)(fd, maps + n, sizeof maps - 1 - n)) > 0)
        n += k;
    close(fd);
    maps[n] = 0;
    snprintf(mp, sizeof mp, "%s.maps", path);
    mo = open(mp, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (mo >= 0) {
        (write)(mo, maps, (size_t) n);
        close(mo);
    }
    out = open(path, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (out < 0)
        return -1;
    for (l = strtok_r(maps, "\n", &save); l; l = strtok_r(NULL, "\n", &save)) {
        unsigned long a, b;
        char perm[8];
        int pos = 0;
        if (sscanf(l, "%lx-%lx %7s %*s %*s %*s %n", &a, &b, perm, &pos) < 3 || perm[0] != 'r' || perm[1] != 'w')
            continue;
        if (strstr(l, "[vvar") || strstr(l, "[vsyscall") || strstr(l, " /dev/"))
            continue;
        for (; a < b; a += 4096) {
            if (memcmp((const void *) a, zero, 4096) == 0)
                continue;
            if ((write)(out, &a, 8) != 8 || (write)(out, (const void *) a, 4096) != 4096) {
                close(out);
                return -1;
            }
        }
    }
    close(out);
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
#ifdef LCK_E2B
        if (buf[0] == 'T' && buf[1] == ' ') {     /* "T <handoff>\t<body>\t<ack>": finish from here (E2b) */
            char *hand = buf + 2, *body = strchr(hand, '\t'), *ack = NULL, *nl;
            pid_t p;
            int st = 0, a;
            if (body) {
                *body++ = 0;
                ack = strchr(body, '\t');
            }
            if (!ack)
                continue;
            *ack++ = 0;
            if ((nl = strchr(ack, '\n')))
                *nl = 0;
            p = fork();
            if (p == 0) {
                int rc;
                lck_state = 2;
                lck_try_from = 0;
                lck_count = 0;
                if ((rc = lck_transplant(f, hand, body)) != 0) {
                    fprintf(stderr, "lilia-ckpt: transplant failed (%d): %s\n", rc, strerror(errno));
                    _exit(117);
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
            continue;
        }
#endif
        if (buf[0] == 'D' && buf[1] == ' ') {
            char *path = buf + 2, *ack = strchr(path, '\t'), *nl;
            int a, rc;
            if (!ack)
                continue;
            *ack++ = 0;
            if ((nl = strchr(ack, '\n')))
                *nl = 0;
            rc = lck_dump(path);
            a = open(ack, O_WRONLY);
            if (a >= 0) {
                dprintf(a, "%d\n", rc == 0 ? 0 : 116);
                close(a);
            }
            continue;
        }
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
            {
                char *from = strchr(ack, '\t');
                lck_try_from = 0;
                if (from) {
                    *from++ = 0;
                    lck_try_from = atol(from);
                }
            }
            p = fork();
            if (p == 0) {
                lck_state = lay ? 1 : 2;
                lck_count = 0;
                if (lay)
                    lck_try_from = 0;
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
#ifdef LCK_E2B
    if (lck_e2b) {
        char dig[LCK_PATH + 16];
        snprintf(dig, sizeof dig, "%s/%ld.dig", lck_dir, line);
        lck_write_state(dig, line, 0);
    }
#endif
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
    if (lck_line < lck_from)
        return;
    for (i = 0; i < lck_nforce; i++)
        if (lck_force[i] == lck_line)
            force = 1;
    if (!force && (lck_every <= 0 || (lck_line - lck_from) % lck_every != 0))
        return;
#ifdef LCK_E2B
    if (lck_e2b) {
        if (lck_state == 1 && lck_preload && lck_count == 0)
            fm_read_info();         /* before the first canonicalisation, as in lck_lay */
        lck_canon();
        if (lck_state == 2 && lck_try_from > 0 && lck_line >= lck_try_from) {
            char dig[LCK_PATH + 16], hand[LCK_PATH + 16], want[40] = "", l[256];
            FILE *g;
            snprintf(dig, sizeof dig, "%s/%ld.dig", lck_dir, lck_line);
            if ((g = fopen(dig, "r"))) {
                while (fgets(l, sizeof l, g))
                    if (!strncmp(l, "digest ", 7)) {
                        snprintf(want, sizeof want, "%s", l + 7);
                        want[strcspn(want, "\n")] = 0;
                    }
                fclose(g);
            }
            if (getenv("LILIA_CKPT_DEBUG")) {   /* the answer's own state file, to compare with <n>.dig */
                char ans[LCK_PATH + 16];
                snprintf(ans, sizeof ans, "%s/%ld.ans", lck_dir, lck_line);
                lck_write_state(ans, lck_line, 0);
            }
            if (want[0]) {
                char got[40];
                snprintf(got, sizeof got, "%llx", lck_digest(NULL));
                if (!strcmp(got, want)) {
                    fflush(NULL);
                    lck_record(f);
                    snprintf(hand, sizeof hand, "%s/handoff", lck_dir);
                    if (lck_write_state(hand, lck_line, 1) == 0)
                        _exit(42);  /* the controller finishes from the old run's \end{document} checkpoint */
                }
            }
        }
    }
#endif
    if (lck_state != 1 || lck_count >= lck_max)
        return;
    lck_lay(f, lck_line);
}
#endif
