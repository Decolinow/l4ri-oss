FROM node:20-alpine AS build
WORKDIR /workspace

COPY frontend/packages/web/package*.json frontend/packages/web/
COPY frontend/apps/oss-web/package*.json frontend/apps/oss-web/
RUN npm --prefix frontend/packages/web ci
RUN npm --prefix frontend/apps/oss-web ci

COPY LICENSE ./LICENSE
COPY NOTICE ./NOTICE
COPY THIRD-PARTY-NOTICES.md ./THIRD-PARTY-NOTICES.md
COPY frontend/ ./frontend/
RUN npm --prefix frontend/packages/web run build
RUN npm --prefix frontend/apps/oss-web run check:boundary
RUN npm --prefix frontend/apps/oss-web run build

# Unprivileged runtime: numeric user 101, port 8080, pid file and temporary paths under /tmp.
# The tag is pinned to an exact version (stable line 1.30, digest sha256:f5116ed4606f3eb015dd4a8e28cb9b351476dc0ad4bc6e9f93b19cec130cdf03 on Docker Hub, 2026-11-23); bump it deliberately.
FROM nginxinc/nginx-unprivileged:1.30.6-alpine AS runtime
COPY --from=build /workspace/frontend/apps/oss-web/dist/ /usr/share/nginx/html/
COPY --from=build /workspace/LICENSE /usr/share/nginx/html/LICENSE
COPY --from=build /workspace/NOTICE /usr/share/nginx/html/NOTICE
# The bundle serves the Inter font (SIL OFL 1.1), whose license requires its notice to accompany the font files.
COPY --from=build /workspace/THIRD-PARTY-NOTICES.md /usr/share/nginx/html/THIRD-PARTY-NOTICES.md
COPY frontend/apps/oss-web/nginx.conf /etc/nginx/conf.d/default.conf
COPY --chmod=755 frontend/apps/oss-web/scripts/render-runtime-config.sh /docker-entrypoint.d/05-render-lari-config.sh
# LARI_API_URL is the API URL browsers use, not the web port.
ENV LARI_API_URL=http://localhost:8080
# Runtime config.js is written here (a writable /tmp volume); nginx.conf serves it from the same path.
ENV LARI_RUNTIME_CONFIG_DIR=/tmp/lari-runtime
USER 101
EXPOSE 8080
CMD ["nginx", "-g", "daemon off;"]
