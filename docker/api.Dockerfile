# syntax=docker/dockerfile:1.7
# Kotoba API: managed code only (API, auth, FSRS, tokenizer, importers, exports, general/llm queues).
# Build context: server/
FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble AS build
WORKDIR /build
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY third_party/ third_party/
COPY src/ src/
RUN dotnet publish src/Kotoba.Api/Kotoba.Api.csproj -c Release -r linux-x64 --self-contained false \
      -p:UseAppHost=false -o /app

# chiseled-extra = distroless + ICU (never plain chiseled/alpine: NFKC would silently be a no-op).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    Kotoba__DataRoot=/data \
    DOTNET_gcServer=0
USER 1654
EXPOSE 8080
# No shell in chiseled images: the app has a --healthcheck mode. The worker waits for "healthy"
# (migrations done); --start-interval makes that quick on Docker 25+, older engines ignore it.
HEALTHCHECK --interval=30s --timeout=5s --start-period=120s --start-interval=3s --retries=3 CMD ["dotnet", "/app/Kotoba.Api.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "/app/Kotoba.Api.dll"]
