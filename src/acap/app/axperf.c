/*
 * axperf — Network Performance Testing ACAP
 * Copyright (c) 2026 MRDN Labs — MIT License
 *
 * Single-purpose utility ACAP that runs an iperf3 server on demand against a
 * paired Windows companion on the AXIS Camera Station host, so the operator
 * can characterize the link between the two endpoints that exchange the
 * production stream (throughput, RTT, jitter, loss).
 *
 * REST API (always under reverse-proxy path /local/axperf/api/...):
 *
 *   GET  /api/health        — liveness / version / uptime
 *   GET  /api/version       — capabilities & build info
 *   POST /api/run           — start an iperf3 -s --one-off run
 *                             body (optional JSON): {"port":5201,"duration_s":30}
 *                             returns 202 with run_id, or 409 if busy
 *   GET  /api/status        — current state + run_id + iperf3 path info
 *   POST /api/abort         — terminate any running test (idempotent)
 *   GET  /api/result        — last result (state + iperf3 -J JSON if done)
 *
 * The iperf3 binary ships in /usr/local/packages/axperf/bin/iperf3 (i.e.
 * relative to the ACAP install dir, "bin/iperf3").
 */

#include "civetweb.h"
#include "iperf_runner.h"

#include <errno.h>
#include <signal.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <syslog.h>
#include <time.h>
#include <unistd.h>

#define APP_NAME    "axperf"
#define APP_VERSION "0.3.1"
#define LISTEN_PORT "8083"
#define PROXY_PFX   "/local/" APP_NAME "/api"
#define TAG         APP_NAME
#define IPERF3_PATH_REL "lib/iperf3"
#define DEFAULT_TEST_PORT 5201

static volatile sig_atomic_t g_running = 1;
static time_t                g_started_at;
static char                  g_install_dir[512];
static char                  g_iperf3_path[640];

/* ---------- helpers --------------------------------------------------- */

static void
handle_signal(int sig)
{
    (void)sig;
    g_running = 0;
}

/* Resolve the absolute path to the ACAP's installation directory. */
static void
resolve_install_dir(char *out, size_t sz)
{
    char  link[64];
    snprintf(link, sizeof(link), "/proc/%d/exe", getpid());
    char  path[512];
    ssize_t n = readlink(link, path, sizeof(path) - 1);
    if (n <= 0) {
        snprintf(out, sz, ".");
        return;
    }
    path[n] = '\0';
    /* strip /<exe-name> from end */
    char *slash = strrchr(path, '/');
    if (slash) *slash = '\0';
    snprintf(out, sz, "%s", path);
}

static void
send_json(struct mg_connection *conn, int status, const char *json)
{
    size_t len = strlen(json);
    if (status == 200 || status == 202) {
        char hdr[128];
        snprintf(hdr, sizeof(hdr),
                 "HTTP/1.1 %d %s\r\n"
                 "Content-Type: application/json\r\n"
                 "Content-Length: %zu\r\n"
                 "Connection: close\r\n\r\n",
                 status,
                 status == 200 ? "OK" : "Accepted",
                 len);
        mg_write(conn, hdr, strlen(hdr));
        mg_write(conn, json, len);
    } else {
        char hdr[128];
        snprintf(hdr, sizeof(hdr),
                 "HTTP/1.1 %d Error\r\n"
                 "Content-Type: application/json\r\n"
                 "Content-Length: %zu\r\n"
                 "Connection: close\r\n\r\n",
                 status, len);
        mg_write(conn, hdr, strlen(hdr));
        mg_write(conn, json, len);
    }
}

static const char *
state_str(ipr_state_t s)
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

/* Naive JSON-string escape; small payloads only. */
static void
json_escape(char *dst, size_t dst_sz, const char *src)
{
    size_t o = 0;
    if (!src) { if (dst_sz) dst[0] = '\0'; return; }
    for (size_t i = 0; src[i] && o + 6 < dst_sz; i++) {
        unsigned char c = (unsigned char)src[i];
        if (c == '"' || c == '\\') { dst[o++] = '\\'; dst[o++] = c; }
        else if (c == '\n') { dst[o++] = '\\'; dst[o++] = 'n'; }
        else if (c == '\r') { dst[o++] = '\\'; dst[o++] = 'r'; }
        else if (c == '\t') { dst[o++] = '\\'; dst[o++] = 't'; }
        else if (c < 0x20)  { o += (size_t)snprintf(dst + o, dst_sz - o,
                                                    "\\u%04x", c); }
        else { dst[o++] = (char)c; }
    }
    dst[o] = '\0';
}

/* Read the full request body into a NUL-terminated heap buffer. */
static char *
read_body(struct mg_connection *conn, size_t cap)
{
    char *buf = malloc(cap + 1);
    if (!buf) return NULL;
    int rd = mg_read(conn, buf, cap);
    if (rd < 0) { free(buf); return NULL; }
    buf[rd] = '\0';
    return buf;
}

/* Tiny JSON int extractor: looks for `"key": <int>`.  Returns def on miss.
 * We don't take a JSON dependency just for one or two fields. */
static int
json_int_field(const char *body, const char *key, int def)
{
    if (!body) return def;
    char  needle[64];
    snprintf(needle, sizeof(needle), "\"%s\"", key);
    const char *p = strstr(body, needle);
    if (!p) return def;
    p += strlen(needle);
    while (*p == ' ' || *p == ':' || *p == '\t') p++;
    int v;
    if (sscanf(p, "%d", &v) == 1) return v;
    return def;
}

/* ---------- handlers -------------------------------------------------- */

static int
handler_health(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    char  buf[256];
    long  uptime_s = (long)(time(NULL) - g_started_at);
    snprintf(buf, sizeof(buf),
             "{\"status\":\"ok\",\"app\":\"%s\",\"version\":\"%s\","
             "\"uptime_s\":%ld}",
             APP_NAME, APP_VERSION, uptime_s);
    send_json(conn, 200, buf);
    return 1;
}

static int
handler_version(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    char  esc[640];
    json_escape(esc, sizeof(esc), g_iperf3_path);
    char  buf[1024];
    int   iperf_ok = (access(g_iperf3_path, X_OK) == 0);
    snprintf(buf, sizeof(buf),
             "{\"app\":\"%s\",\"version\":\"%s\","
             "\"iperf3_path\":\"%s\",\"iperf3_executable\":%s,"
             "\"capabilities\":[\"health\",\"version\",\"run\","
             "\"status\",\"abort\",\"result\"]}",
             APP_NAME, APP_VERSION, esc, iperf_ok ? "true" : "false");
    send_json(conn, 200, buf);
    return 1;
}

static int
handler_run(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    const struct mg_request_info *ri = mg_get_request_info(conn);

    if (!ri->request_method ||
        (strcmp(ri->request_method, "POST") != 0 &&
         strcmp(ri->request_method, "PUT") != 0)) {
        send_json(conn, 405,
                  "{\"error\":\"method_not_allowed\","
                  "\"hint\":\"POST /api/run\"}");
        return 1;
    }

    char *body = read_body(conn, 4096);
    int port = json_int_field(body, "port", DEFAULT_TEST_PORT);
    int dur  = json_int_field(body, "duration_s", 30);
    free(body);

    ipr_config_t cfg = {
        .port = port, .duration_s = dur, .bind_only_lan = 0
    };
    char run_id[64] = {0};
    int rc = ipr_start(&cfg, run_id, sizeof(run_id));
    if (rc == -2) {
        send_json(conn, 409,
                  "{\"error\":\"busy\",\"hint\":\"abort the current run first\"}");
        return 1;
    }
    if (rc != 0) {
        char buf[128];
        snprintf(buf, sizeof(buf),
                 "{\"error\":\"start_failed\",\"code\":%d}", rc);
        send_json(conn, 500, buf);
        return 1;
    }

    char buf[256];
    snprintf(buf, sizeof(buf),
             "{\"accepted\":true,\"run_id\":\"%s\",\"port\":%d,"
             "\"duration_s\":%d,\"state\":\"arming\"}",
             run_id, port, dur);
    send_json(conn, 202, buf);
    syslog(LOG_INFO, "run accepted: id=%s port=%d", run_id, port);
    return 1;
}

static int
handler_status(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    ipr_result_t r;
    ipr_snapshot(&r);
    char  err_esc[300];
    json_escape(err_esc, sizeof(err_esc), r.error);
    char  buf[1024];
    snprintf(buf, sizeof(buf),
             "{\"state\":\"%s\",\"run_id\":\"%s\",\"port\":%d,"
             "\"started_at\":%ld,\"ended_at\":%ld,"
             "\"exit_code\":%d,\"signal\":%d,"
             "\"has_result\":%s,\"error\":\"%s\"}",
             state_str(r.state),
             r.run_id[0] ? r.run_id : "",
             r.port,
             (long)r.started_at, (long)r.ended_at,
             r.exit_code, r.signal,
             (r.json && r.json_len) ? "true" : "false",
             err_esc);
    send_json(conn, 200, buf);
    ipr_result_free(&r);
    return 1;
}

static int
handler_abort(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    int rc = ipr_abort();
    if (rc == 0) {
        send_json(conn, 200,
                  "{\"aborted\":true,\"hint\":\"poll /api/status\"}");
    } else {
        send_json(conn, 200,
                  "{\"aborted\":false,\"reason\":\"no run in flight\"}");
    }
    return 1;
}

/*
 * /api/result returns a wrapper JSON whose `iperf3` field carries the raw
 * iperf3 -J output as a nested object.  We emit headers, then write
 * `{"state":"done", ..., "iperf3":` then the iperf3 buffer (which is itself
 * a JSON object) then `}`.  This lets the Windows companion just pull the
 * iperf3 sub-object straight without re-serializing.
 */
static int
handler_result(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    ipr_result_t r;
    ipr_snapshot(&r);

    char err_esc[300];
    json_escape(err_esc, sizeof(err_esc), r.error);

    char head[1024];
    int  hlen = snprintf(head, sizeof(head),
        "{\"state\":\"%s\",\"run_id\":\"%s\",\"port\":%d,"
        "\"started_at\":%ld,\"ended_at\":%ld,"
        "\"exit_code\":%d,\"signal\":%d,\"error\":\"%s\","
        "\"iperf3\":",
        state_str(r.state),
        r.run_id[0] ? r.run_id : "",
        r.port,
        (long)r.started_at, (long)r.ended_at,
        r.exit_code, r.signal, err_esc);

    const char *body  = (r.json && r.json_len) ? r.json : "null";
    size_t      blen  = (r.json && r.json_len) ? r.json_len : 4;
    size_t      total = (size_t)hlen + blen + 1;

    char hdr[256];
    int  hdlen = snprintf(hdr, sizeof(hdr),
        "HTTP/1.1 200 OK\r\n"
        "Content-Type: application/json\r\n"
        "Content-Length: %zu\r\n"
        "Connection: close\r\n\r\n",
        total);
    mg_write(conn, hdr,  (size_t)hdlen);
    mg_write(conn, head, (size_t)hlen);
    mg_write(conn, body, blen);
    mg_write(conn, "}",  1);

    ipr_result_free(&r);
    return 1;
}

static int
handler_root(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    mg_send_file(conn, "html/index.html");
    return 1;
}

static int
handler_notfound(struct mg_connection *conn, void *cbdata)
{
    (void)cbdata;
    const struct mg_request_info *ri = mg_get_request_info(conn);
    char  buf[512];
    snprintf(buf, sizeof(buf),
             "{\"error\":\"not_found\",\"method\":\"%s\",\"uri\":\"%s\","
             "\"hint\":\"see /api/version for capabilities\"}",
             ri->request_method ? ri->request_method : "?",
             ri->local_uri      ? ri->local_uri      : "?");
    send_json(conn, 404, buf);
    return 1;
}

/* ---------- glue ----------------------------------------------------- */

static void
register_endpoint(struct mg_context *ctx, const char *path,
                  mg_request_handler handler)
{
    char proxy_path[256];
    mg_set_request_handler(ctx, path, handler, NULL);
    snprintf(proxy_path, sizeof(proxy_path), "%s%s", PROXY_PFX, path);
    mg_set_request_handler(ctx, proxy_path, handler, NULL);
}

int
main(void)
{
    openlog(TAG, LOG_PID, LOG_DAEMON);
    signal(SIGTERM, handle_signal);
    signal(SIGINT,  handle_signal);

    g_started_at = time(NULL);

    resolve_install_dir(g_install_dir, sizeof(g_install_dir));
    snprintf(g_iperf3_path, sizeof(g_iperf3_path),
             "%s/%s", g_install_dir, IPERF3_PATH_REL);

    syslog(LOG_INFO, "starting %s v%s; install_dir=%s iperf3=%s",
           APP_NAME, APP_VERSION, g_install_dir, g_iperf3_path);

    if (ipr_init(g_iperf3_path) != 0) {
        syslog(LOG_WARNING,
               "iperf3 unavailable at %s — /api/run will fail",
               g_iperf3_path);
    }

    mg_init_library(0);
    struct mg_callbacks callbacks = {0};
    const char         *options[] = {
        "listening_ports",     LISTEN_PORT,
        "request_timeout_ms",  "10000",
        "error_log_file",      "error.log",
        0
    };
    struct mg_context *ctx = mg_start(&callbacks, NULL, options);
    if (!ctx) {
        syslog(LOG_ERR, "civetweb start failed on port %s", LISTEN_PORT);
        return EXIT_FAILURE;
    }

    register_endpoint(ctx, "/health",  handler_health);
    register_endpoint(ctx, "/version", handler_version);
    register_endpoint(ctx, "/run",     handler_run);
    register_endpoint(ctx, "/status",  handler_status);
    register_endpoint(ctx, "/abort",   handler_abort);
    register_endpoint(ctx, "/result",  handler_result);

    /* Root handlers - $ anchors to exact-match in civetweb's pattern
     * syntax. Without $, "/" is a prefix match that swallows api paths
     * and serves the HTML page for them. */
    mg_set_request_handler(ctx, "/$", handler_root, NULL);
    mg_set_request_handler(ctx, "/local/" APP_NAME "/$", handler_root, NULL);
    mg_set_request_handler(ctx, "/local/" APP_NAME "/index.html$",
                           handler_root, NULL);

    /* generic 404 for anything else */
    mg_set_request_handler(ctx, "**", handler_notfound, NULL);

    syslog(LOG_INFO, "civetweb listening; ready");

    while (g_running) sleep(1);

    syslog(LOG_INFO, "shutting down");
    ipr_shutdown();
    mg_stop(ctx);
    mg_exit_library();
    closelog();
    return EXIT_SUCCESS;
}
