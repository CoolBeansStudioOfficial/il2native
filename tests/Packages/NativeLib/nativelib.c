/* A small native library for proof 2 (SPEC 13): shipped in a package as WASM (a side module, shared memory) and,
 * for the .NET oracle, as a native DLL. Freestanding: no C library, so both builds need nothing but the compiler.
 * tools/packages.mjs builds it. */
#ifdef _WIN32
#define API __declspec(dllexport)
int _fltused = 0; /* (no C runtime: the symbol the compiler expects of one when floats are used) */
#else
#define API __attribute__((visibility("default")))
#endif

typedef unsigned short char16;

API int nl_add(int a, int b) { return a + b; }
API long long nl_mul64(long long a, long long b) { return a * b; }
API double nl_scale(double x, float f) { return x * f; }
API unsigned char nl_byte_sum(unsigned char a, unsigned char b) { return (unsigned char)(a + b); }

API int nl_sum(const int *p, int n) { int s = 0; for (int i = 0; i < n; i++) s += p[i]; return s; }
API void nl_fill(int *p, int n, int v) { for (int i = 0; i < n; i++) p[i] = v + i; }
API void nl_inc(int *p) { (*p)++; }

API int nl_strlen8(const char *s) { int n = 0; if (!s) return -1; while (s[n]) n++; return n; }
API int nl_strlen16(const char16 *s) { int n = 0; if (!s) return -1; while (s[n]) n++; return n; }
/* the sum of the bytes of a UTF-8 text: shows the encoding the marshaller chose */
API int nl_bytes8(const char *s) { int n = 0; while (*s) n += (unsigned char)*s++; return n; }

API int nl_is_even(int x) { return (x & 1) == 0; }          /* a BOOL */
API unsigned char nl_is_odd(int x) { return (x & 1) != 0; } /* one byte, for MarshalAs(U1) */
API char16 nl_upper(char16 c) { return c >= 'a' && c <= 'z' ? (char16)(c - 32) : c; }

struct Point { int x, y; };
struct Box { double w, h, d; };
struct Wrap { float v; };
API int nl_point_sum(struct Point p) { return p.x + p.y; }
API struct Point nl_make_point(int x, int y) { struct Point p = { x * 10, y * 10 }; return p; }
API double nl_box_volume(struct Box b) { b.w *= 2; return b.w * b.h * b.d / 2; } /* changes its copy */
API struct Box nl_make_box(double s) { struct Box b = { s, s + 1, s + 2 }; return b; }
API float nl_wrap_twice(struct Wrap w) { return w.v * 2; }
API struct Wrap nl_make_wrap(float v) { struct Wrap w = { v + 0.5f }; return w; }
API void nl_move_point(struct Point *p, int dx) { p->x += dx; p->y -= dx; }

/* state in the library's own memory */
static int counter = 100;
API int nl_next_id(void) { return ++counter; }
static const char greeting[] = "hello from C";
API const char *nl_greeting(void) { return greeting; }
static char buffer[64];
API char *nl_echo(const char *s) { int i = 0; for (; s[i] && i < 62; i++) buffer[i] = s[i]; buffer[i++] = '!'; buffer[i] = 0; return buffer; }

