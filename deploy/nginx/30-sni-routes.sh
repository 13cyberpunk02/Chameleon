#!/bin/sh
#
# Собирает /etc/nginx/stream-routes.conf: куда nginx отправляет подключение на 443 по имени
# домена (SNI) из первого пакета TLS. Трафик не расшифровывается.
#
#   CHAMELEON_SNI_ROUTES   домен=цель через запятую, например
#                          s1.example.com=sing-box:443,site.example.com=site
#                          Домен можно задать маской: *.example.com.
#   CHAMELEON_SNI_DEFAULT  цель для остальных имён и подключений без SNI (по умолчанию chameleon)
#
# Цели: chameleon - сервер Chameleon; site - сайт на этом nginx по https (сертификаты из
# CHAMELEON_EXTRA_DOMAINS); host:port - любой контейнер, например sing-box:443 или xray:443.
# chameleon получает PROXY-заголовок с настоящим IP клиента. Остальные цели идут через
# внутренний переход, который этот заголовок снимает: sing-box, xray и обычные TLS-серверы
# его не ждут.

set -eu
set -f # маски вида *.example.com - не шаблоны файлов

OUT=/etc/nginx/stream-routes.conf
hop_port=10000
hops=""
map_lines=""
addr=""

log() { echo "sni-routes: $*" >&2; }

# Цель -> адрес в $addr. Для всего, кроме chameleon, заводит переход без PROXY-заголовка.
resolve() {
  local target
  case "$1" in
    chameleon) addr=chameleon:8443; return 0 ;;
    site) target=127.0.0.1:8444 ;;
    *[!A-Za-z0-9.:_-]* | :* | *:) log "непонятная цель '$1': нужно chameleon, site или host:port"; return 1 ;;
    *:*) target="$1" ;;
    *) log "непонятная цель '$1': нужно chameleon, site или host:port"; return 1 ;;
  esac
  hop_port=$((hop_port + 1))
  hops="$hops
server {
    listen 127.0.0.1:$hop_port proxy_protocol;
    set \$hop_$hop_port $target;   # через переменную: адрес контейнера ищется при подключении
    proxy_pass \$hop_$hop_port;
    proxy_connect_timeout 5s;
    proxy_timeout 1h;
    proxy_socket_keepalive on;
    tcp_nodelay on;
}"
  addr="127.0.0.1:$hop_port"
}

for route in $(printf '%s' "${CHAMELEON_SNI_ROUTES:-}" | tr ',' ' '); do
  name="${route%%=*}"
  target="${route#*=}"
  name="$(printf '%s' "$name" | tr '[:upper:]' '[:lower:]')"
  case "$route" in
    *=*) ;;
    *) log "пропускаю '$route': нужно домен=цель"; continue ;;
  esac
  case "$name" in
    '' | *[!a-z0-9.*-]*) log "пропускаю '$route': странное имя домена"; continue ;;
  esac
  resolve "$target" || continue
  map_lines="$map_lines
    $name $addr;"
  log "$name -> $target"
done

default_target="${CHAMELEON_SNI_DEFAULT:-chameleon}"
if ! resolve "$default_target"; then
  log "CHAMELEON_SNI_DEFAULT не разобран, остальные имена идут в chameleon"
  default_target=chameleon
  resolve chameleon
fi
log "остальные имена и подключения без SNI -> $default_target"

cat >"$OUT" <<CONF
# Собрано 30-sni-routes.sh из CHAMELEON_SNI_ROUTES и CHAMELEON_SNI_DEFAULT. Не править руками.
map \$ssl_preread_server_name \$chameleon_backend {
    hostnames;$map_lines
    default $addr;
}
$hops
CONF
