FROM node:22-alpine AS build
WORKDIR /app

COPY package.json package-lock.json ./
RUN npm ci

COPY . .
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.29-alpine-slim

USER root
RUN apk upgrade --no-cache

ENV BACKEND_UPSTREAM=http://backend:80 \
    NGINX_ENVSUBST_FILTER=^BACKEND_UPSTREAM$

COPY --chown=101:101 nginx.conf /etc/nginx/templates/default.conf.template
COPY --chown=101:101 --from=build /app/dist /usr/share/nginx/html

USER 101
EXPOSE 8080

HEALTHCHECK --interval=15s --timeout=5s --start-period=10s --retries=3 \
    CMD wget -qO- http://127.0.0.1:8080/ >/dev/null 2>&1 || exit 1
