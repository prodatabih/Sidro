# Stage 1: Build React PWA (sidro-web)
FROM node:22-alpine AS web-build
WORKDIR /web
COPY src/sidro-web/package*.json ./
RUN npm ci
COPY src/sidro-web/ ./
RUN npm run build

# Stage 2: Publish .NET 10 Sidro.Api
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Sidro.Core/ src/Sidro.Core/
COPY src/Sidro.Data/ src/Sidro.Data/
COPY src/Sidro.Vault/ src/Sidro.Vault/
COPY src/Sidro.Mcp/ src/Sidro.Mcp/
COPY src/Sidro.Api/ src/Sidro.Api/
COPY --from=web-build /Sidro.Api/wwwroot/ src/Sidro.Api/wwwroot/
RUN dotnet publish src/Sidro.Api/Sidro.Api.csproj -c Release -o /app/publish

# Stage 3: Minimal Linux runtime with Tesseract OCR + libsodium + bos/hrv/srp_latn/eng models
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends \
      curl ca-certificates tesseract-ocr libfontconfig1 libsodium23 \
    && rm -rf /var/lib/apt/lists/*

RUN mkdir -p /app/tessdata /data && \
    for lang in bos hrv srp_latn eng; do \
      curl -fsSL "https://github.com/tesseract-ocr/tessdata_fast/raw/main/${lang}.traineddata" \
        -o "/app/tessdata/${lang}.traineddata"; \
    done

COPY --from=dotnet-build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production \
    Sidro__Mode=Server \
    Sidro__ListenUrl=http://0.0.0.0:5180 \
    Sidro__DataDirectory=/data \
    Sidro__TessdataDirectory=/app/tessdata

VOLUME ["/data"]
EXPOSE 5180

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
  CMD curl -fsS http://127.0.0.1:5180/ > /dev/null || exit 1

ENTRYPOINT ["dotnet", "Sidro.Api.dll"]
