# Build the static SPA, then serve it from unprivileged nginx which also reverse-proxies /api to the API.
FROM node:22-alpine AS build
WORKDIR /ui
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.27-alpine AS runtime
# API_UPSTREAM is substituted into the config at container start (nginx envsubst templates).
ENV API_UPSTREAM=http://api:8080
COPY nginx.conf.template /etc/nginx/templates/default.conf.template
COPY security-headers.conf /etc/nginx/security-headers.conf
COPY --from=build /ui/dist /usr/share/nginx/html
EXPOSE 8080
