// SPDX-License-Identifier: MIT
// Copyright (c) 2026 BeShO-ShO
//
// Loaded into NetworkManager with LD_PRELOAD (see 70-phonedeck-p2p.conf) so that the PC can be
// the group owner when a phone casts to it. NetworkManager always asks for Wi-Fi Direct GO intent
// 7, which lets the phone run the link; on the Surface Go 3's Intel card that crashes the card's
// firmware (linux/README.md, "Wireless (add-on)").
//
// It wraps GLib's g_dbus_connection_call(), which NetworkManager uses for wpa_supplicant. Before a
// Wi-Fi Direct connection it sets the connection's Wi-Fi Display IEs (wifi-p2p.wfd-ies) as
// wpa_supplicant's WFDIEs property. When those say this PC is a sink, as PhoneDeck's connection
// does, the go_intent of the P2PDevice.Connect that follows becomes 15. Anything else, a source or
// no IEs at all, leaves Connect as it is, and every other call passes through unchanged.

#define _GNU_SOURCE
#include <dlfcn.h>
#include <gio/gio.h>

#define SINK_GO_INTENT 15

typedef void (*call_fn)(GDBusConnection *, const gchar *, const gchar *, const gchar *,
                        const gchar *, GVariant *, const GVariantType *, GDBusCallFlags, gint,
                        GCancellable *, GAsyncReadyCallback, gpointer);

// Whether the last WFDIEs NetworkManager set describe a sink. NetworkManager calls from its main
// thread, but be safe.
static volatile gint sink;

// Wi-Fi Display subelements: id (1), length (2, big-endian), body. Device Information (id 0, 6
// bytes) starts with 2 bytes of flags whose low 2 bits are the device type: 0 source, 1 primary
// sink, 2 secondary sink, 3 dual-role.
static gboolean
ies_are_sink(const guint8 *ies, gsize len)
{
    gsize at = 0;

    while (at + 3 <= len) {
        guint  id     = ies[at];
        gsize  length = ((gsize) ies[at + 1] << 8) | ies[at + 2];
        guint  type;

        if (at + 3 + length > len)
            return FALSE;
        if (id == 0 && length >= 2) {
            type = ies[at + 4] & 0x3;
            return type == 1 || type == 2;
        }
        at += 3 + length;
    }
    return FALSE;
}

// Notes Properties.Set("fi.w1.wpa_supplicant1", "WFDIEs", <ay>).
static void
note_wfd_ies(const gchar *interface_name, const gchar *method_name, GVariant *parameters)
{
    GVariant   *iface, *property, *value, *inner;
    gsize       len;
    const void *bytes;

    if (g_strcmp0(interface_name, "org.freedesktop.DBus.Properties") != 0
        || g_strcmp0(method_name, "Set") != 0 || !parameters
        || !g_variant_is_of_type(parameters, G_VARIANT_TYPE("(ssv)")))
        return;
    // g_variant_get_child_value() leaves a floating reference alone; NetworkManager's call still
    // owns it.
    iface    = g_variant_get_child_value(parameters, 0);
    property = g_variant_get_child_value(parameters, 1);
    value    = g_variant_get_child_value(parameters, 2);
    if (g_strcmp0(g_variant_get_string(iface, NULL), "fi.w1.wpa_supplicant1") == 0
        && g_strcmp0(g_variant_get_string(property, NULL), "WFDIEs") == 0) {
        inner = g_variant_get_variant(value);
        if (g_variant_is_of_type(inner, G_VARIANT_TYPE_BYTESTRING)) {
            bytes = g_variant_get_fixed_array(inner, &len, 1);
            g_atomic_int_set(&sink, ies_are_sink(bytes, len));
        } else
            g_atomic_int_set(&sink, FALSE);
        g_variant_unref(inner);
    }
    g_variant_unref(iface);
    g_variant_unref(property);
    g_variant_unref(value);
}

// A floating copy of the Connect options with go_intent set to intent.
static GVariant *
with_intent(GVariant *params, int intent)
{
    GVariant       *dict = g_variant_get_child_value(params, 0);
    GVariantBuilder b;
    GVariantIter    it;
    const char     *key;
    GVariant       *value;

    g_variant_builder_init(&b, G_VARIANT_TYPE_VARDICT);
    g_variant_iter_init(&it, dict);
    while (g_variant_iter_next(&it, "{&sv}", &key, &value)) {
        if (g_strcmp0(key, "go_intent") != 0)
            g_variant_builder_add(&b, "{sv}", key, value);
        g_variant_unref(value);
    }
    g_variant_builder_add(&b, "{sv}", "go_intent", g_variant_new_int32(intent));
    g_variant_unref(dict);
    return g_variant_new("(a{sv})", &b);
}

void
g_dbus_connection_call(GDBusConnection    *connection,
                       const gchar        *bus_name,
                       const gchar        *object_path,
                       const gchar        *interface_name,
                       const gchar        *method_name,
                       GVariant           *parameters,
                       const GVariantType *reply_type,
                       GDBusCallFlags      flags,
                       gint                timeout_msec,
                       GCancellable       *cancellable,
                       GAsyncReadyCallback callback,
                       gpointer            user_data)
{
    static call_fn real;
    const int      intent = SINK_GO_INTENT;

    if (!real)
        real = (call_fn) dlsym(RTLD_NEXT, "g_dbus_connection_call");

    note_wfd_ies(interface_name, method_name, parameters);

    if (parameters && g_strcmp0(interface_name, "fi.w1.wpa_supplicant1.Interface.P2PDevice") == 0
        && g_strcmp0(method_name, "Connect") == 0
        && g_variant_is_of_type(parameters, G_VARIANT_TYPE("(a{sv})"))
        && g_atomic_int_get(&sink)) {
        GVariant *replaced;

        g_variant_ref_sink(parameters);
        replaced = with_intent(parameters, intent);
        g_variant_unref(parameters);
        parameters = replaced;
        g_message("phonedeck-nm-p2p: receiving a cast, so Wi-Fi Direct GO intent %d", intent);
    }

    real(connection, bus_name, object_path, interface_name, method_name, parameters, reply_type,
         flags, timeout_msec, cancellable, callback, user_data);
}
