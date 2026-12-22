# syntax=docker/dockerfile:1.12
# Tor client sidecar for the web and worker Container Apps (ADR 0013, #132, #40).
# The Tor Project publishes no client container image (only bridge and
# Snowflake images), so this builds one from the Tor Project's own Debian
# repository on a digest-pinned Debian base:
#   docker build -t freeside-tor tools/images/tor
# SOCKS5 only, on 127.0.0.1:9050, no onion services, no relay or exit.
# Rebuilt weekly (images workflow) so Tor security releases land without a
# code change; the installed version is in the image's SBOM.

FROM debian:trixie-slim@sha256:faa19aad47c2bab02ff384beff2e98af8a452d6a089015a639b502e123d48979

# The deb.torproject.org archive signing key. The build stops unless the
# downloaded key has exactly this fingerprint.
ARG TOR_ARCHIVE_KEY_FPR=A3C4F0F979CAA22CDBA8F512EE8CBC9E886DDD89

RUN set -eux; \
    export DEBIAN_FRONTEND=noninteractive; \
    apt-get update; \
    apt-get install -y --no-install-recommends ca-certificates curl gnupg; \
    curl -fsSL --proto '=https' --tlsv1.2 \
      "https://deb.torproject.org/torproject.org/${TOR_ARCHIVE_KEY_FPR}.asc" -o /tmp/tor.asc; \
    test "$(gpg --show-keys --with-colons /tmp/tor.asc | awk -F: '$1 == "fpr" { print $10; exit }')" = "${TOR_ARCHIVE_KEY_FPR}"; \
    gpg --dearmor < /tmp/tor.asc > /usr/share/keyrings/deb.torproject.org-keyring.gpg; \
    printf 'Types: deb\nURIs: https://deb.torproject.org/torproject.org\nSuites: trixie\nComponents: main\nSigned-By: /usr/share/keyrings/deb.torproject.org-keyring.gpg\n' \
      > /etc/apt/sources.list.d/tor.sources; \
    apt-get update; \
    apt-get install -y --no-install-recommends tor deb.torproject.org-keyring; \
    apt-get purge -y --auto-remove curl gnupg; \
    rm -rf /var/lib/apt/lists/* /tmp/tor.asc; \
    tor --version

COPY --chown=root:root --chmod=0444 torrc /etc/tor/torrc

# debian-tor is the package's own unprivileged user. Its data directory is the
# only writable path Tor needs.
RUN install -d -o debian-tor -g debian-tor -m 0700 /var/lib/tor
USER debian-tor

EXPOSE 9050
ENTRYPOINT ["tor", "-f", "/etc/tor/torrc"]
