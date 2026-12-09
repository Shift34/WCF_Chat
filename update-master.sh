#!/usr/bin/env bash
# Забирает origin/master и перезапускает ChatServer в Docker.
# Локальные правки в этом каталоге на сервере будут сброшены.
set -euo pipefail

cd "$(dirname "$0")"

git fetch origin master
git checkout master
git reset --hard origin/master

docker build -t chat-server .
docker rm -f chat-server >/dev/null 2>&1 || true
docker run -d --name chat-server --restart unless-stopped -p 8080:8080 chat-server

docker ps --filter name=chat-server
