# Built by linux/build-rpm.sh, which sets app_version. NuGet packages are downloaded during the
# build, so this doesn't build in mock or Koji.
%{!?app_version: %global app_version 0}
%{!?app_shown: %global app_shown %{app_version}}
%global id io.github.beshosho.PhoneDeck
%global lib %{_libdir}/phonedeck
# .NET's files have no debug information rpm can split off, and its launchers must not be stripped.
%global debug_package %{nil}
%global __strip /bin/true
%global source_date_epoch_from_changelog 0

# systemd's own macros reach a user's services with "systemctl -M user@", which fails when GNOME
# Software does the installing (dnf5daemon, Fedora 45: "Failed to start transient service unit").
# So find the running services, and ask each one's user manager directly, as that user.
# 1: what may follow the program's path, 2: what to do with the service
%define running_services() \
for exe in /proc/[0-9]*/exe; do \
  case "$(readlink "$exe" 2>/dev/null)" in "%{lib}/phonedeck-service"%{1}) ;; *) continue ;; esac \
  uid=$(stat -c %%u "${exe%%/exe}" 2>/dev/null) && gid=$(id -g "$uid" 2>/dev/null) || continue \
  for action in daemon-reload "%{2} phonedeck.service"; do \
    timeout 20 setpriv --reuid="$uid" --regid="$gid" --clear-groups \\\
      env XDG_RUNTIME_DIR="/run/user/$uid" systemctl --user $action || : \
  done \
done \
:

Name:           phonedeck
Version:        %{app_version}
Release:        1%{?dist}
Summary:        Use this PC's keyboard, mouse and touchscreen on an Android phone
License:        MIT
URL:            https://github.com/BeShO-ShO/PhoneDeck
Source0:        %{name}.tar.gz
ExclusiveArch:  x86_64

BuildRequires:  dotnet-sdk-10.0
BuildRequires:  desktop-file-utils
BuildRequires:  libappstream-glib
BuildRequires:  systemd-rpm-macros
# The fast-link helper, and the add-on for NetworkManager, which the wireless cast add-on needs.
BuildRequires:  gcc
BuildRequires:  pkgconfig(gio-2.0)

Requires:       dotnet-runtime-10.0
Requires:       bluez
Requires:       gtk4
Requires:       libadwaita
Requires:       gstreamer1
Requires:       gstreamer1-plugins-base
# The capture device, sound and JPEG; the GPU's decoder and converter; the picture in GTK.
Requires:       gstreamer1-plugins-good
Requires:       gstreamer1-plugins-bad-free
Requires:       gstreamer1-plugin-gtk4
# pactl finds the capture device's sound input.
Requires:       pulseaudio-utils
Requires:       hicolor-icon-theme
# setpriv, for the scripts below.
Requires(preun): util-linux
Requires(posttrans): util-linux
# From RPM Fusion, so dnf skips it where that isn't set up. Fedora's own libva-intel-media-driver
# can't convert colours, and without that the viewer uses the processor instead of the GPU.
Recommends:     intel-media-driver
Provides:       bundled(nuget-GirCore) = 0.8.1
Provides:       bundled(nuget-Tmds.DBus.Protocol) = 0.95.2

%description
PhoneDeck makes the PC a Bluetooth keyboard, mouse, touchscreen and pen for an
Android phone, and shows the phone's screen through a USB capture device.
Nothing needs to be installed on the phone.

Whoever is signed in at the screen gets read access to the keyboards, mice and
touchpads, which PhoneDeck needs to forward them. Their other programs can
read them too.

PhoneDeck is based on windows-ble-hid by Abhishek Raj.

%prep
%autosetup -n %{name}

%build
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_HOME=$PWD/.dotnet-home
for project in PhoneDeck.Linux.Service PhoneDeck.Linux.App; do
  dotnet publish src/$project -c Release -r linux-x64 --self-contained false \
    -p:PublishReadyToRun=true -p:DebugType=none -p:PhoneDeckVersion=%{app_shown} \
    -o out --verbosity quiet
done
gcc %{optflags} -fPIC -shared %{build_ldflags} -o out/phonedeck-nm-p2p.so \
  linux/nm-addon/phonedeck-nm-p2p.c $(pkg-config --cflags --libs gio-2.0) -ldl
gcc %{optflags} -fPIE -pie %{build_ldflags} -o out/phonedeck-fast-link linux/fast-link/phonedeck-fast-link.c

%install
mkdir -p %{buildroot}%{lib} %{buildroot}%{_bindir}
cp -a out/. %{buildroot}%{lib}/
find %{buildroot}%{lib} -type f -exec chmod 644 {} +
chmod 755 %{buildroot}%{lib}/phonedeck %{buildroot}%{lib}/phonedeck-service %{buildroot}%{lib}/phonedeck-fast-link
# Everything in the folder but the fast-link helper, which the file list names once, with its permission:
# listed twice, which of the two counts isn't fixed, and v1.10.0 lost the permission that way.
find %{buildroot}%{lib} -mindepth 1 -maxdepth 1 ! -name phonedeck-fast-link | sed "s|^%{buildroot}||" > lib.files
ln -s ../%{_lib}/phonedeck/phonedeck %{buildroot}%{_bindir}/phonedeck
ln -s ../%{_lib}/phonedeck/phonedeck-service %{buildroot}%{_bindir}/phonedeck-service
cd linux/packaging
sed -i 's|@LIB@|%{lib}|' phonedeck.service phonedeck-fast-link.service %{id}.desktop 70-phonedeck-p2p.conf
install -Dpm644 phonedeck.service phonedeck-fast-link.service -t %{buildroot}%{_userunitdir}
install -Dpm644 70-phonedeck.preset -t %{buildroot}%{_userpresetdir}
install -Dpm644 %{id}.Service.service -t %{buildroot}%{_datadir}/dbus-1/services
install -Dpm644 70-phonedeck.rules -t %{buildroot}%{_udevrulesdir}
install -Dpm644 70-phonedeck-p2p.conf -t %{buildroot}%{_unitdir}/NetworkManager.service.d
install -Dpm644 %{id}.metainfo.xml -t %{buildroot}%{_metainfodir}
install -Dpm644 phonedeck-256.png %{buildroot}%{_datadir}/icons/hicolor/256x256/apps/%{id}.png
desktop-file-install --dir=%{buildroot}%{_datadir}/applications %{id}.desktop

%check
linux/fast-link/test.sh
appstream-util validate-relax --nonet %{buildroot}%{_metainfodir}/%{id}.metainfo.xml

%post
%systemd_user_post phonedeck.service
# The add-on for NetworkManager loads when NetworkManager next starts, usually at the next restart
# of the PC. Restarting it here would drop the network in the middle of an install.
systemctl daemon-reload >/dev/null 2>&1 || :
# Applies the rule to the keyboards that are already plugged in.
udevadm control --reload >/dev/null 2>&1 || :
udevadm trigger --subsystem-match=input --action=change >/dev/null 2>&1 || :

%preun
%systemd_user_preun phonedeck.service
if [ $1 -eq 0 ]; then
  %{running_services * stop}
fi

%postun
%systemd_user_postun phonedeck.service
systemctl daemon-reload >/dev/null 2>&1 || :

%posttrans
# After an update, "(deleted)" marks a service that still runs the old program.
%{running_services *deleted? try-restart}

%files -f lib.files
%license LICENSE linux/packaging/THIRD-PARTY-NOTICES
%doc linux/README.md
%{_bindir}/phonedeck
%{_bindir}/phonedeck-service
%dir %{lib}
# Asking the phone for a faster rate is a raw Bluetooth command. The program takes no input.
%caps(cap_net_raw=ep) %{lib}/phonedeck-fast-link
%{_userunitdir}/phonedeck.service
%{_userunitdir}/phonedeck-fast-link.service
%{_userpresetdir}/70-phonedeck.preset
%{_udevrulesdir}/70-phonedeck.rules
%dir %{_unitdir}/NetworkManager.service.d
%{_unitdir}/NetworkManager.service.d/70-phonedeck-p2p.conf
%{_datadir}/dbus-1/services/%{id}.Service.service
%{_datadir}/applications/%{id}.desktop
%{_metainfodir}/%{id}.metainfo.xml
%{_datadir}/icons/hicolor/256x256/apps/%{id}.png
