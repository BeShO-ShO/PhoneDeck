// SPDX-License-Identifier: MIT
// For test.sh: does what NetworkManager does before a Wi-Fi Direct connection (sets WFDIEs, then
// calls P2PDevice.Connect), plus an unrelated call with the same options, to a path nobody serves.
// The calls fail; test.sh reads what went out on the bus.
//   test-send [IES-HEX|-]...   each argument sets WFDIEs first ("-" for an empty array)
#include <gio/gio.h>

static void
done(GObject *o, GAsyncResult *r, gpointer loop)
{
    g_main_loop_quit(loop);
}

static void
call(GDBusConnection *c, GMainLoop *loop, const char *iface, const char *method, GVariant *args)
{
    g_dbus_connection_call(c, "org.freedesktop.DBus", "/test", iface, method, args, NULL, 0, 2000,
                           NULL, done, loop);
    g_main_loop_run(loop);
}

static GVariant *
options(void)
{
    GVariantBuilder b;

    g_variant_builder_init(&b, G_VARIANT_TYPE_VARDICT);
    g_variant_builder_add(&b, "{sv}", "wps_method", g_variant_new_string("pbc"));
    g_variant_builder_add(&b, "{sv}", "go_intent", g_variant_new_int32(7));
    return g_variant_new("(a{sv})", &b);
}

int
main(int argc, char **argv)
{
    GDBusConnection *c    = g_bus_get_sync(G_BUS_TYPE_SESSION, NULL, NULL);
    GMainLoop       *loop = g_main_loop_new(NULL, FALSE);

    for (int i = 1; i < argc; i++) {
        gsize   len   = 0;
        guint8 *bytes = g_new0(guint8, strlen(argv[i]) / 2 + 1);

        for (const char *h = argv[i]; h[0] && h[1] && argv[i][0] != '-'; h += 2)
            bytes[len++] = (guint8) g_ascii_strtoull((char[]) {h[0], h[1], 0}, NULL, 16);
        call(c, loop, "org.freedesktop.DBus.Properties", "Set",
             g_variant_new("(ssv)", "fi.w1.wpa_supplicant1", "WFDIEs",
                           g_variant_new_fixed_array(G_VARIANT_TYPE_BYTE, bytes, len, 1)));
        g_free(bytes);
    }
    call(c, loop, "fi.w1.wpa_supplicant1.Interface.P2PDevice", "Connect", options());
    call(c, loop, "fi.w1.wpa_supplicant1.Interface", "Scan", options());
    return 0;
}
