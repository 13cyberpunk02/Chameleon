#!/bin/sh
#
# Выпуск и продление сертификатов Let's Encrypt. Проверка идёт через nginx (порт 80, папка
# /var/www/acme).
#
#   CHAMELEON_DOMAIN         сертификат сервера Chameleon. Лежит в /etc/letsencrypt/live/chameleon/,
#                            оттуда его раз в минуту перечитывает сервер.
#   CHAMELEON_EXTRA_DOMAINS  домены сайта на nginx через запятую (цель site в маршрутах по SNI,
#                            сайт для Reality у sing-box/xray). Копии кладутся в
#                            /nginx-certs/ДОМЕН/, nginx берёт их при каждом рукопожатии.
#
# Без доменов контейнер просто ждёт: сервер работает с самоподписанным сертификатом.

DOMAIN="${CHAMELEON_DOMAIN:-}"
EXTRA="$(printf '%s' "${CHAMELEON_EXTRA_DOMAINS:-}" | tr ',' ' ' | tr '[:upper:]' '[:lower:]')"
EMAIL="${CHAMELEON_ACME_EMAIL:-}"
WEBROOT=/var/www/acme
LIVE=/etc/letsencrypt/live/chameleon
MARKER=/etc/letsencrypt/chameleon-domain
NGINX_CERTS=/nginx-certs
NGINX_UID=101 # пользователь nginx в образе nginx:alpine

log() { echo "$(date -u '+%Y-%m-%d %H:%M:%S')Z  [certbot] $*"; }

trap 'exit 0' TERM INT

# Сертификат прежнего домена (перешли на работу по IP) выдавал бы этот домен любому зонду.
if [ -z "$DOMAIN" ] && { [ -e "$LIVE" ] || [ -f "$MARKER" ]; }; then
  log "домен убран: удаляю сертификат $(cat "$MARKER" 2>/dev/null)"
  certbot delete --cert-name chameleon --non-interactive >/dev/null 2>&1 || rm -rf "$LIVE"
  rm -f "$MARKER"
fi

if [ -z "$DOMAIN" ] && [ -z "$EXTRA" ]; then
  log "домены не заданы: сертификат не нужен, сервер работает по IP"
  while :; do sleep 86400 & wait $!; done
fi

# issue ИМЯ_СЕРТИФИКАТА ДОМЕН. --keep-until-expiring: при свежем сертификате ничего не
# делает, за 30 дней до конца продлевает.
issue() {
  set -- certonly --webroot -w "$WEBROOT" -d "$2" --cert-name "$1" \
    --non-interactive --agree-tos --keep-until-expiring --key-type ecdsa
  if [ -n "$EMAIL" ]; then set -- "$@" --email "$EMAIL"; else set -- "$@" --register-unsafely-without-email; fi
  if [ "${CHAMELEON_ACME_STAGING:-0}" = 1 ]; then set -- "$@" --staging; fi
  certbot "$@"
}

# Копия для nginx: ключ Let's Encrypt доступен только root, а рабочие процессы nginx - нет.
publish() {
  src="/etc/letsencrypt/live/$1"
  dst="$NGINX_CERTS/$1"
  mkdir -p "$dst" &&
    cp -L "$src/fullchain.pem" "$dst/fullchain.pem.new" &&
    cp -L "$src/privkey.pem" "$dst/privkey.pem.new" &&
    chown -R "$NGINX_UID:$NGINX_UID" "$dst" &&
    chmod 700 "$dst" && chmod 600 "$dst"/*.new &&
    mv -f "$dst/fullchain.pem.new" "$dst/fullchain.pem" &&
    mv -f "$dst/privkey.pem.new" "$dst/privkey.pem"
}

mkdir -p "$WEBROOT"
sleep 3 # даём nginx подняться

while :; do
  ok=1

  if [ -n "$DOMAIN" ]; then
    # Сертификат на другой домен (домен сменили) выпускаем заново.
    if [ -f "$LIVE/cert.pem" ] && [ "$(cat "$MARKER" 2>/dev/null)" != "$DOMAIN" ]; then
      log "сертификат выписан на другой домен, выпускаю для $DOMAIN"
      certbot delete --cert-name chameleon --non-interactive >/dev/null 2>&1 || true
    fi
    if issue chameleon "$DOMAIN"; then
      echo "$DOMAIN" >"$MARKER"
      log "сертификат для $DOMAIN в порядке"
    else
      log "не удалось получить сертификат для $DOMAIN: проверьте, что домен указывает на этот сервер и порт 80 открыт"
      ok=0
    fi
  fi

  for d in $EXTRA; do
    if issue "$d" "$d" && publish "$d"; then
      log "сертификат сайта $d в порядке"
    else
      log "не удалось получить сертификат сайта $d: проверьте, что домен указывает на этот сервер и порт 80 открыт"
      ok=0
    fi
  done

  # Лимит Let's Encrypt - 5 неудачных проверок в час, чаще пытаться бессмысленно.
  if [ "$ok" = 1 ]; then
    log "следующая проверка через 12 часов"
    pause=43200
  else
    log "повтор через час"
    pause=3600
  fi
  sleep "$pause" & wait $!
done
