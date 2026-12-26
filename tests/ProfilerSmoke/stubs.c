/* Runs the machine code of D3D9Stubs.cs with the calling convention Direct3D uses (Linux, x64 and -m32).
   Usage: stubs <folder written by "ProfilerSmoke stubs <folder>"> */
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>

#if defined(__x86_64__)
#define API __attribute__((ms_abi))
#define PREFIX "x64"
#define DATA ((uint8_t *)0x123456780000)
#else
#define API __attribute__((stdcall))
#define PREFIX "x86"
#define DATA ((uint8_t *)0x20000000)
#endif

typedef uintptr_t w;
static w seen[10];

#define ORIGINALS 0x100
/* One "original" per argument count, because stdcall functions remove their own arguments. */
static w API orig2(w a, w b) { seen[0] = a; seen[1] = b; return 0x77; }
static w API orig3(w a, w b, w c) { seen[2] = c; orig2(a, b); return 0x77; }
static w API orig4(w a, w b, w c, w d) { seen[3] = d; orig3(a, b, c); return 0x77; }
static w API orig5(w a, w b, w c, w d, w e) { seen[4] = e; orig4(a, b, c, d); return 0x77; }
static w API orig7(w a, w b, w c, w d, w e, w f, w g) { seen[5] = f; seen[6] = g; orig5(a, b, c, d, e); return 0x77; }
static w API orig9(w a, w b, w c, w d, w e, w f, w g, w h, w i) { seen[7] = h; seen[8] = i; orig7(a, b, c, d, e, f, g); return 0x77; }

static void *stub[10];
static uint64_t counter(int offset) { return *(uint64_t *)(DATA + offset); }
static void expect(int ok, const char *what)
{
    if (!ok) { fprintf(stderr, "FAILED (%s): %s\n", PREFIX, what); exit(1); }
}
static void args(int n, const w *want, w result, const char *what)
{
    expect(result == 0x77, what);
    expect(memcmp(seen, want, n * sizeof(w)) == 0, what);
    memset(seen, 0, sizeof seen);
}

int main(int argc, char **argv)
{
    expect(argc == 2, "usage");
    expect(mmap(DATA, 0x1000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) == DATA, "data page");
    uint8_t *code = mmap(0, 0x1000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    void *originals[10] = { orig4, orig7, orig5, orig9, orig3, orig2, orig3, orig3, orig5, orig2 };
    for (int i = 0; i < 10; i++) {
        char path[1024];
        snprintf(path, sizeof path, "%s/%s_%d.bin", argv[1], PREFIX, i);
        FILE *f = fopen(path, "rb");
        expect(f != NULL, path);
        stub[i] = code + 128 * i;
        size_t n = fread(stub[i], 1, 128, f);
        expect(n > 0 && fgetc(f) == EOF, "stub fits its slot");
        fclose(f);
        *(void **)(DATA + ORIGINALS + 8 * i) = originals[i];
    }
    expect(mprotect(code, 0x1000, PROT_READ | PROT_EXEC) == 0, "mprotect");
    /* Start just below 2^32 to see the carry of the 32-bit version. */
    *(uint64_t *)(DATA + 0x08) = 0xFFFFFFFFull;
    *(uint64_t *)(DATA + 0x20 + 8 * 4) = 0xFFFFFFF0ull;

    { w a[] = { 0x111, 5, 9, 12 }; args(4, a, ((w API (*)(w, w, w, w))stub[0])(a[0], a[1], a[2], a[3]), "DrawPrimitive"); }
    expect(counter(0x00) == 1 && counter(0x20 + 8 * 5) == 12, "strip counted");
    { w a[] = { 0x111, 4, 1, 2, 300, 7, 100 }; args(7, a, ((w API (*)(w, w, w, w, w, w, w))stub[1])(a[0], a[1], a[2], a[3], a[4], a[5], a[6]), "DrawIndexedPrimitive"); }
    expect(counter(0x08) == 0x100000000ull && counter(0x20 + 8 * 4) == 0xFFFFFFF0ull + 100 && counter(0x60) == 300, "indexed list counted");
    { w a[] = { 0x111, 6, 33, 0x222, 24 }; args(5, a, ((w API (*)(w, w, w, w, w))stub[2])(a[0], a[1], a[2], a[3], a[4]), "DrawPrimitiveUP"); }
    expect(counter(0x10) == 1 && counter(0x20 + 8 * 6) == 33, "fan from memory counted");
    { w a[] = { 0x111, 4, 0, 40, 20, 0x333, 101, 0x444, 32 };
      args(9, a, ((w API (*)(w, w, w, w, w, w, w, w, w))stub[3])(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8]), "DrawIndexedPrimitiveUP"); }
    expect(counter(0x18) == 1 && counter(0x20 + 8 * 4) == 0xFFFFFFF0ull + 120 && counter(0x60) == 340, "indexed list from memory counted");

    w API (*texture)(w, w, w) = stub[4];
    w order[][2] = { { 0, 0x1000 }, { 0, 0x1000 }, { 1, 0x2000 }, { 0, 0x2000 }, { 0, 0 }, { 0, 0x2000 } };
    for (int i = 0; i < 6; i++) { w a[] = { 0x111, order[i][0], order[i][1] }; args(3, a, texture(a[0], a[1], a[2]), "SetTexture"); }
    expect(counter(0x68) == 6 && counter(0x70) == 4, "texture changes of stage 0");

    { w a[] = { 0x111, 0x55 }; args(2, a, ((w API (*)(w, w))stub[5])(a[0], a[1]), "SetMaterial"); }
    { w a[] = { 0x111, 256, 0x66 }; args(3, a, ((w API (*)(w, w, w))stub[6])(a[0], a[1], a[2]), "SetTransform"); }
    { w a[] = { 0x111, 14, 1 }; args(3, a, ((w API (*)(w, w, w))stub[7])(a[0], a[1], a[2]), "SetRenderState"); }
    { w a[] = { 0x111, 0, 0x77, 3, 32 }; args(5, a, ((w API (*)(w, w, w, w, w))stub[8])(a[0], a[1], a[2], a[3], a[4]), "SetStreamSource"); }
    { w a[] = { 0x111, 0x88 }; args(2, a, ((w API (*)(w, w))stub[9])(a[0], a[1]), "SetIndices"); }
    expect(counter(0x80) == 1 && counter(0x88) == 1 && counter(0x90) == 1 && counter(0x98) == 1 && counter(0xA0) == 1, "single counters");
    printf("%s stubs ok\n", PREFIX);
    return 0;
}
