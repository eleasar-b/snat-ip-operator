FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props .editorconfig ./
COPY src/SnatIpOperator/SnatIpOperator.csproj src/SnatIpOperator/
RUN dotnet restore src/SnatIpOperator/SnatIpOperator.csproj

COPY src/ src/
RUN dotnet publish src/SnatIpOperator/SnatIpOperator.csproj -c Release --no-restore -o /out

# Chiseled: kein Shell, kein Paketmanager, läuft als non-root (UID 1654)
FROM mcr.microsoft.com/dotnet/runtime:11.0-noble-chiseled AS final
WORKDIR /app
COPY --from=build /out/ ./
ENTRYPOINT ["dotnet", "SnatIpOperator.dll"]
