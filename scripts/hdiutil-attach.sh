#!/usr/bin/env bash
# hdiutil attach, tried again after a short wait: on the macOS runners it sometimes fails with
# "Resource temporarily unavailable" while the system is still busy with the image just made or
# downloaded. Usage: scripts/hdiutil-attach.sh <dmg> <mountpoint>
set -euo pipefail
dmg=$1
mount=$2
wait=5
for try in 1 2 3 4 5; do
	hdiutil attach "$dmg" -readonly -nobrowse -mountpoint "$mount" && exit 0
	[ "$try" -lt 5 ] || break
	echo "::warning::hdiutil attach failed (try $try of 5), trying again in ${wait}s"
	sleep "$wait"
	wait=$((wait * 2))
done
echo "::error::hdiutil attach $dmg failed 5 times"
exit 1
