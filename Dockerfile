FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/OsrsChannelBot/OsrsChannelBot.csproj src/OsrsChannelBot/
RUN dotnet restore src/OsrsChannelBot/OsrsChannelBot.csproj
COPY src/ src/
RUN dotnet publish src/OsrsChannelBot/OsrsChannelBot.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .
# SQLite and transcript scratch space; mount a persistent local volume here.
VOLUME /app/data
ENV DOTNET_ENVIRONMENT=Production
ENTRYPOINT ["dotnet", "OsrsChannelBot.dll"]
