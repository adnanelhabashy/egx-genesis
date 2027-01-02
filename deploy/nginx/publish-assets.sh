#!/bin/sh
set -eu

if [ "$EGX_BUNDLE_ENTRY" = studio.html ]; then
    case "${EGX_ENVIRONMENT:-Production}" in
        Development|Test) ;;
        *) echo "Studio requires the Development or Test environment" >&2; exit 1 ;;
    esac
fi

# All hosts must be able to serve assets from every HTML document already delivered.
# Publish each content-hashed or version-named file atomically before nginx starts serving the new HTML.
destination="/var/lib/egx/$EGX_BUNDLE_ENTRY/assets"
mkdir -p "$destination"
source=/usr/share/nginx/html/assets
find "$source" -type f | while IFS= read -r asset; do
    target="$destination/${asset#"$source"/}"
    [ ! -f "$target" ] || continue
    mkdir -p "${target%/*}"
    pending=$(mktemp "$destination/.publish.XXXXXX")
    trap 'rm -f "$pending"' EXIT
    cp "$asset" "$pending"
    chmod 644 "$pending"
    mv -f "$pending" "$target"
    trap - EXIT
done
