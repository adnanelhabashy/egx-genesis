#!/bin/sh
set -eu

if [ "$EGX_BUNDLE_ENTRY" = studio.html ]; then
    case "${EGX_ENVIRONMENT:-Production}" in
        Development|Test) ;;
        *) echo "Studio requires the Development or Test environment" >&2; exit 1 ;;
    esac
fi

# All hosts must be able to serve assets from every HTML document already delivered.
# Publish each content-hashed file atomically before nginx starts serving the new HTML.
destination="/var/lib/egx/$EGX_BUNDLE_ENTRY/assets"
mkdir -p "$destination"
for asset in /usr/share/nginx/html/assets/*; do
    [ -f "$asset" ] || continue
    target="$destination/${asset##*/}"
    [ ! -f "$target" ] || continue
    pending=$(mktemp "$destination/.publish.XXXXXX")
    trap 'rm -f "$pending"' EXIT
    cp "$asset" "$pending"
    chmod 644 "$pending"
    mv -f "$pending" "$target"
    trap - EXIT
done
