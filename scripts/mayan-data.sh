#!/usr/bin/env bash
# Move a whole Mayan (documents, database and settings) to another Compose project or machine,
# for example from MAYAN_MODE=included to a Mayan on its own (docs/deployment.md).
#
#   scripts/mayan-data.sh export <compose-project> <archive.tar>
#   scripts/mayan-data.sh import <compose-project> <archive.tar>
#
# Export needs that Mayan stopped and changes nothing in it. Import refuses a project that
# already has Mayan data. The archive holds every document: keep it private, delete it after.
set -euo pipefail
cd "$(dirname "$0")/.."

usage() { sed -n '5,6p' "$0" >&2; exit 2; }
[[ $# == 3 && $2 =~ ^[a-z0-9][a-z0-9_-]*$ ]] || usage
action=$1 project=$2 archive=$3
volumes="mayan-postgres-data mayan-storage-data mayan-media"
image=$(sed -n 's/^ *image: \(redis:.*\)$/\1/p' deploy/mayan/compose.yml)

mounts=()
for volume in $volumes; do mounts+=(-v "${project}_$volume:/data/$volume"); done
in_container() { docker run --rm -i --network none --user 0 --entrypoint sh "${mounts[@]}" "$image" -c "$1"; }

case $action in
export)
    [[ ! -e $archive ]] || { echo "$archive already exists" >&2; exit 1; }
    for volume in $volumes; do
        docker volume inspect "${project}_$volume" >/dev/null 2>&1 \
            || { echo "project $project has no $volume volume" >&2; exit 1; }
        # A copy of a running database or file store is broken without saying so.
        [[ -z $(docker ps -q --filter "volume=${project}_$volume") ]] \
            || { echo "stop Mayan first: $volume is in use" >&2; exit 1; }
    done
    umask 077
    trap 'rm -f "$archive.part"' EXIT
    in_container "tar -C /data -cf - $volumes" > "$archive.part"
    mv "$archive.part" "$archive"
    echo "exported Mayan from $project to $archive"
    ;;
import)
    [[ -f $archive ]] || { echo "$archive does not exist" >&2; exit 1; }
    for volume in $volumes; do
        if docker volume inspect "${project}_$volume" >/dev/null 2>&1; then
            echo "project $project already has a $volume volume; import only into a new project" >&2
            exit 1
        fi
    done
    # Compose adopts only volumes that carry its labels.
    for volume in $volumes; do
        docker volume create --label "com.docker.compose.project=$project" \
            --label "com.docker.compose.volume=$volume" "${project}_$volume" >/dev/null
    done
    if ! in_container "tar -C /data -xf -" < "$archive"; then
        for volume in $volumes; do docker volume rm "${project}_$volume" >/dev/null; done
        echo "the import failed; nothing was kept" >&2
        exit 1
    fi
    echo "imported Mayan from $archive into $project"
    ;;
*) usage ;;
esac
