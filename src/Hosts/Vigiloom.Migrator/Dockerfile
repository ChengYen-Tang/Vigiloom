FROM mcr.microsoft.com/dotnet/sdk:10.0 AS source
WORKDIR /src
COPY . .
RUN dotnet restore src/Hosts/Vigiloom.Migrator/Vigiloom.Migrator.csproj \
    && dotnet restore src/Hosts/Vigiloom.Web/Vigiloom.Web.csproj \
    && dotnet restore src/Hosts/Vigiloom.Gateway/Vigiloom.Gateway.csproj

FROM source AS build
RUN dotnet publish src/Hosts/Vigiloom.Migrator/Vigiloom.Migrator.csproj --no-restore -c Release -o /out /p:UseAppHost=false /p:ErrorOnDuplicatePublishOutputFiles=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "Vigiloom.Migrator.dll"]
