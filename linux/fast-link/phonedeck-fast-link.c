// Asks the phone for a short Bluetooth LE connection interval, as the Windows version does with
// ThroughputOptimized. The phone collects mouse movements once per interval: left alone, a Galaxy
// S26 Ultra settles on 47.5 ms a few seconds after it connects, and grants 15 ms when asked
// (2026-12-21).
//
// BlueZ has no call for this, and the kernel wants CAP_NET_RAW for the HCI command, so this is a
// program of its own with that file capability. phonedeck-service keeps NoNewPrivileges. It takes
// no input, sends that one command, and only on LE links a phone opened to this PC: where this PC
// is the central (a Bluetooth mouse, say) it changes nothing. It receives link events only, never
// what is typed.
#include <errno.h>
#include <linux/capability.h>
#include <poll.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>

// From BlueZ's hci.h, so that its headers aren't needed to build.
#define BTPROTO_HCI 1
#define SOL_HCI 0
#define HCI_FILTER 2
#define HCIGETDEVLIST _IOR('H', 210, int)
#define HCIGETCONNLIST _IOR('H', 212, int)
#define LE_LINK 0x80
#define CONNECTED 1
#define EV_DISCONNECTED 0x05
#define EV_COMMAND_STATUS 0x0f
#define EV_LE 0x3e
#define LE_CONNECTED 0x01
#define LE_UPDATED 0x03
#define LE_CONNECTED_ENHANCED 0x0a
#define LE_CONNECTED_ENHANCED_V2 0x29
#define LE_CONNECTION_UPDATE 0x2013

struct sockaddr_hci { sa_family_t family; uint16_t dev, channel; };
struct hci_filter { uint32_t types, events[2]; uint16_t opcode; };
struct dev_list { uint16_t count; struct { uint16_t id; uint32_t opt; } dev[16]; };
struct conn { uint16_t handle; uint8_t address[6], type, out; uint16_t state; uint32_t mode; };
struct conn_list { uint16_t dev, count; struct conn conn[16]; };

enum { MIN_INTERVAL = 9, MAX_INTERVAL = 12, SUPERVISION = 500 }; // 11.25 ms, 15 ms, 5 s
enum { ADAPTERS = 4, LINKS = 8, ASKS = 5 };

// The phone uses 7.5 ms while it reads the services, then its own choice: wait for that. A phone
// that keeps choosing otherwise is asked ever less often, then left alone.
static const int64_t wait_ms[ASKS] = { 2000, 20000, 60000, 300000, 300000 };
static const int64_t held_ms = 60000; // granted for this long: a later change is a new matter

struct link { bool used; uint16_t handle; int asks; int64_t due, fast_since; };
struct adapter { int fd; uint16_t dev; struct link links[LINKS]; };

static unsigned le16(const uint8_t *p) { return p[0] | p[1] << 8; }

static struct link *find(struct adapter *a, unsigned handle)
{
    for (int i = 0; i < LINKS; i++)
        if (a->links[i].used && a->links[i].handle == handle) return &a->links[i];
    return NULL;
}

/// interval: in 1.25 ms units, 0 when not known.
static void note_interval(struct link *l, unsigned interval, int64_t now)
{
    if (interval) printf("[link] the phone checks in every %.2f ms\n", interval * 1.25);
    if (interval && interval <= MAX_INTERVAL) {
        l->due = 0;
        if (!l->fast_since) l->fast_since = now;
        return;
    }
    if (l->fast_since && now - l->fast_since >= held_ms) l->asks = 0;
    l->fast_since = 0;
    if (!l->due && l->asks < ASKS) l->due = now + wait_ms[l->asks];
}

static void add_link(struct adapter *a, unsigned handle, unsigned interval, int64_t now)
{
    struct link *l = find(a, handle);
    for (int i = 0; !l && i < LINKS; i++)
        if (!a->links[i].used) l = &a->links[i];
    if (!l) return;
    *l = (struct link){ .used = true, .handle = handle };
    note_interval(l, interval, now);
}

/// One HCI packet from the socket: the type (4), the event, its length, its parameters.
static void on_packet(struct adapter *a, const uint8_t *p, size_t n, int64_t now)
{
    if (n < 3 || p[0] != 4 || n < 3u + p[2]) return;
    const uint8_t *e = p + 3;
    size_t len = p[2];
    struct link *l;
    if (p[1] == EV_DISCONNECTED && len >= 4) {
        if (e[0] == 0 && (l = find(a, le16(e + 1)))) l->used = false;
    } else if (p[1] == EV_COMMAND_STATUS && len >= 4) {
        if (le16(e + 2) == LE_CONNECTION_UPDATE && e[0]) printf("[link] the adapter refused the faster rate (0x%02x)\n", e[0]);
    } else if (p[1] == EV_LE && len >= 1) {
        bool enhanced = e[0] == LE_CONNECTED_ENHANCED || e[0] == LE_CONNECTED_ENHANCED_V2;
        size_t at = enhanced ? 24 : 12; // where the interval is; the enhanced one has two more addresses
        if ((e[0] == LE_CONNECTED || enhanced) && len >= at + 2) {
            if (e[1] == 0 && e[4] == 1) add_link(a, le16(e + 2), le16(e + at), now); // this PC is the peripheral
        } else if (e[0] == LE_UPDATED && len >= 6 && (l = find(a, le16(e + 2)))) {
            if (e[1]) printf("[link] the phone refused the faster rate (0x%02x)\n", e[1]);
            else note_interval(l, le16(e + 4), now);
        }
    }
}

/// The next link to ask for, which counts as asked. Null if none is due.
static struct link *take_due(struct adapter *a, int64_t now)
{
    for (int i = 0; i < LINKS; i++) {
        struct link *l = &a->links[i];
        if (!l->used || !l->due || l->due > now) continue;
        l->asks++;
        l->due = l->asks < ASKS ? now + wait_ms[l->asks] : 0;
        return l;
    }
    return NULL;
}

static void build_request(uint8_t out[18], unsigned handle)
{
    const unsigned v[] = { handle, MIN_INTERVAL, MAX_INTERVAL, 0, SUPERVISION, 0, 0 };
    out[0] = 1; // a command
    out[1] = LE_CONNECTION_UPDATE & 0xff;
    out[2] = LE_CONNECTION_UPDATE >> 8;
    out[3] = 14;
    for (int i = 0; i < 7; i++) {
        out[4 + 2 * i] = v[i] & 0xff;
        out[5 + 2 * i] = v[i] >> 8;
    }
}

#ifndef FAST_LINK_TEST
static int64_t now_ms(void)
{
    struct timespec t;
    clock_gettime(CLOCK_BOOTTIME, &t);
    return t.tv_sec * 1000LL + t.tv_nsec / 1000000;
}

static bool allowed(void)
{
    struct __user_cap_header_struct h = { .version = _LINUX_CAPABILITY_VERSION_3 };
    struct __user_cap_data_struct d[2] = { 0 };
    return syscall(SYS_capget, &h, d) == 0 && (d[0].effective & (1u << CAP_NET_RAW));
}

static int open_adapter(uint16_t dev)
{
    int fd = socket(AF_BLUETOOTH, SOCK_RAW | SOCK_CLOEXEC | SOCK_NONBLOCK, BTPROTO_HCI);
    if (fd < 0) return -1;
    struct hci_filter f = { .types = 1u << 4,
                            .events = { 1u << EV_DISCONNECTED | 1u << EV_COMMAND_STATUS, 1u << (EV_LE - 32) } };
    struct sockaddr_hci address = { .family = AF_BLUETOOTH, .dev = dev };
    if (setsockopt(fd, SOL_HCI, HCI_FILTER, &f, sizeof f) || bind(fd, (struct sockaddr *)&address, sizeof address)) {
        close(fd);
        return -1;
    }
    return fd;
}

/// Finds new adapters, and links whose events were missed: those from before this started.
static int scan(struct adapter *adapters, int64_t now)
{
    int open = 0;
    struct dev_list devices = { .count = 16 };
    int probe = socket(AF_BLUETOOTH, SOCK_RAW | SOCK_CLOEXEC, BTPROTO_HCI);
    if (probe < 0) return 0;
    if (ioctl(probe, HCIGETDEVLIST, &devices)) devices.count = 0;
    for (int d = 0; d < devices.count; d++) {
        struct adapter *a = NULL;
        for (int i = 0; i < ADAPTERS; i++)
            if (adapters[i].fd >= 0 && adapters[i].dev == devices.dev[d].id) a = &adapters[i];
        for (int i = 0; !a && i < ADAPTERS; i++) {
            if (adapters[i].fd >= 0) continue;
            int fd = open_adapter(devices.dev[d].id);
            if (fd < 0) break;
            a = &adapters[i];
            *a = (struct adapter){ .fd = fd, .dev = devices.dev[d].id };
        }
    }
    for (int i = 0; i < ADAPTERS; i++) {
        struct adapter *a = &adapters[i];
        if (a->fd < 0) continue;
        open++;
        struct conn_list list = { .dev = a->dev, .count = 16 };
        if (ioctl(probe, HCIGETCONNLIST, &list)) continue;
        for (int l = 0; l < LINKS; l++) {
            bool there = false;
            for (int c = 0; c < list.count; c++) there |= list.conn[c].handle == a->links[l].handle;
            if (!there) a->links[l].used = false;
        }
        for (int c = 0; c < list.count; c++) {
            struct conn *k = &list.conn[c];
            if (k->type == LE_LINK && !k->out && k->state == CONNECTED && !find(a, k->handle)) add_link(a, k->handle, 0, now);
        }
    }
    close(probe);
    return open;
}

int main(void)
{
    setvbuf(stdout, NULL, _IOLBF, 0);
    if (!allowed()) {
        printf("[link] not allowed to ask for a faster Bluetooth rate; the RPM sets that up\n");
        return 77;
    }
    struct adapter adapters[ADAPTERS];
    for (int i = 0; i < ADAPTERS; i++) adapters[i] = (struct adapter){ .fd = -1 };
    int64_t next_scan = 0;
    for (;;) {
        int64_t now = now_ms();
        if (now >= next_scan) next_scan = now + (scan(adapters, now) ? 60000 : 5000);

        int64_t wake = next_scan;
        struct pollfd fds[ADAPTERS];
        for (int i = 0; i < ADAPTERS; i++) {
            struct adapter *a = &adapters[i];
            struct link *l;
            while (a->fd >= 0 && (l = take_due(a, now))) {
                uint8_t request[18];
                build_request(request, l->handle);
                if (write(a->fd, request, sizeof request) < 0) printf("[link] could not ask for a faster rate: %s\n", strerror(errno));
                else printf("[link] asked the phone for 11.25 to 15 ms\n");
            }
            for (int k = 0; k < LINKS; k++)
                if (a->links[k].used && a->links[k].due && a->links[k].due < wake) wake = a->links[k].due;
            fds[i] = (struct pollfd){ .fd = a->fd, .events = POLLIN };
        }
        if (poll(fds, ADAPTERS, wake > now ? (int)(wake - now) : 0) <= 0) continue;
        now = now_ms();
        for (int i = 0; i < ADAPTERS; i++) {
            if (!fds[i].revents) continue;
            uint8_t packet[260];
            ssize_t n = read(adapters[i].fd, packet, sizeof packet);
            if (n > 0) on_packet(&adapters[i], packet, n, now);
            else if (n == 0 || (errno != EAGAIN && errno != EINTR)) { // the adapter is gone, as after some sleeps
                close(adapters[i].fd);
                adapters[i] = (struct adapter){ .fd = -1 };
                next_scan = now + 1000;
            }
        }
    }
}
#endif
