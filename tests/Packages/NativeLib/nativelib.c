/* A small native library for proof 2 (SPEC 16): shipped in a package as WASM (a side module, shared memory) and,
 * for the .NET oracle, as a native DLL. Freestanding: no C library, so both builds need nothing but the compiler.
 * tools/packages.mjs builds it.
 * Every function records its call (its name and the arguments as it sees them: numbers, a double's or a float's bits,
 * what a pointer points to) in a log in the library's own memory, which nl_calls returns. A program that prints it at
 * its end makes its output show the sequence of calls it made into the library: SPEC 16's native-library oracle,
 * the same under .NET with the native build and compiled with the WASM build. */
#ifdef _WIN32
#define API __declspec(dllexport)
int _fltused = 0; /* (no C runtime: the symbol the compiler expects of one when floats are used) */
#else
#define API __attribute__((visibility("default")))
#endif

typedef unsigned short char16;

/* the call log (no C library: its own formatting) */
static char calls[8192];
static int ncalls;
static void put(const char *s) { while (*s && ncalls < (int)sizeof calls - 1) calls[ncalls++] = *s++; calls[ncalls] = 0; }
static void put_i(long long v)
{
    char t[24]; int n = 0; unsigned long long u = v < 0 ? 0ull - (unsigned long long)v : (unsigned long long)v;
    do { t[n++] = (char)('0' + u % 10); u /= 10; } while (u);
    if (v < 0) t[n++] = '-';
    char o[24]; int k = 0; while (n) o[k++] = t[--n]; o[k] = 0; put(o);
}
static void put_x(unsigned long long v, int digits)
{
    char o[20]; o[0] = '0'; o[1] = 'x';
    for (int i = 0; i < digits; i++) o[2 + i] = "0123456789ABCDEF"[(v >> ((digits - 1 - i) * 4)) & 15];
    o[2 + digits] = 0; put(o);
}
static void put_d(double d) { union { double d; unsigned long long u; } x; x.d = d; put_x(x.u, 16); }
static void put_f(float f) { union { float f; unsigned u; } x; x.f = f; put_x(x.u, 8); }
static void put_s8(const char *s) { if (!s) { put("null"); return; } put("\""); put(s); put("\""); }
static void put_s16(const char16 *s) { if (!s) { put("null"); return; } put("u\""); for (; *s; s++) { put_x(*s, 4); } put("\""); }
#define CALL(name) put(name "(")
#define SEP put(",")
#define END put(")\n")

API int nl_add(int a, int b) { CALL("nl_add"); put_i(a); SEP; put_i(b); END; return a + b; }
API long long nl_mul64(long long a, long long b) { CALL("nl_mul64"); put_i(a); SEP; put_i(b); END; return a * b; }
API double nl_scale(double x, float f) { CALL("nl_scale"); put_d(x); SEP; put_f(f); END; return x * f; }
API unsigned char nl_byte_sum(unsigned char a, unsigned char b) { CALL("nl_byte_sum"); put_i(a); SEP; put_i(b); END; return (unsigned char)(a + b); }

API int nl_sum(const int *p, int n) { CALL("nl_sum"); if (!p) put("null"); else { put("["); for (int i = 0; i < n; i++) { if (i) SEP; put_i(p[i]); } put("]"); } SEP; put_i(n); END; int s = 0; for (int i = 0; i < n; i++) s += p[i]; return s; }
API void nl_fill(int *p, int n, int v) { CALL("nl_fill"); put(p ? "buffer" : "null"); SEP; put_i(n); SEP; put_i(v); END; for (int i = 0; i < n; i++) p[i] = v + i; }
API void nl_inc(int *p) { CALL("nl_inc"); put("&"); put_i(*p); END; (*p)++; }

API int nl_strlen8(const char *s) { CALL("nl_strlen8"); put_s8(s); END; int n = 0; if (!s) return -1; while (s[n]) n++; return n; }
API int nl_strlen16(const char16 *s) { CALL("nl_strlen16"); put_s16(s); END; int n = 0; if (!s) return -1; while (s[n]) n++; return n; }
/* the sum of the bytes of a UTF-8 text: shows the encoding the marshaller chose */
API int nl_bytes8(const char *s) { CALL("nl_bytes8"); put_s8(s); END; int n = 0; while (*s) n += (unsigned char)*s++; return n; }

API int nl_is_even(int x) { CALL("nl_is_even"); put_i(x); END; return (x & 1) == 0; }          /* a BOOL */
API unsigned char nl_is_odd(int x) { CALL("nl_is_odd"); put_i(x); END; return (x & 1) != 0; } /* one byte, for MarshalAs(U1) */
API char16 nl_upper(char16 c) { CALL("nl_upper"); put_x(c, 4); END; return c >= 'a' && c <= 'z' ? (char16)(c - 32) : c; }

struct Point { int x, y; };
struct Box { double w, h, d; };
struct Wrap { float v; };
API int nl_point_sum(struct Point p) { CALL("nl_point_sum"); put("{"); put_i(p.x); SEP; put_i(p.y); put("}"); END; return p.x + p.y; }
API struct Point nl_make_point(int x, int y) { CALL("nl_make_point"); put_i(x); SEP; put_i(y); END; struct Point p = { x * 10, y * 10 }; return p; }
API double nl_box_volume(struct Box b) { CALL("nl_box_volume"); put("{"); put_d(b.w); SEP; put_d(b.h); SEP; put_d(b.d); put("}"); END; b.w *= 2; return b.w * b.h * b.d / 2; } /* changes its copy */
API struct Box nl_make_box(double s) { CALL("nl_make_box"); put_d(s); END; struct Box b = { s, s + 1, s + 2 }; return b; }
API float nl_wrap_twice(struct Wrap w) { CALL("nl_wrap_twice"); put("{"); put_f(w.v); put("}"); END; return w.v * 2; }
API struct Wrap nl_make_wrap(float v) { CALL("nl_make_wrap"); put_f(v); END; struct Wrap w = { v + 0.5f }; return w; }
API void nl_move_point(struct Point *p, int dx) { CALL("nl_move_point"); put("&{"); put_i(p->x); SEP; put_i(p->y); put("}"); SEP; put_i(dx); END; p->x += dx; p->y -= dx; }

/* state in the library's own memory */
static int counter = 100;
API int nl_next_id(void) { CALL("nl_next_id"); END; return ++counter; }
static const char greeting[] = "hello from C";
API const char *nl_greeting(void) { CALL("nl_greeting"); END; return greeting; }
static char buffer[64];
API char *nl_echo(const char *s) { CALL("nl_echo"); put_s8(s); END; int i = 0; for (; s[i] && i < 62; i++) buffer[i] = s[i]; buffer[i++] = '!'; buffer[i] = 0; return buffer; }


/* the call log so far (not itself a logged call) */
API const char *nl_calls(void) { return calls; }
