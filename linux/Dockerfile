# Dev Linux: the App Builder's one working container (no desktop, no RDP). Rootless Docker inside, coding CLIs, tool chain.
# Build: docker build -t dev-linux:0.1.0 linux/   (no secret is in this image)
FROM debian:13

ARG DEV_USER=dev
ARG CLAUDE_CODE_VERSION=2.1.346
ARG CODEX_VERSION=0.177.3

ENV DEBIAN_FRONTEND=noninteractive LANG=de_DE.UTF-8 LC_ALL=de_DE.UTF-8 TZ=Europe/Berlin \
    DEV_USER=${DEV_USER} DISABLE_AUTOUPDATER=1

RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl gnupg locales tzdata \
 && sed -i 's/^# *\(de_DE.UTF-8\|en_US.UTF-8\)/\1/' /etc/locale.gen && locale-gen \
 && ln -sf /usr/share/zoneinfo/$TZ /etc/localtime \
 && rm -rf /var/lib/apt/lists/*

# Package sources: Docker, Microsoft (.NET), NodeSource (Node 26 is the current LTS "Lithium", checked 2026-12-12), GitHub CLI.
RUN install -m 0755 -d /etc/apt/keyrings \
 && curl -fsSL https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc \
 && echo "deb [arch=amd64 signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian trixie stable" > /etc/apt/sources.list.d/docker.list \
 && curl -fsSL https://packages.microsoft.com/config/debian/13/packages-microsoft-prod.deb -o /tmp/ms.deb && dpkg -i /tmp/ms.deb && rm /tmp/ms.deb \
 && curl -fsSL https://deb.nodesource.com/gpgkey/nodesource-repo.gpg.key | gpg --dearmor -o /etc/apt/keyrings/nodesource.gpg \
 && echo "deb [arch=amd64 signed-by=/etc/apt/keyrings/nodesource.gpg] https://deb.nodesource.com/node_26.x nodistro main" > /etc/apt/sources.list.d/nodesource.list \
 && curl -fsSL https://cli.github.com/packages/githubcli-archive-keyring.gpg -o /etc/apt/keyrings/githubcli.gpg \
 && echo "deb [arch=amd64 signed-by=/etc/apt/keyrings/githubcli.gpg] https://cli.github.com/packages stable main" > /etc/apt/sources.list.d/github-cli.list

# Tool chain (chromium is for headless use only)
RUN apt-get update && apt-get install -y --no-install-recommends \
      tini docker-ce docker-ce-cli containerd.io docker-ce-rootless-extras docker-buildx-plugin docker-compose-plugin \
      uidmap slirp4netns fuse-overlayfs iptables kmod libcap2-bin \
      dotnet-sdk-10.0 nodejs gh git git-lfs build-essential python3 \
      jq ripgrep fd-find tmux rsync openssh-server openssh-client \
      chromium fonts-noto-core postgresql-client procps iproute2 bubblewrap less nano \
 && rm -rf /var/lib/apt/lists/*

# Coding CLIs, exact versions (update by changing the build args). DISABLE_AUTOUPDATER=1 above: the image version is the version.
RUN npm install -g "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" "@openai/codex@${CODEX_VERSION}" && npm cache clean --force

# The user (uid/gid 1000; the home folder volume depends on both).
# newuidmap/newgidmap get file capabilities instead of the setuid bit: with setuid root the write to uid_map is refused inside a container
# without CAP_SYS_ADMIN, and the rootless Docker daemon could not start (measured in the probe, 2026-11-26).
RUN groupadd -g 1000 "$DEV_USER" && useradd -m -u 1000 -g 1000 -s /bin/bash "$DEV_USER" \
 && echo "$DEV_USER:100000:65536" > /etc/subuid && echo "$DEV_USER:100000:65536" > /etc/subgid \
 && chmod u-s /usr/bin/newuidmap /usr/bin/newgidmap \
 && setcap cap_setuid=ep /usr/bin/newuidmap && setcap cap_setgid=ep /usr/bin/newgidmap \
 && mkdir -p /var/lib/dev /run/sshd

COPY rootfs/ /
RUN chmod 755 /usr/local/bin/dev-entrypoint /usr/local/bin/devq

VOLUME ["/home/${DEV_USER}", "/var/lib/dev"]
EXPOSE 22
ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/dev-entrypoint"]
