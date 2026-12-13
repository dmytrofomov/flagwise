# One Dockerfile: docker-compose passes SERVICE=Accounts|Posts|Reports|Moderation.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG SERVICE
WORKDIR /src

# Project and package files first, so the restore is cached until one of them changes.
# --locked-mode fails the build if the dependency graph differs from packages.lock.json.
COPY global.json Directory.Build.props Directory.Packages.props nuget.config ./
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/packages.lock.json src/BuildingBlocks/
COPY src/Services/${SERVICE}/${SERVICE}.Core/${SERVICE}.Core.csproj src/Services/${SERVICE}/${SERVICE}.Core/packages.lock.json src/Services/${SERVICE}/${SERVICE}.Core/
COPY src/Services/${SERVICE}/${SERVICE}.Api/${SERVICE}.Api.csproj src/Services/${SERVICE}/${SERVICE}.Api/packages.lock.json src/Services/${SERVICE}/${SERVICE}.Api/
RUN dotnet restore src/Services/${SERVICE}/${SERVICE}.Api/${SERVICE}.Api.csproj --locked-mode

COPY src/BuildingBlocks/ src/BuildingBlocks/
COPY src/Services/${SERVICE}/${SERVICE}.Core/ src/Services/${SERVICE}/${SERVICE}.Core/
COPY src/Services/${SERVICE}/${SERVICE}.Api/ src/Services/${SERVICE}/${SERVICE}.Api/
RUN dotnet publish src/Services/${SERVICE}/${SERVICE}.Api/${SERVICE}.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0
ARG SERVICE
WORKDIR /app
COPY --from=build /app .
ENV APP_DLL=${SERVICE}.Api.dll     ASPNETCORE_HTTP_PORTS=8080
USER app
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_DLL\" \"$@\"", "--"]
