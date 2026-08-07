/*
 * axperf — iperf_runner implementation.
 */

#define _GNU_SOURCE  /* pipe2(), O_CLOEXEC */

#include "iperf_runner.h"

#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/select.h>
#include <sys/wait.h>
#include <syslog.h>
#include <time.h>
#include <unistd.h>

/* ---------- module state (single-instance) ---------------------------- */

static pthread_mutex_t g_mu       = PTHREAD_MUTEX_INITIALIZER;
static char            g_iperf3[512];
static ipr_result_t    g_result;            /* current/last */
static pid_t           g_child_pid = -1;    /* >0 while running */
static pthread_t       g_worker;
static int             g_worker_joinable = 0;

/* When ipr_abort() runs while we hold g_mu and need to signal the child, we
 * cache the pid here and signal AFTER releasing the mutex, so the worker
 * thread can transition state without deadlocking. */

/* ---------- helpers --------------------------------------------------- */

static void
gen_run_id(char *out, size_t sz)
{
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    /* run-<sec>-<nsec_msb> */
    snprintf(out, sz, "run-%ld-%06ld",
             (long)ts.tv_sec, (long)(ts.tv_nsec / 1000));
}

static const char *
state_name(ipr_state_t s)
{
    switch (s) {
    case IPR_STATE_IDLE:    return "idle";
    case IPR_STATE_ARMING:  return "arming";
    case IPR_STATE_RUNNING: return "running";
    case IPR_STATE_DONE:    return "done";
    case IPR_STATE_ERROR:   return "error";
    case IPR_STATE_ABORTED: return "aborted";
    }
    return "unknown";
}

static void
result_reset_locked(void)
{
    free(g_result.json);
    memset(&g_result, 0, sizeof(g_result));
    g_result.exit_code = -1;
}

/* ---------- worker thread -------------------------------------------- */

typedef struct {
    ipr_config_t cfg;
    char         run_id[64];
} worker_args_t;

static void *
worker_main(void *vp)
{
    worker_args_t *args = vp;
    int            pipefd[2];
    pid_t          pid;

    if (pipe2(pipefd, O_CLOEXEC) != 0) {
        pthread_mutex_lock(&g_mu);
        g_result.state = IPR_STATE_ERROR;
        snprintf(g_result.error, sizeof(g_result.error),
                 "pipe2: %s", strerror(errno));
        g_result.ended_at = time(NULL);
        pthread_mutex_unlock(&g_mu);
        free(args);
        return NULL;
    }

    /* Build argv: iperf3 -s -p <port> -J --one-off  (no bind = listens on *) */
    char port_buf[16];
    snprintf(port_buf, sizeof(port_buf), "%d", args->cfg.port);
    char *argv[] = {
        g_iperf3,
        (char *)"-s",
        (char *)"-p", port_buf,
        (char *)"-J",
        (char *)"--one-off",
        NULL
    };

    pid = fork();
    if (pid < 0) {
        close(pipefd[0]);
        close(pipefd[1]);
        pthread_mutex_lock(&g_mu);
        g_result.state = IPR_STATE_ERROR;
        snprintf(g_result.error, sizeof(g_result.error),
                 "fork: %s", strerror(errno));
        g_result.ended_at = time(NULL);
        pthread_mutex_unlock(&g_mu);
        free(args);
        return NULL;
    }

    if (pid == 0) {
        /* child */
        dup2(pipefd[1], STDOUT_FILENO);
        dup2(pipefd[1], STDERR_FILENO);
        close(pipefd[0]);
        close(pipefd[1]);
        execv(g_iperf3, argv);
        /* exec failed */
        fprintf(stderr,
                "{\"error\":\"exec_failed\",\"path\":\"%s\",\"errno\":%d}",
                g_iperf3, errno);
        _exit(127);
    }

    /* parent */
    close(pipefd[1]);

    pthread_mutex_lock(&g_mu);
    g_child_pid    = pid;
    g_result.state = IPR_STATE_RUNNING;
    pthread_mutex_unlock(&g_mu);

    syslog(LOG_INFO, "iperf3 started: pid=%d port=%d run_id=%s",
           (int)pid, args->cfg.port, args->run_id);

    /* read all output into a heap buffer */
    char  *buf = malloc(IPERF_RESULT_BUF_SIZE);
    size_t off = 0;
    if (buf) {
        for (;;) {
            ssize_t n = read(pipefd[0], buf + off,
                             IPERF_RESULT_BUF_SIZE - 1 - off);
            if (n < 0) {
                if (errno == EINTR) continue;
                break;
            }
            if (n == 0) break; /* EOF */
            off += (size_t)n;
            if (off >= IPERF_RESULT_BUF_SIZE - 1) break;
        }
        buf[off] = '\0';
    }
    close(pipefd[0]);

    int status = 0;
    while (waitpid(pid, &status, 0) < 0 && errno == EINTR) { /* retry */ }

    /* commit result */
    pthread_mutex_lock(&g_mu);
    g_child_pid       = -1;
    g_result.ended_at = time(NULL);
    g_result.json     = buf;     /* hand off ownership */
    g_result.json_len = off;

    if (WIFEXITED(status)) {
        g_result.exit_code = WEXITSTATUS(status);
        g_result.signal    = 0;
    } else if (WIFSIGNALED(status)) {
        g_result.exit_code = -1;
        g_result.signal    = WTERMSIG(status);
    }

    if (g_result.state == IPR_STATE_ABORTED) {
        /* aborted state was set by ipr_abort(); leave it */
    } else if (WIFEXITED(status) && WEXITSTATUS(status) == 0) {
        g_result.state = IPR_STATE_DONE;
    } else {
        g_result.state = IPR_STATE_ERROR;
        if (!g_result.error[0]) {
            snprintf(g_result.error, sizeof(g_result.error),
                     "iperf3 exit=%d signal=%d",
                     g_result.exit_code, g_result.signal);
        }
    }
    pthread_mutex_unlock(&g_mu);

    syslog(LOG_INFO,
           "iperf3 ended: run_id=%s exit=%d signal=%d state=%s bytes=%zu",
           args->run_id, g_result.exit_code, g_result.signal,
           state_name(g_result.state), off);

    free(args);
    return NULL;
}

/* ---------- public API ----------------------------------------------- */

int
ipr_init(const char *iperf3_path)
{
    if (!iperf3_path) return -1;
    snprintf(g_iperf3, sizeof(g_iperf3), "%s", iperf3_path);
    if (access(g_iperf3, X_OK) != 0) {
        syslog(LOG_ERR, "iperf3 not executable at %s: %s",
               g_iperf3, strerror(errno));
        return -1;
    }
    pthread_mutex_lock(&g_mu);
    result_reset_locked();
    g_result.state = IPR_STATE_IDLE;
    pthread_mutex_unlock(&g_mu);
    return 0;
}

void
ipr_shutdown(void)
{
    ipr_abort();
    if (g_worker_joinable) {
        pthread_join(g_worker, NULL);
        g_worker_joinable = 0;
    }
    pthread_mutex_lock(&g_mu);
    free(g_result.json);
    memset(&g_result, 0, sizeof(g_result));
    pthread_mutex_unlock(&g_mu);
}

void
ipr_snapshot(ipr_result_t *out)
{
    pthread_mutex_lock(&g_mu);
    *out = g_result;
    if (g_result.json && g_result.json_len) {
        out->json = malloc(g_result.json_len + 1);
        if (out->json) {
            memcpy(out->json, g_result.json, g_result.json_len);
            out->json[g_result.json_len] = '\0';
        } else {
            out->json_len = 0;
        }
    } else {
        out->json     = NULL;
        out->json_len = 0;
    }
    pthread_mutex_unlock(&g_mu);
}

void
ipr_result_free(ipr_result_t *r)
{
    if (!r) return;
    free(r->json);
    r->json     = NULL;
    r->json_len = 0;
}

int
ipr_start(const ipr_config_t *cfg, char *run_id_out, size_t run_id_sz)
{
    if (!cfg || cfg->port < 1024 || cfg->port > 65535) return -1;

    /* Reap a previous worker thread if present.  We can't hold g_mu while
     * joining, so fetch joinability under the lock, release, then join. */
    int can_join;
    pthread_mutex_lock(&g_mu);
    if (g_result.state == IPR_STATE_ARMING ||
        g_result.state == IPR_STATE_RUNNING) {
        pthread_mutex_unlock(&g_mu);
        return -2; /* busy */
    }
    can_join = g_worker_joinable;
    pthread_mutex_unlock(&g_mu);

    if (can_join) {
        pthread_join(g_worker, NULL);
        pthread_mutex_lock(&g_mu);
        g_worker_joinable = 0;
        pthread_mutex_unlock(&g_mu);
    }

    worker_args_t *args = calloc(1, sizeof(*args));
    if (!args) return -3;
    args->cfg = *cfg;
    gen_run_id(args->run_id, sizeof(args->run_id));

    pthread_mutex_lock(&g_mu);
    result_reset_locked();
    g_result.state      = IPR_STATE_ARMING;
    g_result.started_at = time(NULL);
    g_result.port       = cfg->port;
    snprintf(g_result.run_id, sizeof(g_result.run_id), "%s", args->run_id);

    pthread_attr_t attr;
    pthread_attr_init(&attr);
    int rc = pthread_create(&g_worker, &attr, worker_main, args);
    pthread_attr_destroy(&attr);
    if (rc != 0) {
        free(args);
        g_result.state = IPR_STATE_ERROR;
        snprintf(g_result.error, sizeof(g_result.error),
                 "pthread_create: %s", strerror(rc));
        pthread_mutex_unlock(&g_mu);
        return -4;
    }
    g_worker_joinable = 1;

    if (run_id_out && run_id_sz) {
        snprintf(run_id_out, run_id_sz, "%s", args->run_id);
    }
    pthread_mutex_unlock(&g_mu);

    return 0;
}

int
ipr_abort(void)
{
    pid_t pid;
    pthread_mutex_lock(&g_mu);
    pid = g_child_pid;
    if (pid > 0 && (g_result.state == IPR_STATE_RUNNING ||
                    g_result.state == IPR_STATE_ARMING)) {
        g_result.state = IPR_STATE_ABORTED;
        snprintf(g_result.error, sizeof(g_result.error),
                 "aborted by request");
    } else {
        pthread_mutex_unlock(&g_mu);
        return 1; /* nothing to do */
    }
    pthread_mutex_unlock(&g_mu);

    /* Polite SIGTERM, then SIGKILL after grace period.  iperf3 -s --one-off
     * normally responds to SIGTERM within milliseconds. */
    kill(pid, SIGTERM);
    for (int i = 0; i < 20; i++) {
        if (kill(pid, 0) != 0) break;     /* gone */
        struct timespec wait = {0, 50 * 1000 * 1000}; /* 50 ms */
        nanosleep(&wait, NULL);
    }
    if (kill(pid, 0) == 0) {
        kill(pid, SIGKILL);
    }
    return 0;
}
