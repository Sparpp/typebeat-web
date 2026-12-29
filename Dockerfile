FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
# CI stages the browser publish in wwwroot before sending the build context.
# No private checkout, package feed credentials or client SDK are needed here.
# Restore still requires the local feed directory declared in nuget.config.
RUN mkdir -p external/packages \
    && dotnet publish src/Typebeat.Web/Typebeat.Web.csproj -c Release -o /app \
    && cd /app/wwwroot/client \
    && for asset in main.js packs.js logo.png menu-background-4.jpg _framework/dotnet.js _framework/Typebeat.Play.*wasm \
        packs/core.pack packs/fonts.pack packs/samples.pack packs/extra.pack packs/shaders.pack packs/notices.txt \
        packs/sys.dic.pack packs/unk.dic.pack packs/char.bin.pack packs/matrix.bin.pack; do \
        test -s "$asset" || { echo "Missing browser asset $asset. Run python3 src/Typebeat.Play/build.py before docker build."; exit 1; }; \
       done

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# libgssapi-krb5-2: Npgsql probes for Kerberos support at startup; without the lib it logs a
# loud (harmless) error on every boot. We use password auth, but clean logs are worth it.
# ffmpeg: PreviewGenerator shells out to it to clip 30 s beatmap previews at upload time (its
# absence degrades to "no preview", silently). --no-install-recommends keeps the image lean.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgssapi-krb5-2 ffmpeg \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Typebeat.Web.dll"]
