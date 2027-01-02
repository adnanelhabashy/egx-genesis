#!/bin/sh
# SeaweedFS S3 identities are rendered from the environment at start, never stored in the
# repository (ADR-0039). One identity per bucket, for the buckets this store holds: a Genesis
# key cannot touch Mayan's bucket and the Mayan key cannot touch egx-attachments.
set -eu

identities=
identity() {  # identity <bucket> <access key> <secret key>
  [ -n "$2$3" ] || return 0
  if [ -z "$2" ] || [ -z "$3" ]; then
    echo "The $1 bucket needs both an access key and a secret key." >&2
    exit 1
  fi
  identities="$identities${identities:+,}
  {\"name\":\"$1\",\"credentials\":[{\"accessKey\":\"$2\",\"secretKey\":\"$3\"}],\"actions\":[\"Read:$1\",\"Write:$1\",\"List:$1\"]}"
}
identity egx-attachments "${S3_ATTACHMENTS_ACCESS_KEY:-}" "${S3_ATTACHMENTS_SECRET_KEY:-}"
identity mayan "${S3_MAYAN_ACCESS_KEY:-}" "${S3_MAYAN_SECRET_KEY:-}"
# Without an identity SeaweedFS would accept anyone.
if [ -z "$identities" ]; then
  echo "SeaweedFS needs the keys of at least one bucket." >&2
  exit 1
fi

# The S3 gateway reads this secret-bearing file; keep it private to the container.
umask 077
printf '{"identities":[%s\n]}\n' "$identities" > /tmp/s3.json
exec weed "$@"
