# syntax=docker/dockerfile:1
#
# Reference image of a game host built on this framework (slice 021, FG-038). Guide: framework/docs/guides/container.md.
# [VERIFY] Never built with Docker in the framework repository (no Docker on its build machines): the RUN commands were run
# outside Docker against the framework's SampleHost (publish, --check-config of every flavor) and the test filter switch was
# checked; record the first docker build / docker run of a game in the guide.
#
# Use: copy this file to the GAME repository root as `Dockerfile` and templates/container/dockerignore as `.dockerignore`;
# set the ARG defaults below (solution, host project, host assembly, flavors). The build context is the whole game repository
# (its solution, its tests for the test stage, the framework submodule). Keep the developer flavor out of the image in the host
# project: <Content Update="appsettings.Local.json" CopyToPublishDirectory="Never" />; every flavor file that is published
# (Dev included) ships in the image and must hold no real secret. Build from the game root, submodule at its tag:
#
#   git submodule update --init
#   git -C framework describe --tags --exact-match          # the pinned tag: the image cannot check it (no .git, below)
#   docker build --build-arg GIT_SHA=$(git rev-parse HEAD) -t <game>-server:<git sha> .
#
# No secret, certificate, flavor or dev-tool switch is baked in: everything is set when the container runs
# (ASPNETCORE_ENVIRONMENT, Couchbase__*, ...). The container listens on HTTP 8080; TLS ends at the proxy in front of it.
# The framework repository itself never contains a file named Dockerfile within 3 levels of its root: build pipelines that
# look for one (find -maxdepth 3 -name Dockerfile) would build it from a game checkout (ContainerTemplateTests).

# Exactly the SDK of global.json (framework/global.json, copied to the game root on every framework bump).
ARG SDK_VERSION=10.0.403

FROM mcr.microsoft.com/dotnet/sdk:${SDK_VERSION} AS build
# The game's solution, host project and host assembly name (the published <assembly>.dll).
ARG SOLUTION=Game.slnx
ARG HOST_PROJECT=src/Game.Host/Game.Host.csproj
ARG HOST_ASSEMBLY=Game.Host
# Flavors (ASPNETCORE_ENVIRONMENT values) whose game config the image must pass; Local is a developer flavor, not an image one.
ARG CHECK_FLAVORS="Dev Beta Uat Live"
# The build context has no .git (dockerignore), so a test that asks git (the framework submodule tag, a tracked-files check)
# cannot run here: mark such tests [Trait("Category", "RequiresGit")] (or skip them when .git is absent) and leave the tag
# check to the pipeline's checkout step.
ARG TEST_FILTER="--filter-not-trait Category=RequiresGit"
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
WORKDIR /src
COPY . .

# Test stage: an image exists only for a commit that builds with 0 warnings (TreatWarningsAsErrors through
# framework/build/GameServer.Consumer.props) and whose tests pass, the game's config tests included. NuGet packages live in a
# BuildKit cache mount, not in a layer.
RUN --mount=type=cache,id=gameserver-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet build "$SOLUTION" -c Release \
    && dotnet test --solution "$SOLUTION" -c Release --no-build $TEST_FILTER

# Not --no-build: the framework projects are not in the game's solution, so the solution build compiles them in their default
# Debug configuration and a --no-build publish fails with MSB3030 (FG-038). The project publish builds the Release assemblies.
RUN --mount=type=cache,id=gameserver-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet publish "$HOST_PROJECT" -c Release -o /app

# Config check of the published binary (FG-037): every flavor's game config (manifest, files, module rules, catalogs, bundle
# size) with no store, secret, endpoint or port; exit 1 fails the build. Logs and analytics point outside /app so that no
# state of the check can reach the runtime image (the check writes none today).
RUN cd /app \
    && for flavor in $CHECK_FLAVORS; do \
        ASPNETCORE_ENVIRONMENT="$flavor" \
        Observability__Logging__Directory=/tmp/check-config/logs \
        GameServer__Analytics__Directory=/tmp/check-config/analytics \
        dotnet "$HOST_ASSEMBLY.dll" --check-config || exit 1; \
    done \
    && rm -rf /tmp/check-config

# Ubuntu 24.04 with tzdata (GameServer:Analytics:TimeZone); not -alpine or -noble-chiseled, which have no time zone data
# (-noble-chiseled-extra has it, but has no shell for the ENTRYPOINT below).
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG HOST_ASSEMBLY=Game.Host
WORKDIR /app

# Logs and analytics outside /app (owned by root), writable by the non-root user `app` (UID/GID 1654 in the .NET images): a
# volume mounted there must be writable by 1654 (Kubernetes securityContext.fsGroup: 1654, or chown 1654).
RUN mkdir -p /var/lib/gameserver/logs /var/lib/gameserver/analytics \
    && chown -R app:app /var/lib/gameserver
ENV Observability__Logging__Directory=/var/lib/gameserver/logs \
    GameServer__Analytics__Directory=/var/lib/gameserver/analytics \
    HOST_ASSEMBLY=${HOST_ASSEMBLY}

# Content root = /app (the working directory): appsettings*.json and config/ ship inside the image; a config change is a new image.
COPY --from=build /app .

# The context has no .git, so the commit comes in as a build argument (pipeline: GIT_SHA=$CI_COMMIT_SHA). Declared last so
# only this label depends on the commit.
ARG GIT_SHA=unknown
LABEL org.opencontainers.image.revision="${GIT_SHA}"

# Numeric user (APP_UID = 1654 in the .NET images), so Kubernetes runAsNonRoot can verify it is not root.
USER $APP_UID
# ASPNETCORE_HTTP_PORTS=8080 comes from the base image ([VERIFY] in the guide).
EXPOSE 8080
# exec: dotnet is PID 1 and receives SIGTERM (graceful shutdown). Arguments after the image name reach the host, so the same
# image runs the modes: `docker run <image> --check-config`, `docker run <image> --provision`.
ENTRYPOINT ["/bin/sh", "-c", "exec dotnet \"/app/$HOST_ASSEMBLY.dll\" \"$@\"", "--"]
