#!/usr/bin/env bash
# hdiutil attach, tried again after a short wait: on the macOS runners it sometimes fails with
# "Resource temporarily unavailable" while another process still holds a lock on the image just made or
# downloaded. That lock can outlast every wait (2027-01-01: five tries in 75 s, twice), so after the first
# failure a fresh copy is attached: the same bytes, and nobody has locked it.
# Usage: scripts/hdiutil-attach.sh <dmg> <mountpoint>
set -euo pipefail
dmg=$1
mount=$2
image=$dmg
wait=5
for try in 1 2 3 4 5; do
	if hdiutil attach "$image" -readonly -nobrowse -mountpoint "$mount"; then exit 0; fi
	# Who holds it, for the next time this is looked into
	lsof -- "$image" || true
	[ "$try" -lt 5 ] || break
	echo "::warning::hdiutil attach failed (try $try of 5), trying a copy of the image in ${wait}s"
	sleep "$wait"
	wait=$((wait * 2))
	# Not next to the image: what is there gets published
	image=$(mktemp -d)/$(basename "$dmg")
	cp "$dmg" "$image"
done
echo "::error::hdiutil attach $dmg failed 5 times"
exit 1
