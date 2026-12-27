FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
COPY SongVoter.csproj packages.lock.json ./
RUN dotnet restore --locked-mode
COPY . .
COPY appsettings.example.json appsettings.json
RUN dotnet publish -c Release --no-restore -o /app/publish

FROM build AS test
RUN dotnet restore tests/SongVoter.Tests --locked-mode && dotnet test tests/SongVoter.Tests --no-restore --filter Category=Unit

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS final
RUN apt-get update && apt-get install -y --only-upgrade --no-install-recommends libc6 libc-bin && rm -rf /var/lib/apt/lists/*
WORKDIR /app
EXPOSE 4200
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "Coflnet.SongVoter.dll"]
