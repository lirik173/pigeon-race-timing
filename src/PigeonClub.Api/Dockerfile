# syntax=docker/dockerfile:1
# Build context: repository root (see docker-compose.yml).
# Multi-arch safe: the SDK stage runs on the build host's platform and produces a portable
# framework-dependent app (no RID), which runs unchanged on linux/amd64 and linux/arm64.

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY src/PigeonClub.Domain/PigeonClub.Domain.csproj src/PigeonClub.Domain/
COPY src/PigeonClub.Api/PigeonClub.Api.csproj src/PigeonClub.Api/
RUN dotnet restore src/PigeonClub.Api/PigeonClub.Api.csproj
COPY src/PigeonClub.Domain/ src/PigeonClub.Domain/
COPY src/PigeonClub.Api/ src/PigeonClub.Api/
RUN dotnet publish src/PigeonClub.Api/PigeonClub.Api.csproj -c Release -o /app --no-restore -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
# busybox wget is used by the compose healthcheck
ENTRYPOINT ["dotnet", "PigeonClub.Api.dll"]
