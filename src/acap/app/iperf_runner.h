/*
 * axperf — Network Performance Testing ACAP
 * Copyright (c) 2026 MRDN Labs — MIT License
 *
 * iperf_runner: spawn `iperf3 -s --one-off -J ...` in a worker thread, capture
 * its stdout into a JSON buffer, expose a state machine (idle/arming/running/
 * done/error) and a hard-stop API.
 *
 * Threading model:
 *   - One global runner instance (single test at a time, by design).
 *   - The main thread accepts /api/run and immediately returns 202 ACCEPTED
 *     after marking the runner as arming.
 *   - A detached worker thread fork+exec's iperf3, blocks on waitpid, then
 *     transitions state to done/error.
 *   - /api/abort signals SIGTERM to the child, then SIGKILL after a short
 *     grace period.
 */

#ifndef AXPERF_IPERF_RUNNER_H
#define AXPERF_IPERF_RUNNER_H

#include <stddef.h>
#include <sys/types.h>
#include <time.h>

#define IPERF_RESULT_BUF_SIZE (256 * 1024)  /* JSON output cap */

typedef enum {
    IPR_STATE_IDLE    = 0,
    IPR_STATE_ARMING  = 1,
    IPR_STATE_RUNNING = 2,
    IPR_STATE_DONE    = 3,
    IPR_STATE_ERROR   = 4,
    IPR_STATE_ABORTED = 5
} ipr_state_t;

typedef struct {
    int     port;            /* TCP/UDP port to listen on */
    int     duration_s;      /* test duration cap (advisory; iperf3's --one-off
                                already exits after one test) */
    int     bind_only_lan;   /* 1 = bind 0.0.0.0; we don't try to be clever */
} ipr_config_t;

typedef struct {
    /* immutable identity for this run */
    char        run_id[64];
    time_t      started_at;
    time_t      ended_at;
    int         port;

    /* lifecycle */
    ipr_state_t state;
    int         exit_code;        /* iperf3 process exit code, or -1 */
    int         signal;           /* terminating signal, 0 if none */
    char        error[256];       /* error message if state==ERROR */

    /* output (iperf3 -J prints one big JSON object on stdout) */
    char       *json;             /* heap-allocated, may be NULL */
    size_t      json_len;
} ipr_result_t;

/* Initialize once at startup.  iperf3_path = absolute path to bundled binary */
int ipr_init(const char *iperf3_path);

/* Tear down at shutdown */
void ipr_shutdown(void);

/* Atomically read a snapshot of the runner state.  Returns *t* (the caller's
 * own struct, filled in).  Result.json is strdup'd; caller frees with
 * ipr_result_free(). */
void ipr_snapshot(ipr_result_t *out);

/* Free fields owned by a snapshot returned via ipr_snapshot(). */
void ipr_result_free(ipr_result_t *r);

/* Start a run.  Returns 0 on success, non-zero if a run is already in flight
 * or arming failed.  Fills *run_id_out (>= 64 bytes). */
int ipr_start(const ipr_config_t *cfg, char *run_id_out, size_t run_id_sz);

/* Abort the current run, if any.  Returns 0 if a run was actively aborted,
 * 1 if no run was in flight.  Always non-blocking. */
int ipr_abort(void);

#endif /* AXPERF_IPERF_RUNNER_H */
