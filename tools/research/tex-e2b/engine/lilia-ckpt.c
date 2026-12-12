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
     LILIA_CKPT_E2B     pdfTeX: 1 = state digests of raw bytes (E2b), 2 = the address-free digest (see "mode 2" below)
     LILIA_CKPT_DIG_EVERY  mode 2: a state file every this many lines, checkpoint or not
     LILIA_CKPT_TRIES   mode 2: full digests an answering run computes at most (default 40)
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
static long lck_dig_every LCK_S;   /* mode 2: a state file every this many lines, checkpoint or not */
static long lck_try_from LCK_S;
static long lck_tries LCK_S = 40, lck_tried LCK_S;  /* LILIA_CKPT_TRIES: full digests an answer computes at most */    /* an answering resumer: from this line on, hand off when the state matches */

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
    if ((v = getenv("LILIA_CKPT_TRIES")))
        lck_tries = atol(v);
    if ((v = getenv("LILIA_CKPT_DIG_EVERY")))
        lck_dig_every = atol(v);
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
static uintptr_t lck_piece LCK_S = 64;   /* LILIA_CKPT_PIECES=<bytes>: the size of a debugging piece */
static lck_u64 lck_h_ex(lck_u64 h, char *a, char *b, struct lck_ex *ex, int nex, FILE *log, const char *name)
{
    int i;
    char *c = a;
    for (i = 0; i <= nex; i++) {
        char *stop = i < nex ? ex[i].a : b;
        if (stop > b)
            stop = b;
        while (c < stop) {
            uintptr_t g = 4096;
            char *e = c + g - ((uintptr_t) c & (g - 1));
            if (e > stop)
                e = stop;
            if (log) {                  /* debugging lines only: the hash itself never depends on the piece size */
                char *q = c;
                while (q < e) {
                    char *r = q + lck_piece - ((uintptr_t) q & (lck_piece - 1));
                    if (r > e)
                        r = e;
                    fprintf(log, "piece %s %lx %llx\n", name, (unsigned long) (q - a), lck_h(0, q, (size_t) (r - q)));
                    q = r;
                }
            }
            h = lck_h(h, c, (size_t) (e - c));
            c = e;
        }
        if (i < nex && ex[i].a + ex[i].n > c)
            c = ex[i].a + ex[i].n;
    }
    return h;
}

/* ---- E2b, mode 2 (LILIA_CKPT_E2B=2): a digest that does not depend on where things sit in mem. ----

   After an ordinary edit the new run holds the same data as the old run at other addresses, so raw bytes never match.
   Mode 2 walks mem from its roots (the sparse arrays, eqtb, the save stack, the page and contribution lists, the
   marks, the conditional stack, the fonts' glue, the PDF objects waiting to be written) by node type, and hashes
   what it finds in the order it finds it. A pointer is hashed as the ordinal of its target's first visit, so two
   states that differ only by a renaming of addresses hash alike. Three guards keep it honest:
   - accounting: the words the walk claimed must be exactly the allocator's in-use words (the variable-size region
     without the free ring, the one-word region without the avail list). A word nobody claimed, a word claimed
     twice, an unknown node type or eq_type: the line is "blocked" and never hands off;
   - quiet lines only: vertical mode, no open list, no macro or token list being read, no scanning in progress, and
     the C stack is main_control -> get_x_token -> get_next -> input_line (the return addresses are hashed, so the
     place in main_control counts too). Then everything TeX knows is in mem and the globals, not in C locals;
   - the globals (.data, .bss) are still compared raw, without the pointers hashed by the walk and the allocator's
     own variables. A global that differs and is not listed keeps the line from matching.
   The byte check against a cold compile remains the judge. */
#include <execinfo.h>
#include <elf.h>
#include <sys/mman.h>

static int *lck_map LCK_S;          /* per mem word: 0 not visited, > 0 ordinal of the node starting here, -1 inside */
static long lck_nid LCK_S, lck_cl_lo LCK_S, lck_cl_hi LCK_S;
static const char *lck_block LCK_S; /* why this line cannot hand off (NULL: it can) */
static long lck_block_at LCK_S;
static lck_u64 lck_th LCK_S;
static halfword lck_lostat LCK_S;   /* lo_mem_stat_max */
static int lck_trace_eq LCK_S;
static FILE *lck_tr LCK_S;          /* LILIA_CKPT_TRACE: one line per step of the walk */

#define LCK_TH(x) do { lck_th = (lck_th ^ (lck_u64) (long long) (x)) * 0x9E3779B97F4A7C15ULL; lck_th ^= lck_th >> 29; } while (0)
#define LCK_BLOCK(why, at) do { if (!lck_block) { lck_block = (why); lck_block_at = (long) (at); } } while (0)
#define LCK_LH(p) (zmem[p].hh.v.LH)
#define LCK_RH(p) (zmem[p].hh.v.RH)
#define LCK_CI(p) (zmem[p].cint)
#define LCK_TYPE(p) (zmem[p].hh.u.B0)
#define LCK_SUB(p) (zmem[p].hh.u.B1)
#define LCK_HISTAT(p) ((p) >= memtop - 14 && (p) <= memtop)

static long lck_fid(long f);
static long lck_tokv(long t);

static int lck_claim(halfword p, int n, int lo)
{
    int i;
    if (lo ? (p <= lck_lostat || p + n > lomemmax) : (p < himemmin || p > memend || LCK_HISTAT(p))) {
        LCK_BLOCK(lo ? "node outside the variable-size region" : "word outside the one-word region", p);
        return 0;
    }
    for (i = 0; i < n; i++)
        if (lck_map[p + i - membot]) {
            LCK_BLOCK("word claimed twice", p + i);
            return 0;
        }
    lck_map[p - membot] = (int) ++lck_nid;
    for (i = 1; i < n; i++)
        lck_map[p + i - membot] = -1;
    if (lo)
        lck_cl_lo += n;
    else
        lck_cl_hi++;
    return 1;
}

/* 1: p is a node not seen yet (the caller claims and walks it). 0: null, static or seen; it is hashed already. */
static int lck_new(halfword p, int tag)
{
    LCK_TH(tag);
    if (p == LCK_NULL) {
        LCK_TH(1);
        return 0;
    }
    if (p < membot || p > memmax) {
        LCK_BLOCK("pointer outside mem", p);
        return 0;
    }
    if (p <= lck_lostat || LCK_HISTAT(p)) {
        LCK_TH(2);
        LCK_TH(p);
        return 0;
    }
    if (lck_map[p - membot] > 0) {
        LCK_TH(3);
        LCK_TH(lck_map[p - membot]);
        return 0;
    }
    if (lck_map[p - membot] < 0) {
        LCK_BLOCK("pointer into the middle of a node", p);
        return 0;
    }
    LCK_TH(4);
    return 1;
}

/* A pointer to something the walk has met already (or null, or static). */
static void lck_ref(halfword p, int tag)
{
    if (lck_new(p, tag))
        LCK_BLOCK("pointer to a node the walk has not met", p);
}

/* A pointer that is only read while it still points into a list the walk has met; anything else is one value. */
static void lck_soft(halfword p)
{
    LCK_TH('?');
    if (p == LCK_NULL)
        LCK_TH(1);
    else if (p > lck_lostat && p <= memmax && !LCK_HISTAT(p) && lck_map[p - membot] > 0)
        LCK_TH(lck_map[p - membot]);
    else
        LCK_TH(0);
}

static void lck_tok(halfword p)     /* a token list with its reference count */
{
    if (!lck_new(p, 'T') || !lck_claim(p, 1, 0))
        return;
    LCK_TH(LCK_LH(p));
    for (p = LCK_RH(p); p != LCK_NULL; p = LCK_RH(p)) {
        if (!lck_claim(p, 1, 0))
            return;
        LCK_TH(lck_tokv(LCK_LH(p)));
    }
    LCK_TH('t');
}

static void lck_list1(halfword p)   /* a list of one-word nodes without a head */
{
    LCK_TH('1');
    for (; p != LCK_NULL; p = LCK_RH(p)) {
        if (!lck_claim(p, 1, 0))
            return;
        LCK_TH(LCK_LH(p));
    }
}

static void lck_glue(halfword p)
{
    if (!lck_new(p, 'G') || !lck_claim(p, 4, 1))
        return;
    LCK_TH(LCK_LH(p));
    LCK_TH(LCK_RH(p));
    LCK_TH(LCK_CI(p + 1));
    LCK_TH(LCK_CI(p + 2));
    LCK_TH(LCK_CI(p + 3));
}

static void lck_shape(halfword p)   /* \parshape, or one of e-TeX's penalty arrays: info = n, 2n+1 words */
{
    halfword n, j;
    if (!lck_new(p, 'P'))
        return;
    n = LCK_LH(p);
    if (n < 0 || n > 100000 || !lck_claim(p, 2 * n + 1, 1)) {
        LCK_BLOCK("shape node", p);
        return;
    }
    LCK_TH(n);
    for (j = 1; j <= 2 * n; j++)
        LCK_TH(LCK_CI(p + j));
}

static void lck_action(halfword p)  /* a PDF action (pdf_action_size = 4, reference count in link(p+2)) */
{
    int t, named;
    if (!lck_new(p, 'A') || !lck_claim(p, 4, 1))
        return;
    t = LCK_TYPE(p);
    named = LCK_SUB(p);
    LCK_TH(LCK_LH(p));
    LCK_TH(LCK_RH(p + 2));
    if (t == 3) {                   /* user */
        lck_tok(LCK_LH(p + 2));
        return;
    }
    lck_tok(LCK_LH(p + 1));         /* file */
    LCK_TH(LCK_RH(p + 1));          /* new window */
    if (t == 0)
        lck_tok(LCK_LH(p + 2));     /* page tokens */
    if (t != 0 && (named & 1))
        lck_tok(LCK_RH(p));
    else
        LCK_TH(LCK_RH(p));
    if (named & 2)
        lck_tok(LCK_RH(p + 3));
    else
        LCK_TH(LCK_RH(p + 3));
}

static void lck_nodes(halfword p);

static void lck_whatsit(halfword p)
{
    int s = LCK_SUB(p), k;
    LCK_TH(LCK_LH(p));
    switch (s) {
    case 0:                         /* open */
        if (!lck_claim(p, 3, 1))
            return;
        LCK_TH(LCK_LH(p + 1)); LCK_TH(LCK_RH(p + 1)); LCK_TH(LCK_LH(p + 2)); LCK_TH(LCK_RH(p + 2));
        break;
    case 1: case 3: case 4:         /* write, special, late special */
    case 7: case 8:                 /* pdf literal, late literal */
        if (!lck_claim(p, 2, 1))
            return;
        LCK_TH(LCK_LH(p + 1));
        lck_tok(LCK_RH(p + 1));
        break;
    case 2: case 5:                 /* close, language */
        if (!lck_claim(p, 2, 1))
            return;
        LCK_TH(LCK_LH(p + 1)); LCK_TH(LCK_RH(p + 1));
        break;
    case 10:                        /* refobj */
        if (!lck_claim(p, 2, 1))
            return;
        LCK_TH(LCK_LH(p + 1));
        break;
    case 12: case 14:               /* refxform, refximage */
        if (!lck_claim(p, 5, 1))
            return;
        for (k = 1; k <= 3; k++)
            LCK_TH(LCK_CI(p + k));
        LCK_TH(LCK_LH(p + 4));
        break;
    case 15:                        /* annot */
        if (!lck_claim(p, 7, 1))
            return;
        for (k = 1; k <= 3; k++)
            LCK_TH(LCK_CI(p + k));
        lck_tok(LCK_LH(p + 5));
        LCK_TH(LCK_CI(p + 6));
        break;
    case 16:                        /* start link */
        if (!lck_claim(p, 7, 1))
            return;
        for (k = 1; k <= 3; k++)
            LCK_TH(LCK_CI(p + k));
        lck_tok(LCK_LH(p + 5));
        lck_action(LCK_RH(p + 5));
        LCK_TH(LCK_CI(p + 6));
        break;
    case 19:                        /* dest: the rule only for fitr, the zoom only for xyz */
        if (!lck_claim(p, 7, 1))
            return;
        if (LCK_TYPE(p + 5) == 7)
            for (k = 1; k <= 3; k++)
                LCK_TH(LCK_CI(p + k));
        LCK_TH(LCK_LH(p + 5));
        if (LCK_SUB(p + 5) > 0)
            lck_tok(LCK_RH(p + 5));
        else
            LCK_TH(LCK_RH(p + 5));
        if (LCK_TYPE(p + 5) == 0)
            LCK_TH(LCK_LH(p + 6));
        LCK_TH(LCK_RH(p + 6));
        break;
    case 17: case 23: case 42: case 43: /* end link, save pos, pdf save, pdf restore: no data */
        lck_claim(p, 2, 1);
        break;
    case 40:                        /* colorstack */
        if (LCK_LH(p + 1) <= 1) {
            if (!lck_claim(p, 3, 1))
                return;
            LCK_TH(LCK_LH(p + 1)); LCK_TH(LCK_RH(p + 1));
            lck_tok(LCK_RH(p + 2));
        } else {
            if (!lck_claim(p, 2, 1))
                return;
            LCK_TH(LCK_LH(p + 1)); LCK_TH(LCK_RH(p + 1));
        }
        break;
    case 41:                        /* setmatrix */
        if (!lck_claim(p, 2, 1))
            return;
        lck_tok(LCK_RH(p + 1));
        break;
    default:
        LCK_BLOCK("whatsit subtype the walk does not know", s);
    }
}

static void lck_nodes(halfword p)   /* a node list */
{
    LCK_TH('L');
    while (p != LCK_NULL && !lck_block) {
        int t;
        lck_u64 g;
        if (!lck_new(p, 'N'))
            return;
        if (p >= himemmin) {        /* a character: its font by identity */
            if (!lck_claim(p, 1, 0))
                return;
            LCK_TH(lck_fid(LCK_TYPE(p))); LCK_TH(LCK_SUB(p));
            p = LCK_RH(p);
            continue;
        }
        t = LCK_TYPE(p);
        if (lck_tr)
            fprintf(lck_tr, "nd %d %d %llx\n", t, LCK_SUB(p), lck_th);
        switch (t) {
        case 0: case 1:             /* hlist, vlist */
            if (!lck_claim(p, 9, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_CI(p + 1)); LCK_TH(LCK_CI(p + 2)); LCK_TH(LCK_CI(p + 3)); LCK_TH(LCK_CI(p + 4));
            LCK_TH(LCK_LH(p + 5));
            memcpy(&g, &zmem[p + 6], 8);
            LCK_TH(g);
            LCK_TH(LCK_CI(p + 7)); LCK_TH(LCK_CI(p + 8));
            lck_nodes(LCK_RH(p + 5));
            break;
        case 2:                     /* rule */
            if (!lck_claim(p, 6, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_CI(p + 1)); LCK_TH(LCK_CI(p + 2)); LCK_TH(LCK_CI(p + 3));
            LCK_TH(LCK_CI(p + 4)); LCK_TH(LCK_CI(p + 5));
            break;
        case 3:                     /* insertion */
            if (!lck_claim(p, 5, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_CI(p + 1)); LCK_TH(LCK_CI(p + 2)); LCK_TH(LCK_CI(p + 3));
            lck_glue(LCK_RH(p + 4));
            lck_nodes(LCK_LH(p + 4));
            break;
        case 4:                     /* mark */
            if (!lck_claim(p, 2, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_LH(p + 1));
            lck_tok(LCK_RH(p + 1));
            break;
        case 5:                     /* adjust */
            if (!lck_claim(p, 2, 1))
                return;
            LCK_TH(LCK_LH(p));
            lck_nodes(LCK_CI(p + 1));
            break;
        case 6:                     /* ligature */
            if (!lck_claim(p, 2, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(lck_fid(LCK_TYPE(p + 1))); LCK_TH(LCK_SUB(p + 1));
            lck_nodes(LCK_RH(p + 1));
            break;
        case 7:                     /* discretionary */
            if (!lck_claim(p, 2, 1))
                return;
            LCK_TH(LCK_LH(p));
            lck_nodes(LCK_LH(p + 1));
            lck_nodes(LCK_RH(p + 1));
            break;
        case 8:
            lck_whatsit(p);
            break;
        case 9: case 11: case 12:   /* math, kern, penalty */
            if (!lck_claim(p, 4, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_CI(p + 1)); LCK_TH(LCK_CI(p + 2)); LCK_TH(LCK_CI(p + 3));
            break;
        case 10:                    /* glue */
            if (!lck_claim(p, 4, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_CI(p + 2)); LCK_TH(LCK_CI(p + 3));
            lck_glue(LCK_LH(p + 1));
            lck_nodes(LCK_RH(p + 1));
            break;
        case 40:                    /* margin kern */
            if (!lck_claim(p, 3, 1))
                return;
            LCK_TH(LCK_LH(p));
            LCK_TH(LCK_CI(p + 1));
            if (lck_new(LCK_LH(p + 2), 'm') && lck_claim(LCK_LH(p + 2), 1, 0)) {
                LCK_TH(lck_fid(LCK_TYPE(LCK_LH(p + 2)))); LCK_TH(LCK_SUB(LCK_LH(p + 2)));
            }
            break;
        default:
            LCK_BLOCK("node type the walk does not know", t);
            return;
        }
        p = LCK_RH(p);
    }
    LCK_TH('l');
}

/* ---- Fonts made on demand (mode 2). ----
   With font expansion (microtype), pdfTeX makes a copy of a font for each stretch or shrink step the first time a
   line needs it (auto_expand_font). An edit changes which line needs which step first, so two runs end with the same
   copies under other internal numbers. Such a copy shares its base font's PDF object and is written as the base font
   with a horizontal scaling, so its number never reaches the PDF. Here a copy is known by (base font, step): the
   fonts are hashed copy by copy in that order, a character node's font goes through lck_fid, the copy's name (and
   the twin string load_expand_font leaves behind) is taken out of the string pool's hash, and its words in font
   memory are hashed where they are found. Every other font keeps its number: a base font under another number
   changes the PDF's resource names, and must not match. */
#define LCK_FPERM(f) ((f) > 0 && (f) <= fontptr && pdffontexpandratio[f] != 0 && pdffontautoexpand[f] \
                      && pdffontblink[f] > 0 && pdffontblink[f] <= fontptr && pdffontexpandratio[pdffontblink[f]] == 0)

/* Font resource names (LILIA_PDF_FONTRES=obj). pdfTeX names a font in the PDF /F<n>, n its internal number, and a
   font loaded after the two runs made their copies at other moments has another number. With this switch the name
   is the font object's number instead (pdftex-fontres.patch calls this), and the internal number of a font that is
   not a copy reaches the PDF nowhere else: the digest then knows such a font by its rank among those fonts. Without
   the switch the internal number stays in the digest. The PDF differs from stock pdfTeX's in these names only. */
static int lck_fontres_on LCK_S = -1;
static int lck_fontres(void)
{
    if (lck_fontres_on < 0) {
        const char *v = getenv("LILIA_PDF_FONTRES");
        lck_fontres_on = v && !strcmp(v, "obj");
    }
    return lck_fontres_on;
}

integer liliafontres(integer f)
{
    return lck_fontres() && f > 0 && f <= fontptr && pdffontnum[f] > 0 ? pdffontnum[f] : f;
}

static long *lck_frk LCK_S;         /* rank of each font that is not a copy; -1 for a copy */
static long lck_frk_n LCK_S = -1, lck_frk_m LCK_S = -1;
static long lck_frank(long f)
{
    long k, n = 0;
    if (lck_frk_n != fontptr || lck_frk_m != fmemptr) {
        free(lck_frk);
        lck_frk = malloc(((size_t) fontptr + 1) * sizeof *lck_frk);
        if (!lck_frk) {
            lck_frk_n = -1;
            return f;
        }
        for (k = 0; k <= fontptr; k++)
            lck_frk[k] = LCK_FPERM(k) ? -1 : n++;
        lck_frk_n = fontptr;
        lck_frk_m = fmemptr;
    }
    return lck_frk[f];
}

static long lck_fbase(long f)       /* a font that is not a copy: its number, or its rank with the switch */
{
    return lck_fontres() && f >= 0 && f <= fontptr ? lck_frank(f) : f;
}

static long lck_fid(long f)
{
    if (LCK_FPERM(f))
        return 1000000L + lck_fbase(pdffontblink[f]) * 8192 + pdffontexpandratio[f] + 4096;
    return f < 0 || f > fontptr ? -1000L - f : lck_fbase(f);
}

static long lck_font_of(long id);
#define LCK_FID0 17626              /* font_id_base: eqtb and hash entries of the font identifiers */
/* A token: a control sequence that is a font identifier by the font's identity. */
static long lck_tokv(long t)
{
    if (t >= 4095 + LCK_FID0 && t <= 4095 + LCK_FID0 + fontptr)
        return 2000000000L + lck_fid(t - 4095 - LCK_FID0);
    return t;
}
static long lck_eqloc(long loc)     /* an eqtb place, by the font's identity in the font identifiers' region */
{
    if (loc >= LCK_FID0 && loc <= LCK_FID0 + fontptr)
        return 2000000000L + lck_fid(loc - LCK_FID0);
    return loc;
}

static long lck_font_of(long id)    /* this run's font for an identity, or -1 */
{
    long k;
    for (k = 0; k <= fontptr; k++)
        if (lck_fid(k) == id)
            return k;
    return -1;
}

/* Is font k's name string (or the twin load_expand_font left before it) a copy's? */
static int lck_twin(long s)
{
    return s > 0 && strstart[s] - strstart[s - 1] == strstart[s + 1] - strstart[s]
           && !memcmp(strpool + strstart[s - 1], strpool + strstart[s], (size_t) (strstart[s + 1] - strstart[s]));
}

static long lck_copy_words(long k)  /* a copy's own words in font memory: widths, italic corrections, kerns */
{
    long b = pdffontblink[k];
    return (heightbase[b] - widthbase[b]) + (ligkernbase[b] - italicbase[b]) + (extenbase[b] - (kernbase[b] + 32768));
}

/* Copies left out (mode 2 with LILIA_PDF_FONTRES=obj). A copy is computed from its base font alone, writes nothing to
   the PDF (it shares its base's object and, with the switch, no number of a font reaches the PDF), and its glyph
   bits are compared per object (lck_cu_union). So a copy one run has made and the other not yet changes nothing
   ahead: the run that lacks it makes the same one when a line needs it. The copies are then left out of the digest,
   and the counters below do not count them, their names or their words. */
static int lck_nocopies(void)
{
    return lck_e2b == 2 && lck_fontres();
}

static void lck_counts(long q[4])   /* fontptr, strptr, poolptr, fmemptr, without the copies when they are left out */
{
    long k;
    q[0] = fontptr; q[1] = strptr; q[2] = poolptr; q[3] = fmemptr;
    if (!lck_nocopies())
        return;
    for (k = 0; k <= fontptr; k++)
        if (LCK_FPERM(k)) {
            long s = fontname[k];
            q[0]--;
            q[3] -= lck_copy_words(k);
            q[1]--;
            q[2] -= strstart[s + 1] - strstart[s];
            if (lck_twin(s)) {
                q[1]--;
                q[2] -= strstart[s] - strstart[s - 1];
            }
        }
}

static int lck_cmp_fid(const void *a, const void *b)
{
    long x = lck_fid(*(const long *) a), y = lck_fid(*(const long *) b);
    return x < y ? -1 : x > y;
}

/* Canonical string numbers (mode 2): a string's place among the strings that are not a font copy's name. Two runs
   that made the same copies at other moments number every later string differently, and string numbers sit in the
   hash table (control sequence names), the font records and the PDF destination names. Set by lck_fonts, for the
   rest of the digest. A copy's name maps to a marker: only its font record points at it, and hashes it by content. */
static long *lck_scanon LCK_S;
static long lck_snon LCK_S;         /* strings that are not a copy's name */
static size_t lck_scanon_n LCK_S;

/* The digest's large scratch arrays come straight from mmap and go back with munmap: freed into malloc's heap,
   the main run would write them again at the next digest, and every checkpoint forked in between would keep its
   own copy of those pages. */
static void *lck_mm(size_t n)
{
    void *p = mmap(NULL, n ? n : 1, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    return p == MAP_FAILED ? NULL : p;
}
static void lck_unmm(void *p, size_t n)
{
    if (p)
        munmap(p, n ? n : 1);
}
static long lck_sno(long s)
{
    if (!lck_scanon || s < 0)
        return s;
    return s < strptr ? lck_scanon[s] : 1000000000L + lck_snon + (s - strptr);  /* past the end: a flushed string */
}

static void lck_str(long s)
{
    long n = strstart[s + 1] - strstart[s];
    LCK_TH(n);
    lck_th = lck_h(lck_th, strpool + strstart[s], (size_t) n);
}

static void lck_fmem(long lo, long n, unsigned char *cov)
{
    long i;
    if (lo < 0 || n < 0 || lo + n > fmemptr) {
        LCK_BLOCK("a font's words are outside font memory", lo);
        return;
    }
    LCK_TH(n);
    for (i = 0; i < n; i++) {
        cov[lo + i] = 1;
        LCK_TH(fontinfo[lo + i].cint);
    }
}

static void lck_font_rec1(long k, unsigned char *cov);
static void lck_eq(memoryword *w, long loc);
static void lck_font_rec(long k, unsigned char *cov)
{
    lck_u64 before = lck_th;        /* a record's own hash, folded in: the same with or without the trace */
    lck_th = 0;
    lck_font_rec1(k, cov);
    if (lck_tr)
        fprintf(lck_tr, "fontrec %ld %llx\n", lck_fid(k), (unsigned long long) lck_th);
    lck_th = lck_h(before, &lck_th, 8);
}

static void lck_font_rec1(long k, unsigned char *cov)
{
    long b = LCK_FPERM(k) ? pdffontblink[k] : k, lo = charbase[b] + fontbc[b], hi = parambase[b] + fontparams[b] + 1;
    LCK_TH('F'); LCK_TH(lck_fid(k));
    lck_str(fontname[k]);
    LCK_TH(lck_sno(fontarea[k]));
    LCK_TH(hash[17626 + k].v.LH); LCK_TH(lck_sno(hash[17626 + k].v.RH));
    lck_eq(&zeqtb[LCK_FID0 + k], LCK_FID0 + k);     /* its identifier (set_font, the font itself) */
    lck_th = lck_h(lck_th, &fontcheck[k], sizeof fontcheck[k]);
#define LCK_V(a) LCK_TH(a[k])
    LCK_V(fontsize); LCK_V(fontdsize); LCK_V(fontparams); LCK_V(fontbc); LCK_V(fontec); LCK_V(fontused);
    LCK_V(hyphenchar); LCK_V(skewchar); LCK_V(fontbchar); LCK_V(fontfalsebchar);
    LCK_TH(bcharlabel[k] == 0 ? -1 : bcharlabel[k] - lo);
    LCK_TH(charbase[k] - lo); LCK_TH(heightbase[k] - lo); LCK_TH(depthbase[k] - lo); LCK_TH(ligkernbase[k] - lo);
    LCK_TH(extenbase[k] - lo); LCK_TH(parambase[k] - lo);
    if (b == k) {
        LCK_TH(widthbase[k] - lo); LCK_TH(italicbase[k] - lo); LCK_TH(kernbase[k] - lo);
        lck_fmem(lo, hi - lo, cov);
    } else {                        /* a copy: its own widths, italic corrections and kerns, the rest is the base's */
        long own = widthbase[k];
        long n = (heightbase[b] - widthbase[b]) + (ligkernbase[b] - italicbase[b]) + (extenbase[b] - (kernbase[b] + 32768));
        LCK_TH(italicbase[k] - own); LCK_TH(kernbase[k] - own);
        lck_fmem(own, n, cov);
    }
    LCK_V(pdffonttype); LCK_V(pdffontattr); LCK_V(pdffontnobuiltintounicode); LCK_V(pdffontsize);
    LCK_TH(pdffontnum[k] < 0 ? -1 - lck_fid(-pdffontnum[k]) : pdffontnum[k]);  /* < 0: the font whose object it shares */
    LCK_TH((uintptr_t) pdffontmap[k]);
    LCK_V(vfpacketbase); LCK_V(vfdefaultfont); LCK_V(vflocalfontnum); LCK_V(vfefnts); LCK_V(vfifnts);
    LCK_TH(pdffontblink[k] > 0 ? lck_fid(pdffontblink[k]) : pdffontblink[k]); LCK_V(pdffonthasspacechar); LCK_V(pdffontstep); LCK_V(pdffontexpandratio);
    LCK_V(pdffontautoexpand); LCK_V(pdffontlpbase); LCK_V(pdffontrpbase); LCK_V(pdffontefbase);
    LCK_V(pdffontknbsbase); LCK_V(pdffontstbsbase); LCK_V(pdffontshbsbase); LCK_V(pdffontknbcbase);
    LCK_V(pdffontknacbase);
#undef LCK_V
    LCK_TH(lck_fid(pdffontstretch[k])); LCK_TH(lck_fid(pdffontshrink[k]));
    /* pdf_font_elink (the chain of a font's copies, newest first) is not hashed: the copies themselves are. */
    lck_glue(fontglue[k]);
}

/* The fonts, the hash table and the string pool. */
static void lck_fonts(void)
{
    long k, n = 0, *perm = malloc(((size_t) fontptr + 2) * sizeof *perm);
    size_t ncov = (size_t) fmemptr + 1, nskip = (size_t) strptr + 2;
    unsigned char *cov = lck_mm(ncov), *skip = lck_mm(nskip);
    if (!perm || !cov || !skip) {
        LCK_BLOCK("no memory for the fonts", 0);
        goto done;
    }
    {
        long q[4];
        lck_counts(q);
        LCK_TH(q[0]); LCK_TH(q[3]); LCK_TH(q[1]); LCK_TH(q[2]);
    }
    for (k = 0; k <= fontptr; k++)
        if (LCK_FPERM(k)) {
            long s = fontname[k];
            skip[s] = 1;
            if (lck_twin(s))
                skip[s - 1] = 1;    /* the name load_expand_font made for its lookup and left */
            if (lck_nocopies()) {   /* its own words: neither hashed nor counted as unclaimed */
                long w, own = widthbase[k], nw = lck_copy_words(k);
                if (own < 0 || own + nw > fmemptr) {
                    LCK_BLOCK("a copy's words are outside font memory", k);
                    goto done;
                }
                for (w = 0; w < nw; w++)
                    cov[own + w] = 2;
            }
        }
    lck_unmm(lck_scanon, lck_scanon_n);
    lck_scanon_n = ((size_t) strptr + 1) * sizeof *lck_scanon;
    if (!(lck_scanon = lck_mm(lck_scanon_n))) {
        LCK_BLOCK("no memory for the strings", 0);
        goto done;
    }
    for (k = 0, n = 0; k < strptr; k++)
        lck_scanon[k] = skip[k] ? -7 : n++;
    lck_snon = n;
    n = 0;
    for (k = 0; k <= fontptr && !lck_block; k++) {
        if (LCK_FPERM(k))           /* a copy: hashed below, by identity, not by its place */
            perm[n++] = k;
        else
            lck_font_rec(k, cov);
    }
    qsort(perm, (size_t) n, sizeof *perm, lck_cmp_fid);
    for (k = 0; k < n && !lck_block; k++) {
        if (k > 0 && lck_fid(perm[k]) == lck_fid(perm[k - 1]))
            LCK_BLOCK("two copies of one font at one step", perm[k]);
        if (!lck_nocopies())
            lck_font_rec(perm[k], cov);
    }
    if (lck_tr)
        fprintf(lck_tr, "fontpart recs %llx\n", (unsigned long long) lck_th);
    for (k = 0, n = 0; k < fmemptr; k++)    /* font memory no font claimed: with its place (copies' words not counted) */
        if (cov[k] == 2)
            n++;
        else if (!cov[k]) {
            LCK_TH(k - n); LCK_TH(fontinfo[k].cint);
        }
    if (lck_tr)
        fprintf(lck_tr, "fontpart fmem %llx\n", (unsigned long long) lck_th);
    for (k = 514; k <= hashtop; k++)     /* the hash table, names by canonical number; font ids are in the records */
        if (k < LCK_FID0 || k > LCK_FID0 + 9000) {
            LCK_TH(hash[k].v.LH); LCK_TH(lck_sno(hash[k].v.RH));
        }
    if (lck_tr)
        fprintf(lck_tr, "fontpart hash %llx\n", (unsigned long long) lck_th);
    for (k = 0; k < strptr; k++)
        if (!skip[k])               /* a copy's name: hashed with its font, not by its place */
            lck_str(k);
    if (lck_tr)
        fprintf(lck_tr, "fontpart strings %llx\n", (unsigned long long) lck_th);
    if (lck_tr && getenv("LILIA_CKPT_STRS"))
        for (k = atol(getenv("LILIA_CKPT_STRS")); k < strptr; k++) {
            long c;
            fprintf(lck_tr, "str %ld %d ", k, skip[k]);
            for (c = strstart[k]; c < strstart[k + 1]; c++)
                fputc(strpool[c] >= 32 && strpool[c] < 127 ? strpool[c] : '?', lck_tr);
            fputc('\n', lck_tr);
        }
done:
    free(perm);
    lck_unmm(cov, ncov);
    lck_unmm(skip, nskip);
}

/* e-TeX's sparse arrays: four levels of index nodes (9 words, 16 pointers), then the elements. */
static void lck_sa(halfword p, int depth, int root)
{
    int k;
    if (!lck_new(p, 'I'))
        return;
    if (depth < 4) {
        if (!lck_claim(p, 9, 1))
            return;
        LCK_TH(LCK_LH(p));
        lck_ref(LCK_RH(p), 'u');
        for (k = 1; k <= 8 && !lck_block; k++) {
            lck_sa(LCK_LH(p + k), depth + 1, root);
            lck_sa(LCK_RH(p + k), depth + 1, root);
        }
        return;
    }
    if (root == 6) {                /* a mark class: five token lists */
        if (!lck_claim(p, 4, 1))
            return;
        LCK_TH(LCK_LH(p));
        lck_ref(LCK_RH(p), 'u');
        for (k = 1; k <= 3; k++) {
            lck_tok(LCK_LH(p + k));
            lck_tok(LCK_RH(p + k));
        }
    } else if (root <= 1) {         /* count, dimen */
        if (!lck_claim(p, 3, 1))
            return;
        LCK_TH(LCK_LH(p));
        lck_ref(LCK_RH(p), 'u');
        LCK_TH(LCK_LH(p + 1)); LCK_TH(LCK_RH(p + 1));
        LCK_TH(LCK_CI(p + 2));
    } else {
        if (!lck_claim(p, 2, 1))
            return;
        LCK_TH(LCK_LH(p));
        lck_ref(LCK_RH(p), 'u');
        LCK_TH(LCK_LH(p + 1));
        if (root <= 3)
            lck_glue(LCK_RH(p + 1));
        else if (root == 4)
            lck_nodes(LCK_RH(p + 1));
        else
            lck_tok(LCK_RH(p + 1));
    }
}

static void lck_sa_chain(halfword p)    /* saved sparse array values */
{
    LCK_TH('S');
    while (p != LCK_NULL && !lck_block) {
        int i;
        if (!lck_new(p, 's'))
            return;
        i = LCK_TYPE(p);
        if (!lck_claim(p, i < 32 ? 3 : 2, 1))
            return;
        LCK_TH(LCK_LH(p));
        lck_ref(LCK_LH(p + 1), 'e');
        if (i < 32) {
            LCK_TH(LCK_RH(p + 1));
            LCK_TH(LCK_CI(p + 2));
        } else if (i < 64)
            lck_glue(LCK_RH(p + 1));
        else if (i < 80)
            lck_nodes(LCK_RH(p + 1));
        else if (i < 96)
            lck_tok(LCK_RH(p + 1));
        else
            LCK_TH(LCK_RH(p + 1));
        p = LCK_RH(p);
    }
}

/* One eqtb word of regions 1 to 4 (or its copy on the save stack). */
static void lck_eq(memoryword *w, long loc)
{
    int t = w->hh.u.B0;
    halfword e = w->hh.v.RH;
    LCK_TH(w->hh.v.LH);
    if (t >= 114 && t <= 117)       /* call, long_call, outer_call, long_outer_call */
        lck_tok(e);
    else if (t == 120)              /* glue_ref */
        lck_glue(e);
    else if (t == 121)              /* shape_ref */
        lck_shape(e);
    else if (t == 122)              /* box_ref */
        lck_nodes(e);
    else if (t == 89) {             /* register: a sparse array element unless it is one of the five type codes */
        if (e < membot || e > lck_lostat)
            lck_ref(e, 'r');
        else
            LCK_TH(e);
    } else if (t == 71) {           /* toks_register */
        if (e != membot)
            lck_ref(e, 'r');
        else
            LCK_TH(e);
    } else if (t == 87)             /* set_font */
        LCK_TH(lck_fid(e));
    else if (loc == 27689 || (loc >= 27693 && loc < 27693 + 48))
        LCK_TH(lck_fid(e));         /* cur_font and the math fonts: font numbers */
    else if (t <= 123)
        LCK_TH(e);
    else
        LCK_BLOCK("eq_type the walk does not know", t);
    if (lck_tr && lck_trace_eq)
        fprintf(lck_tr, "eq %ld %llx\n", loc, lck_th);
}

/* The functions main_control, get_x_token and get_next, from the binary's own symbol table. */
static uintptr_t lck_fn[3][2] LCK_S;
static int lck_fn_ok LCK_S;
/* utils.c's \pdfsave stack (static there): the pointer and the capacity are left out of the digest, and a line with
   an entry in use is not quiet. Found in the symbol table like the functions. */
static uintptr_t lck_pos[4] LCK_S;  /* pos_stack, pos_stack_size, pos_stack_used; avlfindobj's search key */
static size_t lck_tmp1_n LCK_S;
struct lck_ex;
static struct lck_ex *lck_exl LCK_S;  /* the places of .data/.bss left out of the digest, sorted (lck_digest) */
static int lck_exn LCK_S;

static void lck_symbols(void)
{
    static const char *want[3] = { "maincontrol", "getxtoken", "getnext" };
    int fd = open("/proc/self/exe", O_RDONLY), i, k;
    struct stat st;
    char *m;
    Elf64_Ehdr *eh;
    Elf64_Shdr *sh;
    uintptr_t bias = 0;
    lck_fn_ok = -1;
    if (fd < 0 || fstat(fd, &st) != 0)
        return;
    m = mmap(NULL, (size_t) st.st_size, PROT_READ, MAP_PRIVATE, fd, 0);
    close(fd);
    if (m == MAP_FAILED)
        return;
    eh = (Elf64_Ehdr *) m;
    sh = (Elf64_Shdr *) (m + eh->e_shoff);
    for (i = 0; i < eh->e_shnum; i++) {
        Elf64_Sym *s;
        char *str;
        long n, j;
        if (sh[i].sh_type != SHT_SYMTAB)
            continue;
        s = (Elf64_Sym *) (m + sh[i].sh_offset);
        str = m + sh[sh[i].sh_link].sh_offset;
        n = (long) (sh[i].sh_size / sizeof *s);
        for (j = 0; j < n; j++) {
            static const char *data[4] = { "pos_stack", "pos_stack_size", "pos_stack_used", "tmp.1" };
            for (k = 0; k < 3; k++)
                if (ELF64_ST_TYPE(s[j].st_info) == STT_FUNC && !strcmp(str + s[j].st_name, want[k])) {
                    lck_fn[k][0] = s[j].st_value;
                    lck_fn[k][1] = s[j].st_value + s[j].st_size;
                }
            for (k = 0; k < 4; k++)
                if (ELF64_ST_TYPE(s[j].st_info) == STT_OBJECT && !strcmp(str + s[j].st_name, data[k])) {
                    lck_pos[k] = s[j].st_value;
                    if (k == 3)
                        lck_tmp1_n = s[j].st_size;
                }
        }
    }
    munmap(m, (size_t) st.st_size);
    if (!lck_fn[0][0] || !lck_fn[1][0] || !lck_fn[2][0] || !lck_pos[0] || !lck_pos[1] || !lck_pos[2] || !lck_pos[3])
        return;
    bias = (uintptr_t) (void *) maincontrol - lck_fn[0][0];
    for (k = 0; k < 3; k++) {
        lck_fn[k][0] += bias;
        lck_fn[k][1] += bias;
        lck_pos[k] += bias;
    }
    lck_pos[3] += bias;
    lck_fn_ok = 1;
}

/* Quiet: nothing of TeX's state is in C locals or half-read input. Hashes where in main_control we are. */
static void lck_quiet(void)
{
    void *bt[12];
    int n, i, k;
    if (curlist.modefield != 1 || nestptr != 0)
        LCK_BLOCK("not in vertical mode at the outer level", curlist.modefield);
    if (scannerstatus != 0)
        LCK_BLOCK("scanner busy", scannerstatus);
    if (expanddepthcount != 0)
        LCK_BLOCK("inside an expansion", expanddepthcount);
    if (paramptr != 0)
        LCK_BLOCK("macro parameters on the stack", paramptr);
    if (pseudofiles != LCK_NULL)
        LCK_BLOCK("a pseudo file is open", pseudofiles);
    if (curinput.statefield == 0)
        LCK_BLOCK("reading a token list", 0);
    for (i = 0; i < inputptr; i++)
        if (inputstack[i].statefield == 0)
            LCK_BLOCK("a token list on the input stack", i);
    if (pdflinkstackptr != 0)
        LCK_BLOCK("an open PDF link", pdflinkstackptr);
    if (zipwritestate != 0)
        LCK_BLOCK("the PDF writer is inside a stream", zipwritestate);
    if (lck_fn_ok == 0)
        lck_symbols();
    if (lck_fn_ok < 0) {
        LCK_BLOCK("no symbol table in the binary", 0);
        return;
    }
    if (*(int *) lck_pos[2] != 0)
        LCK_BLOCK("a \\pdfsave without its \\pdfrestore", *(int *) lck_pos[2]);
    n = backtrace(bt, 12);
    for (i = 0; i < n && i < 6; i++)
        if ((uintptr_t) bt[i] >= lck_fn[2][0] && (uintptr_t) bt[i] < lck_fn[2][1])
            break;
    if (i + 2 >= n || i >= 6 || (uintptr_t) bt[i + 1] < lck_fn[1][0] || (uintptr_t) bt[i + 1] >= lck_fn[1][1]
        || (uintptr_t) bt[i + 2] < lck_fn[0][0] || (uintptr_t) bt[i + 2] >= lck_fn[0][1]) {
        LCK_BLOCK("not called from main_control's get_x_token", i);
        return;
    }
    for (k = 0; k < 3; k++)
        LCK_TH((uintptr_t) bt[i + k]);
}

static void lck_who(long k, FILE *out)   /* debugging: who points at mem word k? */
{
    long q;
    int *g;
    for (q = membot; q <= memend; q++)
        if ((LCK_LH(q) == k || LCK_RH(q) == k) && (q <= lomemmax || q >= himemmin))
            fprintf(out, "  from mem %ld (map %d) %s\n", q, lck_map[q - membot], LCK_LH(q) == k ? "info" : "link");
    for (q = 1; q <= eqtbtop; q++)
        if (zeqtb[q].hh.v.RH == k)
            fprintf(out, "  from eqtb %ld type %d\n", q, zeqtb[q].hh.u.B0);
    for (q = 0; q < saveptr; q++)
        if (savestack[q].hh.v.RH == k)
            fprintf(out, "  from save %ld\n", q);
    for (q = 0; q < pdfmemptr; q++)
        if (pdfmem[q] == k)
            fprintf(out, "  from pdfmem %ld\n", q);
    for (q = 0; q <= objptr; q++)
        if (objtab[q].int4 == k)
            fprintf(out, "  from objtab %ld aux\n", q);
    for (g = (int *) __bss_start; (char *) (g + 1) <= _end; g++)
        if (*g == k)
            fprintf(out, "  from bss +%lx\n", (unsigned long) ((char *) g - __bss_start));
    for (g = (int *) __data_start; (char *) (g + 1) <= _edata; g++)
        if (*g == k)
            fprintf(out, "  from data +%lx\n", (unsigned long) ((char *) g - __data_start));
}

static void lck_mark(const char *name, FILE *out)
{
    if (out)
        fprintf(out, "region w:%s %llx\n", name, lck_th);
}

/* The walk. Returns its hash; lck_block says whether the line may hand off. */
/* Orphans. Words in use the walk did not reach are hashed with what their pointers lead to, in case a root is
   missing from the walk. That guard is kept for every unreached word something still holds the address of: a word
   in use in mem, eqtb, the save stack, nest, the input stack, PDF memory, the object table, the fonts' glue, the
   hyphenation lists, or any 4-byte value in .data/.bss (a number that happens to equal the address counts too), and
   then the unreached words those lead to. The rest (orphans) can never be read again: no pointer to them is left.
   Their own pointers may lead to memory since freed and reused, so for them only their places and contents are
   hashed. Returns per word: 0 not unreached, 1 orphan, 2 unreached but held; NULL if out of memory. */
/* The process's mapped ranges (/proc/self/maps), to tell a real pointer from two 4-byte values. */
static int lck_maps(uintptr_t (*r)[2], int cap)
{
    FILE *m = fopen("/proc/self/maps", "r");
    char l[512];
    int n = 0;
    if (!m)
        return 0;
    while (n < cap && fgets(l, sizeof l, m)) {
        unsigned long a, b;
        if (sscanf(l, "%lx-%lx", &a, &b) == 2) {
            r[n][0] = a;
            r[n][1] = b;
            n++;
        }
    }
    fclose(m);
    return n;
}

static unsigned char *lck_orphans(size_t words)
{
    unsigned char *st = lck_mm(words);
    long *stk, n = 0, k;
    size_t cap = 1 << 16;
    int *g;
    if (!st)
        return NULL;
    stk = malloc(cap * sizeof *stk);
    if (!stk) {
        lck_unmm(st, words);
        return NULL;
    }
    for (k = lck_lostat + 1; k <= memend; k++) {
        if (k == lomemmax)
            k = himemmin;
        if (!lck_map[k - membot] && !LCK_HISTAT(k))
            st[k - membot] = 1;
    }
#define LCK_REF(v) do { long v_ = (long) (v); if (v_ > lck_lostat && v_ <= memend && st[v_ - membot] == 1) { \
        st[v_ - membot] = 2; if ((size_t) n == cap) { cap *= 2; stk = realloc(stk, cap * sizeof *stk); } \
        if (stk) stk[n++] = v_; } } while (0)
    for (k = membot; k <= memend && stk; k++) {   /* words in use the walk reached, and the static ones */
        if (k == lomemmax)
            k = himemmin;
        if (st[k - membot] || lck_map[k - membot] == -2)
            continue;
        LCK_REF(LCK_LH(k)); LCK_REF(LCK_RH(k));
    }
    for (k = 0; k <= eqtbtop && stk; k++) {
        LCK_REF(zeqtb[k].hh.v.LH); LCK_REF(zeqtb[k].hh.v.RH);
    }
    for (k = 0; k < saveptr && stk; k++) {
        LCK_REF(savestack[k].hh.v.LH); LCK_REF(savestack[k].hh.v.RH);
    }
    for (k = 0; k <= nestptr && stk; k++) {
        LCK_REF(nest[k].headfield); LCK_REF(nest[k].tailfield); LCK_REF(nest[k].eTeXauxfield);
        LCK_REF(nest[k].auxfield.hh.v.LH); LCK_REF(nest[k].auxfield.hh.v.RH);
    }
    for (k = 0; k <= inputptr && stk; k++) {
        LCK_REF(inputstack[k].startfield); LCK_REF(inputstack[k].locfield);
    }
    for (k = 0; k < pdfmemptr && stk; k++)
        LCK_REF(pdfmem[k]);
    for (k = 0; k <= objptr && stk; k++) {
        LCK_REF(objtab[k].int0); LCK_REF(objtab[k].int1); LCK_REF(objtab[k].int3); LCK_REF(objtab[k].int4);
    }
    for (k = 0; k <= fontptr && stk; k++)
        LCK_REF(fontglue[k]);
    for (k = 0; k <= hyphsize && stk; k++)
        LCK_REF(hyphlist[k]);
    {   /* .data and .bss, without the places the digest leaves out (pointers of arrays that grow, leftovers that are
           set again before they are read, this file's own section), and without 8-byte slots holding an address
           mapped in this process: a C pointer, placed at random (ASLR), whose halves can equal a mem address by
           chance and would make the orphans differ from run to run. A TeX value is 4 bytes; two of them side by side
           would have to spell a mapped address to be skipped. */
        static uintptr_t mr[1024][2] LCK_S;
        int seg, i, nm = lck_maps(mr, 1024);
        for (seg = 0; seg < 2 && stk; seg++) {
            char *a = seg ? __bss_start : __data_start, *b = seg ? _end : _edata, *c = a;
            for (i = 0; i <= lck_exn && stk; i++) {
                char *stop = i < lck_exn ? lck_exl[i].a : b;
                if (stop > b)
                    stop = b;
                for (g = (int *) (((uintptr_t) c + 3) & ~(uintptr_t) 3); (char *) (g + 1) <= stop && stk; g++) {
                    if (((uintptr_t) g & 7) == 0 && (char *) (g + 2) <= stop) {
                        uintptr_t v;
                        int j;
                        memcpy(&v, g, sizeof v);
                        for (j = 0; j < nm && !(v >= mr[j][0] && v < mr[j][1]); j++)
                            ;
                        if (j < nm) {
                            g++;        /* both halves */
                            continue;
                        }
                    }
                    LCK_REF(*g);
                }
                if (i < lck_exn && lck_exl[i].a + lck_exl[i].n > c)
                    c = lck_exl[i].a + lck_exl[i].n;
            }
        }
    }
    while (n > 0 && stk) {          /* and what those lead to */
        long w = stk[--n];
        LCK_REF(LCK_LH(w)); LCK_REF(LCK_RH(w));
    }
#undef LCK_REF
    if (!stk) {
        lck_unmm(st, words);
        return NULL;
    }
    free(stk);
    return st;
}

static lck_u64 lck_walk(FILE *out)
{
    long k, free_lo = 0, free_hi = 0, guard, want_lo, want_hi;
    size_t words = (size_t) (memmax - membot + 2);
    halfword p;
    int *otype = NULL;
    integer *pm = NULL;
    lck_block = NULL;
    lck_block_at = 0;
    lck_th = 0xABCDEF12345ULL;
    lck_nid = lck_cl_lo = lck_cl_hi = 0;
    lck_lostat = membot + 19;
    lck_tr = out && getenv("LILIA_CKPT_TRACE") ? out : NULL;
    lck_trace_eq = lck_tr && atoi(getenv("LILIA_CKPT_TRACE")) >= 2;
    lck_quiet();
    lck_mark("quiet", out);
    if (lck_block)
        return 0;
    lck_map = mmap(NULL, words * sizeof(int), PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (lck_map == MAP_FAILED) {
        LCK_BLOCK("no memory for the map", 0);
        return 0;
    }
    for (k = 0; k <= 6 && !lck_block; k++)
        lck_sa(saroot[k], 0, (int) k);
    lck_mark("sa", out);
    for (k = membot; k <= lck_lostat; k++) {    /* the five static glue specifications */
        LCK_TH(LCK_LH(k)); LCK_TH(LCK_RH(k)); LCK_TH(LCK_CI(k));
    }
    LCK_TH(LCK_LH(memtop)); LCK_TH(LCK_LH(memtop - 2));
    LCK_TH(LCK_LH(memtop - 9)); LCK_TH(LCK_RH(memtop - 9));
    LCK_TH(LCK_LH(memtop - 10)); LCK_TH(LCK_RH(memtop - 10));
    LCK_TH(LCK_LH(memtop - 11)); LCK_TH(LCK_RH(memtop - 11));
    for (k = 1; k < 29277 && !lck_block; k++)   /* eqtb regions 1 to 4; the font identifiers are in the fonts */
        if (k < LCK_FID0 || k > LCK_FID0 + 9000)  /* max_font_max: the region is fixed; unused entries are empty */
            lck_eq(&zeqtb[k], k);
    for (k = 29277; k <= 30192; k++)            /* regions 5 and 6: integers and dimensions */
        LCK_TH(zeqtb[k].cint);
    for (k = 30193; k <= eqtbtop && !lck_block; k++)
        lck_eq(&zeqtb[k], k);
    lck_mark("eqtb", out);
    lck_sa_chain(sachain);
    if (curgroup != 0 && curgroup != 1 && curgroup != 14)
        LCK_BLOCK("a group that keeps more on the save stack", curgroup);
    for (k = saveptr - 1; k >= 0 && !lck_block; k--) {
        memoryword *w = &savestack[k];
        int t = w->hh.u.B0, lev = w->hh.u.B1;
        halfword idx = w->hh.v.RH;
        LCK_TH(w->hh.v.LH);
        switch (t) {
        case 0:                     /* restore_old_value: the saved word is below */
            LCK_TH(lck_eqloc(idx));
            if (--k < 0) {
                LCK_BLOCK("save stack", k);
                break;
            }
            if (idx < 29277 || idx > 30192)
                lck_eq(&savestack[k], idx);
            else
                LCK_TH(savestack[k].cint);
            break;
        case 1:                     /* restore_zero */
            LCK_TH(lck_eqloc(idx));
            break;
        case 2:                     /* insert_token */
            LCK_TH(lck_tokv(idx));
            break;
        case 3:                     /* level_boundary */
            LCK_TH(idx);
            if (lev != 0 && lev != 1 && lev != 14)
                LCK_BLOCK("a group that keeps more on the save stack", lev);
            if (eTeXmode == 1 && --k >= 0)
                LCK_TH(savestack[k].cint);
            break;
        case 4:                     /* restore_sa */
            lck_sa_chain(idx);
            break;
        default:
            LCK_BLOCK("save stack entry", t);
        }
    }
    lck_mark("save", out);
    lck_nodes(LCK_RH(memtop - 1));  /* the contribution list */
    lck_mark("contrib", out);
    lck_nodes(LCK_RH(memtop - 2));  /* the current page */
    lck_mark("page", out);
    for (guard = 0, p = LCK_RH(memtop); p != memtop && !lck_block && guard < 1000; guard++, p = LCK_RH(p)) {
        if (!lck_new(p, 'i') || !lck_claim(p, 4, 1))
            break;
        LCK_TH(LCK_LH(p));
        LCK_TH(LCK_CI(p + 3));
        if (LCK_TYPE(p) == 1) {     /* split_up */
            lck_ref(LCK_RH(p + 1), 'b');
            lck_ref(LCK_LH(p + 1), 'b');
        }
        lck_ref(LCK_RH(p + 2), 'b');
        lck_ref(LCK_LH(p + 2), 'b');
    }
    lck_ref(pagetail, 'p');
    lck_ref(curlist.tailfield, 'p');
    LCK_TH(curlist.modefield); LCK_TH(curlist.headfield); LCK_TH(curlist.eTeXauxfield);
    LCK_TH(curlist.pgfield); LCK_TH(curlist.mlfield); LCK_TH(curlist.auxfield.cint);
    if (LCK_RH(memtop - 2) != LCK_NULL)         /* stale while the page is empty */
        lck_ref(bestpagebreak, 'p');
    if (lastglue != 268435455L)
        lck_glue(lastglue);
    else
        LCK_TH(7);
    lck_nodes(discptr[2]);
    lck_nodes(discptr[3]);
    if (discptr[2] != LCK_NULL)
        lck_ref(discptr[1], 'p');
    for (k = 0; k < 5; k++)
        lck_tok(curmark[k]);
    lck_mark("lists", out);
    for (p = condptr; p != LCK_NULL && !lck_block; p = LCK_RH(p)) {
        if (!lck_new(p, 'c') || !lck_claim(p, 2, 1))
            break;
        LCK_TH(LCK_LH(p));
        LCK_TH(LCK_CI(p + 1));
    }
    for (k = 1; k <= inopen; k++)
        lck_ref(ifstack[k], 'c');
    lck_mark("cond", out);
    lck_fonts();
    lck_mark("fonts", out);
    for (k = 0; k <= hyphsize && !lck_block; k++)
        if (hyphlist[k] != LCK_NULL) {
            LCK_TH(k);
            lck_list1(hyphlist[k]);
        }
    lck_mark("hyph", out);
    lck_tok(pdfinfotoks); lck_tok(pdfcatalogtoks); lck_tok(pdfnamestoks); lck_tok(pdftrailertoks);
    lck_tok(pdftraileridtoks);
    lck_nodes(altrule);
    lck_soft(prevtail);
    lck_soft(savetail);
    /* The PDF object table: byte offsets are left out; the pointers into mem of objects not written yet are walked. */
    if (headtab[10] != 0)
        LCK_BLOCK("article threads", headtab[10]);
    otype = calloc((size_t) objptr + 2, sizeof *otype);
    pm = malloc(((size_t) pdfmemptr + 1) * sizeof *pm);
    if (!otype || !pm)
        LCK_BLOCK("no memory for the object table", 0);
    else {
        int t;
        memcpy(pm, pdfmem, (size_t) pdfmemptr * sizeof *pm);
        for (t = 1; t <= 10; t++)
            for (guard = 0, k = headtab[t]; k > 0 && k <= objptr && guard <= objptr; guard++, k = objtab[k].int1)
                otype[k] = t;
#define LCK_SLOT(i, walk) do { if ((i) < pdfmemptr) { walk(pdfmem[i]); pm[i] = 0; } } while (0)
        for (k = 0; k <= objptr && !lck_block; k++) {
            objentry e = objtab[k];
            if (e.int3 == -1 && e.int2 > -1)
                e.int2 = -7;
            /* A named destination's obj_info is minus its name's string number: by canonical number. */
            LCK_TH((otype[k] == 5 || otype[k] == 6) && e.int0 < 0 ? -lck_sno(-(long) e.int0) - 1
                   : otype[k] == 3 ? lck_fid(e.int0) : e.int0);    /* a font object's obj_info is its font */
            LCK_TH(e.int2); LCK_TH(e.int3);
            if (otype[k] != 0)          /* obj_link is never set for an object outside the lists */
                LCK_TH(e.int1);
            if (lck_tr)
                fprintf(lck_tr, "obj %ld t%d %d %d %lld %d %d\n", k, otype[k], e.int0, e.int1, (long long) e.int2, e.int3,
                        otype[k] == 0 ? 0 : e.int4);
            switch (otype[k]) {
            case 0:                 /* not in a list: an annotation's whatsit (used only while its page ships) */
                break;
            case 5: case 6:         /* destinations: only "is it defined" is read after its page */
                LCK_TH(e.int4 != LCK_NULL);
                break;
            case 4:                 /* outline */
                LCK_TH(e.int4);
                if (e.int4 > 0 && pdfmem[e.int4 + 7] != 0)
                    LCK_SLOT(e.int4 + 7, lck_tok);
                break;
            case 7:                 /* raw object */
                LCK_TH(e.int4);
                if (e.int4 > 0) {
                    LCK_SLOT(e.int4, lck_tok);
                    LCK_SLOT(e.int4 + 2, lck_tok);
                }
                break;
            case 8:                 /* form */
                LCK_TH(e.int4);
                if (e.int4 > 0) {
                    LCK_SLOT(e.int4 + 3, lck_nodes);
                    LCK_SLOT(e.int4 + 4, lck_tok);
                    LCK_SLOT(e.int4 + 5, lck_tok);
                }
                break;
            case 9:                 /* image */
                LCK_TH(e.int4);
                if (e.int4 > 0)
                    LCK_SLOT(e.int4 + 3, lck_tok);
                break;
            default:
                LCK_TH(e.int4);
            }
        }
#undef LCK_SLOT
        if (lck_tr)
            for (k = 0; k < pdfmemptr; k++)
                fprintf(lck_tr, "pdfmem %ld %d\n", k, pm[k]);
        lck_th = lck_h(lck_th, pm, (size_t) pdfmemptr * sizeof *pm);
    }
    free(otype);
    free(pm);
    lck_mark("pdfobjects", out);
    /* Accounting. Words in use that the walk did not reach (TeX loses a list now and then, and a root may be
       missing from the walk) are hashed with their addresses, their raw contents and the ordinals of whatever they
       may point to: they only match a run that has the very same words at the very same places. */
    guard = 0;
    p = rover;
    do {
        free_lo += LCK_LH(p);
        if (!lck_block)
            for (k = 0; k < LCK_LH(p) && p + k < lomemmax; k++)
                lck_map[p + k - membot] = -2;
        p = LCK_RH(p + 1);
    } while (p != rover && ++guard < 100000000L && p > lck_lostat && p < lomemmax);
    for (guard = 0, p = avail; p != LCK_NULL && guard < 100000000L; guard++, p = LCK_RH(p)) {
        free_hi++;
        if (!lck_block)
            lck_map[p - membot] = -2;
    }
    want_lo = (long) lomemmax - lck_lostat - 1 - free_lo;
    want_hi = (long) memend - himemmin + 1 - 15 - free_hi;
    if (out)
        fprintf(out, "walk nodes %ld lo %ld of %ld hi %ld of %ld\n", lck_nid, lck_cl_lo, want_lo, lck_cl_hi, want_hi);
    if (!lck_block && (lck_cl_lo != want_lo || lck_cl_hi != want_hi)) {
        long seen = 0;
        unsigned char *st = lck_orphans(words);
        for (k = lck_lostat + 1; k <= memend; k++) {
            halfword a, b;
            if (k == lomemmax)
                k = himemmin;
            if (lck_map[k - membot] || LCK_HISTAT(k))
                continue;
            a = LCK_LH(k);
            b = LCK_RH(k);
            LCK_TH(k); LCK_TH(a); LCK_TH(b);
            if (st && st[k - membot] == 1) {   /* an orphan: never read again, its old pointers lead nowhere */
                if (lck_tr)
                    fprintf(lck_tr, "unr %ld %d %d orphan\n", k, a, b);
                seen++;
                continue;
            }
            if (a > lck_lostat && a <= memend && lck_map[a - membot] > 0)
                LCK_TH(lck_map[a - membot]);
            if (b > lck_lostat && b <= memend && lck_map[b - membot] > 0)
                LCK_TH(lck_map[b - membot]);
            if (lck_tr)
                fprintf(lck_tr, "unr %ld %d %d %d %d\n", k, a, b,
                        a > lck_lostat && a <= memend ? lck_map[a - membot] : 0,
                        b > lck_lostat && b <= memend ? lck_map[b - membot] : 0);
            seen++;
        }
        lck_unmm(st, words);
        if (seen != (want_lo - lck_cl_lo) + (want_hi - lck_cl_hi))
            LCK_BLOCK("the allocator's count and the walk disagree", seen);
        lck_mark("unreached", out);
    }
    if (out && getenv("LILIA_CKPT_UNCLAIMED") && (lck_cl_lo != want_lo || lck_cl_hi != want_hi)) {
        long shown = 0;
        for (k = lck_lostat + 1; k < lomemmax && shown < 60; k++)
            if (!lck_map[k - membot]) {
                long e = k;
                while (e < lomemmax && !lck_map[e - membot])
                    e++;
                fprintf(out, "unclaimed lo %ld len %ld type %d sub %d link %d w1 %d %d\n", k, e - k, LCK_TYPE(k),
                        LCK_SUB(k), LCK_RH(k), LCK_LH(k + 1), LCK_RH(k + 1));
                shown++;
                if (shown <= 8)
                    lck_who(k, out);
                k = e;
            }
        for (k = himemmin, shown = 0; k <= memend && shown < 60; k++)
            if (!lck_map[k - membot] && !LCK_HISTAT(k)) {
                fprintf(out, "unclaimed hi %ld info %d link %d\n", k, LCK_LH(k), LCK_RH(k));
                if (++shown <= 4)
                    lck_who(k, out);
            }
    }
    munmap(lck_map, words * sizeof(int));
    lck_map = NULL;
    return lck_th;
}

/* The digest, with one line per region into <out> (and 4 KB pieces of .data/.bss if LILIA_CKPT_PIECES is set). */
static lck_u64 lck_digest(FILE *out)
{
    lck_u64 tot = 0, h;
    long k;
    static struct lck_ex ex[96] LCK_S;
    int nex = 0;
    FILE *pieces = getenv("LILIA_CKPT_PIECES") ? out : NULL;
    if (pieces && atoi(getenv("LILIA_CKPT_PIECES")) >= 4)
        lck_piece = (uintptr_t) atoi(getenv("LILIA_CKPT_PIECES"));
#define LCK_R(name, ptr, count) do { h = lck_h(0x1234567ULL, (const void *) (ptr), (size_t) (count) * sizeof(*(ptr))); \
        if (out) fprintf(out, "region %s %llx\n", name, h); tot = lck_h(tot, &h, 8); } while (0)
#define LCK_X(var) do { ex[nex].a = (char *) &(var); ex[nex].n = sizeof(var); nex++; } while (0)
    int walk = lck_e2b == 2;
    if (lck_fn_ok == 0)             /* the symbol table: lck_pos for the list below */
        lck_symbols();
    /* .data and .bss, without: the PDF byte offsets, the pointers of arrays that grow by realloc (their contents are
       above), the name buffer (reallocated for every file name), and this file's own section. */
    LCK_X(pdfgone); LCK_X(pdfsaveoffset); LCK_X(pdfstreamlengthoffset);
    LCK_X(objtab); LCK_X(pdfmem); LCK_X(destnames); LCK_X(pdfosbuf); LCK_X(pdfopbuf); LCK_X(pdfbuf);
    LCK_X(pdfosobjnum); LCK_X(pdfosobjoff); LCK_X(nameoffile);
    LCK_X(last_tex_string);         /* maketexstring's last string, flushed right after it is made */
    if (walk && lck_nocopies()) {   /* counted by lck_fonts without the copies */
        LCK_X(fontptr); LCK_X(fmemptr); LCK_X(strptr); LCK_X(poolptr);
    }
    if (lck_pos[0]) {               /* the \pdfsave stack's place and capacity (in use: not quiet) */
        ex[nex].a = (char *) lck_pos[0]; ex[nex].n = sizeof(void *); nex++;
        ex[nex].a = (char *) lck_pos[1]; ex[nex].n = sizeof(int); nex++;
        ex[nex].a = (char *) lck_pos[3]; ex[nex].n = lck_tmp1_n; nex++;   /* avlfindobj's key, set before each search */
    }
    if (walk) {                     /* a string number and a font number: by canonical number, below */
        LCK_X(curname); LCK_X(lasttokensstring); LCK_X(hf);
    }
    if (walk) {                     /* hashed by the walk, or the allocator's own */
        LCK_X(curlist); LCK_X(saroot); LCK_X(sachain); LCK_X(curmark); LCK_X(discptr); LCK_X(condptr);
        LCK_X(pagetail); LCK_X(bestpagebreak); LCK_X(lastglue); LCK_X(pdfinfotoks); LCK_X(pdfcatalogtoks);
        LCK_X(pdfnamestoks); LCK_X(pdftrailertoks); LCK_X(pdftraileridtoks); LCK_X(altrule);
        LCK_X(avail); LCK_X(rover); LCK_X(memend); LCK_X(lomemmax); LCK_X(himemmin); LCK_X(varused); LCK_X(dynused);
        LCK_X(prevtail); LCK_X(savetail);
        /* Pointers left over by a finished job, set again before they are next read: macro arguments, the token
           list just scanned, the sparse array lookup, the line breaker's and the hyphenator's places in a paragraph
           that is gone, the main loop's ligature work, and the lists of the page that has shipped. */
        LCK_X(pstack); LCK_X(defref); LCK_X(curptr); LCK_X(tempptr);
        LCK_X(lastleftmostchar); LCK_X(lastrightmostchar); LCK_X(hliststack); LCK_X(prevcharp); LCK_X(nextcharp);
        LCK_X(firstp); LCK_X(prevp); LCK_X(prevlegal); LCK_X(prevprevlegal); LCK_X(rejectedcurp); LCK_X(curp);
        LCK_X(passive); LCK_X(printednode); LCK_X(bestplace); LCK_X(bestbet); LCK_X(justbox); LCK_X(lastlinefill);
        LCK_X(ha); LCK_X(hb); LCK_X(initlist); LCK_X(curq); LCK_X(ligstack);
        LCK_X(hc); LCK_X(hn); LCK_X(hu); LCK_X(hyf); LCK_X(bestplline); LCK_X(curbox); LCK_X(curmlist); LCK_X(mainp);
        LCK_X(curval); LCK_X(pdflinkstack);
        LCK_X(pdffontlist); LCK_X(pdfobjlist); LCK_X(pdfxformlist); LCK_X(pdfximagelist); LCK_X(pdfannotlist);
        LCK_X(pdflinklist); LCK_X(pdfdestlist); LCK_X(pdfbeadlist); LCK_X(lastthread);
    }
#undef LCK_X
    ex[nex].a = __start_lilia_state;
    ex[nex].n = (size_t) (__stop_lilia_state - __start_lilia_state);
    nex++;
    qsort(ex, nex, sizeof ex[0], lck_cmp_ex);
    lck_exl = ex;                   /* the walk's orphan rule skips these places too */
    lck_exn = nex;
    if (walk) {                     /* mem, eqtb, the save stack and the PDF objects by the walk */
        h = lck_walk(out);
        if (out)
            fprintf(out, "region walk %llx\n", h);
        tot = lck_h(tot, &h, 8);
    } else {
        LCK_R("mem_lo", zmem + membot, lomemmax - membot + 1);
        LCK_R("mem_hi", zmem + himemmin, memend - himemmin + 1);
        LCK_R("eqtb", zeqtb, eqtbtop);
        LCK_R("save", savestack, saveptr);
    }
    if (!walk)
        LCK_R("hash", hash + 514, hashtop - 514 + 1);
    LCK_R("nest", nest, nestptr);
    LCK_R("input", inputstack, inputptr);
    LCK_R("param", paramstack, paramptr);
    LCK_R("buffer", buffer, first);
    LCK_R("linestack", linestack, inopen + 1);
    LCK_R("srcname", sourcefilenamestack, inopen + 1);
    LCK_R("fullsrcname", fullsourcefilenamestack, inopen + 1);
    LCK_R("eofseen", eofseen, inopen + 1);
    LCK_R("grpstack", grpstack, inopen + 1);
    if (!walk)
        LCK_R("ifstack", ifstack, inopen + 1);
    if (!walk) {
    LCK_R("strpool", strpool, poolptr);
    LCK_R("strstart", strstart, strptr + 1);
    LCK_R("fontinfo", fontinfo, fmemptr);
#define LCK_F(a) LCK_R(#a, a, fontptr + 1)
    LCK_F(fontcheck); LCK_F(fontsize); LCK_F(fontdsize); LCK_F(fontparams); LCK_F(fontname); LCK_F(fontarea);
    LCK_F(fontbc); LCK_F(fontec); if (!walk) LCK_F(fontglue); LCK_F(fontused); LCK_F(hyphenchar); LCK_F(skewchar);
    LCK_F(bcharlabel); LCK_F(fontbchar); LCK_F(fontfalsebchar); LCK_F(charbase); LCK_F(widthbase);
    LCK_F(heightbase); LCK_F(depthbase); LCK_F(italicbase); LCK_F(ligkernbase); LCK_F(kernbase); LCK_F(extenbase);
    LCK_F(parambase); LCK_F(pdffonttype); LCK_F(pdffontattr); LCK_F(pdffontnobuiltintounicode);
    if (!walk)
        LCK_F(pdfcharused);
    LCK_F(pdffontsize); LCK_F(pdffontnum); LCK_F(pdffontmap); LCK_F(vfpacketbase); LCK_F(vfdefaultfont);
    LCK_F(vflocalfontnum); LCK_F(vfefnts); LCK_F(vfifnts); LCK_F(pdffontblink); LCK_F(pdffontelink);
    LCK_F(pdffonthasspacechar); LCK_F(pdffontstretch); LCK_F(pdffontshrink); LCK_F(pdffontstep);
    LCK_F(pdffontexpandratio); LCK_F(pdffontautoexpand); LCK_F(pdffontlpbase); LCK_F(pdffontrpbase);
    LCK_F(pdffontefbase); LCK_F(pdffontknbsbase); LCK_F(pdffontstbsbase); LCK_F(pdffontshbsbase);
    LCK_F(pdffontknbcbase); LCK_F(pdffontknacbase);
#undef LCK_F
    }
    h = 0x7654321ULL;               /* the object table, without the byte offsets of written objects */
    for (k = 0; k <= objptr && !walk; k++) {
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
    if (!walk)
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
    if (walk) {                     /* names by canonical number */
        lck_u64 dh = 0x1234567ULL;
        for (k = 0; k < pdfdestnamesptr; k++) {
            long v[2] = { lck_sno(destnames[k].objname), destnames[k].objnum };
            dh = lck_h(dh, v, sizeof v);
        }
        if (out)
            fprintf(out, "region destnames %llx\n", dh);
        tot = lck_h(tot, &dh, 8);
    } else
        LCK_R("destnames", destnames, pdfdestnamesptr);
    LCK_R("hyphword", hyphword, hyphsize + 1);
    if (!walk)
        LCK_R("hyphlist", hyphlist, hyphsize + 1);
    LCK_R("hyphlink", hyphlink, hyphsize + 1);
#undef LCK_R
    h = lck_h_ex(0x55ULL, __data_start, _edata, ex, nex, pieces, "data");
    if (out)
        fprintf(out, "region data %llx\n", h);
    tot = lck_h(tot, &h, 8);
    h = lck_h_ex(0x66ULL, __bss_start, _end, ex, nex, pieces, "bss");
    if (out)
        fprintf(out, "region bss %llx\n", h);
    tot = lck_h(tot, &h, 8);
    if (walk) {
        long v[3] = { lck_sno(curname), lck_sno(lasttokensstring), lck_fid(hf) };
        h = lck_h(0x77ULL, v, sizeof v);
        if (out)
            fprintf(out, "region canon %llx\n", h);
        tot = lck_h(tot, &h, 8);
    }
    lck_unmm(lck_scanon, lck_scanon_n);
    lck_scanon = NULL;
    return tot;
}

/* The glyphs used so far, by PDF font object (mode 2). A font that shares another's font object (pdf_font_num < 0:
   an expanded copy, or the same font at another size) has its bits ORed into that font when the fonts are written
   ("Output fonts definition"), and nothing reads them before. So only the union per object reaches the PDF, and two
   runs that used a glyph through different copies of one font are the same. The union is kept under the object's
   font (the group's head, a font that is not a copy). */
static int lck_cu_head(long k)
{
    return pdffontnum[k] < 0 ? -pdffontnum[k] : k;
}

static void lck_cu_union(long g, unsigned char u[32])
{
    long k;
    int i;
    memset(u, 0, 32);
    for (k = 0; k <= fontptr; k++)
        if (k == g || (pdffontnum[k] < 0 && -pdffontnum[k] == g))
            for (i = 0; i < 32; i++)
                u[i] |= pdfcharused[k][i];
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
    /* Counters that must be equal for the digests to be equal: the answer compares them before it pays for a walk. */
    if (getenv("LILIA_CKPT_TRACE"))  /* the fonts, to see in which order two runs made them */
        for (k = 0; k <= fontptr; k++) {
            long c;
            fprintf(o, "font %ld ", k);
            for (c = strstart[fontname[k]]; c < strstart[fontname[k] + 1]; c++)
                fputc(strpool[c], o);
            fprintf(o, " size %d expand %d base %d used %d obj %d\n", (int) fontsize[k], (int) pdffontexpandratio[k],
                    (int) pdffontblink[k], (int) fontused[k], (int) pdffontnum[k]);
        }
    if (getenv("LILIA_CKPT_TRACE"))
        for (k = 0; k < pdfdestnamesptr; k++) {
            long c;
            fprintf(o, "dest %ld %d ", k, (int) destnames[k].objnum);
            for (c = strstart[destnames[k].objname]; c < strstart[destnames[k].objname + 1]; c++)
                fputc(strpool[c], o);
            {
                long f, below = 0, sn = destnames[k].objname;
                for (f = 1; f <= fontptr; f++)
                    if (LCK_FPERM(f) && fontname[f] < sn) {
                        long t = fontname[f];
                        below++;
                        if (t > 0 && strstart[t] - strstart[t - 1] == strstart[t + 1] - strstart[t]
                            && !memcmp(strpool + strstart[t - 1], strpool + strstart[t], (size_t) (strstart[t + 1] - strstart[t])))
                            below++;
                    }
                fprintf(o, " s%ld c%ld\n", sn, sn - below);
            }
        }
    {
        long q[4];
        lck_counts(q);
        fprintf(o, "quick %ld %ld %ld %ld %ld\n", q[0], q[1], q[2], (long) objptr, (long) pdfmemptr);
    }
    d = lck_digest(o);
    if (lck_e2b == 2 && lck_block)
        fprintf(o, "blocked %s (%ld)\ndigest -\n", lck_block, lck_block_at);
    else
        fprintf(o, "digest %llx\n", d);
    /* The main stream's unflushed bytes: pdfptr, or pdfopptr while the object-stream buffer is switched in. */
    fprintf(o, "pdf %lld %ld %ld %ld\n", (long long) pdfgone, (long) (pdfosmode ? pdfopptr : pdfptr), (long) objptr,
            lck_main_off);
    for (i = 0; i < lck_nfds; i++)
        fprintf(o, "fd %lld %d %s\n", (long long) lck_fds[i].off, lck_fds[i].flags, lck_fds[i].path);
    if (lck_e2b == 2)               /* the glyphs used so far, by font object (lck_cu_union) */
        for (k = 0; k <= fontptr; k++) {
            unsigned char u[32];
            int any = 0;
            if (lck_cu_head(k) != k)
                continue;
            lck_cu_union(k, u);
            for (i = 0; i < 32; i++)
                any |= u[i];
            if (!any)
                continue;
            fprintf(o, "cu %ld ", lck_fid(k));
            for (i = 0; i < 32; i++)
                fprintf(o, "%02x", u[i]);
            fputc('\n', o);
        }
    if (with_objs)
        for (k = 1; k <= objptr; k++)
            if (objtab[k].int3 == -1 && objtab[k].int2 > -1)
                fprintf(o, "obj %ld %lld\n", k, (long long) objtab[k].int2);
    if (fclose(o) != 0 || rename(tmp, path) != 0)
        return -1;
    return 0;
}

/* Mode 2 keeps the "glyph used" bits out of the digest: a new word may use a glyph for the first time in the
   document. The old run's rest can still be reused when every glyph the old run had used by this line is also used
   by the new run: then (old run's bits at the end) OR (new run's bits here) is what a cold run ends with. A glyph
   the edit removed blocks the handoff: the old run's end no longer says whether the rest uses it too.
   One "cu <font> <64 hex digits>" line: 1 if the new run covers it (mode 0), or OR it in (mode 1). */
static int lck_cu_line(const char *l, int merge)
{
    long f;
    int pos = 0, i;
    unsigned b;
    unsigned char u[32];
    if (sscanf(l, "cu %ld %n", &f, &pos) < 1 || pos == 0 || (f = lck_font_of(f)) < 0 || lck_cu_head(f) != f)
        return 0;
    lck_cu_union(f, u);
    for (i = 0; i < 32; i++) {
        if (sscanf(l + pos + 2 * i, "%2x", &b) != 1)
            return 0;
        if (merge)
            pdfcharused[f][i] |= (eightbits) b;
        else if (b & ~(unsigned) u[i])
            return 0;
    }
    return 1;
}

struct lck_st { int merge_cu; long line, ptr, objptr, mainoff; long long gone; char digest[40]; int nfd;
                struct { long long off; int flags; char path[LCK_PATH]; } *fd; long long *obj; };

static int lck_read_state(const char *path, struct lck_st *s)
{
    FILE *f = fopen(path, "r");
    static char l[LCK_PATH + 64] LCK_S;
    int merge = s->merge_cu;
    memset(s, 0, sizeof *s);
    s->merge_cu = merge;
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
        } else if (s->merge_cu && !strncmp(l, "cu ", 3))
            lck_cu_line(l, 1);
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
    nw.merge_cu = lck_e2b == 2;     /* the new run's glyphs join this process's */
    od.merge_cu = 0;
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
                lck_tried = 0;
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
    if (lck_e2b == 1) {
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
    int i, force = 0, only_digest = 0;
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
    {
        int ck = force || (lck_every > 0 && (lck_line - lck_from) % lck_every == 0);
#ifdef LCK_E2B
        int dg = lck_e2b == 2 && lck_dig_every > 0 && (lck_line - lck_from) % lck_dig_every == 0;
        if (!ck && !dg)
            return;
        only_digest = !ck;
#else
        if (!ck)
            return;
#endif
    }
#ifdef LCK_E2B
    if (lck_e2b) {
        if (lck_state == 1 && lck_preload && lck_count == 0)
            fm_read_info();         /* before the first canonicalisation, as in lck_lay */
        if (lck_e2b == 1)
            lck_canon();
        else if (zipwritestate == 0) {  /* mode 2: no unwritten PDF bytes at a digest line, in any run */
            if (!pdfosmode) {
                if (pdfptr > 0)
                    pdfflush();
            } else if (pdfopptr > 0) {  /* the main buffer is set aside while an object stream is filled */
                if (fixedpdfdraftmode == 0 && fwrite(pdfopbuf, 1, (size_t) pdfopptr, pdffile) != (size_t) pdfopptr)
                    pdftex_fail("lilia-ckpt: cannot write the PDF buffer");
                pdfgone += pdfopptr;
                pdflastbyte = pdfopbuf[pdfopptr - 1];
                pdfopptr = 0;
            }
        }
        if (lck_e2b == 2 && lck_state == 1) {   /* this run's own state file for the line */
            char dig[LCK_PATH + 16];
            fflush(NULL);
            lck_record(f);
            snprintf(dig, sizeof dig, "%s/%ld.dig", lck_dir, lck_line);
            lck_write_state(dig, lck_line, 0);
        }
        if (lck_state == 2 && lck_try_from > 0 && lck_line >= lck_try_from) {
            char dig[LCK_PATH + 16], hand[LCK_PATH + 16], want[40] = "", l[256];
            int covered = 1, quick = 1;
            FILE *g;
            snprintf(dig, sizeof dig, "%s/%ld.dig", lck_dir, lck_line);
            if ((g = fopen(dig, "r"))) {
                while (fgets(l, sizeof l, g))
                    if (!strncmp(l, "digest ", 7)) {
                        snprintf(want, sizeof want, "%s", l + 7);
                        want[strcspn(want, "\n")] = 0;
                    } else if (lck_e2b == 2 && !strncmp(l, "cu ", 3) && !lck_cu_line(l, 0))
                        covered = 0;
                    else if (!strncmp(l, "quick ", 6)) {
                        long a = -1, b = -1, c = -1, d = -1, e = -1;
                        sscanf(l + 6, "%ld %ld %ld %ld %ld", &a, &b, &c, &d, &e);
                        long q[4];
                        lck_counts(q);
                        quick = a == q[0] && b == q[1] && c == q[2] && d == objptr && e == pdfmemptr;
                    }
                fclose(g);
            }
            if (getenv("LILIA_CKPT_DEBUG")) {   /* the answer's own state file, to compare with <n>.dig */
                char ans[LCK_PATH + 16];
                snprintf(ans, sizeof ans, "%s/%ld.ans", lck_dir, lck_line);
                lck_write_state(ans, lck_line, 0);
            }
            if (getenv("LILIA_CKPT_DEBUG"))
                fprintf(stderr, "lilia-ckpt: answer line %ld want %s covered %d quick %d tried %ld\n", lck_line,
                        want[0] ? want : "(none)", covered, quick, lck_tried);
            if (want[0] && strcmp(want, "-") && covered && quick && (lck_tries <= 0 || lck_tried++ < lck_tries)) {
                char got[40];
                snprintf(got, sizeof got, "%llx", lck_digest(NULL));
                if (!strcmp(got, want) && covered && !(lck_e2b == 2 && lck_block)) {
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
    if (lck_state != 1 || lck_count >= lck_max || only_digest)
        return;
    lck_lay(f, lck_line);
}
#endif
