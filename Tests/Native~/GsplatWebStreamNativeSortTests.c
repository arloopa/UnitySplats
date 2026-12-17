// SPDX-License-Identifier: MIT
// Standalone tests for the paged ABI; Native~ is not imported by Unity.
#include <assert.h>
#include <stdio.h>
#include "../../Runtime/Plugins/WebGL/GsplatWebNativeSort.c"

#if defined(__EMSCRIPTEN_PTHREADS__) || defined(GSPLAT_SORT_TEST_THREADS)
static void start(gs_sort *s, const gs_stream_span *spans, uint32_t n, uint32_t points, float axis) {
    const double deadline = gs_now() + 5000;
    int state;
    do {
        state = GsplatWebStreamSort_TryStart(s, spans, n, points, 0, 0, axis, 0);
        assert(gs_now() < deadline);
    } while (state == 0);
    assert(state == 1);
}

// A condition wait is appropriate only in this standalone native test, not in the Web
// Player's Unity loop. The public stream wrapper uses only TryStart, Cancel and status polling.
static int wait_state(gs_sort *s) {
    pthread_mutex_lock(&gs_mutex);
    int state;
    while ((state = GsplatWebSort_Status(s)) == GS_QUEUED || state == GS_RUNNING)
        pthread_cond_wait(&gs_done, &gs_mutex);
    pthread_mutex_unlock(&gs_mutex);
    return state;
}

static void test_exact_sparse_and_reuse(void) {
    float left[] = {0,0,-100, 0,0,1, 0,0,2, 0,0,-100};
    float shared[] = {0,0,-100, 0,0,1, 0,0,2, 0,0,-100};
    const gs_stream_span spans[] = {
        {left + 3, 8193, 2, 2}, {shared + 3, 4097, 1, 3}, {shared + 6, 4098, 1, 4}
    };
    const gs_stream_span bad[] = { {left + 3, 0, 2, 1}, {left + 6, 2, 2, 4} };
    const gs_stream_span overflow[] = { {left + 3, UINT32_MAX, 4, 4} };
    gs_sort *s = GsplatWebSort_Create(4);
    assert(s != NULL);
    assert(GsplatWebStreamSort_TryStart(s, bad, 2, 4, 0, 0, 1, 0) == -1);
    assert(GsplatWebStreamSort_TryStart(s, overflow, 1, 4, 0, 0, 1, 0) == -1);
    assert(GsplatWebStreamSort_TryStart(s, spans, 2, 4, 0, 0, 1, 0) == -1);
    assert(GsplatWebSort_Status(s) == GS_IDLE);

    const uint32_t expected_forward[] = {8193,4097,8194,4098};
    const uint32_t expected_reverse[] = {8194,4098,8193,4097};
    start(s, spans, 3, 4, 1);
    assert(wait_state(s) == GS_COMPLETE);
    assert(memcmp(GsplatWebSort_Output(s), expected_forward, sizeof(expected_forward)) == 0);
    start(s, spans, 3, 4, -1);
    assert(wait_state(s) == GS_COMPLETE);
    assert(memcmp(GsplatWebSort_Output(s), expected_reverse, sizeof(expected_reverse)) == 0);

    // Switching to the legacy ABI must not read stale span descriptors.
    const uint32_t old_selection[] = {2,1};
    assert(GsplatWebSort_Start(s, left, 4, old_selection, 2, 0, 0, 1, 0));
    assert(wait_state(s) == GS_COMPLETE);
    assert(GsplatWebSort_Output(s)[0] == 1 && GsplatWebSort_Output(s)[1] == 2);
    assert(GsplatWebStreamSort_TryDestroy(s) == 1);
}

static void test_two_live_workspaces_close_while_queued_or_running(void) {
    float centers[] = {0,0,3, 0,0,1};
    const gs_stream_span spans[] = { {centers, 300, 2, 2} };
    gs_sort *active = GsplatWebSort_Create(2), *queued = GsplatWebSort_Create(2), *next = GsplatWebSort_Create(2);
    assert(active && queued && next);

    // Hold only the worker barrier so this deterministically exercises queued cancellation and
    // denies early freeing while active. Never take this barrier from the production Unity thread.
    pthread_mutex_lock(&gs_barrier_mutex);
    start(active, spans, 1, 2, 1);
    start(queued, spans, 1, 2, 1);
    start(next, spans, 1, 2, 1);
    assert(GsplatWebSort_Status(active) == GS_RUNNING);
    assert(GsplatWebSort_Status(queued) == GS_QUEUED);
    assert(GsplatWebSort_Status(next) == GS_QUEUED);
    assert(!GsplatWebStreamSort_TryDestroy(active) && !GsplatWebStreamSort_TryDestroy(queued));

    const double deadline = gs_now() + 5000;
    do {
        GsplatWebStreamSort_Cancel(queued);
        assert(gs_now() < deadline);
    } while (GsplatWebSort_Status(queued) == GS_QUEUED);
    assert(GsplatWebSort_Status(queued) == GS_CANCELLED);
    assert(GsplatWebStreamSort_TryDestroy(queued));
    GsplatWebStreamSort_Cancel(active);
    assert(!GsplatWebStreamSort_TryDestroy(active));
    pthread_mutex_unlock(&gs_barrier_mutex);

    assert(wait_state(active) == GS_CANCELLED);
    assert(GsplatWebStreamSort_TryDestroy(active));
    assert(wait_state(next) == GS_COMPLETE);
    assert(GsplatWebSort_Output(next)[0] == 301 && GsplatWebSort_Output(next)[1] == 300);
    assert(GsplatWebStreamSort_TryDestroy(next));
}
#endif

int main(void) {
    assert(GsplatWebSort_ApiVersion() == 2);
    assert(GsplatWebStreamSort_ApiVersion() == 1);
#if defined(__EMSCRIPTEN_PTHREADS__) || defined(GSPLAT_SORT_TEST_THREADS)
    assert(GsplatWebStreamSort_ContextBytes() == sizeof(gs_sort));
    assert(GsplatWebStreamSort_SpanBytes() == sizeof(gs_stream_span));
#if defined(__EMSCRIPTEN__)
    assert(GsplatWebStreamSort_SpanBytes() == 16);
#endif
    assert(GsplatWebSort_Initialize(4) > 0);
    test_exact_sparse_and_reuse();
    test_two_live_workspaces_close_while_queued_or_running();
    printf("PASS stream native: %d worker(s), spanStride=%u contextBytes=%u; stable shared page offsets, reversal, legacy reuse, queued/running cancellation and FIFO\n",
           gs_workers, GsplatWebStreamSort_SpanBytes(), GsplatWebStreamSort_ContextBytes());
#else
    assert(GsplatWebStreamSort_ContextBytes() == 0 && GsplatWebStreamSort_SpanBytes() == 0);
    assert(GsplatWebSort_Initialize(4) == 0);
    assert(GsplatWebStreamSort_TryStart(NULL, NULL, 0, 0, 0, 0, 0, 0) == -1);
    assert(GsplatWebStreamSort_TryDestroy(NULL));
    GsplatWebStreamSort_Cancel(NULL);
    puts("PASS stream native: non-threaded ABI links and reports no worker capability");
#endif
#if defined(__EMSCRIPTEN__)
    emscripten_force_exit(0);
#endif
    return 0;
}
