"""Publish the desktop agent's icon on the user's StatusNotifierWatcher."""
import sys

import gi

gi.require_version("GdkPixbuf", "2.0")
from gi.repository import GdkPixbuf, Gio, GLib

try:
    gi.require_version("GioUnix", "2.0")
    from gi.repository import GioUnix
except (ImportError, ValueError):
    GioUnix = Gio

PATH = "/StatusNotifierItem"
INTERFACE = "org.kde.StatusNotifierItem"
WATCHER = "org.kde.StatusNotifierWatcher"
ICON = sys.argv[1]
MENU_PATH = "/Menu"
XML = f"""
<node><interface name="{INTERFACE}">
  <method name="Activate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
  <signal name="NewToolTip"/>
  <property name="Category" type="s" access="read"/>
  <property name="Id" type="s" access="read"/>
  <property name="Title" type="s" access="read"/>
  <property name="Status" type="s" access="read"/>
  <property name="IconPixmap" type="a(iiay)" access="read"/>
  <property name="ItemIsMenu" type="b" access="read"/>
  <property name="Menu" type="o" access="read"/>
  <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
</interface></node>
"""

loop = GLib.MainLoop()
bus = Gio.bus_get_sync(Gio.BusType.SESSION)
state = "Kernel disconnected"


def get_property(_bus, _sender, _path, _interface, name):
    return property_variant(name)


def property_variant(name):
    kind, value = properties[name] if name != "ToolTip" else ("(sa(iiay)ss)", ("", [], "Cortana", state))
    return GLib.Variant(kind, value)


def load_icon(path):
    icon = GdkPixbuf.Pixbuf.new_from_file_at_scale(path, 32, 32, True)
    if not icon.get_has_alpha():
        icon = icon.add_alpha(False, 0, 0, 0)
    width, height = icon.get_width(), icon.get_height()
    rgba, stride = icon.get_pixels(), icon.get_rowstride()
    argb = bytes(rgba[y * stride + x * 4 + channel]
                 for y in range(height) for x in range(width) for channel in (3, 0, 1, 2))
    return [(width, height, argb)]


properties = {
    "Category": ("s", "ApplicationStatus"),
    "Id": ("s", "cortana"),
    "Title": ("s", "Cortana"),
    "Status": ("s", "Active"),
    "IconPixmap": ("a(iiay)", load_icon(ICON)),
    "ItemIsMenu": ("b", False),
}


def activate(_bus, _sender, _path, _interface, _method, _args, invocation):
    launcher = GioUnix.DesktopAppInfo.new("cortana.desktop")
    if launcher is None:
        invocation.return_dbus_error("org.kde.StatusNotifierItem.OpenFailed", "cortana.desktop is unavailable")
        return
    try:
        launcher.launch([], None)
        invocation.return_value(None)
    except GLib.Error as error:
        invocation.return_dbus_error("org.kde.StatusNotifierItem.OpenFailed", str(error))


def create_menu():
    try:
        gi.require_version("Dbusmenu", "0.4")
        from gi.repository import Dbusmenu
    except (ImportError, ValueError):
        print("Tray controls require libdbusmenu-glib.", file=sys.stderr)
        return None

    root = Dbusmenu.Menuitem.new_with_id(0)
    for item_id, label in enumerate(("Lamp", "Sleep"), 1):
        item = Dbusmenu.Menuitem.new_with_id(item_id)
        item.property_set(Dbusmenu.MENUITEM_PROP_LABEL, label)
        item.connect("item-activated", lambda _item, _at, control=label: print(control.lower(), flush=True))
        root.child_append(item)

    server = Dbusmenu.Server.new(MENU_PATH)
    server.set_root(root)
    return server


def register(connection, _name, _owner):
    connection.call(WATCHER, "/StatusNotifierWatcher", WATCHER, "RegisterStatusNotifierItem",
                    GLib.Variant("(s)", (PATH,)), None, Gio.DBusCallFlags.NONE, 3000, None)


def update_status(stdin, _condition):
    global state
    line = stdin.readline()
    if not line:
        loop.quit()
        return GLib.SOURCE_REMOVE
    next_state = "Kernel connected" if line.strip() == "online" else "Kernel disconnected"
    if next_state != state:
        state = next_state
        bus.emit_signal(None, PATH, INTERFACE, "NewToolTip", None)
        bus.emit_signal(None, PATH, "org.freedesktop.DBus.Properties", "PropertiesChanged",
                        GLib.Variant("(sa{sv}as)", (INTERFACE, {"ToolTip": property_variant("ToolTip")}, [])))
    return GLib.SOURCE_CONTINUE


menu = create_menu()
properties["Menu"] = ("o", MENU_PATH if menu is not None else "/")

item = Gio.DBusNodeInfo.new_for_xml(XML).interfaces[0]
bus.register_object(PATH, item, activate, get_property, None)
Gio.bus_watch_name_on_connection(bus, WATCHER, Gio.BusNameWatcherFlags.NONE, register, None)
GLib.io_add_watch(sys.stdin, GLib.PRIORITY_DEFAULT, GLib.IO_IN | GLib.IO_HUP, update_status)
loop.run()
