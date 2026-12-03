using MacroDeck.Plugin.Hosting;
using MacroDeck.Plugin.Serilog;
using SpotifyLyrics;

var plugin = MacroDeckPlugin.CreatePlugin(args)
    .UseMacroDeckLogging()
    .RegisterIntegration<LyricsIntegration>()
    .Build();

await plugin.RunAsync();
