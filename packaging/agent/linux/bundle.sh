#!/usr/bin/env bash
set -Eeuo pipefail

if (( $# < 4 || $# > 5 )) || [[ -n ${5:-} && $5 != -compat ]]; then
    printf '%s\n' 'Usage: bundle.sh <agent-publish-dir> <updater-publish-dir> <output-dir> <unpack-dir> [-compat]' >&2
    exit 2
fi
fail() { printf '%s\n' "$1" >&2; exit 1; }
agent=$(cd -- "$1" && pwd -P)
updater=$(cd -- "$2" && pwd -P)
for file in "$agent/tools/yara" "$agent/tools/ss" "$agent/libicuuc.so.70" "$updater/libicuuc.so.70" \
    "$agent/Vigiloom.Agent" "$agent/Vigiloom.Agent.dll" "$agent/libcoreclr.so" "$agent/libhostfxr.so" \
    "$updater/Vigiloom.Updater" "$updater/Vigiloom.Updater.dll" "$updater/libcoreclr.so" "$updater/libhostfxr.so"; do
    [[ -f $file && ! -L $file ]] || fail 'Self-contained Linux Agent and Updater publications are required.'
done
[[ -z $(find "$agent" "$updater" -type l -print -quit) ]] || fail 'Published application directories cannot contain symbolic links.'
mkdir -p -- "$3"
output=$(cd -- "$3" && pwd -P)
case "$output/" in "$agent/"*|"$updater/"*) fail 'The output directory must be outside the published applications.' ;; esac
[[ -x $4/unzip ]] || fail 'The offline unzip tool is required.'
artifact="$output/vigiloom-agent-linux-x64${5:-}.tar.gz"
( set -o noclobber; : > "$artifact" ) 2>/dev/null || fail 'The output archive already exists.'
stage=
complete=0
cleanup() {
    if [[ -n $stage ]]; then rm -rf -- "$stage"; fi
    if (( ! complete )); then rm -f -- "$artifact"; fi
}
trap cleanup EXIT
stage=$(mktemp -d "$output/.vigiloom-linux-bundle.XXXXXXXX")
source_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
python3 "$source_dir/../../../tools/agent-release/package.py" --publish-directory "$agent" --updater-directory "$updater" --output-directory "$stage" --rid "linux-x64${5:-}"
cp -a -- "$4" "$stage/unpack"
cp -- "$source_dir/unpack.sh" "$source_dir/install.sh" "$source_dir/install-dependencies.sh" "$source_dir/remove.sh" "$source_dir/restore.sh" "$source_dir/change-server.sh" "$source_dir/repair-updater.sh" "$source_dir/vigiloom-agent.service" "$source_dir/vigiloom-updater.service" "$stage/"
chmod 0755 "$stage/install.sh" "$stage/remove.sh" "$stage/restore.sh" "$stage/change-server.sh" "$stage/repair-updater.sh" "$stage/unpack/unzip"
tar -C "$stage" -cf - . | gzip -1 > "$artifact"
complete=1
printf 'Created %s\n' "$artifact"
