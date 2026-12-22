#!/usr/bin/env bash
# Builds an RPM of the committed code into artifacts/.
#
#   linux/build-rpm.sh           version from git: the last tag, plus the commit if it isn't tagged
#   linux/build-rpm.sh v1.8.0    that version
#
# Needs: sudo dnf install git rpm-build dotnet-sdk-10.0 desktop-file-utils libappstream-glib \
#            systemd-rpm-macros gcc glib2-devel
set -euo pipefail

cd "$(dirname "$0")/.."
# What the app shows, such as v1.8.0-3-gc0636cc. The package's own version can't take that form.
if [ $# -gt 0 ]; then shown=$1
else shown=$(git describe --tags --match 'v[0-9]*' 2>/dev/null || git rev-parse --short=7 HEAD)
fi

if [ $# -gt 0 ]; then version=${1#v}
elif tag=$(git describe --tags --exact-match 2>/dev/null); then version=${tag#v}
else
  # ^ sorts after the last release and before the next one.
  tag=$(git describe --tags --abbrev=0 2>/dev/null || echo v0)
  version="${tag#v}^$(git log -1 --format=%cd --date=format:%Y%m%d%H%M)git$(git rev-parse --short=7 HEAD)"
fi
version=${version//-/\~} # 1.8.0-beta1 comes before 1.8.0

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/SOURCES" artifacts
git archive --format=tar.gz --prefix=phonedeck/ -o "$work/SOURCES/phonedeck.tar.gz" HEAD
rpmbuild -bb --define "_topdir $work" --define "app_version $version" --define "app_shown $shown" \
  linux/packaging/phonedeck.spec
cp -v "$work"/RPMS/x86_64/*.rpm artifacts/
# Without its permission the helper can't ask the phone for a faster rate (v1.10.0).
for rpm in "$work"/RPMS/x86_64/*.rpm; do
  rpm -qp --filecaps "$rpm" | grep -q 'phonedeck-fast-link[[:space:]]*cap_net_raw=ep' \
    || { echo "$rpm: phonedeck-fast-link lacks cap_net_raw" >&2; exit 1; }
done
