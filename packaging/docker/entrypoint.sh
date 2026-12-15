#!/bin/sh
# noctis-server's container entrypoint: the server never runs as root.
#
# Started as root (the default `docker run`): files in the data volume that are not the
# unprivileged "app" user's (a volume written by an earlier image, which ran as root, or by a
# `docker exec` run as root) are handed to "app", then the server starts as "app".
# Started as another user (`docker run --user ...`): the server simply runs as that user.
set -e

DATA="${NOCTIS_DATA_DIR:-/data}"

if [ "$(id -u)" = "0" ]; then
    mkdir -p "$DATA"
    # Only what is not app's already: a no-op on every start after the first.
    find "$DATA" -xdev \( ! -user app -o ! -group app \) -exec chown -h app:app {} +
    exec setpriv --reuid=app --regid=app --init-groups /app/noctis-server "$@"
fi

exec /app/noctis-server "$@"
