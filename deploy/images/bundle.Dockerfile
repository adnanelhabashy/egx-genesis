# One static frontend bundle (ADR-0025): the Runtime or the Studio. Build context: the repository root.
#
#   EGX_BUNDLE_BASE   URL prefix the bundle is served under; the load balancer strips it again
#   EGX_BUNDLE_ENTRY  HTML entry inside web/, and the document nginx serves for unknown paths
#
# The bundle is built here, so an image is built from the repository alone with no host toolchain.
FROM node:24-alpine@sha256:c20202e30389495313c0525dea9595a486ff2b09dda6bdf40bf95706e2498a54 AS web
ARG EGX_BUNDLE_BASE=/runtime/
ARG EGX_BUNDLE_ENTRY=runtime.html
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
ENV EGX_BUNDLE_BASE=${EGX_BUNDLE_BASE} \
    EGX_BUNDLE_ENTRY=${EGX_BUNDLE_ENTRY}
RUN npm run build

FROM nginx:1.29-alpine@sha256:5616878291a2eed594aee8db4dade5878cf7edcb475e59193904b198d9b830de AS runtime
ARG EGX_BUNDLE_ENTRY=runtime.html
# The image's entrypoint substitutes ${EGX_BUNDLE_ENTRY} into the template at container start.
ENV EGX_BUNDLE_ENTRY=${EGX_BUNDLE_ENTRY}
COPY deploy/nginx/bundle.conf.template /etc/nginx/templates/default.conf.template
COPY --chmod=755 deploy/nginx/publish-assets.sh /docker-entrypoint.d/40-publish-assets.sh
COPY --from=web /web/dist/ /usr/share/nginx/html/
EXPOSE 8080
