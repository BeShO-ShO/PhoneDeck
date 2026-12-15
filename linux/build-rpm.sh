#!/usr/bin/env bash
# Builds an RPM of the committed code into artifacts/.
#
#   linux/build-rpm.sh           version from git: the last tag, plus the commit if it isn't tagged
#   linux/build-rpm.sh v1.8.0    that version
#
# Needs: sudo dnf install git rpm-build dotnet-sdk-10.0 desktop-file-utils libappstream-glib \
#            systemd-rpm-macros
set -euo pipefail

cd "$(dirname "$0")/.."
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
rpmbuild -bb --define "_topdir $work" --define "app_version $version" linux/packaging/phonedeck.spec
cp -v "$work"/RPMS/x86_64/*.rpm artifacts/
