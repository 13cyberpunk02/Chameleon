# nginx перед Chameleon: проброс 443 (с маршрутами по SNI), проверки Let's Encrypt на 80
# и сайт-прикрытие.
FROM nginx:1.29-alpine
# openssl - для временного сертификата сайта, который создаётся при каждом запуске.
RUN apk add --no-cache openssl && rm -f /etc/nginx/conf.d/default.conf && mkdir -p /var/www/acme /etc/nginx/certs
COPY nginx.conf site.conf /etc/nginx/
COPY --chmod=755 30-sni-routes.sh 40-site-certs.sh /docker-entrypoint.d/
COPY templates/ /etc/nginx/templates/
COPY site/ /usr/share/nginx/site/
EXPOSE 80 443
