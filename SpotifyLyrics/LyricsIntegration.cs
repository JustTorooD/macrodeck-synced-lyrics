using System.Text.Json;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Config.Options;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Events;
using MacroDeck.Ui.Model.Nodes;
using MacroDeck.Ui.Model.Patches;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using MacroDeck.Ui.Widgets;
using Microsoft.Extensions.Logging;

namespace SpotifyLyrics;

public sealed class LyricsIntegration : IPluginIntegration, IWidgetTypeProvider, IUiProvider
{
    // Distance between two lines, as a fraction of the tile's height.
    // 0.32: three lines fit the tile with room for each to wrap onto two lines (see DESIGN.md, Layout).
    private const double LineStep = 0.32;

    // Widget data keys; the settings fields write them, so they must never change.
    private const string SongSourceKey = "songSource";
    private const string LyricsSourceKey = "lyricsSource";
    private const string ClientIdKey = "spotifyClientId";
    private const string ReduceMotionKey = "reduceMotion";

    private static readonly LyricsFrame Sample = new(
        LyricText.Empty, new("Previous line", ""), new("Current line", "ad-lib"), new("Next line", ""), 1);

    private readonly ILogger _logger;
    private readonly LyricsSources _lyrics;
    private readonly WindowsPlayback _windows = new();
    private readonly SpotifyAccount _account;
    private readonly SpotifyPlayback _spotify;
    private readonly Dictionary<string, LyricsEngine> _engines = [];
    private readonly Lock _enginesGate = new();

    // Known before registration finishes, so a deck that asks for the widget at startup is not refused.
    private string _widgetType = "com.justtorood.synced-lyrics::lyrics";

    public LyricsIntegration(ILogger<LyricsIntegration> logger)
    {
        _logger = logger;
        _lyrics = new LyricsSources(logger);
        _account = new SpotifyAccount(logger);
        _spotify = new SpotifyPlayback(_account, logger);
    }

    public string ProviderName => "Synced Lyrics for Spotify";

    public IReadOnlyList<IActionDefinition> Actions { get; } = [];

    public IReadOnlyList<UiSurfaceDeclaration> Surfaces { get; } =
    [
        new() { Kind = UiSurfaceKinds.Widget, SessionMode = UiSessionModes.Shared },
        new() { Kind = UiSurfaceKinds.Preview, SessionMode = UiSessionModes.Shared },
        new() { Kind = UiSurfaceKinds.Config, SessionMode = UiSessionModes.Exclusive },
    ];

    public Task InitializeAsync(IIntegrationContext context) => _account.LoadAsync(context.Storage, CancellationToken.None);

    public async Task InitializeAsync(IWidgetTypeProviderContext context, CancellationToken cancellationToken)
    {
        var registration = await context.RegisterWidgetTypeAsync(
            new WidgetTypeDescriptor(
                "lyrics",
                LocalizedText.FromLiteral("Synced Lyrics for Spotify"),
                LocalizedText.FromLiteral("Synced lyrics: previous, current and next line. At least 2 columns wide."),
                DataSchema: """
                    {"type":"object","properties":{
                      "backgroundColor":{"type":"string"},"border":{"type":"object"},
                      "songSource":{"type":"string"},"lyricsSource":{"type":"string"},"spotifyClientId":{"type":"string"},
                      "reduceMotion":{"type":"boolean"}}}
                    """,
                HasConfiguration: true)
            {
                AppearanceProperties = [WidgetAppearanceProperty.BackgroundColor],
            },
            cancellationToken);
        _widgetType = registration.WidgetTypeId;
    }

    public Task ShutdownAsync()
    {
        lock (_enginesGate)
        {
            foreach (var engine in _engines.Values)
            {
                engine.Dispose();
            }

            _engines.Clear();
        }

        _spotify.Dispose();
        _account.Dispose();
        _lyrics.Dispose();
        return Task.CompletedTask;
    }

    public Task<IUiSession?> CreateSessionAsync(UiSessionRequest request, CancellationToken cancellationToken)
    {
        var surface = request.Surface;
        if (UiWidgetSurface.IsConfigurationFor(surface, _widgetType))
        {
            var origin = new OriginHolder();
            return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, Configuration(surface, origin)), null, origin));
        }

        if (!UiWidgetSurface.IsFor(surface, _widgetType))
        {
            return Task.FromResult<IUiSession?>(null);
        }

        // The picker card must not read anything live.
        if (UiWidgetSurface.IsSampleRequested(surface))
        {
            return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, Tile(surface, () => Sample)), null, null));
        }

        var engine = EngineFor(UiWidgetSurface.Data(surface));
        return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, Tile(surface, () => engine.Frame.Value)), engine, null));
    }

    // Widgets with the same song and lyrics sources share one engine, so they show the same line at the same time.
    private LyricsEngine EngineFor(JsonElement data)
    {
        var song = SongSources.Read(ReadString(data, SongSourceKey));
        var choice = LyricsChoices.Read(ReadString(data, LyricsSourceKey));
        lock (_enginesGate)
        {
            var key = $"{song}|{choice}";
            if (!_engines.TryGetValue(key, out var engine))
            {
                IPlaybackSource source = song == SongSources.Spotify ? _spotify : _windows;
                _engines[key] = engine = new LyricsEngine(_logger, source, _lyrics, choice);
            }

            return engine;
        }
    }

    private UiWidgetConfiguration Configuration(UiSurface surface, OriginHolder origin)
    {
        var data = UiWidgetSurface.Data(surface);
        var song = new UiState<string>(SongSources.Read(ReadString(data, SongSourceKey)));
        var choice = new UiState<string>(LyricsChoices.Read(ReadString(data, LyricsSourceKey)));
        var clientId = new UiState<string>(ReadString(data, ClientIdKey) ?? "");
        var status = new UiState<string>(_account.IsConnected ? "Connected to Spotify." : "Not connected.");
        var reduceMotion = new UiState<bool>(data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty(ReduceMotionKey, out var still) && still.ValueKind == JsonValueKind.True);

        return new UiWidgetConfiguration
        {
            Key = "config",
            Properties = new UiWidgetProperties
            {
                Key = "properties",
                Children =
                [
                    new UiChoiceInput
                    {
                        Key = SongSourceKey,
                        Label = "Song source",
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                        [
                            UiOption.Of(SongSources.Pc, LocalizedText.FromLiteral("Spotify app on this PC")),
                            UiOption.Of(SongSources.Spotify, LocalizedText.FromLiteral("Spotify account, any device")),
                        ]),
                        Binding = Bind.To(song),
                    },
                    new UiWhen
                    {
                        Key = "spotifySetup",
                        Condition = () => song.Value == SongSources.Spotify,
                        Content = () => new UiConfigStack
                        {
                            Key = "spotify",
                            Children =
                            [
                                new UiProse
                                {
                                    Key = "spotifyHelp",
                                    Text = "Spotify needs an app of your own: at developer.spotify.com/dashboard create an app, "
                                        + $"add the Redirect URI {SpotifyAccount.RedirectUri}, tick Web API, and paste its Client ID here. "
                                        + "Then press Connect on this PC and allow access in the browser. "
                                        + "The widget only reads what is playing; Spotify is asked once a second.",
                                },
                                new UiStringInput { Key = ClientIdKey, Label = "Client ID", Binding = Bind.To(clientId) },
                                new UiConfigStack
                                {
                                    Key = "spotifyButtons",
                                    Direction = "horizontal",
                                    Children =
                                    [
                                        new UiConfigButton
                                        {
                                            Key = "spotifyConnect",
                                            Label = "Connect Spotify",
                                            Events =
                                            [
                                                UiEventHandler.OnAsync(UiConfigEvents.Activate, async token =>
                                                {
                                                    // Kept before the first wait: the field holds the latest event's origin.
                                                    var pressedOn = origin.Current;
                                                    status.Value = "Waiting for Spotify in your browser. Keep this panel open.";
                                                    status.Value = await _account.LoginAsync(
                                                        clientId.Value,
                                                        url => pressedOn?.OpenUrlAsync(url, token) ?? Task.FromResult(false),
                                                        token);
                                                }),
                                            ],
                                        },
                                        new UiConfigButton
                                        {
                                            Key = "spotifyDisconnect",
                                            Label = "Disconnect",
                                            Events =
                                            [
                                                UiEventHandler.OnAsync(UiConfigEvents.Activate, async token =>
                                                {
                                                    await _account.DisconnectAsync(token);
                                                    status.Value = "Not connected.";
                                                }),
                                            ],
                                        },
                                    ],
                                },
                                new UiProse { Key = "spotifyStatus", Text = UiText.From(() => status.Value) },
                            ],
                        },
                    },
                    new UiChoiceInput
                    {
                        Key = LyricsSourceKey,
                        Label = "Lyrics source",
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                            [.. LyricsChoices.All.Select(c => UiOption.Of(c.Id, LocalizedText.FromLiteral(c.Label)))]),
                        Binding = Bind.To(choice),
                    },
                    // A plugin cannot read the device's own reduced-motion setting, so the widget offers its own.
                    new UiBooleanInput
                    {
                        Key = ReduceMotionKey,
                        Label = "Reduce motion",
                        Description = "Lines change in place and the logo only fades, without sliding, zooming or turning.",
                        Binding = Bind.To(reduceMotion),
                    },
                    // Macro Deck's own background colour and border fields.
                    UiWidgetAppearance.Section(
                        data,
                        UiWidgetAppearanceFields.BackgroundColor
                            | UiWidgetAppearanceFields.TransparentBackground
                            | UiWidgetAppearanceFields.Border),
                ],
            },
        };
    }

    private static string? ReadString(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// How the tile draws its text and motion. Null colours mean the theme's own text roles, which stay readable on
    /// the tile's own face. Shadow is for a background whose colour is unknown; Still turns the slides and turns off.
    /// </summary>
    private sealed record Look(string? Primary, string? Secondary, bool Shadow, bool Still);

    // The background sits on a root stack because only there does "transparent" also hide the tile's own face.
    // A change of the stored settings reopens the session, so reading them once is enough.
    private static UiStack Tile(UiSurface surface, Func<LyricsFrame> frame)
    {
        var data = UiWidgetSurface.Data(surface);
        var background = UiWidgetAppearance.Read(data).BackgroundColor;
        var colours = background is { Length: > 0 } ? Lyrics.ReadableText(background) : null;
        var look = new Look(
            colours?.Primary,
            colours?.Secondary,
            Shadow: background is { Length: > 0 } && colours is null,
            Still: data.ValueKind == JsonValueKind.Object && data.TryGetProperty(ReduceMotionKey, out var still) && still.ValueKind == JsonValueKind.True);
        var root = Root(surface, frame, look) with { Fill = true };
        return background is { Length: > 0 }
            ? new UiStack { Key = "background", Background = UiValue.Of(background), Children = [root] }
            : new UiStack { Key = "background", Children = [root] };
    }

    private static UiResponsive Root(UiSurface surface, Func<LyricsFrame> frame, Look look) => new()
    {
        Key = "root",
        Default = new UiStack
        {
            Key = "tooNarrow",
            Justify = UiComponentJustify.Center,
            Padding = UiWidgetSafeArea.For(surface),
            Children =
            [
                new UiTextRun
                {
                    Key = "hint",
                    Text = "Make this widget 2 columns wide",
                    Size = 0.12,
                    Role = look.Primary is null ? UiValue.Of(UiComponentTextRoles.Primary) : UiValue.None<string>(),
                    Color = look.Primary is { } colour ? UiValue.Of(colour) : UiValue.None<string>(),
                    Shadow = look.Shadow ? UiValue.Of(true) : UiValue.None<bool>(),
                    Align = UiComponentAlignments.Center,
                    Wrap = UiValue.Of(true),
                    MaxLines = 4,
                },
            ],
        },
        Variants =
        [
            new UiResponsiveVariant
            {
                MinWidth = 2,
                Content = new UiLayer
                {
                    Key = "stage",
                    Children =
                    [
                        // The lyrics fade and lift away while the logo takes their place.
                        new UiModifier
                        {
                            Key = "lyricsFade",
                            Opacity = UiValue.From(() => 1 - Ease(frame().Logo)),
                            Child = new UiTransform
                            {
                                Key = "lyricsLift",
                                OffsetY = UiValue.From(() => look.Still ? 0 : -0.15 * Ease(frame().Logo)),
                                Children =
                                [
                                    new UiLayer
                                    {
                                        Key = "lines",
                                        Children =
                                        [
                                            Line(surface, look, "outgoing", -2, frame, f => f.Outgoing),
                                            Line(surface, look, "previous", -1, frame, f => f.Previous),
                                            Line(surface, look, "current", 0, frame, f => f.Current),
                                            Line(surface, look, "next", 1, frame, f => f.Next),
                                        ],
                                    },
                                ],
                            },
                        },
                        Logo(frame, look),
                    ],
                },
            },
        ],
    };

    private static double Ease(double t) => t * t * (3 - (2 * t));

    // The plugin's own mark (the same as Assets/icon.svg): three lyric lines on a dark tile, the middle one lit.
    // Our own art, because Spotify's logo may not be redrawn, zoomed or turned. Drawn as shapes so nothing is uploaded.
    // With reduced motion it only fades; the zoom and turn are left out.
    private static UiTransform Logo(Func<LyricsFrame> frame, Look look) => new()
    {
        Key = "logo",
        Zoom = UiValue.From(() => look.Still ? 1 : 0.55 + (0.45 * Ease(frame().Logo))),
        // The turn upright makes "nothing is playing" read as a change of state, not a cut (see DESIGN.md, Motion).
        Rotation = UiValue.From(() => look.Still ? 0 : -25 * (1 - Ease(frame().Logo))),
        // Zoom and turn around the middle; clients do not agree on a default pivot.
        OriginX = UiValue.Of(0.5),
        OriginY = UiValue.Of(0.5),
        Children =
        [
            // Centred explicitly: the iPad client centres a fixed-size child by default, the PC client did not.
            new UiStack
            {
                Key = "logoCentre",
                Justify = UiComponentJustify.Center,
                Align = UiComponentAlignments.Center,
                Children =
                [
                    new UiModifier
                    {
                        Key = "logoFade",
                        Opacity = UiValue.From(() => Ease(frame().Logo)),
                        // The logo is how the widget says nothing is playing, so screen readers are told that while it shows.
                        AccessibilityLabel = UiText.Optional(() => frame().Logo >= 0.5 ? UiText.Of("Nothing is playing on Spotify") : UiText.None()),
                        Frame = UiValue.Of(new UiFrame { Width = UiLength.OfBasis(0.62), Height = UiLength.OfBasis(0.62), AspectRatio = 1 }),
                        Child = new UiLayer
                        {
                            Key = "logoArt",
                            Children =
                            [
                                Mark("tile", "M0.22 0 H0.78 A0.22 0.22 0 0 1 1 0.22 V0.78 A0.22 0.22 0 0 1 0.78 1 H0.22 A0.22 0.22 0 0 1 0 0.78 V0.22 A0.22 0.22 0 0 1 0.22 0 Z", "#1c2b24"),
                                Mark("lineTop", Bar(0.28, 0.72, 0.28), "#5d7a6c"),
                                Mark("lineMiddle", Bar(0.1875, 0.8125, 0.5), "#7ee2a8"),
                                Mark("lineBottom", Bar(0.28, 0.72, 0.72), "#5d7a6c"),
                            ],
                        },
                    },
                ],
            },
        ],
    };

    private static UiShape Mark(string key, string path, string colour) =>
        new() { Key = key, Shape = UiComponentShapes.Path, Path = path, Color = colour };

    // A round-ended bar from x1 to x2 centred on y, as thick as the 6/64 strokes in the icon.
    private static string Bar(double x1, double x2, double y)
    {
        const double r = 0.047;
        return FormattableString.Invariant($"M{x1} {y - r} H{x2} A{r} {r} 0 0 1 {x2} {y + r} H{x1} A{r} {r} 0 0 1 {x1} {y - r} Z");
    }

    // Each line starts one slot lower and slides up to its own slot; with reduced motion it appears in place.
    // The current line uses the main text colour and the lines around it the secondary one, both readable at full
    // strength, so the hierarchy never rests on fading text below the contrast minimum.
    private static UiTransform Line(UiSurface surface, Look look, string key, int slot, Func<LyricsFrame> frame, Func<LyricsFrame, LyricText> text)
    {
        double Offset() => look.Still ? slot : slot + 1 - frame().Progress;
        var (mainRole, mainColour) = slot == 0
            ? (UiComponentTextRoles.Primary, look.Primary)
            : (UiComponentTextRoles.Secondary, look.Secondary);

        return new UiTransform
        {
            Key = key,
            OffsetY = UiValue.From(() => Offset() * LineStep),
            // Neighbours at 75% size: the current line stands out by size as well as colour.
            Zoom = UiValue.From(() => 1 - (0.25 * Math.Min(1, Math.Abs(Offset())))),
            Children =
            [
                new UiModifier
                {
                    Key = key + "Fade",
                    Opacity = UiValue.From(() => Fade(Math.Abs(Offset()))),
                    // Wrapped text does not shrink, so the first layout that needs no ellipsis is drawn.
                    Child = new UiFirstFit
                    {
                        Key = key + "Fit",
                        // Sizes are fractions of the tile, so a bigger tile gets bigger text; each step trades size
                        // for one more line, so a long line shrinks instead of being cut (see DESIGN.md, Type).
                        Children = [Text("large", 0.11, 2), Text("medium", 0.085, 3), Text("small", 0.065, 4)],
                    },
                },
            ],
        };

        UiStack Text(string size, double fontSize, int maxLines) => new()
        {
            Key = size,
            Justify = UiComponentJustify.Center,
            Padding = UiWidgetSafeArea.For(surface),
            Children =
            [
                new UiWhen
                {
                    Key = "hasMain",
                    Condition = () => text(frame()).Main.Length > 0,
                    Content = () => Run("main", t => t.Main, fontSize, maxLines, mainRole, mainColour),
                },
                new UiWhen
                {
                    Key = "hasAdLib",
                    Condition = () => text(frame()).AdLib.Length > 0,
                    // 65%: small enough to read as a subtitle of its line, large enough to read at a glance.
                    Content = () => Run("adLib", t => t.AdLib, fontSize * 0.65, 2, UiComponentTextRoles.Secondary, look.Secondary),
                },
            ],
        };

        UiTextRun Run(string runKey, Func<LyricText, string> part, double fontSize, int maxLines, string role, string? colour) => new()
        {
            Key = runKey,
            Text = UiText.From(() => part(text(frame()))),
            Size = fontSize,
            // Bold: the deck is read at a glance from arm's length, where regular weight thins out (see DESIGN.md, Type).
            Weight = UiComponentTextWeights.Bold,
            // A colour picked against the user's background replaces the theme's role.
            Role = colour is null ? UiValue.Of(role) : UiValue.None<string>(),
            Color = colour is null ? UiValue.None<string>() : UiValue.Of(colour),
            Shadow = look.Shadow ? UiValue.Of(true) : UiValue.None<bool>(),
            Align = UiComponentAlignments.Center,
            Wrap = UiValue.Of(true),
            MaxLines = maxLines,
        };
    }

    // Full strength up to one slot away; only a line leaving or arriving beyond that fades.
    private static double Fade(double distance) => distance <= 1 ? 1 : Math.Max(0, 2 - distance);

    /// <summary>The device that pressed the latest button, so a link opens in that device's browser.</summary>
    private sealed class OriginHolder
    {
        public IUiEventOrigin? Current { get; set; }
    }

    private sealed class ViewSession : IUiSession
    {
        private readonly UiView _view;
        private readonly OriginHolder? _origin;
        private LyricsEngine? _engine;

        public ViewSession(UiView view, LyricsEngine? engine, OriginHolder? origin)
        {
            _view = view;
            _engine = engine;
            _origin = origin;
            _view.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _view.HandlerFaulted += (_, fault) =>
                Faulted?.Invoke(this, new UiSessionFaultedEventArgs(fault.Exception.Message, fault.Exception));
            engine?.AddViewer();
        }

        public event EventHandler? Changed;

        public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

        public UiTree BuildTree() => _view.Tree;

        public IReadOnlyList<UiPatch> DrainPatches() => _view.DrainPatches();

        public void Dispatch(UiEvent uiEvent) => _view.Dispatch(uiEvent);

        // Dispatch is never called twice at once for one session, so the handler reads this event's origin.
        public void Dispatch(UiEvent uiEvent, IUiEventOrigin origin)
        {
            if (_origin is not null)
            {
                _origin.Current = origin;
            }

            _view.Dispatch(uiEvent);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _engine, null)?.RemoveViewer();
            _view.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
