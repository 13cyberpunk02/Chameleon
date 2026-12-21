# Развёртывание: сервер в Docker на VPS + клиент на Windows 10

> Самый простой способ поднять сервер - одним скриптом, см. [INSTALL.md](INSTALL.md).
> Ниже - ручная настройка и подробности.

Схема: **клиент (Windows)** поднимает локальный SOCKS5 и туннелирует через
**сервер (VPS, Docker)** по TLS с браузерным отпечатком. Наружу это выглядит как
обычный HTTPS.

---

## 1. Сервер на VPS (Docker, nginx, Let's Encrypt)

Нужен Docker + docker compose. Скопируйте весь проект на VPS (git clone или
`scp`). Проще всего запустить из корня проекта установочный скрипт: он спросит домен
(Enter - работать по IP), запишет настройки и поднимет контейнеры:

```bash
sudo ./scripts/install-docker.sh
```

Вручную: создайте `.env` рядом с `docker-compose.yml` и запустите compose.

```bash
cat > .env <<EOF
CHAMELEON_DOMAIN=vpn.example.com        # пусто - без домена, по IP
CHAMELEON_ACME_EMAIL=you@example.com    # необязательно
CHAMELEON_SNI=vpn.example.com           # с доменом - тот же домен
CHAMELEON_PUBLIC=vpn.example.com:443    # без домена - IP_VPS:443
CHAMELEON_ALLOWLIST=1
CHAMELEON_API_TOKEN=$(openssl rand -hex 32)
EOF
docker compose --profile panel up -d --build
docker compose logs chameleon   # <-- здесь напечатан публичный ключ сервера
```

### Как устроено

```
интернет ─▶ nginx :443 ──(TCP как есть + PROXY)──▶ chameleon :8443 (TLS, Noise)
              │                                        │ без ключа (браузер, зонд)
              │                                        ▼
              ├─ :80  Let's Encrypt, редирект на https   nginx :8081 - сайт deploy/nginx/site
              └─ certbot: выпуск и продление сертификата в томе letsencrypt
```

- **nginx** (`deploy/nginx`) держит порты 80 и 443. 443 он не расшифровывает, а передаёт
  Chameleon вместе с настоящим IP клиента (PROXY protocol).
- **chameleon** сам терминирует TLS. Свой клиент дальше говорит по протоколу Chameleon,
  всех остальных сервер отправляет на сайт-прикрытие: зонд видит обычный сайт по https с
  настоящим сертификатом.
- **certbot** (`deploy/certbot/run.sh`) при заданном `CHAMELEON_DOMAIN` получает сертификат
  через проверку на порту 80 и раз в 12 часов продлевает его, если до конца меньше 30 дней.
  Сервер перечитывает `/etc/letsencrypt/live/chameleon/*.pem` раз в минуту, перезапуск не
  нужен. Пока сертификата нет, сертификат самоподписанный. Сертификат на другое имя, чем
  `CHAMELEON_SNI` (остался от прежнего домена), сервер не использует, а certbot удаляет его,
  если домен убрали: иначе он выдавал бы старый домен любому зонду.
- **Порт 80** настроен в `deploy/nginx/templates/http-redirect.conf.template`: перенаправление
  идёт на `CHAMELEON_PORT`, то есть работает и с нестандартным портом.
- Журналы контейнеров ограничены: до 3 файлов по 10 МБ на контейнер.
- **Сайт-прикрытие** лежит в `deploy/nginx/site`. Замените файлы своими и пересоберите:
  `docker compose up -d --build nginx`.

Ключ сервера хранится в томе `chameleon-data`, сертификат - в томе `letsencrypt`, поэтому
при пересоздании контейнеров они не меняются. Откройте 80/tcp и 443/tcp в фаерволе и
облачной security-group.

### Опции (`.env`)

- `CHAMELEON_DOMAIN` - свой домен. A-запись должна указывать на VPS, без прокси Cloudflare.
- `CHAMELEON_ACME_EMAIL` - почта для писем Let's Encrypt. `CHAMELEON_ACME_STAGING=1` -
  тестовые сертификаты без лимитов (браузер им не доверяет), удобно для проверки.
- `CHAMELEON_SNI` - с доменом должен совпадать с ним. Без домена - домен, под который
  маскируется TLS (SNI и CN самоподписанного сертификата).
- `CHAMELEON_PORT` / `CHAMELEON_HTTP_PORT` - внешние порты nginx, по умолчанию 443 и 80.
  Для Let's Encrypt порт 80 должен быть доступен снаружи именно как 80.
- `CHAMELEON_DECOY=host:80` - свой сайт-прикрытие вместо встроенного. Сервер ходит к нему
  без TLS, поэтому порт должен отдавать обычный HTTP.
- `CHAMELEON_CERT_PFX` / `CHAMELEON_CERT_PASS` - сертификат в .pfx вместо Let's Encrypt
  (задайте в `environment` сервиса `chameleon`).
- `DOTNET_GCHeapHardLimit` - жёсткий лимит кучи .NET в байтах, **в hex**. По умолчанию
  сервер собран с лимитом 96 МБ (`0x6000000`) - под маленький VPS. Каждая активная
  сессия на быстром канале может держать до 16 МБ неподтверждённых данных, поэтому
  при нескольких одновременных быстрых клиентах лимит стоит поднять, например
  `DOTNET_GCHeapHardLimit=0x10000000` (256 МБ). Переменная окружения имеет приоритет
  над значением, зашитым при сборке.

Остановить / обновить:
```bash
docker compose down
docker compose up -d --build
```

### Веб-панель (необязательно)

Панель показывает сессии и трафик и управляет клиентами. Задайте длинный случайный
токен и запустите её отдельным профилем:

```bash
echo "CHAMELEON_API_TOKEN=$(openssl rand -hex 32)" >> .env
docker compose --profile panel up -d --build
```

Панель слушает только `127.0.0.1:8080` на VPS, а порт API `9090` наружу не публикуется.
Откройте её через SSH-туннель и введите токен из `.env`:

```bash
ssh -L 8080:127.0.0.1:8080 root@IP_VPS
# в браузере: http://127.0.0.1:8080
```

Для постоянного доступа по домену поставьте перед ней свой прокси с настоящим TLS,
например nginx:

```nginx
location / {
    proxy_pass http://127.0.0.1:8080;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

Не публикуйте порт панели напрямую в интернет: без TLS токен и сессия идут открытым
текстом, а заголовок `X-Real-IP` сможет подделать любой.

Вход панели - сессия в HttpOnly-cookie на 12 часов, после перезапуска сервера нужно
войти заново. Скрипты могут обращаться к API с заголовком `Authorization: Bearer <токен>`.
После 10 неверных токенов за минуту источник получает ответ 429 до конца этой минуты.

`CHAMELEON_API_TRUST_PROXY=1` включайте только если API доступен лишь через ваш прокси:
сервер начинает верить заголовкам `X-Real-IP` и `X-Forwarded-Proto`.

### Соседи на том же 443: sing-box, xray, сайт на своём домене

nginx читает имя домена (SNI) из первого пакета TLS, не расшифровывая его, и по нему
отправляет подключение нужному сервису. Например, `s1.example.com` уходит в sing-box,
`vpn.example.com` - в Chameleon, а снаружи открыт только 443.

```
:443 nginx ─┬─ vpn.example.com, всё прочее ─▶ chameleon (с PROXY-заголовком: настоящий IP)
            ├─ s1.example.com ─▶ sing-box:443 (заголовок снимается: sing-box его не ждёт)
            └─ site.example.com ─▶ сайт nginx по https (:8444)
```

Настройки - в `/etc/chameleon/docker.env` (значения через запятую без пробелов):

```bash
CHAMELEON_DOMAIN=vpn.example.com                    # домен Chameleon, как обычно
CHAMELEON_SNI_ROUTES=s1.example.com=sing-box:443    # домен=цель; цель: chameleon, site, контейнер:порт
CHAMELEON_SNI_DEFAULT=                              # куда остальные имена (пусто - chameleon)
CHAMELEON_EXTRA_DOMAINS=s1.example.com              # сертификаты сайта на nginx (site, Reality)
CHAMELEON_SITE_DIR=/etc/chameleon/site              # свой сайт (пусто - deploy/nginx/site)
```

Свои контейнеры описываются в `/etc/chameleon/docker-compose.override.yml`. Скрипт
установки подключает этот файл сам, обновление его не трогает:

```yaml
services:
  sing-box:
    image: ghcr.io/sagernet/sing-box:latest
    container_name: sing-box
    restart: unless-stopped
    command: ["-D", "/var/lib/sing-box", "-C", "/etc/sing-box/", "run"]
    volumes:
      - /etc/chameleon/sing-box:/etc/sing-box:ro
```

Наружу sing-box порты не публикует: до него ходит только nginx. Для **Reality** настоящим
сайтом служит nginx: `"handshake": { "server": "nginx", "server_port": 8444 }`, а домен из
`server_name` впишите в `CHAMELEON_EXTRA_DOMAINS` - certbot выпустит для него сертификат,
и зонд увидит обычный сайт с настоящим сертификатом. Если Reality настроен на чужой сайт
(например, `www.microsoft.com`), в маршруте указывается это чужое имя. Пока certbot не выпустил
сертификат, nginx отдаёт временный самоподписанный, а через полминуты после выпуска сам
переходит на настоящий: Reality работает с первой минуты.

Адрес `127.0.0.1` в конфиге sing-box/xray внутри контейнера указывает на сам контейнер, а
не на сервер: переносите конфиг с заменой `handshake` (`dest` у xray) на `nginx:8444`.
Имя `nginx` знает только DNS Docker. Если в sing-box задан свой DNS (DoH и т.п.), укажите
для этого подключения системный, иначе Reality получит NXDOMAIN:

```json
"dns": { "servers": [ ...ваши серверы..., { "type": "local", "tag": "local" } ] },
...
"handshake": { "server": "nginx", "server_port": 8444, "domain_resolver": "local" }
```
Скрипт установки после запуска проверяет, что nginx доходит до каждой цели маршрутов, и
предупреждает о такой ссылке. `CHAMELEON_DECOY` - это адрес `host:port`, а не папка сайта:
папку задаёт `CHAMELEON_SITE_DIR`.

xray подключается так же. Он умеет принимать PROXY-заголовок
(`"sockopt": { "acceptProxyProtocol": true }`), но маршрут всё равно снимает заголовок:
включать это в xray не нужно.

Проверка: `echo | openssl s_client -connect IP:443 -servername ДОМЕН | grep subject` для
каждого домена. Журнал маршрутов: `docker logs chameleon-nginx | grep sni-routes`.

### Мало места на диске

Сборка образов на сервере требует около 4 ГБ свободного места: скрипт проверяет это
заранее. Если места меньше, соберите образы на своём компьютере (нужен Docker) и перенесите
готовые, это около 0,5 ГБ:

```bash
# на компьютере, в корне репозитория
docker compose --profile panel build
docker save chameleon-server chameleon-nginx chameleon-panel -o chameleon-images.tar
scp chameleon-images.tar root@IP_VPS:/root/

# на VPS
docker load -i /root/chameleon-images.tar && rm /root/chameleon-images.tar
curl -fsSL https://raw.githubusercontent.com/13cyberpunk02/Chameleon/master/scripts/install-docker.sh | sudo bash -s -- --no-build
```

Образы собираются под процессор компьютера: для VPS на ARM добавьте
`DOCKER_DEFAULT_PLATFORM=linux/arm64` перед `docker compose build`.

---

## 2. Клиент на Windows 10

Нужен .NET 9 SDK (или Runtime для готового бинарника).

### Вариант А: запуск из исходников
```powershell
dotnet run --project src/Chameleon.Client -- IP_VPS:443 <PUBKEY_HEX>
```

### Вариант Б: собрать один .exe
```powershell
dotnet publish src/Chameleon.Client -c Release -r win-x64 --self-contained ^
  -p:PublishSingleFile=true -o publish
publish\Chameleon.Client.exe IP_VPS:443 <PUBKEY_HEX>
```

Аргументы:
```
Chameleon.Client <server_host:port> <server_pubkey_hex> [socks] [sni]
```
- `socks` - локальный адрес SOCKS5, по умолчанию `127.0.0.1:1080`.
- `sni` - должен совпадать с `CHAMELEON_SNI` сервера (по умолчанию совпадает).

Клиент напечатает:
```
SOCKS5-прокси слушает на 127.0.0.1:1080
```

> ChaCha20-Poly1305 на Windows 10 отсутствует в системе - клиент автоматически
> использует встроенную реализацию, никаких действий не требуется.

### Мультипуть (необязательно)
Дополнительные несущие (другой IP/CDN/ретранслятор) - через запятую:
```powershell
$env:CHAMELEON_EXTRA="IP2:443,IP3:443"
dotnet run --project src/Chameleon.Client -- IP_VPS:443 <PUBKEY_HEX>
```

---

## 3. Направить трафик в туннель

Укажите приложению/системе SOCKS5-прокси `127.0.0.1:1080`.

- **Firefox:** Настройки -> Сеть -> Ручная настройка прокси -> SOCKS v5 хост
  `127.0.0.1`, порт `1080`, «Проксировать DNS при SOCKS v5».
- **Chrome/Windows:** запустите с `--proxy-server="socks5://127.0.0.1:1080"`
  или задайте системный прокси.
- **Проверка из консоли:**
  ```powershell
  curl --socks5-hostname 127.0.0.1:1080 https://ifconfig.me
  ```
  Должен вернуть IP вашего VPS.

---

## 4. Проверка, что всё живо

На сервере: `docker compose logs -f`. На клиенте - строка про SOCKS5 и
`несущих в сессии: 1`. Если запрос через `curl --socks5-hostname` доходит -
туннель работает.

---

## Важные оговорки

- Это **исследовательский прототип**. Самоподписанный сертификат + приём любого
  серта на клиенте годятся для проверки работоспособности, но для реальной
  скрытности нужен настоящий домен, настоящий сертификат и, в идеале, пиннинг.
- **Прохождение ТСПУ не гарантировано** и проверяется только на месте, у вашего
  оператора, и заново после каждого обновления систем фильтрации.
- По умолчанию сервер принимает любого клиента, прошедшего рукопожатие с его публичным
  ключом. Чтобы пускать только добавленных клиентов, задайте `CHAMELEON_ALLOWLIST=1`.
- Криптография местами не константного времени (см. README) - не для
  высокорисковых сценариев без замены на аудированную библиотеку.
