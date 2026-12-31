#!/bin/sh
# SeaweedFS S3 identities are rendered from the environment at start, never stored in the
# repository (ADR-0039). Two identities, one per bucket: a Genesis key cannot touch Mayan's
# bucket and the Mayan key cannot touch egx-attachments.
set -eu
: "${S3_ATTACHMENTS_ACCESS_KEY:?S3_ATTACHMENTS_ACCESS_KEY is required}"
: "${S3_ATTACHMENTS_SECRET_KEY:?S3_ATTACHMENTS_SECRET_KEY is required}"
: "${S3_MAYAN_ACCESS_KEY:?S3_MAYAN_ACCESS_KEY is required}"
: "${S3_MAYAN_SECRET_KEY:?S3_MAYAN_SECRET_KEY is required}"
: "${S3_ATTACHMENTS_BUCKET:=egx-attachments}"
: "${S3_MAYAN_BUCKET:=mayan}"

cat > /tmp/s3.json <<EOF
{"identities":[
  {"name":"egx-attachments","credentials":[{"accessKey":"${S3_ATTACHMENTS_ACCESS_KEY}","secretKey":"${S3_ATTACHMENTS_SECRET_KEY}"}],"actions":["Read:${S3_ATTACHMENTS_BUCKET}","Write:${S3_ATTACHMENTS_BUCKET}","List:${S3_ATTACHMENTS_BUCKET}"]},
  {"name":"mayan","credentials":[{"accessKey":"${S3_MAYAN_ACCESS_KEY}","secretKey":"${S3_MAYAN_SECRET_KEY}"}],"actions":["Read:${S3_MAYAN_BUCKET}","Write:${S3_MAYAN_BUCKET}","List:${S3_MAYAN_BUCKET}"]}
]}
EOF
# The S3 gateway reads this secret-bearing file; keep it private to the container.
chmod 600 /tmp/s3.json
exec weed "$@"
