# nginx перед Chameleon: проброс 443, проверки Let's Encrypt на 80 и сайт-прикрытие.
FROM nginx:1.29-alpine
RUN rm -f /etc/nginx/conf.d/default.conf && mkdir -p /var/www/acme
COPY nginx.conf /etc/nginx/nginx.conf
COPY templates/ /etc/nginx/templates/
COPY site/ /usr/share/nginx/site/
EXPOSE 80 443
