#!/bin/sh
# Stage the pinned Arabic tessdata_best model for the Mayan overlay. Run once at setup/build
# on a machine with access; runtime stays offline. The file is gitignored (binary).
set -eu
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$here/models"
url="https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/ara.traineddata"
sha="ab9d157d8e38ca00e7e39c7d5363a5239e053f5b0dbdb3167dde9d8124335896"
target="$here/models/ara.traineddata"
if [ -f "$target" ] && [ "$(sha256sum "$target" | cut -d' ' -f1)" = "$sha" ]; then
  echo "Already staged: $target"
  exit 0
fi
curl --fail --location --proto '=https' --tlsv1.2 --output "$target.tmp" "$url"
actual=$(sha256sum "$target.tmp" | cut -d' ' -f1)
if [ "$actual" != "$sha" ]; then
  rm -f "$target.tmp"
  echo "SHA-256 mismatch for ara.traineddata: got $actual, expected $sha" >&2
  exit 1
fi
mv "$target.tmp" "$target"
echo "Staged $target ($sha)"
