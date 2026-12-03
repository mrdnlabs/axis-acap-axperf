#define _POSIX_C_SOURCE 200809L
#include "civetweb.h"
#include "cjson.h"
#include "iperf_runner.h"
#include <dirent.h>
#include <math.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <syslog.h>
#include <time.h>
#include <unistd.h>
#define APP_VERSION "0.4.0"
static volatile sig_atomic_t running = 1;
static time_t started;
static char iperf_path[768];
static void stop_signal(int sig) { (void)sig; running = 0; }
static void send_object(struct mg_connection *conn, int status, cJSON *obj)
{
    char *text = obj ? cJSON_PrintUnformatted(obj) : NULL;
    if (!text) { mg_send_http_error(conn, 500, "%s", "allocation failed"); cJSON_Delete(obj); return; }
    mg_printf(conn, "HTTP/1.1 %d Response\r\nContent-Type: application/json\r\nContent-Length: %zu\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n%s", status, strlen(text), text);
    cJSON_free(text); cJSON_Delete(obj);
}
static int fail(struct mg_connection *conn, int status, const char *msg)
{
    cJSON *obj = cJSON_CreateObject(); cJSON_AddStringToObject(obj, "error", msg); send_object(conn, status, obj); return 1;
}
static cJSON *read_object(struct mg_connection *conn)
{
    const struct mg_request_info *ri = mg_get_request_info(conn);
    if (ri->content_length <= 0 || ri->content_length > 4096) return NULL;
    char body[4097]; size_t total = 0, want = (size_t)ri->content_length;
    while (total < want) { int n = mg_read(conn, body + total, want - total); if (n <= 0) return NULL; total += (size_t)n; }
    body[total] = '\0';
    cJSON *obj = cJSON_ParseWithOpts(body, NULL, 1);
    if (!cJSON_IsObject(obj)) { cJSON_Delete(obj); return NULL; }
    return obj;
}
static int integer_field(cJSON *body, const char *key, int def, int low, int high)
{
    cJSON *v = cJSON_GetObjectItemCaseSensitive(body, key);
    if (!v) return def;
    if (!cJSON_IsNumber(v) || !isfinite(v->valuedouble) || v->valuedouble < low || v->valuedouble > high || v->valuedouble - floor(v->valuedouble) > 0) return -1;
    return (int)v->valuedouble;
}
static const char *state_name(ipr_state_t state)
{
    switch (state) {
    case IPR_STATE_IDLE: return "idle"; case IPR_STATE_ARMING: return "arming";
    case IPR_STATE_RUNNING: return "running"; case IPR_STATE_DONE: return "done";
    case IPR_STATE_ERROR: return "error"; case IPR_STATE_ABORTED: return "aborted";
    } return "unknown";
}
static int route(struct mg_connection *conn, void *data)
{
    (void)data;
    const struct mg_request_info *ri = mg_get_request_info(conn);
    const char *path = ri->local_uri ? ri->local_uri : "";
    const char *prefix = "/local/axperf/api";
    if (strncmp(path, prefix, strlen(prefix)) == 0) path += strlen(prefix);
    int post = ri->request_method && strcmp(ri->request_method, "POST") == 0;
    int get = ri->request_method && strcmp(ri->request_method, "GET") == 0;
    if (!strcmp(path, "/run")) {
        if (!post) return fail(conn, 405, "POST required");
        cJSON *body = read_object(conn);
        if (!body) return fail(conn, 400, "JSON object (max 4096 bytes) required");
        ipr_config_t cfg = {.port = integer_field(body, "port", 5201, 1024, 65535), .duration_s = integer_field(body, "duration_s", 30, 1, 600)};
        cJSON_Delete(body);
        if (cfg.port < 0 || cfg.duration_s < 0) return fail(conn, 400, "port 1024..65535 and duration_s 1..600 required");
        char id[64]; int rc = ipr_start(&cfg, id, sizeof(id));
        if (rc) return fail(conn, rc == -2 ? 409 : 500, rc == -2 ? "busy" : "unable to start iperf");
        cJSON *obj = cJSON_CreateObject(); cJSON_AddBoolToObject(obj, "accepted", 1);
        cJSON_AddStringToObject(obj, "run_id", id); cJSON_AddStringToObject(obj, "state", "arming"); send_object(conn, 202, obj); return 1;
    }
    if (!strcmp(path, "/abort")) {
        if (!post) return fail(conn, 405, "POST required");
        cJSON *body = read_object(conn);
        cJSON *id = cJSON_GetObjectItemCaseSensitive(body, "run_id");
        if (!cJSON_IsString(id) || !id->valuestring[0]) { cJSON_Delete(body); return fail(conn, 400, "run_id required"); }
        int rc = ipr_abort_run(id->valuestring); cJSON_Delete(body);
        if (rc < 0) return fail(conn, 409, "run_id does not own current run");
        cJSON *obj = cJSON_CreateObject(); cJSON_AddBoolToObject(obj, "aborted", rc == 0); send_object(conn, 200, obj); return 1;
    }
    if (!get) return fail(conn, 405, "GET required");
    cJSON *obj = cJSON_CreateObject();
    if (!strcmp(path, "/health") || !strcmp(path, "/version")) {
        cJSON_AddStringToObject(obj, "status", "ok"); cJSON_AddStringToObject(obj, "app", "axperf");
        cJSON_AddStringToObject(obj, "version", APP_VERSION); cJSON_AddNumberToObject(obj, "uptime_s", (double)(time(NULL) - started));
        cJSON_AddBoolToObject(obj, "iperf3_executable", access(iperf_path, X_OK) == 0);
        cJSON_AddStringToObject(obj, "iperf3_version", "3.22");
        cJSON_AddStringToObject(obj, "abort_ownership", "run_id");
    } else if (!strcmp(path, "/status") || !strcmp(path, "/result")) {
        ipr_result_t r;
        int full = !strcmp(path, "/result");
        if (full) ipr_snapshot(&r); else ipr_snapshot_metadata(&r);
        cJSON_AddStringToObject(obj, "state", state_name(r.state)); cJSON_AddStringToObject(obj, "run_id", r.run_id);
        cJSON_AddNumberToObject(obj, "port", r.port); cJSON_AddNumberToObject(obj, "started_at", (double)r.started_at);
        cJSON_AddNumberToObject(obj, "ended_at", (double)r.ended_at); cJSON_AddNumberToObject(obj, "exit_code", r.exit_code);
        cJSON_AddNumberToObject(obj, "signal", r.signal); cJSON_AddStringToObject(obj, "error", r.error);
        cJSON_AddBoolToObject(obj, "has_result", r.json_len > 0);
        if (full) {
            cJSON *result = r.json ? cJSON_ParseWithOpts(r.json, NULL, 1) : NULL;
            cJSON_AddItemToObject(obj, "iperf3", result ? result : cJSON_CreateNull());
            cJSON_AddBoolToObject(obj, "output_valid", result != NULL);
            cJSON_AddStringToObject(obj, "stderr", r.stderr_text);
        }
        ipr_result_free(&r);
    } else if (!strcmp(path, "/clock") || !strcmp(path, "/metrics")) {
        struct timespec ts; clock_gettime(CLOCK_REALTIME, &ts);
        cJSON_AddNumberToObject(obj, "unix_ms", (double)ts.tv_sec * 1000 + (double)ts.tv_nsec / 1e6);
        clock_gettime(CLOCK_MONOTONIC, &ts);
        cJSON_AddNumberToObject(obj, "monotonic_ms", (double)ts.tv_sec * 1000 + (double)ts.tv_nsec / 1e6);
        if (!strcmp(path, "/metrics")) {
            FILE *fp = fopen("/proc/meminfo", "r"); char line[256]; unsigned long value;
            if (fp) { while (fgets(line, sizeof(line), fp)) {
                if (sscanf(line, "MemAvailable: %lu kB", &value) == 1) cJSON_AddNumberToObject(obj, "memory_available_kb", (double)value);
                if (sscanf(line, "MemTotal: %lu kB", &value) == 1) cJSON_AddNumberToObject(obj, "memory_total_kb", (double)value);
            } fclose(fp); }
            fp = fopen("/proc/self/status", "r");
            if (fp) { while (fgets(line, sizeof(line), fp)) if (sscanf(line, "VmRSS: %lu kB", &value) == 1) cJSON_AddNumberToObject(obj, "acap_rss_kb", (double)value); fclose(fp); }
            double load; fp = fopen("/proc/loadavg", "r");
            if (fp) { if (fscanf(fp, "%lf", &load) == 1) cJSON_AddNumberToObject(obj, "load_1m", load); fclose(fp); }
            DIR *dir = opendir("/proc/self/fd");
            if (dir) { unsigned count = 0; struct dirent *ent; while ((ent = readdir(dir))) if (ent->d_name[0] != '.') count++; closedir(dir); cJSON_AddNumberToObject(obj, "acap_fds", count); }
        }
    } else { cJSON_Delete(obj); return fail(conn, 404, "not_found"); }
    send_object(conn, 200, obj); return 1;
}
int main(void)
{
    signal(SIGTERM, stop_signal); signal(SIGINT, stop_signal);
    started = time(NULL);
    char exe[640]; ssize_t n = readlink("/proc/self/exe", exe, sizeof(exe) - 1);
    if (n <= 0) return EXIT_FAILURE;
    exe[n] = '\0'; char *slash = strrchr(exe, '/'); if (!slash) return EXIT_FAILURE; *slash = '\0';
    snprintf(iperf_path, sizeof(iperf_path), "%s/lib/iperf3", exe);
    if (ipr_init(iperf_path)) return EXIT_FAILURE;
    mg_init_library(0);
    const char *options[] = {"listening_ports", "127.0.0.1:8083", "request_timeout_ms", "5000", "num_threads", "4", NULL};
    struct mg_context *ctx = mg_start(NULL, NULL, options);
    if (!ctx) return EXIT_FAILURE;
    mg_set_request_handler(ctx, "**", route, NULL);
    while (running) sleep(1);
    mg_stop(ctx); /* drain requests before tearing down the runner */
    ipr_shutdown(); mg_exit_library(); return EXIT_SUCCESS;
}
