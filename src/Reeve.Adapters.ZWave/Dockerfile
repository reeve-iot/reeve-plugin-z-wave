# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183

FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:2794448a07118a6eaf00f29ab5d2bf44928517ce5ff86505a63a69230374f599 AS dotnet-build
WORKDIR /src

COPY nuget.config Directory.Build.props Directory.Build.targets ./
COPY tools/third-party-notices/ThirdPartyNotices.targets tools/third-party-notices/WriteThirdPartyNotices.cs tools/third-party-notices/
COPY tools/third-party-notices/licenses/ tools/third-party-notices/licenses/
COPY src/Reeve.Adapters.ZWave/ src/Reeve.Adapters.ZWave/
COPY src/Reeve.Adapters.ZWave.Contracts/ src/Reeve.Adapters.ZWave.Contracts/

WORKDIR /src/src/Reeve.Adapters.ZWave
RUN dotnet publish "Reeve.Adapters.ZWave.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM --platform=linux/amd64 node:26.13-alpine3.24@sha256:6bd9ab43c0ec0190ca7b2d193906cb8b7edf6e7f4afa43ddeccd6452710bffb5 AS node-licence

FROM node:26.13-alpine3.24@sha256:6bd9ab43c0ec0190ca7b2d193906cb8b7edf6e7f4afa43ddeccd6452710bffb5 AS node-bundle
WORKDIR /opt/zwave-js-server

COPY src/Reeve.Adapters.ZWave/package.json src/Reeve.Adapters.ZWave/package-lock.json ./
RUN npm ci --omit=dev --ignore-scripts

RUN mkdir -p bin && ln -s ../node_modules/@zwave-js/server/dist-cjs/bin/server.js bin/server.js && test -e bin/server.js

COPY tools/third-party-notices/npm-notices.mjs tools/third-party-notices/node-licences.mjs tools/third-party-notices/notices.test.mjs /tmp/third-party-notices/
COPY tools/third-party-notices/node-bundled/ /usr/local/share/licenses/node-bundled/
COPY tools/third-party-notices/licenses/ /tmp/third-party-notices/licenses/
RUN node --test /tmp/third-party-notices/notices.test.mjs
RUN node /tmp/third-party-notices/npm-notices.mjs /opt/zwave-js-server \
        "the zwave-js-server bundle of the Reeve Z-Wave adapter image" /opt/zwave-js-server/THIRD-PARTY-NOTICES.md
COPY --from=node-licence /usr/local/LICENSE /usr/local/LICENSE
RUN node /tmp/third-party-notices/node-licences.mjs /usr/local/LICENSE /usr/local/share/licenses/node-bundled

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine3.24@sha256:d39b72ad1534fa0faf52b488bffb0762df7ba269d120f0338713d4dda2a41bf5 AS runtime

LABEL org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.source="https://github.com/reeve-iot/reeve-plugin-z-wave"

COPY LICENSE /usr/share/licenses/reeve/LICENSE

RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    --mount=type=bind,source=tools/third-party-notices/alpine-licenses,target=/tmp/alpine-licenses \
    --mount=type=bind,source=tools/third-party-notices/alpine-packages,target=/tmp/alpine-packages \
    apk add --no-cache libstdc++ libgcc libatomic ca-certificates tini && \
    mkdir -p /var/lib/zwave-js /opt/zwave-js-server && \
    OS_PACKAGES_ALPINE_LICENSES=/tmp/alpine-licenses OS_PACKAGES_ALPINE_PACKAGES=/tmp/alpine-packages \
        sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md

WORKDIR /app
COPY --from=node-bundle /usr/local/bin/node /usr/local/bin/node
COPY --from=node-bundle /usr/local/LICENSE /usr/local/LICENSE
COPY --from=node-bundle /usr/local/share/licenses/node-bundled/ /usr/local/share/licenses/node-bundled/
COPY --from=dotnet-build /app/publish .
COPY --from=node-bundle /opt/zwave-js-server /opt/zwave-js-server
RUN printf '\n## Operating system packages\n\nThe operating system packages of this image, with their licences and the written offer for their source code, are listed in `/usr/share/doc/reeve/OS-PACKAGES.md`.\n' >> /app/THIRD-PARTY-NOTICES.md

ARG VERSION=0.0.0-dev
ENV REEVE_APP_VERSION=$VERSION

EXPOSE 8081

ENTRYPOINT ["/sbin/tini", "--", "dotnet", "Reeve.Adapters.ZWave.dll"]
