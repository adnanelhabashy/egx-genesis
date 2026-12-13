#!/bin/sh
# Starts one database host's etcd member and then Patroni in the foreground (issue #227).
set -eu

node=${PATRONI_NAME:?PATRONI_NAME is required}
app_subnet=${APP_SUBNET:-10.0.0.0/24}
db_subnet=${DB_SUBNET:-10.0.1.0/24}

# Patroni 4 does not expand env: in YAML, so quote-escape the secrets into the private config.
esc() { printf '%s' "$1" | sed 's/[&/\]/\\&/g'; }
sq() { printf '%s' "$1" | sed "s/'/''/g"; }
sed -e "s/^name: pg-1$/name: $node/" \
    -e "s/pg-1:8008/$node:8008/" \
    -e "s/pg-1:5432/$node:5432/" \
    -e "s#10.0.0.0/24#$app_subnet#" \
    -e "s#10.0.1.0/24#$db_subnet#" \
    -e "s/password: env:POSTGRES_PASSWORD/password: '$(esc "$(sq "$POSTGRES_PASSWORD")")'/" \
    -e "s/password: env:REPLICATION_PASSWORD/password: '$(esc "$(sq "$REPLICATION_PASSWORD")")'/" \
    /etc/egx/patroni.yml > /tmp/patroni.yml
chown postgres:postgres /tmp/patroni.yml
chmod 0600 /tmp/patroni.yml

# Peer traffic (replication, pg_basebackup, etcd) uses the database subnet, not the app subnet;
# etcd listens only there and on loopback, so app-subnet hosts cannot write the DCS.
self_ip=""
for peer in pg-1 pg-2 pg-3; do
    ip=""
    for _ in $(seq 1 30); do
        ip=$(getent hosts "$peer.db" | awk '$1 ~ /^[0-9.]+$/ { print $1; exit }')
        [ -n "$ip" ] && break
        sleep 1
    done
    [ -n "$ip" ] || { echo "could not resolve $peer.db" >&2; exit 1; }
    echo "$ip $peer" >> /etc/hosts
    if [ "$peer" = "$node" ]; then self_ip=$ip; fi
done
# pgBackRest archive-push verifies that the postmaster's cwd matches pg1-path.
mkdir -p /var/lib/postgresql/19/docker
chmod 0700 /var/lib/postgresql/19/docker
chown -R postgres:postgres /var/lib/postgresql /var/lib/etcd /var/lib/pgbackrest /var/log/pgbackrest /var/spool/pgbackrest /mnt/backup-offsite
cd /var/lib/postgresql/19/docker

# If etcd exits on its own, SIGTERM Patroni (PID 1 after the execs) so it stops PostgreSQL cleanly
# and the container's restart policy brings both back, instead of a node silently without etcd.
exec su-exec postgres sh -c '
    { etcd --name "$0" --data-dir /var/lib/etcd \
        --listen-client-urls "http://$1:2379,http://127.0.0.1:2379" --advertise-client-urls "http://$0:2379" \
        --listen-peer-urls "http://$1:2380" --initial-advertise-peer-urls "http://$0:2380" \
        --initial-cluster "pg-1=http://pg-1:2380,pg-2=http://pg-2:2380,pg-3=http://pg-3:2380" \
        --initial-cluster-state new
      echo "etcd exited; stopping Patroni so the container restarts" >&2; kill -TERM 1; } &
    exec patroni /tmp/patroni.yml
' "$node" "$self_ip"
