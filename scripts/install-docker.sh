#!/usr/bin/env bash
#
# Chameleon: установка сервера и веб-панели в Docker. Запускать от root:
#
#   curl -fsSL https://raw.githubusercontent.com/13cyberpunk02/Chameleon/master/scripts/install-docker.sh | sudo bash
#
# Снаружи работает nginx (порты 80 и 443), за ним сервер Chameleon. Если у вас есть домен,
# скрипт получит для него сертификат Let's Encrypt, дальше он продлевается сам. Без домена
# сервер работает по своему IP. Посторонние (браузеры, зонды) видят обычный сайт из
# deploy/nginx/site.
#
# Если Docker нет, скрипт поставит его сам. Повторный запуск обновляет сервер:
# ключи, клиенты и настройки сохраняются.
#
#   --yes          не задавать вопросов (значения по умолчанию или из переменных ниже)
#   --reconfigure  задать вопросы заново, например чтобы добавить или сменить домен;
#                  ключи, клиенты и токен панели сохраняются
#   --uninstall    остановить и удалить контейнеры; данные в томах Docker остаются
#   --no-build     не собирать образы на сервере, а взять уже загруженные (docker load):
#                  сборка требует ~4 ГБ на диске, готовые образы - около 0,5 ГБ
#
# Настройки без вопросов: CHAMELEON_DOMAIN, CHAMELEON_ACME_EMAIL, CHAMELEON_ADDRESS,
# CHAMELEON_PORT, CHAMELEON_SNI, CHAMELEON_DECOY, CHAMELEON_CLIENT_NAME;
# источник кода: CHAMELEON_REPO, CHAMELEON_BRANCH.
#
# Соседи на том же 443 (sing-box, xray, сайт на своём домене): CHAMELEON_SNI_ROUTES,
# CHAMELEON_SNI_DEFAULT, CHAMELEON_EXTRA_DOMAINS, CHAMELEON_SITE_DIR в /etc/chameleon/docker.env
# и свои контейнеры в /etc/chameleon/docker-compose.override.yml. Подробно в DEPLOY.md.

set -euo pipefail

REPO_URL="${CHAMELEON_REPO:-https://github.com/13cyberpunk02/Chameleon.git}"
BRANCH="${CHAMELEON_BRANCH:-master}"
INSTALL_DIR=/opt/chameleon
CONFIG_DIR=/etc/chameleon
ENV_FILE="$CONFIG_DIR/docker.env"
OVERRIDE_FILE="$CONFIG_DIR/docker-compose.override.yml"
LINK_FILE="$CONFIG_DIR/first-client.txt"
SERVER_CONTAINER=chameleon
PANEL_CONTAINER=chameleon-panel
NGINX_CONTAINER=chameleon-nginx
CERTBOT_CONTAINER=chameleon-certbot
CERT_FILE=/etc/letsencrypt/live/chameleon/fullchain.pem
CERT_MARKER=/etc/letsencrypt/chameleon-domain
API_URL=http://chameleon:9090
PANEL_PORT=8080
HTTP_PORT=80
MIN_MEMORY_MB=2048
BUILD_DISK_MB=4096   # SDK .NET, Node.js и слои сборки
RUN_DISK_MB=1024     # готовые образы
SWAP_MB=2048
IMAGES=(chameleon-server chameleon-nginx chameleon-panel)

ASSUME_YES=0
UNINSTALL=0
RECONFIGURE=0
NO_BUILD=0
for arg in "$@"; do
  case "$arg" in
    --yes) ASSUME_YES=1 ;;
    --no-build) NO_BUILD=1 ;;
    --reconfigure) RECONFIGURE=1 ;;
    --uninstall) UNINSTALL=1 ;;
    *) echo "Неизвестный параметр: $arg" >&2; exit 2 ;;
  esac
done

info() { printf '\n\033[1;32m==>\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33mВнимание:\033[0m %s\n' "$*"; }
die() { printf '\n\033[1;31mОшибка:\033[0m %s\n' "$*" >&2; exit 1; }

# ask ПЕРЕМЕННАЯ "Вопрос" "значение по умолчанию". Заранее заданная переменная побеждает.
ask() {
  local var="$1" question="$2" default="$3" answer=""
  if [ -n "${!var:-}" ]; then return; fi
  if [ "$ASSUME_YES" = 0 ] && [ -r /dev/tty ]; then
    if [ -n "$default" ]; then
      read -r -p "$question [$default]: " answer </dev/tty || true
    else
      read -r -p "$question: " answer </dev/tty || true
    fi
  fi
  printf -v "$var" '%s' "${answer:-$default}"
}

# Значение из прошлой установки.
old() {
  [ -f "$ENV_FILE" ] || return 0
  sed -n "s/^$1=//p" "$ENV_FILE" | tail -n 1
}

is_domain() {
  [[ "$1" =~ ^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]*[a-z0-9]$ ]]
}

find_source_dir() {
  local script_dir=""
  # При запуске через curl | bash файла скрипта нет, а из клона репозитория код уже на месте.
  if [ -n "${BASH_SOURCE[0]:-}" ] && [ -f "${BASH_SOURCE[0]}" ]; then
    script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
  fi
  if [ -n "$script_dir" ] && [ -f "$script_dir/../Chameleon.slnx" ]; then
    SOURCE_DIR="$(cd "$script_dir/.." && pwd)"
    LOCAL_SOURCE=1
  else
    SOURCE_DIR="$INSTALL_DIR/src"
    LOCAL_SOURCE=0
  fi
}

compose() {
  local files=(-f "$SOURCE_DIR/docker-compose.yml")
  # Свои контейнеры (sing-box, xray) живут вне репозитория: обновление их не трогает.
  [ -f "$OVERRIDE_FILE" ] && files+=(-f "$OVERRIDE_FILE")
  docker compose --project-name chameleon --project-directory "$SOURCE_DIR" \
    "${files[@]}" --env-file "$ENV_FILE" --profile panel "$@"
}

uninstall() {
  info "Удаляю контейнеры Chameleon"
  find_source_dir
  if [ -f "$ENV_FILE" ] && [ -f "$SOURCE_DIR/docker-compose.yml" ]; then
    compose down
  else
    docker rm -f "$SERVER_CONTAINER" "$PANEL_CONTAINER" "$NGINX_CONTAINER" "$CERTBOT_CONTAINER" 2>/dev/null || true
  fi
  rm -rf "$INSTALL_DIR"
  info "Готово. Ключи и база клиентов остались в томе chameleon_chameleon-data, сертификат - в chameleon_letsencrypt, настройки - в $CONFIG_DIR. Полное удаление: docker volume rm chameleon_chameleon-data chameleon_letsencrypt chameleon_acme-webroot && rm -rf $CONFIG_DIR"
}

ensure_tools() {
  local missing=()
  command -v curl >/dev/null || missing+=(curl)
  command -v git >/dev/null || missing+=(git)
  command -v openssl >/dev/null || missing+=(openssl)
  command -v ss >/dev/null || missing+=(iproute2)
  command -v free >/dev/null || missing+=(procps)
  command -v qrencode >/dev/null || missing+=(qrencode)
  [ "${#missing[@]}" -gt 0 ] || return 0
  info "Устанавливаю: ${missing[*]}"
  if command -v apt-get >/dev/null; then
    export DEBIAN_FRONTEND=noninteractive
    apt-get update -qq
    apt-get install -y -qq ca-certificates "${missing[@]}" >/dev/null
  elif command -v dnf >/dev/null; then
    # На этих системах пакет называется iproute, а QR-код необязателен.
    local names=() name
    for name in "${missing[@]}"; do
      case "$name" in
        iproute2) names+=(iproute) ;;
        qrencode) ;;
        *) names+=("$name") ;;
      esac
    done
    if [ "${#names[@]}" -gt 0 ]; then dnf install -y -q "${names[@]}" >/dev/null; fi
  else
    die "Установите вручную: ${missing[*]}"
  fi
}

ensure_docker() {
  if ! command -v docker >/dev/null; then
    info "Устанавливаю Docker"
    curl -fsSL https://get.docker.com | sh >/dev/null
  fi
  command -v systemctl >/dev/null && systemctl enable --now docker >/dev/null 2>&1 || true
  docker info >/dev/null 2>&1 || die "Docker установлен, но не запущен: проверьте systemctl status docker."
  docker compose version >/dev/null 2>&1 || die "Нет плагина docker compose. Установите его: https://docs.docker.com/compose/install/linux/"
}

free_disk_mb() {
  local dir=/var/lib/docker
  [ -d "$dir" ] || dir=/
  df -Pm "$dir" | awk 'NR == 2 {print $4}'
}

# Проверяем место заранее: иначе сборка падает на середине с «No space left on device».
ensure_disk() {
  local need_mb=$BUILD_DISK_MB avail_mb
  [ "$NO_BUILD" = 1 ] && need_mb=$RUN_DISK_MB
  avail_mb="$(free_disk_mb)"
  [ "$avail_mb" -ge "$need_mb" ] && return
  df -h / >&2
  if [ "$NO_BUILD" = 1 ]; then
    die "На диске свободно ${avail_mb} МБ, нужно хотя бы ${need_mb} МБ. Освободите место: apt-get clean, journalctl --vacuum-size=100M, docker system prune."
  fi
  die "На диске свободно ${avail_mb} МБ, а сборке нужно около ${need_mb} МБ. Освободите место (apt-get clean, journalctl --vacuum-size=100M, docker system prune) или соберите образы на своём компьютере и запустите установку с --no-build: см. DEPLOY.md, «Мало места на диске»."
}

# Сборка требует больше памяти, чем есть на маленьком VPS: без подкачки её убьёт OOM killer.
ensure_memory() {
  local total_mb file=/swapfile
  [ "$NO_BUILD" = 0 ] || return 0 # без сборки хватает обычной памяти
  total_mb=$(free -m | awk '/^Mem:/ {m=$2} /^Swap:/ {s=$2} END {print m+s}')
  if [ "$total_mb" -ge "$MIN_MEMORY_MB" ] || [ -e "$file" ]; then return; fi
  # Подкачка сама занимает диск: не отнимаем место, нужное сборке.
  if [ "$(free_disk_mb)" -lt $((BUILD_DISK_MB + SWAP_MB)) ]; then
    warn "Памяти мало (${total_mb} МБ), а на подкачку не хватает места на диске. Сборка может упасть; надёжнее собрать образы на своём компьютере и запустить установку с --no-build."
    return
  fi
  info "Памяти мало (${total_mb} МБ): создаю файл подкачки 2 ГБ"
  if fallocate -l 2G "$file" 2>/dev/null || dd if=/dev/zero of="$file" bs=1M count=2048 status=none; then
    chmod 600 "$file"
    if mkswap "$file" >/dev/null && swapon "$file"; then
      grep -q "^$file " /etc/fstab || echo "$file none swap sw 0 0" >>/etc/fstab
      return
    fi
  fi
  rm -f "$file"
  warn "Не удалось создать подкачку: сборке может не хватить памяти."
}

detect_address() {
  curl -4 -fsS --max-time 5 https://api.ipify.org 2>/dev/null ||
    curl -4 -fsS --max-time 5 https://ifconfig.me 2>/dev/null ||
    hostname -I 2>/dev/null | awk '{print $1}' || true
}

# Порт занят чем-то, кроме наших же контейнеров (их порты держит docker-proxy).
port_taken() {
  local line
  line="$(ss -ltnpH "sport = :$1" 2>/dev/null | head -1)"
  [ -n "$line" ] && ! printf '%s' "$line" | grep -q docker-proxy
}

require_port() {
  if port_taken "$1"; then
    die "Порт $1 уже занят: $(ss -ltnpH "sport = :$1" | head -1). $2"
  fi
}

check_dns() {
  local domain="$1" ips
  ips="$(getent ahostsv4 "$domain" 2>/dev/null | awk '{print $1}' | sort -u | tr '\n' ' ' || true)"
  if [ -z "$ips" ]; then
    warn "Домен $domain пока не находится в DNS. Добавьте A-запись $domain -> ${SERVER_IP:-IP сервера}. Сертификат выпустится сам, когда запись заработает: попытка раз в час."
    return
  fi
  if [ -n "$SERVER_IP" ] && ! printf ' %s' "$ips" | grep -q " $SERVER_IP "; then
    warn "Домен $domain указывает на ${ips% }, а у этого сервера адрес $SERVER_IP. Исправьте A-запись. В Cloudflare выключите проксирование (серое облако, «DNS only»): через прокси Cloudflare Chameleon не работает."
  fi
  # Let's Encrypt и клиенты сначала идут по IPv6: AAAA-запись на чужой адрес ломает и сертификат, и подключение.
  local ips6 own6
  ips6="$(getent ahostsv6 "$domain" 2>/dev/null | awk '$1 !~ /^::ffff:/ {print $1}' | sort -u | tr '\n' ' ' || true)"
  if [ -n "$ips6" ]; then
    own6="$(ip -6 addr show scope global 2>/dev/null | awk '/inet6/ {sub(/\/.*/, "", $2); print $2}' | tr '\n' ' ')"
    if ! printf ' %s' "$own6" | grep -qF " ${ips6%% *} "; then
      warn "У $domain есть AAAA-запись (${ips6% }), но это не IPv6-адрес этого сервера. Удалите её или исправьте: иначе Let's Encrypt не выдаст сертификат, а клиенты с IPv6 не подключатся."
    fi
  fi
}

configure() {
  # При обновлении берём то, что выбрали в прошлый раз. Установки до появления nginx
  # (без CHAMELEON_DOMAIN в файле) один раз проходят вопросы заново.
  if [ -f "$ENV_FILE" ] && [ "$RECONFIGURE" = 0 ] && grep -q '^CHAMELEON_DOMAIN=' "$ENV_FILE"; then
    # shellcheck disable=SC1090
    . "$ENV_FILE"
    return
  fi
  if [ -f "$ENV_FILE" ] && [ "$RECONFIGURE" = 0 ]; then
    info "Новое в этой версии: перед сервером стоит nginx с сайтом-прикрытием, а для своего домена скрипт получит сертификат Let's Encrypt. Ключи и клиенты сохранятся."
  fi

  local old_public old_host old_domain old_sni default_address
  old_public="$(old CHAMELEON_PUBLIC)"
  old_host="${old_public%:*}"
  old_domain="$(old CHAMELEON_DOMAIN)"
  # Раньше домен можно было указать как «адрес сервера».
  if [ -z "$old_domain" ] && ! grep -q '^CHAMELEON_DOMAIN=' "$ENV_FILE" 2>/dev/null && is_domain "$old_host"; then
    old_domain="$old_host"
  fi
  SERVER_IP="$(detect_address)"

  info "Несколько вопросов (Enter - значение в скобках)"
  if [ -n "$old_domain" ]; then
    ask CHAMELEON_DOMAIN "Домен сервера (введите - чтобы работать по IP)" "$old_domain"
  else
    ask CHAMELEON_DOMAIN "Ваш домен, если есть (Enter - работать по IP ${SERVER_IP:-сервера})" ""
  fi
  CHAMELEON_DOMAIN="$(printf '%s' "$CHAMELEON_DOMAIN" | tr '[:upper:]' '[:lower:]' | sed -e 's|^[a-z]*://||' -e 's|[/:].*$||' -e 's|\.$||')"
  [ "$CHAMELEON_DOMAIN" = - ] && CHAMELEON_DOMAIN=""

  if [ -n "$CHAMELEON_DOMAIN" ]; then
    is_domain "$CHAMELEON_DOMAIN" || die "Это не похоже на домен: $CHAMELEON_DOMAIN. Нужен вид example.com или vpn.example.com, кириллический домен - в punycode (xn--...)."
    check_dns "$CHAMELEON_DOMAIN"
    ask CHAMELEON_ACME_EMAIL "Почта для писем Let's Encrypt о сертификате (Enter - без почты)" "$(old CHAMELEON_ACME_EMAIL)"
    CHAMELEON_ADDRESS="$CHAMELEON_DOMAIN"
    # С настоящим сертификатом SNI должен совпадать с доменом: иначе сразу видно подмену.
    CHAMELEON_SNI="$CHAMELEON_DOMAIN"
  else
    CHAMELEON_ACME_EMAIL=""
    default_address="$SERVER_IP"
    if [ -n "$old_host" ] && ! is_domain "$old_host"; then default_address="$old_host"; fi
    ask CHAMELEON_ADDRESS "IP-адрес этого сервера для клиентов" "$default_address"
    [ -n "$CHAMELEON_ADDRESS" ] || die "Не удалось определить адрес сервера. Задайте его: CHAMELEON_ADDRESS=1.2.3.4"
    old_sni="$(old CHAMELEON_SNI)"
    if [ -z "$old_sni" ] || [ "$old_sni" = "$old_domain" ]; then old_sni=www.microsoft.com; fi
    ask CHAMELEON_SNI "Домен маскировки (SNI)" "$old_sni"
  fi

  local old_port
  old_port="$(old CHAMELEON_PORT)"
  ask CHAMELEON_PORT "Порт (443 выглядит как обычный HTTPS)" "${old_port:-443}"
  case "$CHAMELEON_PORT" in
    '' | *[!0-9]*) die "Порт должен быть числом: $CHAMELEON_PORT" ;;
  esac
  [ "$CHAMELEON_PORT" != "$HTTP_PORT" ] || die "Порт $HTTP_PORT занят под проверки Let's Encrypt, выберите другой."
  require_port "$CHAMELEON_PORT" "Освободите его или выберите другой."
  require_port "$HTTP_PORT" "Он нужен nginx: для проверок Let's Encrypt и перенаправления на https. Освободите его."
  require_port "$PANEL_PORT" "Он нужен веб-панели. Освободите его."

  if [ ! -s "$LINK_FILE" ]; then ask CHAMELEON_CLIENT_NAME "Имя первого клиента" "Мой клиент"; fi

  CHAMELEON_API_TOKEN="$(old CHAMELEON_API_TOKEN)"
  [ -n "$CHAMELEON_API_TOKEN" ] || CHAMELEON_API_TOKEN="$(openssl rand -hex 32)"
  CHAMELEON_DECOY="${CHAMELEON_DECOY:-$(old CHAMELEON_DECOY)}"
  local allowlist
  allowlist="$(old CHAMELEON_ALLOWLIST)"
  # Соседи на 443 задаются руками в этом файле: --reconfigure их не теряет.
  CHAMELEON_SNI_ROUTES="${CHAMELEON_SNI_ROUTES:-$(old CHAMELEON_SNI_ROUTES)}"
  CHAMELEON_SNI_DEFAULT="${CHAMELEON_SNI_DEFAULT:-$(old CHAMELEON_SNI_DEFAULT)}"
  CHAMELEON_EXTRA_DOMAINS="${CHAMELEON_EXTRA_DOMAINS:-$(old CHAMELEON_EXTRA_DOMAINS)}"
  CHAMELEON_SITE_DIR="${CHAMELEON_SITE_DIR:-$(old CHAMELEON_SITE_DIR)}"

  mkdir -p "$CONFIG_DIR"
  install -m 600 /dev/null "$ENV_FILE.new"
  cat >"$ENV_FILE.new" <<EOF
# Настройки Chameleon. После правки запустите установку ещё раз.
CHAMELEON_DOMAIN=$CHAMELEON_DOMAIN
CHAMELEON_ACME_EMAIL=$CHAMELEON_ACME_EMAIL
CHAMELEON_PORT=$CHAMELEON_PORT
CHAMELEON_PUBLIC=$CHAMELEON_ADDRESS:$CHAMELEON_PORT
CHAMELEON_SNI=$CHAMELEON_SNI
# Пусто - сайт из deploy/nginx/site. Свой сайт-прикрытие: host:port без TLS.
CHAMELEON_DECOY=$CHAMELEON_DECOY
CHAMELEON_ALLOWLIST=${allowlist:-1}
CHAMELEON_API_TOKEN=$CHAMELEON_API_TOKEN
# Соседи на 443, см. DEPLOY.md. Значения через запятую без пробелов.
# Маршруты по SNI: домен=цель, цель - chameleon, site или контейнер:порт (sing-box:443).
CHAMELEON_SNI_ROUTES=$CHAMELEON_SNI_ROUTES
# Куда остальные имена и подключения без SNI (пусто - chameleon).
CHAMELEON_SNI_DEFAULT=$CHAMELEON_SNI_DEFAULT
# Домены сайта на nginx (цель site, сайт для Reality): certbot выпустит им сертификаты.
CHAMELEON_EXTRA_DOMAINS=$CHAMELEON_EXTRA_DOMAINS
# Свой каталог сайта-прикрытия (пусто - deploy/nginx/site).
CHAMELEON_SITE_DIR=$CHAMELEON_SITE_DIR
EOF
  mv -f "$ENV_FILE.new" "$ENV_FILE"
  # shellcheck disable=SC1090
  . "$ENV_FILE"
}

get_source() {
  if [ "$LOCAL_SOURCE" = 1 ]; then
    info "Использую код из $SOURCE_DIR"
  elif [ -d "$SOURCE_DIR/.git" ]; then
    info "Обновляю код"
    git -C "$SOURCE_DIR" fetch -q --depth 1 origin "$BRANCH"
    git -C "$SOURCE_DIR" reset -q --hard FETCH_HEAD
  else
    info "Скачиваю код из $REPO_URL"
    mkdir -p "$INSTALL_DIR"
    git clone -q --depth 1 --branch "$BRANCH" "$REPO_URL" "$SOURCE_DIR"
  fi
}

start_containers() {
  info "Собираю и запускаю контейнеры (при первом запуске несколько минут)"
  if [ "$NO_BUILD" = 1 ]; then
    docker image inspect "${IMAGES[@]}" >/dev/null 2>&1 ||
      die "Нет готовых образов ${IMAGES[*]}. Загрузите их (docker load -i chameleon-images.tar) или запустите установку без --no-build."
    compose up -d --no-build --quiet-pull --remove-orphans
  else
    # --pull: свежие базовые образы, то есть исправления безопасности .NET, nginx и Alpine.
    compose build --pull --quiet
    compose up -d --quiet-pull --remove-orphans
  fi
  # Старые образы после каждого обновления остаются и копятся на маленьком диске VPS.
  docker image prune -f >/dev/null 2>&1 || true

  local i
  for i in $(seq 1 30); do
    if api_get /api/server >/dev/null 2>&1; then return; fi
    sleep 1
  done
  compose logs --tail 30 "$SERVER_CONTAINER" >&2 || true
  die "Сервер не запустился за 30 секунд, журнал выше."
}

# Сертификат выпускает контейнер certbot. Ждём его, но не дольше трёх минут: если DNS ещё
# не обновился, certbot сам повторит попытку позже.
wait_certificate() {
  CERT_OK=0
  [ -n "$CHAMELEON_DOMAIN" ] || return 0
  info "Получаю сертификат Let's Encrypt для $CHAMELEON_DOMAIN"
  local i
  for i in $(seq 1 90); do
    if docker exec "$CERTBOT_CONTAINER" test -s "$CERT_FILE" 2>/dev/null &&
      [ "$(docker exec "$CERTBOT_CONTAINER" cat "$CERT_MARKER" 2>/dev/null)" = "$CHAMELEON_DOMAIN" ]; then
      CERT_OK=1
      return 0
    fi
    sleep 2
  done
  docker logs --tail 15 "$CERTBOT_CONTAINER" >&2 || true
  warn "Сертификат пока не получен, журнал выше. Обычно причина в DNS: $CHAMELEON_DOMAIN должен указывать на ${SERVER_IP:-этот сервер}, а порт $HTTP_PORT должен быть открыт. Certbot повторяет попытку раз в час, до тех пор сервер работает с самоподписанным сертификатом."
}

# Соседи на 443: доходит ли nginx до каждой цели маршрутов. Недоступная цель - это
# неработающий sing-box/xray у всех его клиентов, поэтому говорим об этом сразу.
check_routes() {
  [ -n "${CHAMELEON_SNI_ROUTES:-}" ] || return 0
  info "Проверяю маршруты по SNI"
  docker logs "$NGINX_CONTAINER" 2>&1 | sed -n 's/^sni-routes: /  /p' | tail -n 20
  local route target host port i ok
  for route in $(printf '%s' "$CHAMELEON_SNI_ROUTES" | tr ',' ' '); do
    target="${route#*=}"
    case "$target" in chameleon | site | *=*) continue ;; esac
    host="${target%:*}"
    port="${target##*:}"
    ok=0
    for i in $(seq 1 15); do
      if docker exec "$NGINX_CONTAINER" nc -z -w 2 "$host" "$port" >/dev/null 2>&1; then ok=1; break; fi
      sleep 2
    done
    if [ "$ok" = 0 ]; then
      warn "nginx не может подключиться к $target (маршрут $route). Проверьте, что контейнер $host запущен (docker ps, docker logs $host) и описан в $OVERRIDE_FILE."
    fi
  done
  # Частая ошибка при переносе sing-box/xray в Docker: Reality всё ещё смотрит на старый адрес сайта.
  if [ -d "$CONFIG_DIR" ] && grep -rqsE '"(server|dest|target)"[[:space:]]*:[[:space:]]*"127\.0\.0\.1(:[0-9]+)?"' "$CONFIG_DIR"; then
    warn "В конфигурации в $CONFIG_DIR Reality ссылается на 127.0.0.1: внутри контейнера там ничего нет. Для сайта на nginx укажите \"server\": \"nginx\", \"server_port\": 8444 (xray: \"dest\": \"nginx:8444\")."
  fi
  # sing-box со своим DNS (DoH и т.п.) ищет имя nginx снаружи и получает NXDOMAIN.
  if grep -rqsE '"server"[[:space:]]*:[[:space:]]*"nginx"' "$CONFIG_DIR" && grep -rqs '"dns"' "$CONFIG_DIR" &&
    ! grep -rqsE '"domain_resolver"[[:space:]]*:[[:space:]]*"local"' "$CONFIG_DIR"; then
    warn "У sing-box свой DNS, а имя nginx знает только DNS Docker: Reality получит NXDOMAIN. Добавьте в dns.servers {\"type\": \"local\", \"tag\": \"local\"} и в handshake \"domain_resolver\": \"local\"."
  fi
}

# Порт API наружу не опубликован: обращаемся к нему из контейнера панели.
api_get() {
  docker exec "$PANEL_CONTAINER" wget -qO- --header="Authorization: Bearer $CHAMELEON_API_TOKEN" "$API_URL$1"
}

api_post() {
  docker exec "$PANEL_CONTAINER" wget -qO- --header="Authorization: Bearer $CHAMELEON_API_TOKEN" \
    --header='Content-Type: application/json' --post-data="$2" "$API_URL$1"
}

open_firewall() {
  if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q '^Status: active'; then
    info "Открываю порты $HTTP_PORT и $CHAMELEON_PORT в ufw"
    ufw allow "$HTTP_PORT/tcp" >/dev/null
    ufw allow "$CHAMELEON_PORT/tcp" >/dev/null
  fi
}

# Ссылка с личным ключом существует только в ответе API, поэтому сохраняем её один раз.
create_first_client() {
  # Проверяем файл, а не факт обновления: первая установка могла оборваться до создания клиента.
  if [ -s "$LINK_FILE" ]; then return; fi
  info "Создаю первого клиента"
  local name response link
  name="${CHAMELEON_CLIENT_NAME:-Мой клиент}"
  name="${name//\\/}"
  name="${name//\"/}"
  response="$(api_post /api/clients/generate "{\"name\":\"$name\"}")" || die "Не удалось создать клиента."
  link="$(printf '%s' "$response" | sed -n 's/.*"link":"\([^"]*\)".*/\1/p')"
  [ -n "$link" ] || die "Сервер вернул неожиданный ответ при создании клиента."
  install -m 600 /dev/null "$LINK_FILE"
  # JSON кодирует & как &.
  printf '%b\n' "${link//\\u00/\\x}" >"$LINK_FILE"
}

print_summary() {
  local host="${CHAMELEON_PUBLIC%:*}" port="${CHAMELEON_PUBLIC##*:}" site
  site="https://$host"
  [ "$port" = 443 ] || site="$site:$port"

  printf '\n\033[1;32m✔ Сервер Chameleon работает на %s\033[0m\n' "$CHAMELEON_PUBLIC"
  if [ -n "${CHAMELEON_DOMAIN:-}" ]; then
    if [ "${CERT_OK:-0}" = 1 ]; then
      printf 'Сертификат Let'"'"'s Encrypt для %s получен и будет продлеваться сам. Сервер подхватит его в течение минуты.\n' "$CHAMELEON_DOMAIN"
    else
      printf 'Сертификат для %s ещё не получен: см. предупреждение выше.\n' "$CHAMELEON_DOMAIN"
    fi
  else
    printf 'Домен не указан: сертификат самоподписанный. Добавить домен: запустите установку с --reconfigure.\n'
  fi
  printf 'Сайт-прикрытие для посторонних: %s\n' "$site"

  if [ -s "$LINK_FILE" ]; then
    printf '\nСсылка для первого клиента. В ней личный ключ: не публикуйте её.\n\n%s\n\n' "$(cat "$LINK_FILE")"
    command -v qrencode >/dev/null && qrencode -t ANSIUTF8 "$(cat "$LINK_FILE")" || true
    printf 'Ссылка сохранена в %s\n' "$LINK_FILE"
  fi
  cat <<EOF

Веб-панель. Выполните на своём компьютере и оставьте окно открытым:
  ssh -L $PANEL_PORT:127.0.0.1:$PANEL_PORT root@${SERVER_IP:-$host}
Затем откройте http://127.0.0.1:$PANEL_PORT и введите токен:
  $CHAMELEON_API_TOKEN

Если клиент не подключается, проверьте, что порты $HTTP_PORT и $port открыты у хостера.
Журнал сервера:  docker logs -f $SERVER_CONTAINER
Сертификат:      docker logs $CERTBOT_CONTAINER
Перезапуск:      docker restart $SERVER_CONTAINER
Настройки:       $ENV_FILE
EOF
}

main() {
  [ "$(id -u)" = 0 ] || die "Нужны права root. Запустите через sudo."
  if [ "$UNINSTALL" = 1 ]; then
    uninstall
    exit 0
  fi
  find_source_dir
  ensure_tools
  ensure_docker
  ensure_disk
  ensure_memory
  SERVER_IP="${SERVER_IP:-}"
  configure
  [ -n "$SERVER_IP" ] || SERVER_IP="$(detect_address)"
  get_source
  start_containers
  open_firewall
  wait_certificate
  check_routes
  create_first_client
  print_summary
}

main
