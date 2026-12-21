#!/bin/sh
#
# Выпуск и продление сертификата Let's Encrypt для CHAMELEON_DOMAIN.
# Проверка идёт через nginx (порт 80, папка /var/www/acme). Сертификат всегда лежит в
# /etc/letsencrypt/live/chameleon/, оттуда его раз в минуту перечитывает сервер.
# Без домена контейнер просто ждёт: сервер работает с самоподписанным сертификатом.

DOMAIN="${CHAMELEON_DOMAIN:-}"
EMAIL="${CHAMELEON_ACME_EMAIL:-}"
WEBROOT=/var/www/acme
LIVE=/etc/letsencrypt/live/chameleon
MARKER=/etc/letsencrypt/chameleon-domain

log() { echo "$(date -u '+%Y-%m-%d %H:%M:%S')Z  [certbot] $*"; }

if [ -z "$DOMAIN" ]; then
  # Сертификат прежнего домена (перешли на работу по IP) выдавал бы этот домен любому зонду.
  if [ -e "$LIVE" ] || [ -f "$MARKER" ]; then
    log "домен убран: удаляю сертификат $(cat "$MARKER" 2>/dev/null)"
    certbot delete --cert-name chameleon --non-interactive >/dev/null 2>&1 || rm -rf "$LIVE"
    rm -f "$MARKER"
  fi
  log "домен не задан: сертификат не нужен, сервер работает по IP"
  trap 'exit 0' TERM INT
  while :; do sleep 86400 & wait $!; done
fi

set -- certonly --webroot -w "$WEBROOT" -d "$DOMAIN" --cert-name chameleon \
  --non-interactive --agree-tos --keep-until-expiring --key-type ecdsa
if [ -n "$EMAIL" ]; then set -- "$@" --email "$EMAIL"; else set -- "$@" --register-unsafely-without-email; fi
if [ "${CHAMELEON_ACME_STAGING:-0}" = 1 ]; then set -- "$@" --staging; fi

trap 'exit 0' TERM INT
mkdir -p "$WEBROOT"
sleep 3 # даём nginx подняться

while :; do
  # Сертификат на другой домен (домен сменили) выпускаем заново.
  if [ -f "$LIVE/cert.pem" ] && [ "$(cat "$MARKER" 2>/dev/null)" != "$DOMAIN" ]; then
    log "сертификат выписан на другой домен, выпускаю для $DOMAIN"
    certbot delete --cert-name chameleon --non-interactive >/dev/null 2>&1 || true
  fi

  # --keep-until-expiring: при свежем сертификате ничего не делает, за 30 дней до конца продлевает.
  if certbot "$@"; then
    echo "$DOMAIN" >"$MARKER"
    log "сертификат для $DOMAIN в порядке, следующая проверка через 12 часов"
    pause=43200
  else
    # Лимит Let's Encrypt - 5 неудачных проверок в час, чаще пытаться бессмысленно.
    log "не удалось получить сертификат: проверьте, что $DOMAIN указывает на этот сервер и порт 80 открыт. Повтор через час"
    pause=3600
  fi
  sleep "$pause" & wait $!
done
