#!/usr/bin/env bash
# Runs only in an isolated Ubuntu 22.04 x64 packaging container. No package
# manager or distribution repository is needed on the monitored machine.
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
out=$1
mkdir -p "$out"/{tools/lib,notices,icu}
sed -i 's/^# deb-src /deb-src /' /etc/apt/sources.list
apt-get update -qq
apt-get install -y -qq --no-install-recommends yara iproute2 libicu70 patchelf unzip >/dev/null

# Bootstrap the installer on minimal hosts without requiring a package manager.
mkdir -p "$out/unpack/lib"
cp /usr/bin/unzip "$out/unpack/"
ldd /usr/bin/unzip | awk '$2 == "=>" && $3 ~ /^\// && $1 !~ /^(libc|libm)\.so/ {print $3}' |
while read -r file; do cp -L "$file" "$out/unpack/lib/"; done
patchelf --force-rpath --set-rpath '$ORIGIN/lib' "$out/unpack/unzip"
cp -L /usr/share/doc/unzip/copyright "$out/unpack/unzip.txt"

cp /usr/bin/{yara,ss} "$out/tools/"
# Keep the tools' libraries private. The OS still provides glibc and its loader.
ldd /usr/bin/yara /usr/bin/ss | awk '$2 == "=>" && $3 ~ /^\// {print $3}' | sort -u |
while read -r file; do
    case "$(basename "$file")" in
        libc.so.*|libm.so.*|libpthread.so.*|librt.so.*|libdl.so.*) continue ;;
    esac
    cp -L "$file" "$out/tools/lib/"
done
for tool in "$out"/tools/{yara,ss}; do
    patchelf --force-rpath --set-rpath '$ORIGIN/lib' "$tool"
done
cp -L /usr/lib/x86_64-linux-gnu/libicu{data,uc,i18n}.so.70 "$out/icu/"

for package in yara libyara8 iproute2 libicu70 libssl3 libmagic1 libjansson4 liblzma5 libbz2-1.0 zlib1g \
    libselinux1 libmnl0 libbsd0 libcap2 libpcre2-8-0 libmd0; do
    cp -L "/usr/share/doc/$package/copyright" "$out/notices/$package.txt"
    dpkg-query -W "$package" >> "$out/notices/versions.txt"
done
cp /usr/share/common-licenses/{GPL-2,LGPL-2.1} "$out/notices/"
if [[ $2 == release ]]; then
    install -d -o _apt /tmp/sources
    cd /tmp/sources
    for package in iproute2 libmnl0 libcap2; do
        apt-get source --download-only -qq "$(dpkg-query -W -f='${source:Package}=${source:Version}' "$package")"
    done
    cp "$0" .
    tar czf "$out/linux-tools-source.tar.gz" .
fi
