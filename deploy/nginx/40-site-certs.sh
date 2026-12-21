#!/bin/sh
#
# Сертификаты сайта на :8444. Для доменов, чьи сертификаты certbot положил в
# /etc/nginx/certs/ДОМЕН/, собирает /etc/nginx/site-certs.conf. Остальным именам отдаётся
# временный самоподписанный сертификат, созданный при запуске. Без него Reality у
# sing-box/xray не работает, пока certbot не выпустил настоящий: nginx обрывал бы рукопожатие,
# и sing-box отклонял бы вообще все подключения.
#
# В фоне раз в 30 секунд проверяет, не появились ли новые домены, и перезагружает nginx.
# Продление уже известных доменов nginx подхватывает сам: файлы читаются при рукопожатии.

set -eu
CERTS=/etc/nginx/certs
FALLBACK=/etc/nginx/fallback
CONF=/etc/nginx/site-certs.conf

# Свой ключ на каждом сервере: одинаковый временный сертификат выдавал бы все установки.
name="$(printf '%s' "${CHAMELEON_EXTRA_DOMAINS:-}" | tr ',' ' ' | awk '{print $1}')"
[ -n "$name" ] || name=localhost
mkdir -p "$FALLBACK"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 365 \
  -subj "/CN=$name" -addext "subjectAltName=DNS:$name" \
  -keyout "$FALLBACK/privkey.pem" -out "$FALLBACK/fullchain.pem" 2>/dev/null
chown -R nginx:nginx "$FALLBACK"
chmod 600 "$FALLBACK"/*.pem

domains() {
  for f in "$CERTS"/*/fullchain.pem; do
    [ -f "$f" ] || continue
    d="${f%/fullchain.pem}"
    d="${d##*/}"
    case "$d" in *[!a-z0-9.-]*) continue ;; esac
    echo "$d"
  done
}

generate() {
  {
    echo "# Собрано 40-site-certs.sh. Не править руками."
    echo 'map $ssl_server_name $site_cert {'
    echo '    hostnames;'
    for d in $(domains); do echo "    $d $CERTS/$d;"; done
    echo "    default $FALLBACK;"
    echo '}'
  } >"$CONF.new"
  mv -f "$CONF.new" "$CONF"
}

generate
echo "site-certs: сертификаты сайта: $(domains | tr '\n' ' ')(прочие имена - временный самоподписанный)" >&2

(
  seen="$(domains)"
  while :; do
    sleep 30
    now="$(domains)"
    [ "$now" = "$seen" ] && continue
    seen="$now"
    generate
    if nginx -s reload 2>/dev/null; then
      echo "site-certs: подключены сертификаты сайта: $(echo $now)" >&2
    fi
  done
) &
