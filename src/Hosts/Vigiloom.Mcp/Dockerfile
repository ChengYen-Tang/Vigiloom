FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY . .
RUN dotnet publish src/Hosts/Vigiloom.Mcp/Vigiloom.Mcp.csproj -a "$TARGETARCH" --self-contained false -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /out .
COPY docker/scripts/compose-instance.sh /app/compose-instance.sh
ENTRYPOINT ["/bin/bash", "/app/compose-instance.sh", "dotnet", "Vigiloom.Mcp.dll"]
