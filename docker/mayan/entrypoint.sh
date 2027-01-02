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

# T7 overlay (ADR-0059): copied to a writable path and its Arabic catalog compiled before
# Mayan initialises, so initial_setup/perform_upgrade collect its static files and Django
# loads its templates and translations. PYTHONPATH and MAYAN_COMMON_EXTRA_APPS_PRE come from
# the container environment (runuser resets exported variables).
if [ ! -d /opt/egx-overlay-src/egx_mayan_overlay ]; then
  echo "Mayan overlay source is missing; mount docker/mayan/overlay at /opt/egx-overlay-src." >&2
  exit 1
fi
rm -rf /opt/egx-overlay
cp -r /opt/egx-overlay-src /opt/egx-overlay
chmod -R a+rX /opt/egx-overlay
/opt/mayan-edms/bin/python /opt/egx-overlay/compile_mo.py \
  /opt/egx-overlay/egx_mayan_overlay/locale/ar/LC_MESSAGES/django.po \
  /opt/egx-overlay/egx_mayan_overlay/locale/ar/LC_MESSAGES/django.mo
rm -rf /opt/egx-overlay/egx_mayan_overlay/__pycache__
# Collect the overlay's local static assets into Mayan's STATIC_ROOT (WhiteNoise manifest).
runuser --user mayan -- /opt/mayan-edms/bin/mayan-edms.py appearance_prepare_static --noinput --verbosity 0
exec /usr/local/bin/entrypoint.sh "$@"
