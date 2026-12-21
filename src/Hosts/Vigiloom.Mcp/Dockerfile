FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY . .
RUN dotnet publish src/Hosts/Vigiloom.Mcp/Vigiloom.Mcp.csproj -a "$TARGETARCH" --self-contained false -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "Vigiloom.Mcp.dll"]
