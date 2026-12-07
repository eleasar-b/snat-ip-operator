FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props .editorconfig ./
COPY src/SnatIpOperator/SnatIpOperator.csproj src/SnatIpOperator/
RUN dotnet restore src/SnatIpOperator/SnatIpOperator.csproj

COPY src/ src/
RUN dotnet publish src/SnatIpOperator/SnatIpOperator.csproj -c Release --no-restore -o /out

# Chiseled: no shell, no package manager, runs as non-root (UID 1654)
FROM mcr.microsoft.com/dotnet/runtime:11.0-resolute-chiseled AS final
WORKDIR /app
COPY --from=build /out/ ./
ENTRYPOINT ["dotnet", "SnatIpOperator.dll"]
