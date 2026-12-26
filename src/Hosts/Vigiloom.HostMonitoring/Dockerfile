FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS source
ARG TARGETARCH
WORKDIR /src
COPY . .
RUN dotnet restore src/Hosts/Vigiloom.Migrator/Vigiloom.Migrator.csproj -a "$TARGETARCH" \
    && dotnet restore src/Hosts/Vigiloom.Web/Vigiloom.Web.csproj -a "$TARGETARCH" \
    && dotnet restore src/Hosts/Vigiloom.Gateway/Vigiloom.Gateway.csproj -a "$TARGETARCH"

FROM source AS build
RUN dotnet publish src/Hosts/Vigiloom.HostMonitoring/Vigiloom.HostMonitoring.csproj --no-restore -a "$TARGETARCH" --self-contained false -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /out .
COPY docker/scripts/compose-instance.sh /app/compose-instance.sh
ENTRYPOINT ["/bin/bash", "/app/compose-instance.sh", "dotnet", "Vigiloom.HostMonitoring.dll"]
