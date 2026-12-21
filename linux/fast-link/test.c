// The decisions of phonedeck-fast-link.c, without a radio. Run by test.sh.
#define FAST_LINK_TEST
#include "phonedeck-fast-link.c"
#include <stdlib.h>

static int failed;
#define CHECK(what, ok) do { bool ok_ = (ok); printf("%s %s\n", ok_ ? "ok  " : "FAIL", what); failed |= !ok_; } while (0)

static void connected(struct adapter *a, int kind, int role, int handle, int interval, int64_t now)
{
    uint8_t p[40] = { 4, EV_LE, kind == LE_CONNECTED ? 19 : 31, kind, 0, handle, 0, role };
    p[3 + (kind == LE_CONNECTED ? 12 : 24)] = interval;
    on_packet(a, p, 3 + p[2], now);
}

static void updated(struct adapter *a, int status, int handle, int interval, int64_t now)
{
    uint8_t p[] = { 4, EV_LE, 10, LE_UPDATED, status, handle, 0, interval, 0, 0, 0, 0, 0 };
    on_packet(a, p, sizeof p, now);
}

int main(void)
{
    struct adapter a = { 0 };
    connected(&a, LE_CONNECTED_ENHANCED, 1, 5, 24, 0);
    updated(&a, 0, 5, 6, 500);
    CHECK("7.5 ms while the phone reads the services: nothing to ask", !take_due(&a, 9000));
    updated(&a, 0, 5, 38, 10000);
    CHECK("47.5 ms: not at once", !take_due(&a, 11000));
    CHECK("47.5 ms: asked after 2 s", take_due(&a, 12000) && find(&a, 5)->asks == 1);
    CHECK("not again at once", !take_due(&a, 12001));
    updated(&a, 0, 5, 12, 13000);
    CHECK("15 ms granted: no more asking", !take_due(&a, 900000));
    updated(&a, 0, 5, 38, 900000);
    CHECK("slowed after a long while: asked after 2 s again", !take_due(&a, 901000) && take_due(&a, 902000));

    a = (struct adapter){ 0 };
    connected(&a, LE_CONNECTED, 1, 5, 38, 0);
    int asks = 0;
    for (int64_t t = 0; t < 7200000; t += 1000) {
        if (take_due(&a, t)) { asks++; updated(&a, 0, 5, 12, t + 100); updated(&a, 0, 5, 38, t + 200); }
    }
    CHECK("a phone that always goes back to slow is asked 5 times, then left alone", asks == 5);

    a = (struct adapter){ 0 };
    connected(&a, LE_CONNECTED, 1, 5, 38, 0);
    asks = 0;
    for (int64_t t = 0; t < 7200000; t += 1000) if (take_due(&a, t)) { asks++; updated(&a, 0x1a, 5, 0, t + 100); }
    CHECK("a phone that refuses is asked 5 times, then left alone", asks == 5);

    a = (struct adapter){ 0 };
    connected(&a, LE_CONNECTED_ENHANCED, 0, 7, 38, 0);
    updated(&a, 0, 7, 38, 10);
    CHECK("a mouse this PC connected to is never touched", !find(&a, 7) && !take_due(&a, 900000));

    add_link(&a, 9, 0, 0);
    CHECK("a phone from before the start is asked", take_due(&a, 2000));
    on_packet(&a, (uint8_t[]){ 4, EV_DISCONNECTED, 4, 0, 9, 0, 0x13 }, 7, 3000);
    CHECK("gone when the phone leaves", !find(&a, 9));

    // Every length of every event, in a buffer of exactly that size, for the address sanitizer.
    for (int event = 0; event < 256; event++)
        for (int kind = 0; kind < 48; kind++)
            for (int n = 0; n < 40; n++) {
                uint8_t *p = malloc(n + 1);
                memset(p, 0, n + 1);
                const uint8_t head[] = { 4, event, n > 3 ? n - 3 : 0, kind, 0, 1, 0, 1 };
                memcpy(p, head, n < 8 ? n : 8);
                struct adapter junk = { 0 };
                uint8_t *q = memcpy(malloc(n ? n : 1), p, n);
                on_packet(&junk, q, n, 0);
                free(q);
                free(p);
            }
    CHECK("packets of any length are read within bounds", true);

    uint8_t r[18];
    build_request(r, 0x0e01);
    CHECK("the request's bytes", !memcmp(r, (uint8_t[]){ 1, 0x13, 0x20, 14, 1, 14, 9, 0, 12, 0, 0, 0, 0xf4, 1, 0, 0, 0, 0 }, 18));
    CHECK("the kernel's structure sizes", sizeof(struct conn) == 16 && sizeof(struct hci_filter) == 16 && sizeof(struct sockaddr_hci) == 6);
    return failed;
}
