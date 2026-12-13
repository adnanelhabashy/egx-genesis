# The database host: PostgreSQL 19 with pgBackRest 2.60.1 (ADR-0044, ADR-0033, issue #228).
# Build context: the repository root, like the other images. Production pulls the built image
# from Harbor; the tarball is fetched here so the build itself needs no host installed package.
FROM postgres:19-alpine@sha256:cac45fb483caee3668946088a1c0532db89d5285c28dbfeac889b4068296e06f

ARG PGBACKREST_VERSION=2.60.1
# SHA-256 of the release tarball: a changed source fails the build.
ARG PGBACKREST_SHA256=9a8aaf770e5e57c18426d5c2fa34e749db1ecb2d56979bf064550d5493a2df55

RUN apk add --no-cache --virtual .build build-base meson ninja python3 py3-yaml perl-dev \
        libxml2-dev openssl-dev lz4-dev zstd-dev bzip2-dev curl curl-dev libpq-dev \
 && curl -fsSL "https://github.com/pgbackrest/pgbackrest/archive/refs/tags/release/${PGBACKREST_VERSION}.tar.gz" \
        -o /tmp/pgbackrest.tar.gz \
 && echo "${PGBACKREST_SHA256}  /tmp/pgbackrest.tar.gz" | sha256sum -c - \
 && cd /tmp && tar xzf pgbackrest.tar.gz && cd "pgbackrest-release-${PGBACKREST_VERSION}" \
 && meson setup build --prefix=/usr --buildtype=release -Dlibssh2=disabled -Dlibzstd=enabled \
 && ninja -C build install \
 && cd / && rm -rf /tmp/pgbackrest* && apk del .build \
 && apk add --no-cache perl libxml2 lz4-libs zstd-libs bzip2 openssl \
 && mkdir -p /var/lib/pgbackrest /mnt/backup-offsite/pgbackrest /var/log/pgbackrest \
        /var/spool/pgbackrest \
 && chown postgres:postgres /var/lib/pgbackrest /mnt/backup-offsite/pgbackrest \
        /var/log/pgbackrest /var/spool/pgbackrest

# pgBackRest is used by archive_command, the backup schedule and the restore drill; a missing
# configuration would otherwise fail the first WAL push silently.
RUN pgbackrest version
