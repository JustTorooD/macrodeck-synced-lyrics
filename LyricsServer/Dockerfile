# Built from the repository root: docker compose -f LyricsServer/compose.yaml up -d --build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY SpotifyLyrics/Lyrics.cs SpotifyLyrics/LyricsSources.cs SpotifyLyrics/LyricsCache.cs SpotifyLyrics/Romanization.cs SpotifyLyrics/
COPY LyricsServer/LyricsServer.csproj LyricsServer/Program.cs LyricsServer/LyricsStore.cs LyricsServer/Pinyin.cs LyricsServer/Romaji.cs LyricsServer/Indic.cs LyricsServer/pinyin.txt LyricsServer/indic.txt LyricsServer/Admin.cs LyricsServer/Discord.cs LyricsServer/Sessions.cs LyricsServer/admin.html LyricsServer/
RUN dotnet publish LyricsServer/LyricsServer.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV LYRICS_DATA=/data ASPNETCORE_HTTP_PORTS=8080
USER app
ENTRYPOINT ["dotnet", "LyricsServer.dll"]
