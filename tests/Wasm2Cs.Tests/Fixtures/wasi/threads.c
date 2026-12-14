// A guest of the WASI tests that uses wasi-threads through pthreads.
// Rebuild threads.wasm with scripts/build-wasi-fixture.sh.
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static atomic_int counter;
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t cond = PTHREAD_COND_INITIALIZER;
static long total;
static int finished;

static void *work(void *arg) {
    long n = (long)arg;
    for (int i = 0; i < 10000; i++) atomic_fetch_add(&counter, 1);
    pthread_mutex_lock(&lock);
    total += n;
    finished++;
    pthread_cond_signal(&cond);
    pthread_mutex_unlock(&lock);
    return (void *)(n * 10);
}

static void *exiter(void *arg) {
    (void)arg;
    usleep(10000);
    exit(5);
}

int main(int argc, char **argv) {
    if (argc > 1 && strcmp(argv[1], "exit") == 0) {
        // A thread ends the guest while the main thread waits for it.
        pthread_t t;
        pthread_create(&t, NULL, exiter, NULL);
        pthread_join(t, NULL);
        return 1;
    }
    enum { N = 4 };
    pthread_t t[N];
    for (long i = 0; i < N; i++) pthread_create(&t[i], NULL, work, (void *)(i + 1));
    pthread_mutex_lock(&lock);
    while (finished < N) pthread_cond_wait(&cond, &lock);
    pthread_mutex_unlock(&lock);
    long joined = 0;
    for (int i = 0; i < N; i++) {
        void *r;
        pthread_join(t[i], &r);
        joined += (long)r;
    }
    printf("counter=%d total=%ld joined=%ld\n", atomic_load(&counter), total, joined);
    return 0;
}
