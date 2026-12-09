# Build context = repository root:  docker build -f src/PigeonClub.Simulator/Dockerfile .
# Multi-arch safe: the SDK stage runs on the build platform and publishes framework-dependent, RID-less IL;
# the runtime image is the official multi-arch .NET runtime (linux/amd64 + linux/arm64).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/PigeonClub.Simulator/ src/PigeonClub.Simulator/
# drop any bin/obj that came from a host or bind-mounted build
RUN rm -rf src/PigeonClub.Simulator/bin src/PigeonClub.Simulator/obj \
 && dotnet publish src/PigeonClub.Simulator/PigeonClub.Simulator.csproj -c Release -o /out --nologo

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out .
# /state is the named volume `simstate` (SPEC §2); created here so the volume inherits ownership of the non-root user
RUN mkdir -p /state && chown "$APP_UID" /state
USER $APP_UID
ENV APP_URL=http://app:8080 \
    SIM_STATE_DIR=/state \
    SIM_SEED=2026 \
    SIM_RACE_INTERVAL_SECONDS=60
VOLUME ["/state"]
ENTRYPOINT ["dotnet", "PigeonClub.Simulator.dll"]
CMD ["run"]
