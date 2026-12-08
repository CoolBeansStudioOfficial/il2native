/* A native library over il2native's small C library (native/libc), for tools/native.mjs libc: it allocates from the
 * module's heap, copies, grows and compares, and the managed probe prints what comes back. */
#include <string.h>
#include <stdlib.h>
#define API __attribute__((visibility("default")))

API int lc_add(int a, int b) { return a + b; }

/* the sum of a copy made in the module's heap */
API int lc_copy_sum(const int *p, int n)
{
    int *q = malloc(n * sizeof(int));
    if (!q) return -1;
    memcpy(q, p, n * sizeof(int));
    int s = 0;
    for (int i = 0; i < n; i++) s += q[i];
    free(q);
    return s;
}

/* strdup, strlen, strcmp, memcmp */
API int lc_dup_len(const char *s)
{
    char *d = strdup(s);
    int n = (int)strlen(d);
    int same = strcmp(d, s) == 0 && memcmp(d, s, n + 1) == 0;
    free(d);
    return same ? n : -1;
}

/* realloc: a buffer that grows a byte at a time keeps what it held */
API int lc_grow(int n)
{
    unsigned char *p = malloc(1);
    p[0] = 0;
    for (int i = 1; i < n; i++) { p = realloc(p, i + 1); p[i] = (unsigned char)(i * 7); }
    int sum = 0;
    for (int i = 0; i < n; i++) sum += p[i];
    free(p);
    return sum;
}

/* a large block, filled and summed: the module's heap grows for it */
API int lc_big(int mib)
{
    size_t n = (size_t)mib << 20;
    unsigned char *p = malloc(n);
    if (!p) return -1;
    memset(p, 3, n);
    int s = 0;
    for (size_t i = 0; i < n; i += 4096) s += p[i];
    free(p);
    return s;
}

/* calloc is zeroed, and two blocks are 16-aligned and apart */
API int lc_calloc(int n)
{
    unsigned char *a = calloc(n, 1), *b = malloc(n);
    int z = 0;
    for (int i = 0; i < n; i++) z |= a[i];
    int ok = z == 0 && ((size_t)a & 15) == 0 && ((size_t)b & 15) == 0 && a != b;
    free(a); free(b);
    return ok;
}
