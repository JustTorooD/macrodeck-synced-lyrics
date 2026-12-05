using MacroDeck.Sdk.Variables;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

/// <summary>
/// Macro Deck variables with the song and the line being sung, for other buttons, scripts and stream overlays.
/// They change while a lyrics widget is shown, since that is when the song is followed.
/// </summary>
public sealed class LyricsVariables(ILogger logger)
{
    public const string Title = "synced_lyrics_title";
    public const string Artist = "synced_lyrics_artist";
    public const string Line = "synced_lyrics_line";
    public const string Next = "synced_lyrics_next";

    public static readonly string[] Names = [Title, Artist, Line, Next];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _values = [];
    private IVariableApi? _api;
    private Dictionary<string, Guid> _ids = [];

    // The one engine whose song and line the variables show: two widgets set to different lyrics sources or delays
    // split and time lines differently, and would make the variables flip between them many times a second.
    private object? _owner;

    /// <summary>Finds or creates the variables. A host without variables leaves them unset; the widget still works.</summary>
    public async Task AttachAsync(IVariableApi api)
    {
        try
        {
            var ids = new Dictionary<string, Guid>();
            foreach (var name in Names)
            {
                var handle = await api.GetByNameAsync(name) ?? await api.CreateAsync(name, VariableType.Text, "", null, null!);
                ids[name] = handle.Id;
            }

            lock (_gate)
            {
                (_api, _ids) = (api, ids);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not set up the lyrics variables");
        }
    }

    /// <summary>Gives the variables to <paramref name="owner"/>, the engine a widget was opened for last.</summary>
    public void Claim(object owner)
    {
        lock (_gate)
        {
            _owner = owner;
        }
    }

    /// <summary>Lets another engine take the variables, once <paramref name="owner"/> stopped.</summary>
    public void Release(object owner)
    {
        lock (_gate)
        {
            if (_owner == owner)
            {
                _owner = null;
            }
        }
    }

    /// <summary>
    /// Sets the variables for <paramref name="from"/>, if it owns them or no one does; only values that changed are
    /// sent, so calling it every frame is cheap.
    /// </summary>
    public void Publish(object from, string title, string artist, string line, string next)
    {
        IVariableApi? api;
        List<(Guid Id, string Value)> changed = [];
        lock (_gate)
        {
            _owner ??= from;
            if (_owner != from)
            {
                return;
            }

            api = _api;
            foreach (var (name, value) in new[] { (Title, title), (Artist, artist), (Line, line), (Next, next) })
            {
                if (api is not null && (!_values.TryGetValue(name, out var old) || old != value))
                {
                    _values[name] = value;
                    changed.Add((_ids[name], value));
                }
            }
        }

        foreach (var (id, value) in changed)
        {
            _ = api!.SetValueAsync(id, value).ContinueWith(
                t => logger.LogInformation(t.Exception, "Could not update a lyrics variable"),
                TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
