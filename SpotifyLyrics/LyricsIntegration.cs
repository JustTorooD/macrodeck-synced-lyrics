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

    // How much bigger a word is drawn at the top of its growth: enough to see, small enough that the room its row keeps
    // for it stays a fifth of a word.
    private const double WordGrowth = 0.15;

    // Words' worth of growth a row holds room for: a word settles while the next one grows, so two can be grown at once,
    // the settling one about half way.
    private const double SpareWords = 1.5;

    // Held words, and fast ones settling while the next grow, can add up to more growth than the spare holds; then every
    // word in the row grows less, by the same share, so the row never widens.
    private static double GrowthScale(double grown) => grown <= SpareWords ? 1 : SpareWords / grown;

    // Arial's widths in ems, near enough for most sans fonts. Letter counts were not: "attention" guessed wider than
    // drawn, the spare shrank too much, the row narrowed and the deck picked a bigger layout for one frame.
    private static double Width(string text) => text.Sum(c => c switch
    {
        _ when Lyrics.IsCjk(c) || c is >= '가' and <= '힣' => 1.0,
        'i' or 'j' or 'l' or '\'' or '.' or ',' or ':' or ';' or '!' or '|' => 0.24,
        'f' or 't' or 'r' or 'I' or ' ' or '"' or '(' or ')' or '-' => 0.31,
        'm' or 'M' or 'W' => 0.86,
        'w' => 0.72,
        _ when char.IsUpper(c) => 0.68,
        _ => 0.556,
    });

    // Ad-libs at 65% of their line's size: small enough to read as its subtitle, large enough to read at a glance.
    private const double AdLibSize = 0.65;

    // Widget data keys; the settings fields write them, so they must never change.
    private const string SongSourceKey = "songSource";
    private const string LyricsSourceKey = "lyricsSource";
    private const string ClientIdKey = "spotifyClientId";
    private const string SpicetifyPortKey = "spicetifyBridgePort";
    private const string VisibleLinesKey = "visibleLines";
    private const string LineSpacingKey = "lineSpacingPercent";
    private const string ProviderPriorityEnabledKey = "providerPriorityEnabled";
    private static string ProviderPriorityKey(int index) => $"providerPriority{index + 1}";
    private const string ReduceMotionKey = "reduceMotion";
    private const string WordSyncKey = "wordSync";
    private const string TextColorKey = "textColor";
    private const string DelayKey = "lyricsDelay";
    private const string RomanizeKey = "romanize";
    private const string AnimationKey = "animation";

    // Macro Deck's own key: it runs the actions stored there when the tile is pressed, as for a button.
    private const string FlowsKey = "flows";

    private static readonly LyricsFrame Sample = new(
        LyricText.Empty, new("Previous line", ""), new("Current line", "ad-lib"), new("Next line", ""), 1);

    private readonly ILogger _logger;
    private readonly LyricsSources _lyrics;
    private readonly LyricsVariables _variables;
    private readonly WindowsPlayback _windows;
    private readonly SpotifyAccount _account;
    private readonly SpotifyPlayback _spotify;
    private readonly Dictionary<string, LyricsEngine> _engines = [];

    // Which engine each placed tile shows, so a press on a tile reports that tile's song.
    private readonly Dictionary<Guid, LyricsEngine> _widgetEngines = [];
    private LyricsEngine? _lastEngine;
    private readonly Lock _enginesGate = new();

    // Known before registration finishes, so a deck that asks for the widget at startup is not refused.
    private string _widgetType = "com.justtorood.synced-lyrics::lyrics";

    public LyricsIntegration(ILogger<LyricsIntegration> logger)
    {
        _logger = logger;
        _lyrics = new LyricsSources(logger) { Server = LyricsSources.DefaultServer };
        _windows = new WindowsPlayback(logger);
        _variables = new LyricsVariables(logger);
        _account = new SpotifyAccount(logger);
        _spotify = new SpotifyPlayback(_account, logger);
        Actions = [new ReportAction(this)];
    }

    public string ProviderName => "Synced Lyrics for Spotify";

    public IReadOnlyList<IActionDefinition> Actions { get; }

    public IReadOnlyList<UiSurfaceDeclaration> Surfaces { get; } =
    [
        new() { Kind = UiSurfaceKinds.Widget, SessionMode = UiSessionModes.Shared },
        new() { Kind = UiSurfaceKinds.Preview, SessionMode = UiSessionModes.Shared },
        new() { Kind = UiSurfaceKinds.Config, SessionMode = UiSessionModes.Exclusive },
    ];

    public async Task InitializeAsync(IIntegrationContext context)
    {
        _lyrics.Cache = new LyricsCache(context.Storage);
        await _account.LoadAsync(context.Storage, CancellationToken.None);
        await _variables.AttachAsync(context.Variables);
    }

    public async Task InitializeAsync(IWidgetTypeProviderContext context, CancellationToken cancellationToken)
    {
        var registration = await context.RegisterWidgetTypeAsync(
            new WidgetTypeDescriptor(
                "lyrics",
                LocalizedText.FromLiteral("Synced Lyrics for Spotify"),
                LocalizedText.FromLiteral("Synced lyrics: choose 3 to 9 lines, with the current line centred. At least 2 columns wide."),
                DataSchema: """
                    {"type":"object","properties":{
                      "backgroundColor":{"type":"string"},"border":{"type":"object"},
                      "songSource":{"type":"string"},"lyricsSource":{"type":"string"},"spotifyClientId":{"type":"string"},"spicetifyBridgePort":{"type":"number"},
                      "reduceMotion":{"type":"boolean"},"wordSync":{"type":"boolean"},"textColor":{"type":"string"},"visibleLines":{"type":"number"},"lineSpacingPercent":{"type":"number"},"providerPriorityEnabled":{"type":"boolean"},"providerPriority1":{"type":"string"},"providerPriority2":{"type":"string"},"providerPriority3":{"type":"string"},"providerPriority4":{"type":"string"},"providerPriority5":{"type":"string"},"providerPriority6":{"type":"string"},"providerPriority7":{"type":"string"},
                      "lyricsDelay":{"type":"number"},"romanize":{"type":"boolean"},"animation":{"type":"string"},"flows":{"type":"array"},"fontFaceId":{"type":"string"},"fontSize":{"type":"number"},"textAlign":{"type":"string"}}}
                    """,
                HasConfiguration: true)
            {
                // Short, long and double press run the user's own actions, as on a button: "Report wrong lyrics" among them.
                SupportsFlows = true,
                AppearanceProperties = [WidgetAppearanceProperty.BackgroundColor, WidgetAppearanceProperty.Font],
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
            _widgetEngines.Clear();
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
        if (UiWidgetSurface.WidgetId(surface) is { } widget)
        {
            lock (_enginesGate)
            {
                _widgetEngines[widget] = engine;
            }
        }

        return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, Tile(surface, () => engine.Frame.Value)), engine, null));
    }

    // The song of the tile pressed; from a button, of the tile opened last, else of any tile showing lyrics.
    private async Task<ActionResult> ReportAsync(string? pressed, CancellationToken token)
    {
        LyricsEngine? engine;
        lock (_enginesGate)
        {
            var own = Guid.TryParse(pressed, out var widget) && _widgetEngines.TryGetValue(widget, out var shown) && _engines.ContainsValue(shown) ? shown : null;
            engine = _engines.Values.Prepend(_lastEngine).Prepend(own).FirstOrDefault(e => e?.Playing is not null);
        }

        if (engine?.Playing is not { } track)
        {
            return ActionResult.Failed(ActionErrorCodes.NotFound, LocalizedText.FromLiteral("No song is showing lyrics."));
        }

        try
        {
            await _lyrics.ReportAsync(track, engine.Choice, token, engine.ProviderPriority);
            return ActionResult.Success();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "The report of wrong lyrics was not sent");
            return ActionResult.Failed(ActionErrorCodes.Unavailable, LocalizedText.FromLiteral("The lyrics server did not take the report; try again later."));
        }
    }

    // A button that reports the song playing now. Its id is saved in users' buttons: never rename it.
    private sealed class ReportAction(LyricsIntegration owner) : IActionDefinition, IActionExecutor
    {
        public string Id => "report-wrong-lyrics";

        public LocalizedText Name => LocalizedText.FromLiteral("Report wrong lyrics");

        public LocalizedText Description => LocalizedText.FromLiteral(
            "Tells the lyrics server that the song playing now has wrong lyrics, so they can be fixed for everyone.");

        public IReadOnlyList<ActionParameter> Parameters => [];

        public IActionExecutor CreateExecutor() => this;

        public Task<ActionResult> ExecuteAsync(ActionExecutionContext context) => owner.ReportAsync(context.OwnerWidgetId, context.CancellationToken);
    }

    // Widgets with the same song and lyrics sources share one engine, so they show the same line at the same time.
    private LyricsEngine EngineFor(JsonElement data)
    {
        var song = SongSources.Read(ReadString(data, SongSourceKey));
        var bridgePort = ReadSpicetifyPort(data);
        var choice = LyricsChoices.Read(ReadString(data, LyricsSourceKey));
        var providerPriority = ReadBool(data, ProviderPriorityEnabledKey, false)
            ? LyricsChoices.ReadPriority(Enumerable.Range(0, 7).Select(i => ReadString(data, ProviderPriorityKey(i))))
            : null;
        var delay = ReadDelay(data);
        var romanize = ReadBool(data, RomanizeKey, false);
        var animation = Animations.Read(ReadString(data, AnimationKey));
        lock (_enginesGate)
        {
            // The delay is part of the key: widgets set to different delays cannot share one timing.
            var key = FormattableString.Invariant($"{song}|{bridgePort}|{choice}|{providerPriority}|{delay}|{romanize}|{animation}");

            // Every delay tried makes an engine; ones no widget uses any more would pile up until Macro Deck closes.
            foreach (var (oldKey, old) in _engines.Where(e => e.Key != key && e.Value != _lastEngine && e.Value.Idle).ToList())
            {
                old.Dispose();
                _engines.Remove(oldKey);
                foreach (var tile in _widgetEngines.Where(t => t.Value == old).Select(t => t.Key).ToList())
                {
                    _widgetEngines.Remove(tile);
                }
            }

            if (!_engines.TryGetValue(key, out var engine))
            {
                IPlaybackSource source = song switch
                {
                    SongSources.Spotify => _spotify,
                    SongSources.Spicetify => new SpicetifyPlayback(bridgePort),
                    _ => _windows,
                };
                _engines[key] = engine = new LyricsEngine(_logger, source, _lyrics, choice, delay, _variables, romanize, animation, providerPriority);
            }

            // A changed setting can land on another engine; it picks up the song the widget was showing.
            if (_lastEngine is { } last)
            {
                engine.ContinueFrom(last);
            }

            _lastEngine = engine;
            return engine;
        }
    }

    private UiWidgetConfiguration Configuration(UiSurface surface, OriginHolder origin)
    {
        var data = UiWidgetSurface.Data(surface);
        var song = new UiState<string>(SongSources.Read(ReadString(data, SongSourceKey)));
        var bridgePort = new UiState<double>(ReadSpicetifyPort(data));
        var choice = new UiState<string>(LyricsChoices.Read(ReadString(data, LyricsSourceKey)));
        var priorityEnabled = new UiState<bool>(ReadBool(data, ProviderPriorityEnabledKey, false));
        var priorityStates = Enumerable.Range(0, 7).Select(i => new UiState<string>(
            LyricsChoices.Read(ReadString(data, ProviderPriorityKey(i))) is var id && id != LyricsChoices.Auto ? id : LyricsChoices.DefaultPriority[i])).ToArray();
        var providerOptions = UiValue.Of<IReadOnlyList<UiOption>>([.. LyricsChoices.All.Where(c => c.Id != LyricsChoices.Auto).Select(c => UiOption.Of(c.Id, LocalizedText.FromLiteral(c.Label)))]);
        var clientId = new UiState<string>(ReadString(data, ClientIdKey) ?? "");
        var status = new UiState<string>(_account.IsConnected ? "Connected to Spotify." : "Not connected.");
        var reduceMotion = new UiState<bool>(ReadBool(data, ReduceMotionKey, false));
        var wordSync = new UiState<bool>(ReadBool(data, WordSyncKey, true));
        var textColor = new UiState<string>(ReadString(data, TextColorKey) ?? "");
        var delay = new UiState<double>(ReadDelay(data));
        var romanize = new UiState<bool>(ReadBool(data, RomanizeKey, false));
        var animation = new UiState<string>(Animations.Read(ReadString(data, AnimationKey)));
        var visibleLines = new UiState<double>(ReadVisibleLines(data));
        var lineSpacing = new UiState<double>(ReadLineSpacingPercent(data));
        var flows = new UiState<JsonElement>(data.ValueKind == JsonValueKind.Object && data.TryGetProperty(FlowsKey, out var stored)
            ? stored.Clone()
            : JsonDocument.Parse("[]").RootElement.Clone());
        var appearance = UiWidgetAppearance.Read(data);
        var font = new UiState<string>(appearance.FontFaceId ?? "");
        var fontSize = new UiState<double>(appearance.FontSize is > 0 and var size ? size : 14);
        var textAlign = new UiState<string>(appearance.TextAlign is "left" or "right" ? appearance.TextAlign : "center");
        var saved = new UiState<string>("");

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
#if WINDOWS
                        [
                            UiOption.Of(SongSources.Pc, LocalizedText.FromLiteral("Spotify app on this PC")),
                            UiOption.Of(SongSources.Spotify, LocalizedText.FromLiteral("Spotify account, any device")),
                            UiOption.Of(SongSources.Spicetify, LocalizedText.FromLiteral("SpicetifyDeck bridge")),
                        ]
#else
                        [
                            UiOption.Of(SongSources.Spotify, LocalizedText.FromLiteral("Spotify account, any device")),
                            UiOption.Of(SongSources.Spicetify, LocalizedText.FromLiteral("SpicetifyDeck bridge")),
                        ]
#endif
                        ),
                        Binding = Bind.To(song),
                    },
                    new UiWhen
                    {
                        Key = "spicetifyBridgeSetup",
                        Condition = () => song.Value == SongSources.Spicetify,
                        Content = () => new UiConfigStack
                        {
                            Key = "spicetifyBridge",
                            Children =
                            [
                                new UiProse
                                {
                                    Key = "spicetifyBridgeHelp",
                                    Text = "Requires SpicetifyDeck 2.0.4 or later in Macro Deck, with its Spicetify bridge installed and Spotify restarted. "
                                        + "This reads local Spotify playback without a Spotify developer app or account login. The default port and the next nine ports are checked.",
                                },
                                new UiNumberInput
                                {
                                    Key = SpicetifyPortKey,
                                    Label = "SpicetifyDeck bridge port",
                                    Description = "The bridge's configured starting port. Usually 8975.",
                                    Min = UiValue.Of(1.0),
                                    Max = UiValue.Of(65535.0),
                                    Step = UiValue.Of(1.0),
                                    ShowSlider = UiValue.Of(false),
                                    Binding = Bind.To(bridgePort),
                                },
                            ],
                        },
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
                    new UiBooleanInput
                    {
                        Key = ProviderPriorityEnabledKey,
                        Label = "Customize provider priority",
                        Description = "In automatic mode this order breaks ties after source agreement and word timing.",
                        Binding = Bind.To(priorityEnabled),
                    },
                    new UiProse { Key = "providerPriorityHelp", Text = UiText.From(() => "Priority order is used only in automatic mode. Duplicate choices are ignored; missing providers follow the default order.") },
                    .. priorityStates.Select((state, index) => new UiChoiceInput
                    {
                        Key = ProviderPriorityKey(index),
                        Label = $"Provider priority {index + 1}",
                        Options = providerOptions,
                        Binding = Bind.To(state),
                    }),
                    new UiNumberInput
                    {
                        Key = DelayKey,
                        Label = "Lyrics delay (seconds)",
                        Description = "Lyrics early? Add delay. Lyrics late? Go below 0. Changes in steps of 0.1 s.",
                        Min = UiValue.Of(-5.0),
                        Max = UiValue.Of(5.0),
                        Step = UiValue.Of(0.1),
                        ShowSlider = UiValue.Of(true),
                        Binding = Bind.To(delay),
                    },
                    new UiNumberInput
                    {
                        Key = VisibleLinesKey,
                        Label = "Visible lyric lines",
                        Description = "Choose 3 to 9 lines. Even counts add one line above the current line; more lines use smaller text and tighter spacing.",
                        Min = UiValue.Of(3.0),
                        Max = UiValue.Of(9.0),
                        Step = UiValue.Of(1.0),
                        ShowSlider = UiValue.Of(true),
                        Binding = Bind.To(visibleLines),
                    },
                    new UiNumberInput
                    {
                        Key = LineSpacingKey,
                        Label = "Line spacing (%)",
                        Description = "100 uses automatic spacing for the visible line count. Lower values bring lines closer; higher values spread them out.",
                        Min = UiValue.Of(50.0),
                        Max = UiValue.Of(110.0),
                        Step = UiValue.Of(5.0),
                        ShowSlider = UiValue.Of(true),
                        Binding = Bind.To(lineSpacing),
                    },
                    new UiBooleanInput
                    {
                        Key = RomanizeKey,
                        Label = "Romanization",
                        Description = "Show lyrics in Latin letters: Japanese in romaji, Chinese in pinyin, and Korean, Cyrillic, Hindi and Punjabi spelled out.",
                        Binding = Bind.To(romanize),
                    },
                    new UiBooleanInput
                    {
                        Key = WordSyncKey,
                        Label = "Word by word",
                        Description = "When the lyrics time each word, light up and grow each word as it is sung.",
                        Binding = Bind.To(wordSync),
                    },
                    new UiColorInput
                    {
                        Key = TextColorKey,
                        Label = "Text colour",
                        Description = "Colour of the current line. Leave empty for a colour that stays readable on the background.",
                        Binding = Bind.To(textColor),
                    },
                    new UiConfigStack
                    {
                        Key = "saved",
                        Children =
                        [
                            new UiProse
                            {
                                Key = "savedHelp",
                                Text = "Lyrics are saved for 30 days, so a song played before loads at once. Wrong lyrics for a song? "
                                    + "Forget the saved ones and they are fetched again. Variables for other buttons: "
                                    + string.Join(", ", LyricsVariables.Names) + ".",
                            },
                            new UiConfigButton
                            {
                                Key = "forgetSaved",
                                Label = "Forget saved lyrics",
                                Events =
                                [
                                    UiEventHandler.OnAsync(UiConfigEvents.Activate, async token =>
                                    {
                                        if (_lyrics.Cache is { } cache)
                                        {
                                            await cache.ClearAsync(token);
                                        }

                                        // The song playing now is held in memory too, so wrong lyrics would stay until it changes.
                                        lock (_enginesGate)
                                        {
                                            foreach (var engine in _engines.Values)
                                            {
                                                engine.Reload();
                                            }
                                        }

                                        saved.Value = "Saved lyrics forgotten. Each song is fetched again when it next plays.";
                                    }),
                                ],
                            },
                            new UiProse { Key = "savedStatus", Text = UiText.From(() => saved.Value) },
                        ],
                    },
                    new UiChoiceInput
                    {
                        Key = AnimationKey,
                        Label = "Animation",
                        Description = "Lighter modes send fewer updates, for when a game or other heavy app makes the lyrics lag.",
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                        [
                            UiOption.Of(Animations.Smooth, LocalizedText.FromLiteral("Smooth")),
                            UiOption.Of(Animations.Balanced, LocalizedText.FromLiteral("Balanced: half the updates")),
                            UiOption.Of(Animations.Light, LocalizedText.FromLiteral("Light: no sliding or growing")),
                        ]),
                        Binding = Bind.To(animation),
                    },
                    // A plugin cannot read the device's own reduced-motion setting, so the widget offers its own.
                    new UiBooleanInput
                    {
                        Key = ReduceMotionKey,
                        Label = "Reduce motion",
                        Description = "Lines change in place and the logo only fades, without sliding, zooming or turning.",
                        Binding = Bind.To(reduceMotion),
                    },
                    // Macro Deck's own background colour and border fields. Its font fields are written out below instead,
                    // because they come with a label position field that has no meaning for lyrics.
                    UiWidgetAppearance.Section(
                        data,
                        UiWidgetAppearanceFields.BackgroundColor
                            | UiWidgetAppearanceFields.TransparentBackground
                            | UiWidgetAppearanceFields.Border),
                    // Under Macro Deck's own keys, so UiWidgetAppearance.Read finds them.
                    new UiDynamicChoiceInput
                    {
                        Key = UiWidgetAppearanceKeys.FontFaceId,
                        Label = "Font",
                        OptionsSourceId = UiValue.Of(UiWidgetAppearanceKeys.FontsOptionsSource),
                        DynamicOptions = UiValue.Of(true),
                        Binding = Bind.To(font),
                    },
                    new UiNumberInput
                    {
                        Key = UiWidgetAppearanceKeys.FontSize,
                        Label = "Font size",
                        Description = "14 is the normal size.",
                        Min = UiValue.Of(7.0),
                        Max = UiValue.Of(21.0),
                        Step = UiValue.Of(1.0),
                        ShowSlider = UiValue.Of(true),
                        Binding = Bind.To(fontSize),
                    },
                    new UiChoiceInput
                    {
                        Key = UiWidgetAppearanceKeys.TextAlign,
                        Label = "Text align",
                        Segmented = UiValue.Of(true),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                        [
                            UiOption.Of("left", LocalizedText.FromLiteral("Left")),
                            UiOption.Of("center", LocalizedText.FromLiteral("Centre")),
                            UiOption.Of("right", LocalizedText.FromLiteral("Right")),
                        ]),
                        Binding = Bind.To(textAlign),
                    },
                    new UiActionsListEditor
                    {
                        Key = FlowsKey,
                        Label = "Press actions",
                        CanRun = UiValue.Of(true),
                        Binding = Bind.To(flows),
                    },
                ],
            },
        };
    }

    private static bool ReadBool(JsonElement data, string key, bool absent) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.ValueKind == JsonValueKind.True
            : absent;

    // Seconds the lyrics are held back, rounded to the field's 0.1 s steps and kept to its range.
    private static double ReadDelay(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(DelayKey, out var value) && value.ValueKind == JsonValueKind.Number
            ? Math.Round(Math.Clamp(value.GetDouble(), -5, 5), 1)
            : 0;

    private static string? ReadString(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ReadSpicetifyPort(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty(SpicetifyPortKey, out var value)
        && value.TryGetInt32(out var port)
        && port is > 0 and <= 65535
            ? port
            : 8975;

    private static int ReadVisibleLines(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty(VisibleLinesKey, out var value)
        && value.TryGetDouble(out var lines)
        && double.IsFinite(lines)
            ? Math.Clamp((int)Math.Round(lines, MidpointRounding.AwayFromZero), 3, 9)
            : 3;

    private static double ReadLineSpacingPercent(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty(LineSpacingKey, out var value)
        && value.TryGetDouble(out var spacing)
        && double.IsFinite(spacing)
            ? Math.Clamp(Math.Round(spacing / 5, MidpointRounding.AwayFromZero) * 5, 50, 110)
            : 100;

    /// <summary>
    /// How the tile draws its text and motion. Null colours mean the theme's own text roles, which stay readable on
    /// the tile's own face. Shadow is for a background whose colour is unknown; Still turns the slides and turns off.
    /// ByWord draws a word-timed line word by word; Font is Macro Deck's font id, null for the theme's.
    /// Scale and Align come from the font size and text align fields.
    /// </summary>
    private sealed record Look(string? Primary, string? Secondary, bool Shadow, bool Still, bool ByWord, string? Font,
        double Scale = 1, string Align = UiComponentAlignments.Center, double LineSpacingScale = 1);

    // Macro Deck's font size is in points, 14 by default for a button's label; the lyrics grow or shrink by the same
    // ratio. Kept to half and one and a half times: past that the lines run into each other.
    private static double ScaleFor(double? fontSize) => fontSize is > 0 and var size ? Math.Clamp(size / 14, 0.5, 1.5) : 1;

    // Text align left or right lines the lyrics up on that side; centred is the default (see DESIGN.md, Identity).
    private static string AlignFor(string? textAlign) => textAlign switch
    {
        "left" => UiComponentAlignments.Start,
        "right" => UiComponentAlignments.End,
        _ => UiComponentAlignments.Center,
    };


    // The background sits on a root stack because only there does "transparent" also hide the tile's own face.
    // A change of the stored settings reopens the session, so reading them once is enough.
    private static UiStack Tile(UiSurface surface, Func<LyricsFrame> frame)
    {
        var data = UiWidgetSurface.Data(surface);
        var visibleLines = ReadVisibleLines(data);
        var appearance = UiWidgetAppearance.Read(data);
        var background = appearance.BackgroundColor;
        var colours = background is { Length: > 0 } ? Lyrics.ReadableText(background) : null;
        // The user's own text colour is used as given; without a known background, the lines around get it at 70%.
        var picked = ReadString(data, TextColorKey) is { } c && Lyrics.IsColour(c) ? c : null;
        var look = new Look(
            picked ?? colours?.Primary,
            colours?.Secondary ?? (picked is null ? null : picked[..7] + "b3"),
            Shadow: background is { Length: > 0 } && colours is null,
            Still: ReadBool(data, ReduceMotionKey, false) || Animations.Read(ReadString(data, AnimationKey)) == Animations.Light,
            ByWord: ReadBool(data, WordSyncKey, true),
            Font: appearance.FontFaceId is { Length: > 0 } font ? font : null,
            Scale: ScaleFor(appearance.FontSize),
            Align: AlignFor(appearance.TextAlign),
            LineSpacingScale: ReadLineSpacingPercent(data) / 100);
        // Keys along the lyrics are one or two letters: every update names a node by its whole path of keys, and a line
        // drawn word by word has a node for each word in each text layout.
        var root = Root(surface, frame, look, visibleLines) with { Fill = true };
        return background is { Length: > 0 }
            ? new UiStack { Key = "b", Background = UiValue.Of(background), Children = [root] }
            : new UiStack { Key = "b", Children = [root] };
    }

    private static UiResponsive Root(UiSurface surface, Func<LyricsFrame> frame, Look look, int visibleLines) => new()
    {
        Key = "r",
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
                    FontFace = look.Font is { } face ? UiValue.Of(face) : UiValue.None<string>(),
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
                    Key = "s",
                    // The lines sit straight in the stage: each wrapper around them is two more levels in the tree
                    // Macro Deck receives, which may be at most 32 levels deep, and a line drawn word by word is deep.
                    Children =
                    [
                        Line(surface, look, "x", -4, frame, f => visibleLines >= 8 ? f.Earlier2 : LyricText.Empty, visibleLines),
                        Line(surface, look, "e", -3, frame, f => visibleLines >= 6 ? f.Earlier : LyricText.Empty, visibleLines),
                        Line(surface, look, "o", -2, frame, f => visibleLines >= 4 ? f.Outgoing : LyricText.Empty, visibleLines),
                        Line(surface, look, "p", -1, frame, f => f.Previous, visibleLines),
                        Line(surface, look, "c", 0, frame, f => f.Current, visibleLines),
                        Line(surface, look, "n", 1, frame, f => f.Next, visibleLines),
                        Line(surface, look, "l", 2, frame, f => visibleLines >= 5 ? f.Later : LyricText.Empty, visibleLines),
                        Line(surface, look, "u", 3, frame, f => visibleLines >= 7 ? f.Later2 : LyricText.Empty, visibleLines),
                        Line(surface, look, "v", 4, frame, f => visibleLines >= 9 ? f.Later3 : LyricText.Empty, visibleLines),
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
    private static double SpacingForVisibleLines(int visibleLines) =>
        visibleLines == 3 ? LineStep : (visibleLines % 2 == 0 ? 0.75 : 0.84) / visibleLines;

    private static UiTransform Line(UiSurface surface, Look look, string key, int slot, Func<LyricsFrame> frame, Func<LyricsFrame, LyricText> text, int visibleLines = 3)
    {
        var fadeRadius = slot <= 0 ? visibleLines / 2 : (visibleLines - 1) / 2;
        var densityScale = visibleLines switch { >= 8 => 0.7, >= 6 => 0.85, _ => 1.0 };
        var lineStep = SpacingForVisibleLines(visibleLines) * look.LineSpacingScale;
        double Offset() => look.Still ? slot : slot + 1 - frame().Progress;
        var (mainRole, mainColour) = slot == 0
            ? (UiComponentTextRoles.Primary, look.Primary)
            : (UiComponentTextRoles.Secondary, look.Secondary);

        UiStack[] textLayouts = visibleLines switch
        {
            >= 8 when slot == 0 => [Text("m", 0.085 * look.Scale, 3, 3), Text("s", 0.065 * look.Scale, 4, 4)],
            >= 8 => [Text("s", 0.055 * look.Scale, 4, 4)],
            >= 6 when slot == 0 => [Text("l1", 0.11 * look.Scale, 2, 1), Text("m", 0.085 * look.Scale, 3, 3), Text("s", 0.065 * look.Scale, 4, 4)],
            >= 6 => [Text("s", 0.06 * look.Scale, 4, 4)],
            _ => [Text("l1", 0.11 * look.Scale, 2, 1), Text("l2", 0.11 * look.Scale, 2, 2),
                Text("m2", 0.085 * look.Scale, 2, 2), Text("m", 0.085 * look.Scale, 3, 3), Text("s", 0.065 * look.Scale, 4, 4)],
        };
        return new UiTransform
        {
            Key = key,
            // Every line also lifts away while the logo takes its place.
            OffsetY = UiValue.From(() => (Offset() * lineStep) - (look.Still ? 0 : 0.15 * Ease(frame().Logo))),
            // Neighbours at 75% size: the current line stands out by size as well as colour.
            Zoom = UiValue.From(() => densityScale * (1 - (0.25 * Math.Min(1, Math.Abs(Offset()))))),
            // Lyrics lined up on one side shrink towards that side, so the lines keep one edge.
            OriginX = look.Align == UiComponentAlignments.Start ? UiValue.Of(0.0)
                : look.Align == UiComponentAlignments.End ? UiValue.Of(1.0) : UiValue.None<double>(),
            Children =
            [
                new UiModifier
                {
                    Key = "f",
                    // And fades away with the lift.
                    Opacity = UiValue.From(() => Fade(Math.Abs(Offset()), fadeRadius) * (1 - Ease(frame().Logo))),
                    // Wrapped text does not shrink, so the first layout that needs no ellipsis is drawn.
                    Child = new UiFirstFit
                    {
                        Key = "t",
                        // Sizes are fractions of the tile, so a bigger tile gets bigger text; each step trades size
                        // or a line for room, so a long line shrinks instead of being cut (see DESIGN.md, Type).
                        // A line drawn word by word cannot wrap, so it is split into rows: one row at the large size first.
                        // Rows are split evenly, so a size gets its two-row layout before three rows: three rows of a
                        // line that fits in two left a word alone in the middle and pushed into the next line.
                        Children = [.. textLayouts],
                    },
                },
            ],
        };

        // Only the current line is drawn word by word, and only when its source timed each word.
        // A longer line than the word slots hold is shown whole instead.
        bool ByWord() => look.ByWord && slot == 0 && text(frame()) is { Main.Length: > 0, Words.Count: > 0 and <= Lyrics.MaxWordsByWord };

        bool Alone() => text(frame()) is { Main.Length: 0, AdLib.Length: > 0 };

        // The same for the ad-libs, each on its own: a source can time one and not the other.
        // A line that is only an ad-lib has no main words beside it, so it may use the main line's limit.
        bool AdLibByWord() => look.ByWord && slot == 0 && text(frame()) is { AdLib.Length: > 0, AdLibWords.Count: > 0 } t
            && t.AdLibWords.Count <= (t.Main.Length == 0 ? Lyrics.MaxWordsByWord : Lyrics.MaxAdLibWordsByWord);

        UiStack Text(string size, double fontSize, int maxLines, int rows) => new()
        {
            Key = size,
            Justify = UiComponentJustify.Center,
            // No cross-axis align here: rows and text keep the full width, and their own justify and align place the
            // words. A centred stack sized each row to its measured words, which the PC client measured too narrow,
            // and it squeezed the words into each other.
            Padding = UiWidgetSafeArea.For(surface),
            Children =
            [
                new UiWhen
                {
                    Key = "hm",
                    Condition = () => text(frame()).Main.Length > 0 && !ByWord(),
                    Content = () => Run("mn", t => t.Main, fontSize, maxLines, mainRole, mainColour),
                },
                // The rows sit straight in this stack, with no stack of their own, to keep the tree shallow.
                .. Enumerable.Range(0, rows).Select(row => new UiWhen
                {
                    Key = $"hw{row}",
                    Condition = () => ByWord() && row < Lyrics.MainRows(text(frame()), rows, AdLibSize),
                    Content = () => WordRow($"r{row}", t => t.Words, row, () => Lyrics.MainRows(text(frame()), rows, AdLibSize), fontSize),
                }),
                new UiWhen
                {
                    Key = "ha",
                    Condition = () => text(frame()).AdLib.Length > 0 && !Alone() && !AdLibByWord(),
                    Content = () => Run("ad", t => t.AdLib, fontSize * AdLibSize, 2, UiComponentTextRoles.Secondary, look.Secondary),
                },
                // Ad-libs are short: two rows at most, and only when one row would be wider than the line above.
                .. Enumerable.Range(0, Math.Min(rows, 2)).Select(row => new UiWhen
                {
                    Key = $"aw{row}",
                    Condition = () => !Alone() && AdLibByWord() && row < Lyrics.AdLibRows(text(frame()), rows, AdLibSize),
                    Content = () => WordRow($"a{row}", t => t.AdLibWords, row, () => Lyrics.AdLibRows(text(frame()), rows, AdLibSize), fontSize * AdLibSize),
                }),
                // A line that is only an ad-lib, as "(Von, Von)" between verses, is drawn as the line itself: a subtitle
                // under nothing read as a gap in the lyrics. Separate whens, because a when keeps the content it made.
                new UiWhen
                {
                    Key = "hl",
                    Condition = () => Alone() && !AdLibByWord(),
                    Content = () => Run("al", t => t.AdLib, fontSize, maxLines, mainRole, mainColour),
                },
                .. Enumerable.Range(0, rows).Select(row => new UiWhen
                {
                    Key = $"lw{row}",
                    Condition = () => Alone() && AdLibByWord(),
                    Content = () => WordRow($"l{row}", t => t.AdLibWords, row, () => rows, fontSize),
                }),
            ],
        };

        // One row of the current line's words, in fixed slots: a repeat's items must be text leaves, and a word changes
        // size on its own. Rows are filled from Lyrics.Rows; unused slots are left out.
        // Words are plain text in the row, which every client lays out alike; a zoom transform around each word drew
        // them all on one spot on the PC client and one under the other on the iPad.
        UiStack WordRow(string key, Func<LyricText, IReadOnlyList<LyricWord>?> timed, int row, Func<int> rows, double fontSize)
        {
            // The same list for the same line: splitting again on every read would be wasted work each frame.
            IReadOnlyList<LyricWord>? splitFor = null;
            IReadOnlyList<LyricWord> items = [];
            IReadOnlyList<LyricWord> Items()
            {
                var words = timed(text(frame()));
                if (!ReferenceEquals(words, splitFor))
                {
                    splitFor = words;
                    var split = words is { Count: > 0 } ? Lyrics.Rows(words, rows()) : [];
                    items = row < split.Count ? split[row] : [];
                }

                return items;
            }

            string Longest() => Items().MaxBy(w => Width(w.Text))?.Text ?? "";

            // A growing word widens its row, and a wider row made the deck's first-fit layout pick two rows until the
            // word shrank again, so the line jumped down and back up. An invisible copy of the row's longest word holds
            // room for the growth and shrinks by as much as the words grow, so the row keeps one width. It sits on the
            // side away from the alignment, half on each side when centred, so resting words line up with plain lines.
            double Grown()
            {
                var longest = Math.Max(0.1, Width(Longest()));
                return Items().Sum(w => Growth(w) * Width(w.Text) / longest);
            }

            double Scale() => GrowthScale(Grown());

            double Spare()
            {
                var grown = Grown();
                return Math.Max(0.001, WordGrowth * (SpareWords - (grown * GrowthScale(grown))));
            }

            // Node ids are capped at 128 characters and a word sits deep in the tree, so its keys are one or two letters.
            return new UiStack
            {
                Key = key,
                Direction = UiComponentDirections.Horizontal,
                // The alignment names are the justify names for start, center and end.
                Justify = look.Align,
                // Bottoms in line, so a growing word rises. The row keeps the height of a resting word, so rows sit as close
                // as wrapped lines do and never move; a growing word reaches up over the row's top for a moment.
                Align = UiComponentAlignments.End,
                MainSize = fontSize * 1.15,
                // Chinese and Japanese put no space between words, so their characters sit side by side.
                Gap = UiSize.From(() => UiLength.OfBasis(Items().Any(w => Lyrics.IsCjk(w.Text[0])) ? 0 : fontSize * 0.3)),
                Children =
                [
                    .. look.Align == UiComponentAlignments.Start ? [] : new[] { SpareRun("sa") },
                    .. Enumerable.Range(0, Lyrics.MaxWordsByWord).Select(slot => new UiWhen
                    {
                        Key = $"s{slot}",
                        Condition = () => slot < Items().Count,
                        Content = () => Word($"g{slot}", () => Items()[slot], fontSize, Scale),
                    }),
                    .. look.Align == UiComponentAlignments.End ? [] : new[] { SpareRun("sb") },
                ],
            };

            UiWhen SpareRun(string key)
            {
                var share = look.Align == UiComponentAlignments.Center ? 0.5 : 1;
                return new UiWhen
                {
                    Key = key,
                    Condition = () => !look.Still && Items().Count > 0,
                    Content = () => new UiTextRun
                    {
                        // A when's key is not part of its content's id, so the side goes here.
                        Key = key + "x",
                        Text = UiText.From(Longest),
                        Size = UiSize.From(() => UiLength.OfBasis(fontSize * share * Spare())),
                        Weight = UiComponentTextWeights.Bold,
                        FontFace = look.Font is { } face ? UiValue.Of(face) : UiValue.None<string>(),
                        Color = UiValue.Of("#00000000"),
                        MaxLines = 1,
                        Wrap = UiValue.Of(false),
                    },
                };
            }
        }

        double Growth(LyricWord word) => look.Still || frame().Clock < 0 ? 0 : Lyrics.WordGrowth(word, frame().Clock);

        // A word lights up when its time comes, and grows a little while it is sung, then settles back (see DESIGN.md,
        // Motion). With reduced motion it only lights up.
        UiTextRun Word(string key, Func<LyricWord> word, double fontSize, Func<double> scale)
        {
            bool Sung() => frame().Clock < 0 || frame().Clock >= word().Start;
            return new UiTextRun
            {
                // A when's key is not part of its content's id, so the slot number goes here.
                Key = key,
                Text = UiText.From(() => word().Text),
                Size = UiSize.From(() => UiLength.OfBasis(fontSize * (1 + (WordGrowth * Growth(word()) * scale())))),
                Weight = UiComponentTextWeights.Bold,
                FontFace = look.Font is { } face ? UiValue.Of(face) : UiValue.None<string>(),
                // Words still to come use the colour of the lines around, which keeps the contrast minimum.
                Role = look.Primary is null
                    ? UiValue.From(() => Sung() ? UiComponentTextRoles.Primary : UiComponentTextRoles.Secondary)
                    : UiValue.None<string>(),
                Color = look.Primary is { } primary
                    ? UiValue.From(() => Sung() ? primary : look.Secondary!)
                    : UiValue.None<string>(),
                Shadow = look.Shadow ? UiValue.Of(true) : UiValue.None<bool>(),
                MaxLines = 1,
                Wrap = UiValue.Of(false),
            };
        }

        UiTextRun Run(string runKey, Func<LyricText, string> part, double fontSize, int maxLines, string role, string? colour) => new()
        {
            Key = runKey,
            Text = UiText.From(() => part(text(frame()))),
            Size = fontSize,
            // Bold: the deck is read at a glance from arm's length, where regular weight thins out (see DESIGN.md, Type).
            Weight = UiComponentTextWeights.Bold,
            FontFace = look.Font is { } face ? UiValue.Of(face) : UiValue.None<string>(),
            // A colour picked against the user's background replaces the theme's role.
            Role = colour is null ? UiValue.Of(role) : UiValue.None<string>(),
            Color = colour is null ? UiValue.None<string>() : UiValue.Of(colour),
            Shadow = look.Shadow ? UiValue.Of(true) : UiValue.None<bool>(),
            Align = look.Align,
            Wrap = UiValue.Of(true),
            MaxLines = maxLines,
        };
    }

    // Full strength up to one slot away; only a line leaving or arriving beyond that fades.
    private static double Fade(double distance, double radius) => distance <= radius ? 1 : Math.Max(0, radius + 1 - distance);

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
