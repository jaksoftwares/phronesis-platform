# syntax=docker/dockerfile:1
# Phronesis API image: chiselled (no shell, no package manager), runs as the non-root `app` user.
# The same image serves HTTP and runs the one-off commands: `migrate`, `seed`.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so dependency layers are cached between code changes.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Phronesis.Shared/Phronesis.Shared.csproj src/Phronesis.Shared/
COPY src/Phronesis.Domain/Phronesis.Domain.csproj src/Phronesis.Domain/
COPY src/Phronesis.Application/Phronesis.Application.csproj src/Phronesis.Application/
COPY src/Phronesis.Infrastructure/Phronesis.Infrastructure.csproj src/Phronesis.Infrastructure/
COPY src/Phronesis.Api/Phronesis.Api.csproj src/Phronesis.Api/
RUN dotnet restore src/Phronesis.Api/Phronesis.Api.csproj

COPY src/ src/
ARG VERSION=0.0.0
RUN dotnet publish src/Phronesis.Api/Phronesis.Api.csproj -c Release -o /out/app --no-restore \
      -p:ContinuousIntegrationBuild=true -p:Version=${VERSION} \
 && mkdir -p /out/data/files

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /out/app ./
# Private uploads volume; owned by the app user so a fresh named volume is writable.
COPY --from=build --chown=1654:1654 /out/data /data

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0 \
    DOTNET_GCConserveMemory=5
USER 1654
EXPOSE 8080
ENTRYPOINT ["dotnet", "Phronesis.Api.dll"]
