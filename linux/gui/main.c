#define _GNU_SOURCE

#include <adwaita.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/un.h>
#include <unistd.h>

#include "hotspot_core.h"

#define APP_ID "io.github.slowcooker648.oneclickhotspot"
#define SOCKET_NAME "oneclick-hotspot.sock"
#define IPC_MAX_REPLY 65536
#define SECRET_HIDE_SECS 30
#define CLIPBOARD_CLEAR_SECS 60
#define QR_RENDER_PX 204
#define MAX_SOURCES 64
#define MAX_FIX_VERBS 16

typedef struct {
    char *data;
    size_t len;
} SecretBuffer;

typedef struct {
    AdwApplication *app;
    GtkWidget *window;
    AdwBanner *banner;
    AdwActionRow *status_row;
    GtkWidget *toggle_btn;
    GtkWidget *diagnose_btn;

    AdwEntryRow *ssid_row;
    AdwPasswordEntryRow *pass_row;
    GtkWidget *generate_btn;
    GtkWidget *copy_btn;
    AdwComboRow *band_row;
    AdwComboRow *security_row;
    AdwComboRow *source_row;
    GtkWidget *validation_label;
    GtkWidget *save_btn;

    GtkWidget *qr_picture;
    GtkWidget *qr_toggle_btn;
    GtkWidget *qr_caption;
    bool qr_visible;

    AdwComboRow *auto_off_row;
    AdwSwitchRow *startup_row;
    AdwSwitchRow *notify_row;

    AdwPreferencesGroup *devices_group;
    GPtrArray *device_rows;

    GtkWidget *diag_window;
    AdwPreferencesGroup *diag_group;
    GPtrArray *diag_rows;
    GtkWidget *diag_fix_all_btn;
    char *diag_all_verbs[MAX_FIX_VERBS];
    size_t diag_all_verb_count;

    char *source_ids[MAX_SOURCES];
    size_t source_count;

    bool filling_ui;
    bool daemon_spawned;
    bool hotspot_on;

    guint poll_timer;
    guint secret_timer;
    guint clipboard_timer;
    SecretBuffer copied_secret;
} AppState;

typedef struct {
    AppState *state;
    char *verb;
} FixClickCtx;

static void secure_zero(void *ptr, size_t len) {
    if (!ptr || len == 0) {
        return;
    }
    volatile uint8_t *p = (volatile uint8_t *)ptr;
    while (len--) {
        *p++ = 0;
    }
}

static void secret_buffer_clear(SecretBuffer *buf) {
    if (buf->data) {
        secure_zero(buf->data, buf->len);
        free(buf->data);
        buf->data = NULL;
    }
    buf->len = 0;
}

static void secret_buffer_set(SecretBuffer *buf, const char *text) {
    secret_buffer_clear(buf);
    if (!text || text[0] == '\0') {
        return;
    }
    size_t n = strlen(text);
    char *copy = (char *)malloc(n + 1);
    if (!copy) {
        return;
    }
    memcpy(copy, text, n + 1);
    buf->data = copy;
    buf->len = n;
}

typedef struct {
    uint8_t *buf;
    size_t len;
} SecurePixelData;

static void secure_pixel_destroy(gpointer user_data) {
    SecurePixelData *pd = (SecurePixelData *)user_data;
    if (!pd) {
        return;
    }
    secure_zero(pd->buf, pd->len);
    free(pd->buf);
    free(pd);
}

/* --- Minimal JSON string escaping & field extraction --- */

static void json_append_escaped(GString *out, const char *s) {
    g_string_append_c(out, '"');
    for (const unsigned char *p = (const unsigned char *)s; *p; p++) {
        switch (*p) {
        case '"':
            g_string_append(out, "\\\"");
            break;
        case '\\':
            g_string_append(out, "\\\\");
            break;
        case '\n':
            g_string_append(out, "\\n");
            break;
        case '\r':
            g_string_append(out, "\\r");
            break;
        case '\t':
            g_string_append(out, "\\t");
            break;
        default:
            if (*p < 0x20) {
                g_string_append_printf(out, "\\u%04x", (unsigned int)*p);
            } else {
                g_string_append_c(out, (char)*p);
            }
            break;
        }
    }
    g_string_append_c(out, '"');
}

static const char *json_find_key_value(const char *obj, const char *key) {
    if (!obj || !key) {
        return NULL;
    }
    char pattern[128];
    int n = snprintf(pattern, sizeof(pattern), "\"%s\":", key);
    if (n <= 0 || (size_t)n >= sizeof(pattern)) {
        return NULL;
    }
    const char *hit = strstr(obj, pattern);
    if (!hit) {
        return NULL;
    }
    const char *val = hit + n;
    while (*val == ' ' || *val == '\t') {
        val++;
    }
    return val;
}

static size_t trim_incomplete_utf8(const char *buf, size_t len) {
    if (len == 0) {
        return 0;
    }
    size_t i = len;
    while (i > 0 && ((unsigned char)buf[i - 1] & 0xC0u) == 0x80u) {
        i--;
    }
    if (i == 0) {
        return 0;
    }
    unsigned char lead = (unsigned char)buf[i - 1];
    if (lead < 0x80u) {
        return i;
    }
    size_t expected = 0;
    if ((lead & 0xE0u) == 0xC0u) {
        expected = 2;
    } else if ((lead & 0xF0u) == 0xE0u) {
        expected = 3;
    } else if ((lead & 0xF8u) == 0xF0u) {
        expected = 4;
    }
    size_t start = i - 1;
    size_t have = len - start;
    if (expected == 0 || have < expected) {
        return start;
    }
    return start + expected;
}

static bool json_parse_string_at(const char *p, char *out, size_t out_cap) {
    if (!p || *p != '"' || !out || out_cap == 0) {
        return false;
    }
    p++;
    size_t pos = 0;
    bool truncated = false;
    while (*p && *p != '"') {
        if (*p == '\\' && p[1]) {
            p++;
            char ch = *p;
            if (ch == 'n') {
                ch = '\n';
            } else if (ch == 'r') {
                ch = '\r';
            } else if (ch == 't') {
                ch = '\t';
            }
            if (pos + 1 < out_cap) {
                out[pos++] = ch;
            } else {
                truncated = true;
            }
            p++;
        } else {
            if (pos + 1 < out_cap) {
                out[pos++] = *p;
            } else {
                truncated = true;
            }
            p++;
        }
    }
    if (truncated) {
        pos = trim_incomplete_utf8(out, pos);
    }
    out[pos] = '\0';
    return *p == '"';
}

static bool json_get_string(const char *obj, const char *key, char *out, size_t out_cap) {
    const char *val = json_find_key_value(obj, key);
    return json_parse_string_at(val, out, out_cap);
}

static bool json_get_bool(const char *obj, const char *key, bool fallback) {
    const char *val = json_find_key_value(obj, key);
    if (!val) {
        return fallback;
    }
    if (strncmp(val, "true", 4) == 0) {
        return true;
    }
    if (strncmp(val, "false", 5) == 0) {
        return false;
    }
    return fallback;
}

static long json_get_int(const char *obj, const char *key, long fallback) {
    const char *val = json_find_key_value(obj, key);
    if (!val) {
        return fallback;
    }
    char *end = NULL;
    long v = strtol(val, &end, 10);
    return (end && end != val) ? v : fallback;
}

/* --- Owner-only Unix domain socket IPC with SO_PEERCRED verification --- */

static bool build_socket_path(char *out, size_t out_cap) {
    const char *rt = getenv("XDG_RUNTIME_DIR");
    if (!rt || rt[0] != '/' || strstr(rt, "..") != NULL) {
        return false;
    }
    int n = snprintf(out, out_cap, "%s/%s", rt, SOCKET_NAME);
    return n > 0 && (size_t)n < out_cap;
}

static void spawn_daemon_once(AppState *st) {
    if (st->daemon_spawned) {
        return;
    }
    st->daemon_spawned = true;

    char self_path[PATH_MAX];
    ssize_t len = readlink("/proc/self/exe", self_path, sizeof(self_path) - 1);
    char sibling[PATH_MAX];
    const char *bin = "oneclick-hotspot";
    if (len > 0) {
        self_path[len] = '\0';
        char *slash = strrchr(self_path, '/');
        if (slash) {
            *slash = '\0';
            int n = snprintf(sibling, sizeof(sibling), "%s/oneclick-hotspot", self_path);
            if (n > 0 && (size_t)n < sizeof(sibling) && access(sibling, X_OK) == 0) {
                bin = sibling;
            }
        }
    }

    char *argv[] = {(char *)bin, (char *)"--tray", NULL};
    g_spawn_async(NULL, argv, NULL, G_SPAWN_SEARCH_PATH, NULL, NULL, NULL, NULL);
}

static int connect_verified_socket(void) {
    char path[sizeof(((struct sockaddr_un *)0)->sun_path)];
    if (!build_socket_path(path, sizeof(path))) {
        return -1;
    }
    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }

    struct timeval rtv = {.tv_sec = 15, .tv_usec = 0};
    struct timeval wtv = {.tv_sec = 2, .tv_usec = 0};
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, sizeof(rtv));
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &wtv, sizeof(wtv));

    size_t path_len = strlen(path);
    if (path_len >= sizeof(((struct sockaddr_un *)0)->sun_path)) {
        close(fd);
        return -1;
    }
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    memcpy(addr.sun_path, path, path_len + 1);

    if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        close(fd);
        return -1;
    }

    struct ucred cred;
    socklen_t cred_len = sizeof(cred);
    if (getsockopt(fd, SOL_SOCKET, SO_PEERCRED, &cred, &cred_len) != 0 ||
        cred_len != sizeof(cred) || cred.uid != geteuid()) {
        close(fd);
        return -1;
    }
    return fd;
}

static char *ipc_send_json(AppState *st, const char *req_line, size_t *out_len) {
    int fd = connect_verified_socket();
    if (fd < 0) {
        spawn_daemon_once(st);
        for (int attempt = 0; attempt < 6 && fd < 0; attempt++) {
            g_usleep(120000);
            fd = connect_verified_socket();
        }
    }
    if (fd < 0) {
        return NULL;
    }

    size_t req_len = strlen(req_line);
    size_t written = 0;
    while (written < req_len) {
        ssize_t w = write(fd, req_line + written, req_len - written);
        if (w <= 0) {
            close(fd);
            return NULL;
        }
        written += (size_t)w;
    }
    if (req_len == 0 || req_line[req_len - 1] != '\n') {
        const char nl = '\n';
        if (write(fd, &nl, 1) != 1) {
            close(fd);
            return NULL;
        }
    }

    char *buf = (char *)malloc(IPC_MAX_REPLY);
    if (!buf) {
        close(fd);
        return NULL;
    }
    size_t total = 0;
    while (total + 1 < IPC_MAX_REPLY) {
        ssize_t r = read(fd, buf + total, IPC_MAX_REPLY - 1 - total);
        if (r <= 0) {
            break;
        }
        total += (size_t)r;
        if (memchr(buf, '\n', total) != NULL) {
            break;
        }
    }
    close(fd);

    buf[total] = '\0';
    char *nl = strchr(buf, '\n');
    if (nl) {
        *nl = '\0';
        total = (size_t)(nl - buf);
    }
    if (out_len) {
        *out_len = total;
    }
    return buf;
}

/* --- Secret visibility, QR rendering, and clipboard hygiene --- */

static GtkText *password_row_text_delegate(AdwPasswordEntryRow *row) {
    GtkEditable *delegate = gtk_editable_get_delegate(GTK_EDITABLE(row));
    return (delegate && GTK_IS_TEXT(delegate)) ? GTK_TEXT(delegate) : NULL;
}

static void hide_secrets(AppState *st) {
    if (st->secret_timer != 0) {
        g_source_remove(st->secret_timer);
        st->secret_timer = 0;
    }
    GtkText *text = password_row_text_delegate(st->pass_row);
    if (text && gtk_text_get_visibility(text)) {
        gtk_text_set_visibility(text, FALSE);
    }
    if (st->qr_visible) {
        st->qr_visible = false;
        gtk_picture_set_paintable(GTK_PICTURE(st->qr_picture), NULL);
        gtk_button_set_label(GTK_BUTTON(st->qr_toggle_btn), "Show QR code");
        gtk_label_set_text(GTK_LABEL(st->qr_caption),
                           "Hidden for privacy. Auto-hides after 30 s or on focus loss.");
    }
}

static gboolean on_secret_timeout(gpointer user_data) {
    AppState *st = (AppState *)user_data;
    st->secret_timer = 0;
    hide_secrets(st);
    return G_SOURCE_REMOVE;
}

static void arm_secret_timer(AppState *st) {
    if (st->secret_timer != 0) {
        g_source_remove(st->secret_timer);
    }
    st->secret_timer = g_timeout_add_seconds(SECRET_HIDE_SECS, on_secret_timeout, st);
}

static void on_password_visibility_changed(GObject *obj, GParamSpec *pspec, gpointer user_data) {
    (void)pspec;
    AppState *st = (AppState *)user_data;
    if (gtk_text_get_visibility(GTK_TEXT(obj))) {
        arm_secret_timer(st);
    }
}

static void on_window_active_changed(GObject *obj, GParamSpec *pspec, gpointer user_data) {
    (void)pspec;
    AppState *st = (AppState *)user_data;
    if (!gtk_window_is_active(GTK_WINDOW(obj))) {
        hide_secrets(st);
    }
}

static void on_window_hide(GtkWidget *widget, gpointer user_data) {
    (void)widget;
    hide_secrets((AppState *)user_data);
}

static void on_clipboard_read_done(GObject *source, GAsyncResult *res, gpointer user_data) {
    AppState *st = (AppState *)user_data;
    GdkClipboard *clip = GDK_CLIPBOARD(source);
    char *current = gdk_clipboard_read_text_finish(clip, res, NULL);
    if (current && st->copied_secret.data && strcmp(current, st->copied_secret.data) == 0) {
        gdk_clipboard_set_text(clip, "");
    }
    if (current) {
        secure_zero(current, strlen(current));
        g_free(current);
    }
    secret_buffer_clear(&st->copied_secret);
}

static gboolean on_clipboard_timeout(gpointer user_data) {
    AppState *st = (AppState *)user_data;
    st->clipboard_timer = 0;
    if (!st->copied_secret.data) {
        return G_SOURCE_REMOVE;
    }
    GdkDisplay *display = gtk_widget_get_display(st->window);
    if (display) {
        GdkClipboard *clip = gdk_display_get_clipboard(display);
        gdk_clipboard_read_text_async(clip, NULL, on_clipboard_read_done, st);
    } else {
        secret_buffer_clear(&st->copied_secret);
    }
    return G_SOURCE_REMOVE;
}

static void render_qr_texture(AppState *st) {
    const char *ssid = gtk_editable_get_text(GTK_EDITABLE(st->ssid_row));
    const char *pass = gtk_editable_get_text(GTK_EDITABLE(st->pass_row));
    uint32_t ssid_len = (uint32_t)strlen(ssid);
    uint32_t pass_len = (uint32_t)strlen(pass);
    uint32_t sae = adw_combo_row_get_selected(st->security_row) == 1 ? 1u : 0u;

    if (oh_validate((const uint8_t *)ssid, ssid_len, (const uint8_t *)pass, pass_len) != 0) {
        gtk_label_set_text(GTK_LABEL(st->qr_caption),
                           "Enter a valid network name and password to show the QR code.");
        return;
    }

    uint32_t cap_side = QR_RENDER_PX > 61 ? QR_RENDER_PX : 61;
    size_t cap_bytes = (size_t)4 * cap_side * cap_side;
    uint8_t *pixels = (uint8_t *)malloc(cap_bytes);
    if (!pixels) {
        return;
    }

    int32_t side = oh_wifi_qr_render((const uint8_t *)ssid, ssid_len,
                                     (const uint8_t *)pass, pass_len,
                                     sae, QR_RENDER_PX, pixels, (uint32_t)cap_bytes);
    if (side <= 0) {
        secure_zero(pixels, cap_bytes);
        free(pixels);
        gtk_label_set_text(GTK_LABEL(st->qr_caption), "Could not render Wi-Fi QR code.");
        return;
    }

    SecurePixelData *pd = (SecurePixelData *)malloc(sizeof(SecurePixelData));
    if (!pd) {
        secure_zero(pixels, cap_bytes);
        free(pixels);
        return;
    }
    pd->buf = pixels;
    pd->len = cap_bytes;

    size_t actual_bytes = (size_t)side * (size_t)side * 4;
    GBytes *bytes = g_bytes_new_with_free_func(pixels, actual_bytes, secure_pixel_destroy, pd);
    GdkTexture *tex = gdk_memory_texture_new(side, side, GDK_MEMORY_B8G8R8A8_PREMULTIPLIED,
                                             bytes, (gsize)side * 4);
    g_bytes_unref(bytes);

    gtk_picture_set_paintable(GTK_PICTURE(st->qr_picture), GDK_PAINTABLE(tex));
    g_object_unref(tex);

    st->qr_visible = true;
    gtk_button_set_label(GTK_BUTTON(st->qr_toggle_btn), "Hide QR code");
    gtk_label_set_text(GTK_LABEL(st->qr_caption),
                       "Scan with your phone camera. Auto-hides in 30 s.");
    arm_secret_timer(st);
}

/* --- Inline validation & actions --- */

static void update_validation(AppState *st) {
    const char *ssid = gtk_editable_get_text(GTK_EDITABLE(st->ssid_row));
    const char *pass = gtk_editable_get_text(GTK_EDITABLE(st->pass_row));
    int32_t rc = oh_validate((const uint8_t *)ssid, (uint32_t)strlen(ssid),
                             (const uint8_t *)pass, (uint32_t)strlen(pass));
    if (rc == 0) {
        gtk_label_set_text(GTK_LABEL(st->validation_label), "");
        gtk_widget_set_visible(st->validation_label, FALSE);
        gtk_widget_set_sensitive(st->save_btn, TRUE);
        gtk_widget_set_sensitive(st->qr_toggle_btn, TRUE);
        gtk_widget_set_sensitive(st->copy_btn, TRUE);
    } else {
        const char *msg = (rc == 1)
                              ? "Network name must be 1 to 32 UTF-8 bytes without control characters."
                              : "Password must be 8 to 63 printable ASCII characters.";
        gtk_label_set_text(GTK_LABEL(st->validation_label), msg);
        gtk_widget_set_visible(st->validation_label, TRUE);
        gtk_widget_set_sensitive(st->save_btn, FALSE);
        gtk_widget_set_sensitive(st->qr_toggle_btn, FALSE);
        gtk_widget_set_sensitive(st->copy_btn, strlen(pass) > 0);
        if (st->qr_visible) {
            hide_secrets(st);
        }
    }
}

static void on_credentials_changed(GtkEditable *editable, gpointer user_data) {
    (void)editable;
    AppState *st = (AppState *)user_data;
    if (!st->filling_ui) {
        if (st->qr_visible) {
            hide_secrets(st);
        }
        update_validation(st);
    }
}

static bool read_urandom_16(uint8_t out[16]) {
    int fd = open("/dev/urandom", O_RDONLY | O_CLOEXEC);
    if (fd < 0) {
        return false;
    }
    size_t got = 0;
    while (got < 16) {
        ssize_t r = read(fd, out + got, 16 - got);
        if (r <= 0) {
            close(fd);
            secure_zero(out, 16);
            return false;
        }
        got += (size_t)r;
    }
    close(fd);
    return true;
}

static void on_generate_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    uint8_t rnd[16];
    uint8_t pw[20];
    memset(pw, 0, sizeof(pw));

    for (int attempt = 0; attempt < 128; attempt++) {
        if (!read_urandom_16(rnd)) {
            break;
        }
        int32_t rc = oh_generate_password(rnd, 16, pw, 19);
        secure_zero(rnd, sizeof(rnd));
        if (rc == 19) {
            pw[19] = '\0';
            hide_secrets(st);
            gtk_editable_set_text(GTK_EDITABLE(st->pass_row), (const char *)pw);
            secure_zero(pw, sizeof(pw));
            update_validation(st);
            adw_banner_set_title(st->banner, "Generated a new password. Click Save settings to apply it.");
            adw_banner_set_button_label(st->banner, NULL);
            adw_banner_set_revealed(st->banner, TRUE);
            return;
        }
        if (rc != -2) {
            break;
        }
    }
    secure_zero(pw, sizeof(pw));
}

static void on_copy_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    const char *pass = gtk_editable_get_text(GTK_EDITABLE(st->pass_row));
    if (!pass || pass[0] == '\0') {
        return;
    }
    GdkDisplay *display = gtk_widget_get_display(st->window);
    if (!display) {
        return;
    }
    GdkClipboard *clip = gdk_display_get_clipboard(display);
    gdk_clipboard_set_text(clip, pass);
    secret_buffer_set(&st->copied_secret, pass);

    if (st->clipboard_timer != 0) {
        g_source_remove(st->clipboard_timer);
    }
    st->clipboard_timer = g_timeout_add_seconds(CLIPBOARD_CLEAR_SECS, on_clipboard_timeout, st);
    adw_banner_set_title(st->banner, "Password copied. Clipboard will clear automatically in 60 seconds.");
    adw_banner_set_button_label(st->banner, NULL);
    adw_banner_set_revealed(st->banner, TRUE);
}

static void on_qr_toggle_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    if (st->qr_visible) {
        hide_secrets(st);
    } else {
        render_qr_texture(st);
    }
}

/* --- Status refresh & device list --- */

static void clear_group_rows(AdwPreferencesGroup *group, GPtrArray *rows) {
    for (guint i = 0; i < rows->len; i++) {
        GtkWidget *row = GTK_WIDGET(g_ptr_array_index(rows, i));
        adw_preferences_group_remove(group, row);
    }
    g_ptr_array_set_size(rows, 0);
}

static void update_devices_from_json(AppState *st, const char *reply) {
    clear_group_rows(st->devices_group, st->device_rows);
    const char *arr = strstr(reply, "\"clients\":[");
    if (!arr) {
        return;
    }
    const char *p = arr + strlen("\"clients\":[");
    size_t count = 0;
    while (*p && *p != ']') {
        const char *obj_start = strchr(p, '{');
        if (!obj_start) {
            break;
        }
        const char *obj_end = strchr(obj_start, '}');
        if (!obj_end) {
            break;
        }
        size_t len = (size_t)(obj_end - obj_start + 1);
        char *slice = g_strndup(obj_start, len);

        char raw_name[512] = {0};
        char ip[64] = {0};
        char mac[32] = {0};
        json_get_string(slice, "name", raw_name, sizeof(raw_name));
        json_get_string(slice, "address", ip, sizeof(ip));
        json_get_string(slice, "mac", mac, sizeof(mac));
        g_free(slice);

        uint8_t clean_name[193];
        int32_t slen = oh_sanitize_name((const uint8_t *)raw_name, (uint32_t)strlen(raw_name),
                                        clean_name, 192);
        if (slen > 0) {
            clean_name[slen] = '\0';
        } else {
            snprintf((char *)clean_name, sizeof(clean_name), "Unnamed device");
        }

        char subtitle[128];
        snprintf(subtitle, sizeof(subtitle), "%s  •  %s",
                 ip[0] ? ip : "Pending IP", mac[0] ? mac : "Unknown MAC");

        GtkWidget *row = adw_action_row_new();
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(row), (const char *)clean_name);
        adw_action_row_set_subtitle(ADW_ACTION_ROW(row), subtitle);
        adw_preferences_group_add(st->devices_group, row);
        g_ptr_array_add(st->device_rows, row);
        count++;

        p = obj_end + 1;
        while (*p == ',' || *p == ' ') {
            p++;
        }
    }

    if (count == 0) {
        GtkWidget *empty = adw_action_row_new();
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(empty), "No devices connected");
        adw_action_row_set_subtitle(ADW_ACTION_ROW(empty),
                                    "Connected phones and laptops will appear here.");
        adw_preferences_group_add(st->devices_group, empty);
        g_ptr_array_add(st->device_rows, empty);
    }
}

static void update_sources_from_json(AppState *st, const char *reply, const char *chosen_source) {
    for (size_t i = 0; i < st->source_count; i++) {
        free(st->source_ids[i]);
        st->source_ids[i] = NULL;
    }
    st->source_count = 0;

    GtkStringList *model = gtk_string_list_new(NULL);
    gtk_string_list_append(model, "Automatic");
    st->source_ids[st->source_count++] = g_strdup("");
    guint selected = 0;

    const char *arr = strstr(reply, "\"sources\":[");
    if (arr) {
        const char *p = arr + strlen("\"sources\":[");
        while (*p && *p != ']' && st->source_count < MAX_SOURCES) {
            const char *obj_start = strchr(p, '{');
            if (!obj_start) {
                break;
            }
            const char *obj_end = strchr(obj_start, '}');
            if (!obj_end) {
                break;
            }
            char *slice = g_strndup(obj_start, (size_t)(obj_end - obj_start + 1));
            char id[128] = {0};
            char dev[64] = {0};
            json_get_string(slice, "id", id, sizeof(id));
            json_get_string(slice, "device", dev, sizeof(dev));
            bool metered = json_get_bool(slice, "metered", false);
            g_free(slice);

            if (id[0] != '\0') {
                char label[220];
                snprintf(label, sizeof(label), "%s (%s%s)", id, dev,
                         metered ? ", metered" : "");
                gtk_string_list_append(model, label);
                st->source_ids[st->source_count] = g_strdup(id);
                if (chosen_source && strcmp(chosen_source, id) == 0) {
                    selected = (guint)st->source_count;
                }
                st->source_count++;
            }
            p = obj_end + 1;
            while (*p == ',' || *p == ' ') {
                p++;
            }
        }
    }

    adw_combo_row_set_model(st->source_row, G_LIST_MODEL(model));
    g_object_unref(model);
    adw_combo_row_set_selected(st->source_row, selected);
}

static void load_network_credentials(AppState *st) {
    size_t len = 0;
    char *reply = ipc_send_json(st, "{\"cmd\":\"get_network\"}", &len);
    if (!reply) {
        return;
    }
    char ssid[64] = {0};
    char pass[128] = {0};
    char band[32] = {0};
    json_get_string(reply, "ssid", ssid, sizeof(ssid));
    json_get_string(reply, "password", pass, sizeof(pass));
    json_get_string(reply, "band", band, sizeof(band));
    bool sae = json_get_bool(reply, "sae", false);

    secure_zero(reply, len);
    free(reply);

    st->filling_ui = true;
    gtk_editable_set_text(GTK_EDITABLE(st->ssid_row), ssid);
    gtk_editable_set_text(GTK_EDITABLE(st->pass_row), pass);
    secure_zero(pass, sizeof(pass));

    guint band_idx = 0;
    if (strcmp(band, "2.4ghz") == 0) {
        band_idx = 1;
    } else if (strcmp(band, "5ghz") == 0) {
        band_idx = 2;
    }
    adw_combo_row_set_selected(st->band_row, band_idx);
    adw_combo_row_set_selected(st->security_row, sae ? 1 : 0);
    st->filling_ui = false;
    update_validation(st);
}

static void refresh_status(AppState *st) {
    size_t len = 0;
    char *reply = ipc_send_json(st, "{\"cmd\":\"status\"}", &len);
    if (!reply) {
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(st->status_row), "Daemon unavailable");
        adw_action_row_set_subtitle(st->status_row,
                                    "Could not connect to the user-owned hotspot service.");
        return;
    }

    char state_str[32] = {0};
    char msg[256] = {0};
    char chosen[128] = {0};
    json_get_string(reply, "state", state_str, sizeof(state_str));
    json_get_string(reply, "message", msg, sizeof(msg));
    json_get_string(reply, "chosen_source", chosen, sizeof(chosen));
    long clients = json_get_int(reply, "client_count", 0);
    long max_clients = json_get_int(reply, "max_clients", 8);
    long auto_off = json_get_int(reply, "auto_off", 0);
    long remaining_s = json_get_int(reply, "auto_off_remaining_s", 0);
    bool notify_join = json_get_bool(reply, "notify_join", false);
    bool startup = json_get_bool(reply, "startup", false);

    st->hotspot_on = strcmp(state_str, "on") == 0;
    const char *title = st->hotspot_on
                            ? "Hotspot is on"
                            : (strcmp(state_str, "off") == 0 ? "Hotspot is off" : "Checking hotspot...");
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(st->status_row), title);

    char sub[320];
    if (st->hotspot_on && remaining_s > 0) {
        snprintf(sub, sizeof(sub), "%ld of %ld devices connected  •  Auto-off in %ld min",
                 clients, max_clients, (remaining_s + 59) / 60);
    } else if (st->hotspot_on) {
        snprintf(sub, sizeof(sub), "%ld of %ld devices connected", clients, max_clients);
    } else if (msg[0] != '\0') {
        snprintf(sub, sizeof(sub), "%s", msg);
    } else {
        snprintf(sub, sizeof(sub), "Ready to share your internet connection.");
    }
    adw_action_row_set_subtitle(st->status_row, sub);
    gtk_button_set_label(GTK_BUTTON(st->toggle_btn), st->hotspot_on ? "Turn off" : "Turn on");

    st->filling_ui = true;
    update_sources_from_json(st, reply, chosen);
    guint auto_idx = 0;
    if (auto_off == 30) {
        auto_idx = 1;
    } else if (auto_off == 60) {
        auto_idx = 2;
    } else if (auto_off == 120) {
        auto_idx = 3;
    } else if (auto_off == 240) {
        auto_idx = 4;
    }
    adw_combo_row_set_selected(st->auto_off_row, auto_idx);
    adw_switch_row_set_active(st->startup_row, startup);
    adw_switch_row_set_active(st->notify_row, notify_join);
    st->filling_ui = false;

    update_devices_from_json(st, reply);
    free(reply);
}

static gboolean on_poll_tick(gpointer user_data) {
    refresh_status((AppState *)user_data);
    return G_SOURCE_CONTINUE;
}

static void send_toggle(AppState *st, bool allow_metered) {
    char req[128];
    snprintf(req, sizeof(req), "{\"cmd\":\"%s\",\"allow_metered\":%s}",
             st->hotspot_on ? "off" : "on", allow_metered ? "true" : "false");
    char *reply = ipc_send_json(st, req, NULL);
    if (!reply) {
        adw_banner_set_title(st->banner, "Could not reach the hotspot service.");
        adw_banner_set_button_label(st->banner, NULL);
        adw_banner_set_revealed(st->banner, TRUE);
        return;
    }
    long code = json_get_int(reply, "code", 6);
    char msg[256] = {0};
    json_get_string(reply, "message", msg, sizeof(msg));
    free(reply);

    if (code == 4) {
        adw_banner_set_title(st->banner,
                             "This internet connection is metered. Confirm to avoid unexpected data costs.");
        adw_banner_set_button_label(st->banner, "Turn on anyway");
        adw_banner_set_revealed(st->banner, TRUE);
    } else if (code != 0) {
        adw_banner_set_title(st->banner, msg[0] ? msg : "Hotspot action failed.");
        adw_banner_set_button_label(st->banner, NULL);
        adw_banner_set_revealed(st->banner, TRUE);
    } else {
        adw_banner_set_revealed(st->banner, FALSE);
    }
    refresh_status(st);
}

static void on_toggle_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    send_toggle((AppState *)user_data, false);
}

static void on_banner_button_clicked(AdwBanner *banner, gpointer user_data) {
    (void)banner;
    send_toggle((AppState *)user_data, true);
}

static void on_save_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    const char *ssid = gtk_editable_get_text(GTK_EDITABLE(st->ssid_row));
    const char *pass = gtk_editable_get_text(GTK_EDITABLE(st->pass_row));
    if (oh_validate((const uint8_t *)ssid, (uint32_t)strlen(ssid),
                    (const uint8_t *)pass, (uint32_t)strlen(pass)) != 0) {
        return;
    }

    const char *band = "auto";
    guint b_idx = adw_combo_row_get_selected(st->band_row);
    if (b_idx == 1) {
        band = "2.4ghz";
    } else if (b_idx == 2) {
        band = "5ghz";
    }
    bool sae = adw_combo_row_get_selected(st->security_row) == 1;
    guint s_idx = adw_combo_row_get_selected(st->source_row);
    const char *src = (s_idx < st->source_count && st->source_ids[s_idx]) ? st->source_ids[s_idx] : "";

    GString *req = g_string_new("{\"cmd\":\"save\",\"ssid\":");
    json_append_escaped(req, ssid);
    g_string_append(req, ",\"password\":");
    json_append_escaped(req, pass);
    g_string_append(req, ",\"band\":");
    json_append_escaped(req, band);
    g_string_append_printf(req, ",\"sae\":%s,\"source\":", sae ? "true" : "false");
    json_append_escaped(req, src);
    g_string_append(req, "}");

    char *reply = ipc_send_json(st, req->str, NULL);
    secure_zero(req->str, req->len);
    g_string_free(req, TRUE);

    if (reply) {
        bool ok = json_get_bool(reply, "ok", false);
        char msg[256] = {0};
        json_get_string(reply, "message", msg, sizeof(msg));
        free(reply);
        adw_banner_set_title(st->banner, msg[0] ? msg : (ok ? "Settings saved." : "Could not save settings."));
        adw_banner_set_button_label(st->banner, NULL);
        adw_banner_set_revealed(st->banner, TRUE);
    }
    refresh_status(st);
}

static void save_options_ipc(AppState *st) {
    if (st->filling_ui) {
        return;
    }
    static const int auto_vals[] = {0, 30, 60, 120, 240};
    guint a_idx = adw_combo_row_get_selected(st->auto_off_row);
    int auto_off = (a_idx < 5) ? auto_vals[a_idx] : 0;
    bool startup = adw_switch_row_get_active(st->startup_row);
    bool notify = adw_switch_row_get_active(st->notify_row);
    guint s_idx = adw_combo_row_get_selected(st->source_row);
    const char *src = (s_idx < st->source_count && st->source_ids[s_idx]) ? st->source_ids[s_idx] : "";

    GString *req = g_string_new(NULL);
    g_string_append_printf(req,
                           "{\"cmd\":\"set_options\",\"auto_off\":%d,\"notify_join\":%s,\"startup\":%s,\"source\":",
                           auto_off, notify ? "true" : "false", startup ? "true" : "false");
    json_append_escaped(req, src);
    g_string_append(req, "}");

    char *reply = ipc_send_json(st, req->str, NULL);
    g_string_free(req, TRUE);
    free(reply);
}

static void on_option_changed(GObject *obj, GParamSpec *pspec, gpointer user_data) {
    (void)obj;
    (void)pspec;
    save_options_ipc((AppState *)user_data);
}

/* --- Diagnose modal (AdwWindow) + Fix / Fix All + Export Support Bundle --- */

static void populate_diagnose_list(AppState *st);

static void run_fix_verbs(AppState *st, char *const *verbs, size_t count) {
    if (count == 0) {
        return;
    }
    GString *req = g_string_new("{\"cmd\":\"fix\",\"verbs\":[");
    for (size_t i = 0; i < count; i++) {
        if (i > 0) {
            g_string_append_c(req, ',');
        }
        json_append_escaped(req, verbs[i]);
    }
    g_string_append(req, "]}");
    char *reply = ipc_send_json(st, req->str, NULL);
    g_string_free(req, TRUE);
    free(reply);
    populate_diagnose_list(st);
    refresh_status(st);
}

static void fix_ctx_free(gpointer data, GClosure *closure) {
    (void)closure;
    FixClickCtx *ctx = (FixClickCtx *)data;
    if (ctx) {
        free(ctx->verb);
        free(ctx);
    }
}

static void on_single_fix_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    FixClickCtx *ctx = (FixClickCtx *)user_data;
    char *arr[1] = {ctx->verb};
    run_fix_verbs(ctx->state, arr, 1);
}

static void on_fix_all_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    run_fix_verbs(st, st->diag_all_verbs, st->diag_all_verb_count);
}

static void on_export_save_done(GObject *source, GAsyncResult *res, gpointer user_data) {
    AppState *st = (AppState *)user_data;
    GtkFileDialog *dialog = GTK_FILE_DIALOG(source);
    GFile *file = gtk_file_dialog_save_finish(dialog, res, NULL);
    if (!file) {
        return;
    }
    char *path = g_file_get_path(file);
    g_object_unref(file);
    if (!path) {
        return;
    }

    GString *req = g_string_new("{\"cmd\":\"export_bundle\",\"path\":");
    json_append_escaped(req, path);
    g_string_append(req, "}");
    g_free(path);

    char *reply = ipc_send_json(st, req->str, NULL);
    g_string_free(req, TRUE);
    if (reply) {
        char msg[256] = {0};
        json_get_string(reply, "message", msg, sizeof(msg));
        free(reply);
        adw_banner_set_title(st->banner, msg[0] ? msg : "Saved support bundle.");
        adw_banner_set_button_label(st->banner, NULL);
        adw_banner_set_revealed(st->banner, TRUE);
    }
}

static void on_export_bundle_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    GtkFileDialog *dialog = gtk_file_dialog_new();
    gtk_file_dialog_set_title(dialog, "Export redacted support bundle");
    gtk_file_dialog_set_initial_name(dialog, "oneclick-hotspot-support.zip");
    GtkWindow *parent = st->diag_window ? GTK_WINDOW(st->diag_window) : GTK_WINDOW(st->window);
    gtk_file_dialog_save(dialog, parent, NULL, on_export_save_done, st);
    g_object_unref(dialog);
}

static void populate_diagnose_list(AppState *st) {
    clear_group_rows(st->diag_group, st->diag_rows);
    for (size_t i = 0; i < st->diag_all_verb_count; i++) {
        free(st->diag_all_verbs[i]);
        st->diag_all_verbs[i] = NULL;
    }
    st->diag_all_verb_count = 0;

    char *reply = ipc_send_json(st, "{\"cmd\":\"diagnose\"}", NULL);
    if (!reply) {
        GtkWidget *row = adw_action_row_new();
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(row), "Diagnostics unavailable");
        adw_action_row_set_subtitle(ADW_ACTION_ROW(row), "Could not contact the hotspot daemon.");
        adw_preferences_group_add(st->diag_group, row);
        g_ptr_array_add(st->diag_rows, row);
        gtk_widget_set_sensitive(st->diag_fix_all_btn, FALSE);
        return;
    }

    const char *arr = strstr(reply, "\"checks\":[");
    if (arr) {
        const char *p = arr + strlen("\"checks\":[");
        while (*p && *p != ']') {
            const char *obj_start = strchr(p, '{');
            if (!obj_start) {
                break;
            }
            const char *obj_end = strchr(obj_start, '}');
            if (!obj_end) {
                break;
            }
            char *slice = g_strndup(obj_start, (size_t)(obj_end - obj_start + 1));

            char name[128] = {0};
            char verdict[32] = {0};
            char detail[512] = {0};
            char fix_label[128] = {0};
            char manual[256] = {0};
            json_get_string(slice, "name", name, sizeof(name));
            json_get_string(slice, "verdict", verdict, sizeof(verdict));
            json_get_string(slice, "detail", detail, sizeof(detail));
            json_get_string(slice, "fix_label", fix_label, sizeof(fix_label));
            json_get_string(slice, "manual_steps", manual, sizeof(manual));

            char first_verb[64] = {0};
            const char *v_arr = strstr(slice, "\"verbs\":[");
            if (v_arr) {
                const char *vq = strchr(v_arr + 9, '"');
                const char *v_end = strchr(v_arr + 9, ']');
                if (vq && v_end && vq < v_end) {
                    json_parse_string_at(vq, first_verb, sizeof(first_verb));
                }
            }
            g_free(slice);

            GtkWidget *row = adw_action_row_new();
            adw_preferences_row_set_title(ADW_PREFERENCES_ROW(row), name);
            if (manual[0] != '\0') {
                char combined[800];
                snprintf(combined, sizeof(combined), "%s\n%s", detail, manual);
                adw_action_row_set_subtitle(ADW_ACTION_ROW(row), combined);
            } else {
                adw_action_row_set_subtitle(ADW_ACTION_ROW(row), detail);
            }

            const char *icon_name = "dialog-information-symbolic";
            if (strcmp(verdict, "Pass") == 0) {
                icon_name = "emblem-ok-symbolic";
            } else if (strcmp(verdict, "Warning") == 0) {
                icon_name = "dialog-warning-symbolic";
            } else if (strcmp(verdict, "Problem") == 0) {
                icon_name = "dialog-error-symbolic";
            }
            GtkWidget *icon = gtk_image_new_from_icon_name(icon_name);
            adw_action_row_add_prefix(ADW_ACTION_ROW(row), icon);

            if (first_verb[0] != '\0') {
                GtkWidget *fix_btn = gtk_button_new_with_label(fix_label[0] ? fix_label : "Fix");
                gtk_widget_set_valign(fix_btn, GTK_ALIGN_CENTER);
                FixClickCtx *ctx = (FixClickCtx *)malloc(sizeof(FixClickCtx));
                if (ctx) {
                    ctx->state = st;
                    ctx->verb = g_strdup(first_verb);
                    g_signal_connect_data(fix_btn, "clicked", G_CALLBACK(on_single_fix_clicked),
                                          ctx, fix_ctx_free, 0);
                }
                adw_action_row_add_suffix(ADW_ACTION_ROW(row), fix_btn);

                bool dup = false;
                for (size_t k = 0; k < st->diag_all_verb_count; k++) {
                    if (strcmp(st->diag_all_verbs[k], first_verb) == 0) {
                        dup = true;
                        break;
                    }
                }
                if (!dup && st->diag_all_verb_count < MAX_FIX_VERBS) {
                    st->diag_all_verbs[st->diag_all_verb_count++] = g_strdup(first_verb);
                }
            }

            adw_preferences_group_add(st->diag_group, row);
            g_ptr_array_add(st->diag_rows, row);

            p = obj_end + 1;
            while (*p == ',' || *p == ' ') {
                p++;
            }
        }
    }
    free(reply);
    gtk_widget_set_sensitive(st->diag_fix_all_btn, st->diag_all_verb_count > 0);
}

static void on_recheck_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    populate_diagnose_list((AppState *)user_data);
}

static void on_diagnose_closed(GtkWindow *win, gpointer user_data) {
    (void)win;
    AppState *st = (AppState *)user_data;
    st->diag_window = NULL;
    st->diag_group = NULL;
    st->diag_fix_all_btn = NULL;
    g_ptr_array_set_size(st->diag_rows, 0);
}

static void on_diagnose_clicked(GtkButton *btn, gpointer user_data) {
    (void)btn;
    AppState *st = (AppState *)user_data;
    if (st->diag_window) {
        gtk_window_present(GTK_WINDOW(st->diag_window));
        populate_diagnose_list(st);
        return;
    }

    GtkWidget *win = adw_window_new();
    gtk_window_set_title(GTK_WINDOW(win), "Diagnose — One Click Hotspot");
    gtk_window_set_default_size(GTK_WINDOW(win), 620, 560);
    gtk_window_set_transient_for(GTK_WINDOW(win), GTK_WINDOW(st->window));
    gtk_window_set_modal(GTK_WINDOW(win), TRUE);
    g_signal_connect(win, "destroy", G_CALLBACK(on_diagnose_closed), st);

    GtkWidget *toolbar = adw_toolbar_view_new();
    GtkWidget *hdr = adw_header_bar_new();

    GtkWidget *recheck = gtk_button_new_with_label("Re-check");
    g_signal_connect(recheck, "clicked", G_CALLBACK(on_recheck_clicked), st);
    adw_header_bar_pack_start(ADW_HEADER_BAR(hdr), recheck);

    GtkWidget *export_btn = gtk_button_new_with_label("Export support bundle…");
    g_signal_connect(export_btn, "clicked", G_CALLBACK(on_export_bundle_clicked), st);
    adw_header_bar_pack_end(ADW_HEADER_BAR(hdr), export_btn);

    GtkWidget *fix_all = gtk_button_new_with_label("Fix All");
    gtk_widget_add_css_class(fix_all, "suggested-action");
    g_signal_connect(fix_all, "clicked", G_CALLBACK(on_fix_all_clicked), st);
    adw_header_bar_pack_end(ADW_HEADER_BAR(hdr), fix_all);

    adw_toolbar_view_add_top_bar(ADW_TOOLBAR_VIEW(toolbar), hdr);

    GtkWidget *page = adw_preferences_page_new();
    GtkWidget *group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(group), "Linux Hotspot Health Checks");
    adw_preferences_group_set_description(
        ADW_PREFERENCES_GROUP(group),
        "Checks NetworkManager, dnsmasq, Wi-Fi AP & concurrency, rfkill, VPN, subnet overlap, and firewall.");
    adw_preferences_page_add(ADW_PREFERENCES_PAGE(page), ADW_PREFERENCES_GROUP(group));
    adw_toolbar_view_set_content(ADW_TOOLBAR_VIEW(toolbar), page);
    adw_window_set_content(ADW_WINDOW(win), toolbar);

    st->diag_window = win;
    st->diag_group = ADW_PREFERENCES_GROUP(group);
    st->diag_fix_all_btn = fix_all;

    populate_diagnose_list(st);
    gtk_window_present(GTK_WINDOW(win));
}

/* --- Main application window --- */

static void on_activate(GtkApplication *gtk_app, gpointer user_data) {
    AppState *st = (AppState *)user_data;
    if (st->window) {
        gtk_window_present(GTK_WINDOW(st->window));
        return;
    }

    AdwStyleManager *style = adw_style_manager_get_default();
    adw_style_manager_set_color_scheme(style, ADW_COLOR_SCHEME_DEFAULT);

    GtkWidget *win = adw_application_window_new(gtk_app);
    gtk_window_set_title(GTK_WINDOW(win), "One Click Hotspot");
    gtk_window_set_default_size(GTK_WINDOW(win), 620, 760);
    g_signal_connect(win, "notify::is-active", G_CALLBACK(on_window_active_changed), st);
    g_signal_connect(win, "hide", G_CALLBACK(on_window_hide), st);
    st->window = win;

    GtkWidget *toolbar = adw_toolbar_view_new();
    GtkWidget *header = adw_header_bar_new();

    GtkWidget *diag_btn = gtk_button_new_with_label("Diagnose…");
    g_signal_connect(diag_btn, "clicked", G_CALLBACK(on_diagnose_clicked), st);
    adw_header_bar_pack_start(ADW_HEADER_BAR(header), diag_btn);
    st->diagnose_btn = diag_btn;

    GtkWidget *toggle_btn = gtk_button_new_with_label("Turn on");
    gtk_widget_add_css_class(toggle_btn, "suggested-action");
    g_signal_connect(toggle_btn, "clicked", G_CALLBACK(on_toggle_clicked), st);
    adw_header_bar_pack_end(ADW_HEADER_BAR(header), toggle_btn);
    st->toggle_btn = toggle_btn;

    adw_toolbar_view_add_top_bar(ADW_TOOLBAR_VIEW(toolbar), header);

    GtkWidget *banner = adw_banner_new("");
    adw_banner_set_revealed(ADW_BANNER(banner), FALSE);
    g_signal_connect(banner, "button-clicked", G_CALLBACK(on_banner_button_clicked), st);
    adw_toolbar_view_add_top_bar(ADW_TOOLBAR_VIEW(toolbar), banner);
    st->banner = ADW_BANNER(banner);

    GtkWidget *page = adw_preferences_page_new();

    /* Group 1: Status */
    GtkWidget *status_group = adw_preferences_group_new();
    GtkWidget *status_row = adw_action_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(status_row), "Checking hotspot…");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(status_row), "Reading NetworkManager settings.");
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(status_group), status_row);
    adw_preferences_page_add(ADW_PREFERENCES_PAGE(page), ADW_PREFERENCES_GROUP(status_group));
    st->status_row = ADW_ACTION_ROW(status_row);

    /* Group 2: Network Settings */
    GtkWidget *net_group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(net_group), "Network settings");

    GtkWidget *ssid_row = adw_entry_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(ssid_row), "Network name (SSID)");
    g_signal_connect(ssid_row, "changed", G_CALLBACK(on_credentials_changed), st);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), ssid_row);
    st->ssid_row = ADW_ENTRY_ROW(ssid_row);

    GtkWidget *pass_row = adw_password_entry_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(pass_row), "Password");
    g_signal_connect(pass_row, "changed", G_CALLBACK(on_credentials_changed), st);
    GtkText *pass_delegate = password_row_text_delegate(ADW_PASSWORD_ENTRY_ROW(pass_row));
    if (pass_delegate) {
        g_signal_connect(pass_delegate, "notify::visibility",
                         G_CALLBACK(on_password_visibility_changed), st);
    }

    GtkWidget *gen_btn = gtk_button_new_with_label("Generate");
    gtk_widget_set_valign(gen_btn, GTK_ALIGN_CENTER);
    g_signal_connect(gen_btn, "clicked", G_CALLBACK(on_generate_clicked), st);
    adw_entry_row_add_suffix(ADW_ENTRY_ROW(pass_row), gen_btn);
    st->generate_btn = gen_btn;

    GtkWidget *copy_btn = gtk_button_new_with_label("Copy");
    gtk_widget_set_valign(copy_btn, GTK_ALIGN_CENTER);
    g_signal_connect(copy_btn, "clicked", G_CALLBACK(on_copy_clicked), st);
    adw_entry_row_add_suffix(ADW_ENTRY_ROW(pass_row), copy_btn);
    st->copy_btn = copy_btn;

    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), pass_row);
    st->pass_row = ADW_PASSWORD_ENTRY_ROW(pass_row);

    const char *const band_items[] = {"Auto", "2.4 GHz", "5 GHz", NULL};
    GtkWidget *band_row = adw_combo_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(band_row), "Band");
    GtkStringList *band_model = gtk_string_list_new(band_items);
    adw_combo_row_set_model(ADW_COMBO_ROW(band_row), G_LIST_MODEL(band_model));
    g_object_unref(band_model);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), band_row);
    st->band_row = ADW_COMBO_ROW(band_row);

    const char *const sec_items[] = {"WPA2-Personal", "WPA3-Personal (SAE)", NULL};
    GtkWidget *sec_row = adw_combo_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(sec_row), "Security");
    GtkStringList *sec_model = gtk_string_list_new(sec_items);
    adw_combo_row_set_model(ADW_COMBO_ROW(sec_row), G_LIST_MODEL(sec_model));
    g_object_unref(sec_model);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), sec_row);
    st->security_row = ADW_COMBO_ROW(sec_row);

    const char *const src_items[] = {"Automatic", NULL};
    GtkWidget *source_row = adw_combo_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(source_row), "Connection to share");
    GtkStringList *src_model = gtk_string_list_new(src_items);
    adw_combo_row_set_model(ADW_COMBO_ROW(source_row), G_LIST_MODEL(src_model));
    g_object_unref(src_model);
    g_signal_connect(source_row, "notify::selected", G_CALLBACK(on_option_changed), st);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), source_row);
    st->source_row = ADW_COMBO_ROW(source_row);

    GtkWidget *val_label = gtk_label_new("");
    gtk_label_set_wrap(GTK_LABEL(val_label), TRUE);
    gtk_label_set_xalign(GTK_LABEL(val_label), 0.0f);
    gtk_widget_add_css_class(val_label, "warning");
    gtk_widget_set_margin_top(val_label, 6);
    gtk_widget_set_visible(val_label, FALSE);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), val_label);
    st->validation_label = val_label;

    GtkWidget *save_btn = gtk_button_new_with_label("Save settings");
    gtk_widget_add_css_class(save_btn, "suggested-action");
    gtk_widget_set_halign(save_btn, GTK_ALIGN_START);
    gtk_widget_set_margin_top(save_btn, 10);
    g_signal_connect(save_btn, "clicked", G_CALLBACK(on_save_clicked), st);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(net_group), save_btn);
    st->save_btn = save_btn;

    adw_preferences_page_add(ADW_PREFERENCES_PAGE(page), ADW_PREFERENCES_GROUP(net_group));

    /* Group 3: Scan to join (QR code) */
    GtkWidget *qr_group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(qr_group), "Scan to join");

    GtkWidget *qr_box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 8);
    gtk_widget_set_halign(qr_box, GTK_ALIGN_CENTER);
    gtk_widget_set_margin_top(qr_box, 6);
    gtk_widget_set_margin_bottom(qr_box, 6);

    GtkWidget *qr_pic = gtk_picture_new();
    gtk_widget_set_size_request(qr_pic, QR_RENDER_PX, QR_RENDER_PX);
    gtk_picture_set_can_shrink(GTK_PICTURE(qr_pic), FALSE);
    gtk_box_append(GTK_BOX(qr_box), qr_pic);
    st->qr_picture = qr_pic;

    GtkWidget *qr_btn = gtk_button_new_with_label("Show QR code");
    gtk_widget_set_halign(qr_btn, GTK_ALIGN_CENTER);
    g_signal_connect(qr_btn, "clicked", G_CALLBACK(on_qr_toggle_clicked), st);
    gtk_box_append(GTK_BOX(qr_box), qr_btn);
    st->qr_toggle_btn = qr_btn;

    GtkWidget *qr_cap = gtk_label_new("Hidden for privacy. Auto-hides after 30 s or on focus loss.");
    gtk_widget_add_css_class(qr_cap, "dim-label");
    gtk_box_append(GTK_BOX(qr_box), qr_cap);
    st->qr_caption = qr_cap;

    adw_preferences_group_add(ADW_PREFERENCES_GROUP(qr_group), qr_box);
    adw_preferences_page_add(ADW_PREFERENCES_PAGE(page), ADW_PREFERENCES_GROUP(qr_group));

    /* Group 4: Options */
    GtkWidget *opt_group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(opt_group), "Options");

    const char *const auto_items[] = {"Never", "30 minutes", "1 hour", "2 hours", "4 hours", NULL};
    GtkWidget *auto_row = adw_combo_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(auto_row), "Turn off automatically");
    GtkStringList *auto_model = gtk_string_list_new(auto_items);
    adw_combo_row_set_model(ADW_COMBO_ROW(auto_row), G_LIST_MODEL(auto_model));
    g_object_unref(auto_model);
    g_signal_connect(auto_row, "notify::selected", G_CALLBACK(on_option_changed), st);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(opt_group), auto_row);
    st->auto_off_row = ADW_COMBO_ROW(auto_row);

    GtkWidget *startup_row = adw_switch_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(startup_row), "Start at sign-in");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(startup_row),
                                "Runs the background service via XDG autostart.");
    g_signal_connect(startup_row, "notify::active", G_CALLBACK(on_option_changed), st);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(opt_group), startup_row);
    st->startup_row = ADW_SWITCH_ROW(startup_row);

    GtkWidget *notify_row = adw_switch_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(notify_row), "Alert when a new device joins");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(notify_row),
                                "Shows a count-only notification without names or addresses.");
    g_signal_connect(notify_row, "notify::active", G_CALLBACK(on_option_changed), st);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(opt_group), notify_row);
    st->notify_row = ADW_SWITCH_ROW(notify_row);

    adw_preferences_page_add(ADW_PREFERENCES_PAGE(page), ADW_PREFERENCES_GROUP(opt_group));

    /* Group 5: Connected devices */
    GtkWidget *dev_group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(dev_group), "Connected devices");
    adw_preferences_group_set_description(
        ADW_PREFERENCES_GROUP(dev_group),
        "To remove every device, generate a new password and save.");
    adw_preferences_page_add(ADW_PREFERENCES_PAGE(page), ADW_PREFERENCES_GROUP(dev_group));
    st->devices_group = ADW_PREFERENCES_GROUP(dev_group);

    adw_toolbar_view_set_content(ADW_TOOLBAR_VIEW(toolbar), page);
    adw_application_window_set_content(ADW_APPLICATION_WINDOW(win), toolbar);

    load_network_credentials(st);
    refresh_status(st);
    st->poll_timer = g_timeout_add_seconds(3, on_poll_tick, st);

    gtk_window_present(GTK_WINDOW(win));
}

static void on_shutdown(GApplication *app, gpointer user_data) {
    (void)app;
    AppState *st = (AppState *)user_data;
    if (st->poll_timer != 0) {
        g_source_remove(st->poll_timer);
        st->poll_timer = 0;
    }
    hide_secrets(st);
    if (st->clipboard_timer != 0) {
        g_source_remove(st->clipboard_timer);
        st->clipboard_timer = 0;
    }
    secret_buffer_clear(&st->copied_secret);
    for (size_t i = 0; i < st->source_count; i++) {
        free(st->source_ids[i]);
    }
    for (size_t i = 0; i < st->diag_all_verb_count; i++) {
        free(st->diag_all_verbs[i]);
    }
    if (st->device_rows) {
        g_ptr_array_free(st->device_rows, TRUE);
    }
    if (st->diag_rows) {
        g_ptr_array_free(st->diag_rows, TRUE);
    }
}

int main(int argc, char **argv) {
    if (oh_abi_version() != 4u) {
        fprintf(stderr, "One Click Hotspot: incompatible libhotspot_core ABI version.\n");
        return 1;
    }

    AppState state;
    memset(&state, 0, sizeof(state));
    state.device_rows = g_ptr_array_new();
    state.diag_rows = g_ptr_array_new();

    AdwApplication *app = adw_application_new(APP_ID, G_APPLICATION_DEFAULT_FLAGS);
    state.app = app;

    g_signal_connect(app, "activate", G_CALLBACK(on_activate), &state);
    g_signal_connect(app, "shutdown", G_CALLBACK(on_shutdown), &state);

    int status = g_application_run(G_APPLICATION(app), argc, argv);
    g_object_unref(app);
    return status;
}
