# syntax=docker/dockerfile:1

# Builds the linux binary from source and ships it alone in a minimal image. Skia comes as the
# NoDependencies native asset and the .NET runtime is bundled into the single file, so the
# final image needs nothing beyond libc and the handful of libraries runtime-deps provides.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

# Restore first, so editing a source file does not re-download the packages.
COPY swmaprenderer.csproj ./
RUN case "$TARGETARCH" in \
        amd64) echo linux-x64 > /rid ;; \
        arm64) echo linux-arm64 > /rid ;; \
        *) echo "unsupported architecture: $TARGETARCH" >&2; exit 1 ;; \
    esac \
    && dotnet restore swmaprenderer.csproj -r "$(cat /rid)"

COPY . .
RUN dotnet publish swmaprenderer.csproj \
        --no-restore \
        --configuration Release \
        --runtime "$(cat /rid)" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:DebugType=none \
        --output /out \
    && find /out -name '*.pdb' -delete

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
COPY --from=build /out/ /app/

# The binary is put on the PATH, so that a render can also be started inside the running container
# with `docker exec` (by hand, or by a scheduler such as ofelia's job-exec). Its own directory
# stays /app, because appsettings.json is read from there.
RUN ln -s /app/swmaprenderer /usr/local/bin/swmaprenderer

# curl lets a scheduler inside the container trigger a render through POST /render, the base image
# having no HTTP client of its own.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

# The port `--serve` listens on, for `POST /render`. The default address only accepts connections
# from inside the container, so the image sets one that takes them from the host too. Publish it
# with -p to reach it.
ENV SWMAP_Render__Listen=http://0.0.0.0:8080/
EXPOSE 8080

# appsettings.json is read from the binary's directory, but --data and every other path
# resolve against the working directory. Mount the client folder and an output folder here:
#
#   docker run -d --name swmaprenderer -p 8080:8080 -v "$PWD:/data" swmaprenderer
#   docker exec swmaprenderer swmaprenderer --data client --map 1 -x 1440 -y 1688 -o map.png
#
# A one-off run passes its own switches: `docker run --rm -v "$PWD:/data" swmaprenderer --map 1 ...`.
WORKDIR /data

# The image's entrypoint is the renderer, with no default arguments. A bare `docker run` therefore
# renders once with the appsettings.json defaults into /data and exits. Pass `--serve` to listen on
# port 8080 for `POST /render` instead, for example `docker run ... swmaprenderer --serve`.
# The renderer is PID 1 here and shuts down on SIGTERM itself, so no wrapper shell is needed. Open a
# shell in the image with `--entrypoint sh`.
ENTRYPOINT ["/app/swmaprenderer"]
