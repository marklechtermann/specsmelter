# syntax=docker/dockerfile:1

# A test environment: SpecSmelter built from this working tree, T3 Code and Claude Code.
# Build and start it with compose, see docker/README.md.

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY . .
# MinVer reads the version from .git.
RUN git config --global --add safe.directory /src \
    && dotnet publish src/SpecSmelter.Cli -c Release -o /out

FROM node:24-bookworm-slim AS node

# The SDK stays in the image, because the gates of a .NET project need it.
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble

RUN apt-get update \
    && apt-get install -y --no-install-recommends git curl ca-certificates jq less nano procps ripgrep socat \
    && rm -rf /var/lib/apt/lists/*

COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
    && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx

ARG CLAUDE_VERSION=latest
RUN npm install -g "@anthropic-ai/claude-code@${CLAUDE_VERSION}" && claude --version

# The npm package only downloads the real program on first use. Do that now, outside the
# home folder, so that a start needs no download and the volume does not keep an old version.
ARG T3_VERSION=latest
RUN npm install -g "t3@${T3_VERSION}" \
    && T3CODE_HOME=/opt/t3 t3 --version \
    && npm uninstall -g t3 \
    && chmod -R a+rX /opt/t3 \
    && ln -s /opt/t3/runtime/versions/*/t3 /usr/local/bin/t3

COPY --from=build /out /opt/specsmelter
RUN ln -s /opt/specsmelter/specsmelter /usr/local/bin/specsmelter

COPY docker/config.yaml /opt/testenv/config.yaml
COPY --chmod=755 docker/entrypoint.sh /usr/local/bin/testenv
COPY --chmod=755 docker/t3-link.sh /usr/local/bin/t3-link

# The user has the id of the person testing, because the login of Claude Code is mounted from
# their home folder and only they may read it. The base image already has a user 1000.
# Agents commit with the name set here; ~/.gitconfig is left to the person testing.
ARG HOST_UID=1000
RUN git config --system user.name "SpecSmelter Test" \
    && git config --system user.email "specsmelter-test@localhost" \
    && userdel --remove ubuntu \
    && useradd --uid "${HOST_UID}" --create-home --shell /bin/bash factory

ENV DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true \
    DISABLE_AUTOUPDATER=1

USER factory
WORKDIR /home/factory
# The mount point must belong to the user.
RUN mkdir .claude

EXPOSE 3773 7879
CMD ["testenv"]
