/* One owner thread controls child lifetime, signaling, reaping and output. */
#define _GNU_SOURCE
#include "iperf_runner.h"
#include <errno.h>
#include <dirent.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/select.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

static pthread_mutex_t g_mu = PTHREAD_MUTEX_INITIALIZER;
static pthread_mutex_t g_start_mu = PTHREAD_MUTEX_INITIALIZER;
static char g_iperf3[640];
static ipr_result_t g_result;
static pthread_t g_worker;
static int g_joinable, g_cancel, g_shutdown;
static unsigned long g_sequence;

static double monotonic_s(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (double)ts.tv_sec + (double)ts.tv_nsec / 1e9;
}

typedef struct { ipr_config_t cfg; } worker_args_t;
/* Observe the child's own listen socket without connecting (a probe connection
 * would consume iperf's --one-off session). Both IPv4 and IPv6 are supported. */
static int listener_ready(pid_t pid, int port)
{
    char directory[64]; snprintf(directory, sizeof(directory), "/proc/%ld/fd", (long)pid);
    DIR *dir = opendir(directory); if (!dir) return 0;
    unsigned long long sockets[32]; size_t count = 0; struct dirent *entry;
    while ((entry = readdir(dir)) && count < 32) {
        char path[384], target[96];
        int length = snprintf(path, sizeof(path), "%s/%s", directory, entry->d_name);
        if (length < 0 || (size_t)length >= sizeof(path)) continue;
        ssize_t n = readlink(path, target, sizeof(target) - 1); if (n <= 0) continue; target[n] = '\0';
        unsigned long long inode;
        if (sscanf(target, "socket:[%llu]", &inode) == 1) sockets[count++] = inode;
    }
    closedir(dir);
    const char *tables[] = {"/proc/net/tcp", "/proc/net/tcp6"};
    for (size_t table = 0; table < 2; table++) {
        FILE *file = fopen(tables[table], "r"); if (!file) continue;
        char line[512];
        while (fgets(line, sizeof(line), file)) {
            char local[80], remote[80]; unsigned state, local_port; unsigned long long inode;
            if (sscanf(line, "%*u: %79s %79s %x %*s %*s %*s %*u %*u %llu", local, remote, &state, &inode) != 4 || state != 10) continue;
            char *colon = strrchr(local, ':');
            if (!colon || sscanf(colon + 1, "%x", &local_port) != 1 || local_port != (unsigned)port) continue;
            for (size_t i = 0; i < count; i++) if (sockets[i] == inode) { fclose(file); return 1; }
        }
        fclose(file);
    }
    return 0;
}
static void *worker_main(void *arg)
{
    worker_args_t *args = arg;
    int out[2] = {-1, -1}, err[2] = {-1, -1};
    pid_t pid = -1;
    char *buf = NULL;
    size_t len = 0, capacity = 0, err_len = 0;
    char stderr_buf[2048] = {0}, error[256] = {0};
    int truncated = 0, status = 0, reaped = 0, aborted = 0;
    double started = monotonic_s(), terminated = 0, child_ended = 0;
    char port[16], duration[16];
    snprintf(port, sizeof(port), "%d", args->cfg.port);
    snprintf(duration, sizeof(duration), "%d", args->cfg.duration_s);
    char *argv[] = {g_iperf3, "-s", "-p", port, "-J", "--one-off",
                    "--idle-timeout", "15", "--server-max-duration", duration,
                    "-i", "5", NULL};
    if (pipe2(out, O_CLOEXEC) || pipe2(err, O_CLOEXEC)) {
        snprintf(error, sizeof(error), "pipe: %s", strerror(errno));
        goto finish;
    }
    pid = fork();
    if (pid < 0) {
        snprintf(error, sizeof(error), "fork: %s", strerror(errno));
        goto finish;
    }
    if (pid == 0) {
        (void)dup2(out[1], STDOUT_FILENO);
        (void)dup2(err[1], STDERR_FILENO);
        close(out[0]); close(out[1]); close(err[0]); close(err[1]);
        execv(g_iperf3, argv);
        _exit(127);
    }
    close(out[1]); out[1] = -1; close(err[1]); err[1] = -1;
    (void)fcntl(out[0], F_SETFL, O_NONBLOCK);
    (void)fcntl(err[0], F_SETFL, O_NONBLOCK);
    int listening = 0;
    while (!reaped || out[0] >= 0 || err[0] >= 0) {
        double now = monotonic_s();
        if (!reaped && !listening && listener_ready(pid, args->cfg.port)) {
            listening = 1;
            pthread_mutex_lock(&g_mu); g_result.state = IPR_STATE_RUNNING; pthread_mutex_unlock(&g_mu);
        }
        pthread_mutex_lock(&g_mu);
        int cancel = g_cancel;
        pthread_mutex_unlock(&g_mu);
        if (!reaped && terminated <= 0 && (cancel || now - started > args->cfg.duration_s + 25)) {
            aborted = cancel;
            snprintf(error, sizeof(error), "%s", cancel ? "aborted by request" : "test deadline exceeded");
            (void)kill(pid, SIGTERM); /* this thread has not reaped this PID */
            terminated = now;
        }
        if (!reaped && terminated > 0 && now - terminated > 1) (void)kill(pid, SIGKILL);
        fd_set fds; FD_ZERO(&fds); int maxfd = -1;
        if (out[0] >= 0) { FD_SET(out[0], &fds); maxfd = out[0]; }
        if (err[0] >= 0) { FD_SET(err[0], &fds); if (err[0] > maxfd) maxfd = err[0]; }
        struct timeval tv = {0, 100000};
        int ready = select(maxfd + 1, &fds, NULL, NULL, &tv);
        for (int stream = 0; stream < 2; stream++) {
            int *fd = stream ? &err[0] : &out[0];
            if (*fd < 0 || ready <= 0 || !FD_ISSET(*fd, &fds)) continue;
            char chunk[16384]; ssize_t n = read(*fd, chunk, sizeof(chunk));
            if (n == 0) { close(*fd); *fd = -1; continue; }
            if (n < 0) { if (errno != EAGAIN && errno != EINTR) { close(*fd); *fd = -1; } continue; }
            if (stream) {
                size_t take = (size_t)n;
                if (take > sizeof(stderr_buf) - 1 - err_len) take = sizeof(stderr_buf) - 1 - err_len;
                memcpy(stderr_buf + err_len, chunk, take); err_len += take;
            } else if (!truncated) {
                if (len + (size_t)n >= IPERF_RESULT_BUF_SIZE) { truncated = 1; continue; }
                if (len + (size_t)n + 1 > capacity) {
                    size_t next = capacity ? capacity * 2 : 65536;
                    if (next < len + (size_t)n + 1) next = len + (size_t)n + 1;
                    if (next > IPERF_RESULT_BUF_SIZE) next = IPERF_RESULT_BUF_SIZE;
                    char *grown = realloc(buf, next);
                    if (!grown) { truncated = 1; snprintf(error, sizeof(error), "result allocation failed"); continue; }
                    buf = grown; capacity = next;
                }
                memcpy(buf + len, chunk, (size_t)n); len += (size_t)n; buf[len] = '\0';
            }
        }
        if (!reaped) {
            pid_t w = waitpid(pid, &status, WNOHANG);
            if (w == pid) { reaped = 1; child_ended = now; }
            else if (w < 0 && errno != EINTR) { reaped = 1; child_ended = now; snprintf(error, sizeof(error), "waitpid failed"); }
        }
        if (reaped && now - child_ended > 1) break;
    }
finish:
    for (int i = 0; i < 2; i++) { if (out[i] >= 0) close(out[i]); if (err[i] >= 0) close(err[i]); }
    if (truncated) { free(buf); buf = NULL; len = 0; snprintf(error, sizeof(error), "result exceeded output limit; output drained"); }
    pthread_mutex_lock(&g_mu);
    g_result.ended_at = time(NULL);
    g_result.exit_code = reaped && WIFEXITED(status) ? WEXITSTATUS(status) : -1;
    g_result.signal = reaped && WIFSIGNALED(status) ? WTERMSIG(status) : 0;
    g_result.json = buf; g_result.json_len = len;
    snprintf(g_result.stderr_text, sizeof(g_result.stderr_text), "%s", stderr_buf);
    if (!error[0] && g_result.exit_code != 0) snprintf(error, sizeof(error), "iperf exit=%d signal=%d", g_result.exit_code, g_result.signal);
    snprintf(g_result.error, sizeof(g_result.error), "%s", error);
    g_result.state = aborted ? IPR_STATE_ABORTED : error[0] ? IPR_STATE_ERROR : IPR_STATE_DONE;
    pthread_mutex_unlock(&g_mu);
    free(args);
    return NULL;
}
int ipr_init(const char *path)
{
    if (!path || strlen(path) >= sizeof(g_iperf3) || access(path, X_OK)) return -1;
    snprintf(g_iperf3, sizeof(g_iperf3), "%s", path);
    return 0;
}
int ipr_start(const ipr_config_t *cfg, char *id, size_t size)
{
    if (!cfg || cfg->port < 1024 || cfg->port > 65535 || cfg->duration_s < 1 || cfg->duration_s > 600 || !g_iperf3[0]) return -1;
    pthread_mutex_lock(&g_start_mu);
    pthread_mutex_lock(&g_mu);
    if (g_shutdown || g_result.state == IPR_STATE_ARMING || g_result.state == IPR_STATE_RUNNING) {
        pthread_mutex_unlock(&g_mu); pthread_mutex_unlock(&g_start_mu); return -2;
    }
    g_result.state = IPR_STATE_ARMING; g_cancel = 0;
    pthread_mutex_unlock(&g_mu);
    if (g_joinable) { pthread_join(g_worker, NULL); g_joinable = 0; }
    worker_args_t *args = calloc(1, sizeof(*args));
    pthread_mutex_lock(&g_mu);
    if (!args) { g_result.state = IPR_STATE_ERROR; pthread_mutex_unlock(&g_mu); pthread_mutex_unlock(&g_start_mu); return -3; }
    args->cfg = *cfg;
    free(g_result.json); memset(&g_result, 0, sizeof(g_result));
    g_result.state = IPR_STATE_ARMING; g_result.exit_code = -1;
    g_result.port = cfg->port; g_result.started_at = time(NULL);
    snprintf(g_result.run_id, sizeof(g_result.run_id), "run-%ld-%lu", (long)g_result.started_at, ++g_sequence);
    int rc = pthread_create(&g_worker, NULL, worker_main, args);
    if (rc) { free(args); g_result.state = IPR_STATE_ERROR; snprintf(g_result.error, sizeof(g_result.error), "pthread_create: %s", strerror(rc)); }
    else { g_joinable = 1; if (id && size) snprintf(id, size, "%s", g_result.run_id); }
    pthread_mutex_unlock(&g_mu); pthread_mutex_unlock(&g_start_mu);
    return rc ? -4 : 0;
}
int ipr_abort_run(const char *id)
{
    pthread_mutex_lock(&g_mu);
    int active = g_result.state == IPR_STATE_ARMING || g_result.state == IPR_STATE_RUNNING;
    int owned = !id || strcmp(id, g_result.run_id) == 0;
    if (active && owned) g_cancel = 1;
    pthread_mutex_unlock(&g_mu);
    return !owned ? -1 : active ? 0 : 1;
}
int ipr_abort(void) { return ipr_abort_run(NULL); }
void ipr_snapshot_metadata(ipr_result_t *out)
{
    pthread_mutex_lock(&g_mu); *out = g_result; out->json = NULL; pthread_mutex_unlock(&g_mu);
}
void ipr_snapshot(ipr_result_t *out)
{
    pthread_mutex_lock(&g_mu); *out = g_result;
    out->json = g_result.json ? strdup(g_result.json) : NULL;
    if (!out->json) out->json_len = 0;
    pthread_mutex_unlock(&g_mu);
}
void ipr_result_free(ipr_result_t *r) { if (r) { free(r->json); r->json = NULL; r->json_len = 0; } }
void ipr_shutdown(void)
{
    pthread_mutex_lock(&g_start_mu);
    pthread_mutex_lock(&g_mu); g_shutdown = 1; g_cancel = 1; pthread_mutex_unlock(&g_mu);
    if (g_joinable) { pthread_join(g_worker, NULL); g_joinable = 0; }
    pthread_mutex_lock(&g_mu); free(g_result.json); g_result.json = NULL; g_result.json_len = 0; pthread_mutex_unlock(&g_mu);
    pthread_mutex_unlock(&g_start_mu);
}
