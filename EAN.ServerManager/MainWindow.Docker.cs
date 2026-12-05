namespace EAN.ServerManager;

public sealed partial class MainWindow
{
    // Dedicated project, no changes to other Compose stacks. Root-owned build context.
    private const string DockerInstallScript = """
set -Eeuo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 027
stage=__STAGE__
base=/opt/acteve-docker
[[ $(id -u) == 0 && -S /var/run/docker.sock ]]
[[ -d "$stage/app" && -f "$stage/production-config.json" && -f "$stage/app/EAN.Server" ]]
[[ ! -e "$base" && ! -L "$base" ]]
# Side-by-side deployment is permitted only in the local WSL test environment.
if [[ -e /opt/acteve || -e /etc/systemd/system/acteve.service ]]; then
  grep -qi microsoft /proc/sys/kernel/osrelease || exit 1
fi
[[ -z $(find "$stage" ! -type f ! -type d -print -quit) ]]
command -v ss >/dev/null
command -v curl >/dev/null
[[ -z $(ss -H -ltn 'sport = :5081') ]]
docker_local() { env -u DOCKER_CONTEXT -u DOCKER_HOST -u DOCKER_CONFIG -u DOCKER_TLS_VERIFY -u DOCKER_CERT_PATH docker --host unix:///var/run/docker.sock "$@"; }
docker_local info >/dev/null
docker_local compose version >/dev/null
# Refuse any existing project, image or container with our reserved identifiers.
[[ -z $(docker_local ps -aq --filter label=com.docker.compose.project=acteve-docker) ]]
[[ -z $(docker_local ps -aq --filter 'name=^/acteve-docker-server$') ]]
[[ -z $(docker_local images -q acteve-local/server:0.1.0-alpha) ]]
mkdir -m 0750 "$base"
install -d -m 0750 "$base/app" "$base/config" "$base/data"
cp -R --no-preserve=ownership,mode -- "$stage/app/." "$base/app/"
chown -R root:root "$base/app"
find "$base/app" -type d -exec chmod 0755 {} +
find "$base/app" -type f -exec chmod 0644 {} +
chmod 0755 "$base/app/EAN.Server"
if [[ -f "$base/app/createdump" ]]; then chmod 0755 "$base/app/createdump"; fi
# Container runs as the Microsoft image's conventional non-root UID/GID.
chown 1654:1654 "$base/data"
chmod 0700 "$base/data"
install -m 0440 -o root -g 1654 "$stage/production-config.json" "$base/config/production-config.json"
cat > "$base/Dockerfile" <<'DOCKERFILE'
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
WORKDIR /app
COPY app/ /app/
USER 1654:1654
ENTRYPOINT ["/app/EAN.Server"]
DOCKERFILE
cat > "$base/.dockerignore" <<'IGNORE'
*
!Dockerfile
!app/
!app/**
IGNORE
cat > "$base/compose.yaml" <<'COMPOSE'
services:
  server:
    container_name: acteve-docker-server
    image: acteve-local/server:0.1.0-alpha
    build:
      context: .
    user: "1654:1654"
    restart: unless-stopped
    read_only: true
    cap_drop: [ALL]
    security_opt:
      - no-new-privileges:true
    tmpfs:
      - /tmp:rw,nosuid,nodev,mode=1777
    environment:
      ASPNETCORE_ENVIRONMENT: Production
      ASPNETCORE_URLS: http://0.0.0.0:5080
      ACTEVE_CONFIG_FILE: /config/production-config.json
      DOTNET_EnableDiagnostics: "0"
    ports:
      - "127.0.0.1:5081:5080"
    volumes:
      - ./config/production-config.json:/config/production-config.json:ro
      - ./data:/data:rw
    logging:
      driver: json-file
      options:
        max-size: "10m"
        max-file: "3"
COMPOSE
compose() { docker_local compose --project-name acteve-docker --project-directory "$base" -f "$base/compose.yaml" "$@"; }
rollback() {
  rc=$?
  trap - EXIT
  if [[ $rc != 0 ]]; then
    compose down >&2 || true
    echo 'Docker installation files retained for inspection.' >&2
  fi
  exit "$rc"
}
trap rollback EXIT
compose config --quiet
compose build --pull >&2
compose up -d --no-build >&2
for i in $(seq 1 60); do
  if [[ $(docker_local inspect -f '{{.State.Running}}' acteve-docker-server 2>/dev/null) == true ]]; then
    code=$(curl --noproxy '*' -s -o /dev/null -w '%{http_code}' --max-time 2 -H 'Host: localhost' http://127.0.0.1:5081/ || true)
    if [[ "$code" == 403 || "$code" == 400 ]]; then echo ACTEVE_INSTALL_OK; exit 0; fi
  fi
  sleep 1
done
exit 1
""";
}
