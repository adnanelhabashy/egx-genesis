#!/bin/sh
# Mayan refuses to boot without an explicit, operator-supplied admin password, so the image
# never creates an auto-generated bootstrap admin password that could stay usable.
set -eu
if [ -z "${MAYAN_ADMIN_PASSWORD:-}" ]; then
  echo "MAYAN_ADMIN_PASSWORD must be set (from the secret provider); Mayan will not auto-generate one." >&2
  exit 1
fi
if [ "${#MAYAN_ADMIN_PASSWORD}" -lt 12 ]; then
  echo "MAYAN_ADMIN_PASSWORD must be at least 12 characters." >&2
  exit 1
fi
export MAYAN_AUTOADMIN_PASSWORD="${MAYAN_ADMIN_PASSWORD}"

# Pinned tessdata_best Arabic model staged by docker/mayan/fetch-models.sh (SHA-256 checked).
if [ ! -s /opt/egx-models/ara.traineddata ]; then
  echo "Staged Arabic OCR model is missing; run docker/mayan/fetch-models.sh first." >&2
  exit 1
fi
cp /opt/egx-models/ara.traineddata /usr/share/tesseract-ocr/5/tessdata/ara.traineddata
chmod 0644 /usr/share/tesseract-ocr/5/tessdata/ara.traineddata
exec /usr/local/bin/entrypoint.sh "$@"
