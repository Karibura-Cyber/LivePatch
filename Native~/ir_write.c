// Apple silicon maps JIT code with MAP_JIT: a thread may either write it or execute it, never both.
// The switch has to happen entirely outside JIT-compiled code, hence this one native function.
#include <libkern/OSCacheControl.h>
#include <pthread.h>
#include <stddef.h>
#include <string.h>

void ir_write(void *dst, const void *src, size_t n) {
    pthread_jit_write_protect_np(0);
    memcpy(dst, src, n);
    pthread_jit_write_protect_np(1);
    sys_icache_invalidate(dst, n);
}
