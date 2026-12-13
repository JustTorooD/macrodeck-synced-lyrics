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
    // Distance between two lines, as a fraction of the tile's height, for three lines.
    // 0.32: three lines fit the tile with room for each to wrap onto two lines (see DESIGN.md, Layout).
    private const double LineStep = 0.32;

    // A row of text takes this many times its size, its line height with room between the rows.
    private const double RowHeight = 1.2;

    // One line key per slot from the line leaving above nine lines (-5) to the last below (4); -2 to 1 are the three-line keys.
    private const string LineKeys = "wxeopcnluv";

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
    private const string ReduceMotionKey = "reduceMotion";
    private const string WordSyncKey = "wordSync";
    private const string TextColorKey = "textColor";
    private const string DelayKey = "lyricsDelay";
    private const string RomanizeKey = "romanize";
    private const string AnimationKey = "animation";
    private const string VisibleLinesKey = "visibleLines";
    private const string LineSpacingKey = "lineSpacingPercent";

    private const string OrderKey = "providerOrder";

    // providerPriority1 to providerPriority7: the contributor's build kept the order in seven fields; read when
    // providerOrder was never saved, so its users keep their order.
    private static string OldOrderKey(int index) => FormattableString.Invariant($"providerPriority{index + 1}");

    // Macro Deck's own key: it runs the actions stored there when the tile is pressed, as for a button.
    private const string FlowsKey = "flows";

    private static readonly LyricsFrame Sample = new(
        LyricText.Empty, new("Previous line", ""), new("Current line", "ad-lib"), new("Next line", ""));

    private readonly ILogger _logger;
    private readonly LyricsSources _lyrics;
    private readonly LyricsVariables _variables;
    // The Spotify app on this PC: Windows media controls, or MPRIS on Linux.
    private readonly IPlaybackSource _pc;
    private readonly SpotifyAccount _account;
    private readonly SpotifyPlayback _spotify;
    private readonly SpicetifyPlayback _spicetify;
    private readonly SpicetifyExtension _extension;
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
#if WINDOWS
        _pc = new WindowsPlayback(logger);
#else
        _pc = new MprisPlayback(logger);
#endif
        _variables = new LyricsVariables(logger);
        _account = new SpotifyAccount(logger);
        _spotify = new SpotifyPlayback(_account, logger);
        _spicetify = new SpicetifyPlayback(logger);
        _extension = new SpicetifyExtension(logger);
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
                LocalizedText.FromLiteral("Synced lyrics: 3 to 9 lines around the current one. At least 2 columns wide."),
                DataSchema: """
                    {"type":"object","properties":{
                      "backgroundColor":{"type":"string"},"border":{"type":"object"},
                      "songSource":{"type":"string"},"lyricsSource":{"type":"string"},"spotifyClientId":{"type":"string"},
                      "reduceMotion":{"type":"boolean"},"providerOrder":{"type":"array","items":{"type":"string"}},
                      "providerPriority1":{"type":"string"},"providerPriority2":{"type":"string"},"providerPriority3":{"type":"string"},"providerPriority4":{"type":"string"},
                      "providerPriority5":{"type":"string"},"providerPriority6":{"type":"string"},"providerPriority7":{"type":"string"},
                      "visibleLines":{"type":"number"},"lineSpacingPercent":{"type":"number"},"wordSync":{"type":"boolean"},"textColor":{"type":"string"},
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
        _spicetify.Dispose();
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
            await _lyrics.ReportAsync(track, engine.Choice, token);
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
        var choice = ChoiceFor(data);
        var delay = ReadDelay(data);
        var romanize = ReadBool(data, RomanizeKey, false);
        var animation = Animations.Read(ReadString(data, AnimationKey));
        lock (_enginesGate)
        {
            // The delay is part of the key: widgets set to different delays cannot share one timing.
            var key = FormattableString.Invariant($"{song}|{choice}|{delay}|{romanize}|{animation}");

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
                    SongSources.Spicetify => _spicetify,
                    _ => _pc,
                };
                _engines[key] = engine = new LyricsEngine(_logger, source, _lyrics, choice, delay, _variables, romanize, animation);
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
        var choice = new UiState<string>(LyricsChoices.Read(ReadString(data, LyricsSourceKey)));
        var clientId = new UiState<string>(ReadString(data, ClientIdKey) ?? "");
        var pastedAddress = new UiState<string>("");
        var spicetifyStatus = new UiState<string>("");
        var status = new UiState<string>(_account.IsConnected ? "Connected to Spotify." : "Not connected.");
        var reduceMotion = new UiState<bool>(ReadBool(data, ReduceMotionKey, false));
        var wordSync = new UiState<bool>(ReadBool(data, WordSyncKey, true));
        var textColor = new UiState<string>(ReadString(data, TextColorKey) ?? "");
        var delay = new UiState<double>(ReadDelay(data));
        var romanize = new UiState<bool>(ReadBool(data, RomanizeKey, false));
        var animation = new UiState<string>(Animations.Read(ReadString(data, AnimationKey)));
        var order = new UiState<IReadOnlyList<string>>(LyricsChoices.Order(ChoiceFor(data, LyricsChoices.Priority))!);
        IReadOnlyList<UiOption> sourceOptions = [.. LyricsChoices.All.Where(c => LyricsChoices.DefaultOrder.Contains(c.Id))
            .Select(c => UiOption.Of(c.Id, LocalizedText.FromLiteral(c.Label)))];
        var visibleLines = new UiState<double>(ReadVisibleLines(data));
        var lineSpacing = new UiState<double>(ReadLineSpacing(data) * 100);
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
                        [
                            UiOption.Of(SongSources.Pc, LocalizedText.FromLiteral("Spotify app on this PC")),
                            UiOption.Of(SongSources.Spotify, LocalizedText.FromLiteral("Spotify account, any device")),
                            UiOption.Of(SongSources.Spicetify, LocalizedText.FromLiteral("Spotify app with Spicetify")),
                        ]),
                        Binding = Bind.To(song),
                    },
                    new UiWhen
                    {
                        Key = "spicetifySetup",
                        Condition = () => song.Value == SongSources.Spicetify,
                        Content = () => new UiConfigStack
                        {
                            Key = "spicetify",
                            Children =
                            [
                                new UiProse
                                {
                                    Key = "spicetifyHelp",
                                    Text = "Exact timing from the Spotify app on this PC, through Spicetify (spicetify.app), which must be installed first. "
                                        + "Install extension adds this plugin's extension to Spicetify and restarts Spotify with it; Remove extension takes it out again. "
                                        + $"The extension talks only to this PC, on port {SpicetifyPlayback.DefaultPort}.",
                                },
                                new UiConfigStack
                                {
                                    Key = "spicetifyButtons",
                                    Direction = "horizontal",
                                    Children =
                                    [
                                        new UiConfigButton
                                        {
                                            Key = "spicetifyInstall",
                                            Label = "Install extension",
                                            Events =
                                            [
                                                UiEventHandler.OnAsync(UiConfigEvents.Activate, async token =>
                                                {
                                                    spicetifyStatus.Value = "Installing; Spotify restarts when it is done.";
                                                    spicetifyStatus.Value = await _extension.InstallAsync(token);
                                                }),
                                            ],
                                        },
                                        new UiConfigButton
                                        {
                                            Key = "spicetifyRemove",
                                            Label = "Remove extension",
                                            Events =
                                            [
                                                UiEventHandler.OnAsync(UiConfigEvents.Activate, async token =>
                                                {
                                                    spicetifyStatus.Value = "Removing; Spotify restarts when it is done.";
                                                    spicetifyStatus.Value = await _extension.RemoveAsync(token);
                                                }),
                                            ],
                                        },
                                    ],
                                },
                                new UiProse { Key = "spicetifyStatus", Text = UiText.From(() => spicetifyStatus.Value) },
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
                                        + "The widget only reads what is playing; Spotify is asked once a second. "
                                        + "Connecting from another device? After you allow access, its browser shows an error page: "
                                        + "copy that page's whole address, paste it below and press Finish login.",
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
                                new UiStringInput { Key = "spotifyPastedAddress", Label = "Address from the browser", Binding = Bind.To(pastedAddress) },
                                new UiConfigButton
                                {
                                    Key = "spotifyPaste",
                                    Label = "Finish login",
                                    Events =
                                    [
                                        UiEventHandler.On(UiConfigEvents.Activate, () =>
                                        {
                                            status.Value = _account.Paste(pastedAddress.Value);
                                            // It holds a one-time login code: not kept in the panel once used.
                                            pastedAddress.Value = "";
                                        }),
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
                    new UiMultiSelectInput
                    {
                        Key = OrderKey,
                        Label = "Source order",
                        Description = "For Priority order: the first source here that has synced lyrics is used. Drag to reorder; untick a source to skip it.",
                        Options = UiValue.Of(sourceOptions),
                        Reorderable = UiValue.Of(true),
                        Binding = Bind.To(order),
                    },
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
                        Label = "Lines shown",
                        Description = "3 to 9 lines. More lines need a taller widget: the text gets smaller to fit. An even count shows one more line above the current one.",
                        Min = UiValue.Of((double)MinLines),
                        Max = UiValue.Of((double)MaxLines),
                        Step = UiValue.Of(1.0),
                        ShowSlider = UiValue.Of(true),
                        Binding = Bind.To(visibleLines),
                    },
                    new UiNumberInput
                    {
                        Key = LineSpacingKey,
                        Label = "Line spacing (%)",
                        Description = "100 fills the widget. Lower brings the lines closer and only makes wrapped lines a little smaller; higher spreads them apart.",
                        Min = UiValue.Of(MinSpacing),
                        Max = UiValue.Of(150.0),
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
                    // The client follows the device's own reduced-motion setting for its transitions, but a plugin cannot read it, and
                    // the words' growth is the plugin's own.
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

    // Priority carries the saved source order; before one is saved, the old seven fields, each source left out of them
    // last as that build did; with neither, the default order.
    private static string ChoiceFor(JsonElement data, string? choice = null)
    {
        choice ??= LyricsChoices.Read(ReadString(data, LyricsSourceKey));
        if (choice != LyricsChoices.Priority)
        {
            return choice;
        }

        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(OrderKey, out var saved) && saved.ValueKind == JsonValueKind.Array)
        {
            return LyricsChoices.Ordered(saved.EnumerateArray().Select(s => s.ValueKind == JsonValueKind.String ? s.GetString() : null));
        }

        return LyricsChoices.Ordered(LyricsChoices.DefaultOrder.Select((_, i) => ReadString(data, OldOrderKey(i))).Concat(LyricsChoices.DefaultOrder));
    }

    private const int MinLines = 3;
    private const int MaxLines = 9;

    private static int ReadVisibleLines(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(VisibleLinesKey, out var value) && value.ValueKind == JsonValueKind.Number
            ? (int)Math.Clamp(Math.Round(value.GetDouble()), MinLines, MaxLines)
            : MinLines;

    // Percent; lower, the lines would touch. Widgets saved with less are shown at this.
    private const double MinSpacing = 85;

    // The spacing as a share of the one that fills the tile, in the field's 5% steps.
    private static double ReadLineSpacing(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(LineSpacingKey, out var value) && value.ValueKind == JsonValueKind.Number
            ? Math.Round(Math.Clamp(value.GetDouble(), MinSpacing, 150) / 5) / 20
            : 1;

    private static string? ReadString(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// How the tile draws its text and motion. Null colours mean the theme's own text roles, which stay readable on
    /// the tile's own face. Shadow is for a background whose colour is unknown; Still turns the slides and turns off.
    /// ByWord draws a word-timed line word by word; Font is Macro Deck's font id, null for the theme's.
    /// Scale and Align come from the font size and text align fields. Fades is off for Light, which swaps the logo at once.
    /// </summary>
    private sealed record Look(string? Primary, string? Secondary, bool Shadow, bool Still, bool ByWord, string? Font,
        double Scale = 1, string Align = UiComponentAlignments.Center, int Lines = 3, double Spacing = 1, bool Fades = true)
    {
        // Past three lines the current line gets twice the height of the others, so it can be large, or wrap, without
        // touching them. All the heights together fill 0.96 of the tile.
        private double Big => Lines > 3 ? 2 : 1;

        // The height of one line around the current one at 100% spacing.
        private double Unit => LineStep * 3 / (Lines - 1 + Big);

        /// <summary>How far from the current line's place a line this many slots away sits, also halfway through a slide.</summary>
        public double Position(double offset)
        {
            var away = Math.Abs(offset);
            return Math.Sign(offset) * Unit * Spacing * ((Math.Min(1, away) * (Big + 1) / 2) + Math.Max(0, away - 1));
        }

        /// <summary>Where the current line sits below the tile's middle: an even count has one more line above it.</summary>
        public double Middle => Lines % 2 == 0 ? Unit * Spacing / 2 : 0;

        // Neighbours at 75% size. The current line's text grows from the size the others have, which is half its own past
        // three lines, so it never reaches into them while it slides in.
        public double Zoom(int slot, double away) => 1 - ((slot == 0 && Lines > 3 ? 0.5 : 0.25) * Math.Min(1, away));

        // The largest text whose rows fit in this many lines' height. Closer lines first use up the room above and below
        // the letters, a fifth of a row in all; the rows inside a wrapped line keep theirs, so only wrapped lines shrink.
        private double Largest(double rows, double height) =>
            Unit * height * Math.Min(Math.Max(1, Spacing) / (RowHeight * rows), Spacing / ((RowHeight * rows) - (RowHeight - 1)));

        // Rounded down: every word's size travels in each update, and a long fraction would take it past the limit.
        private double Fit(double size, int rows, double height) =>
            Math.Min(Math.Round(size * Scale, 4), Math.Floor(Largest(rows, height) * 10000) / 10000);

        // One row is at most this much larger than two, or a line a little too wide for one row would look shrunk.
        private static double OneRow(double size, double twoRows, double ratio) => Math.Min(size, Math.Floor(twoRows * ratio * 10000) / 10000);

        // The current line's layouts, largest first. Where the height caps both two-row sizes to the same one, the second
        // would change nothing: one row halfway between the one-row and two-row sizes goes first instead, or a line a
        // little too wide for the large size would drop to half of it.
        public (string Key, double Size, int Rows)[] Current
        {
            get
            {
                var two = Fit(0.11, 2, Big);
                var one = Lines > 3 ? OneRow(Fit(0.11, 1, Big), two, 1.8) : Fit(0.11, 1, Big);
                return
                [
                    ("l1", one, 1),
                    .. Fit(0.085, 2, Big) == two
                        ? new[] { ("m1", Math.Round(Math.Sqrt(one * two), 4), 1), ("l2", two, 2) }
                        : [("l2", two, 2), ("m2", Fit(0.085, 2, Big), 2)],
                    ("m", Fit(0.085, 3, Big), 3),
                    ("s", Fit(0.065, 4, Big), 4),
                ];
            }
        }

        // The layouts of the lines around it, with the most rows their text wraps to. Past five lines, a third layout would
        // take a slide past the update limit: they are cut after two rows. Their sizes stay close, so the lines look alike.
        public (string Key, double Size, int Rows)[] Around
        {
            get
            {
                if (Lines == 3)
                {
                    return [("l1", Fit(0.11, 2, 1), 2), ("m", Fit(0.085, 3, 1), 3), ("s", Fit(0.065, 4, 1), 4)];
                }

                const double height = 1 / 0.75;
                var two = Fit(0.085, 2, height);
                (string, double, int)[] layouts = [("l1", OneRow(Fit(0.085, 1, height), two, 1.35), 1), ("l2", two, 2)];
                return Lines > 5 ? layouts : [.. layouts, ("m", Fit(0.085, 3, height), 3), ("s", Fit(0.065, 4, height), 4)];
            }
        }

        // Past three lines an ad-lib row may not fit under the line, so a line with one is drawn smaller, only as much as
        // its height needs; a line without one keeps its full size.
        public double AdLibZoom(LyricText line, int slot) =>
            Lines == 3 || line is not { Main.Length: > 0, AdLib.Length: > 0 } ? 1
            : slot != 0 ? 1 / (1 + AdLibSize)
            : Current.Min(l => Math.Min(1, Largest(l.Rows + AdLibSize, Big) / l.Size));

        // An even count shows one more line above: the current line sits half a step below the middle.
        public int Above => Lines / 2;

        public int Below => (Lines - 1) / 2;
    }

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
            Lines: ReadVisibleLines(data),
            Spacing: ReadLineSpacing(data),
            Fades: Animations.Read(ReadString(data, AnimationKey)) != Animations.Light);
        // Keys along the lyrics are one or two letters: every update names a node by its whole path of keys, and a line
        // drawn word by word has a node for each word in each of its five layouts.
        var root = Root(surface, frame, look) with { Fill = true };
        return background is { Length: > 0 }
            ? new UiStack { Key = "b", Background = UiValue.Of(background), Children = [root] }
            : new UiStack { Key = "b", Children = [root] };
    }

    private static UiResponsive Root(UiSurface surface, Func<LyricsFrame> frame, Look look) => new()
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
                    // Only the slots shown get a line: three lines send what they always did.
                    Children =
                    [
                        .. Enumerable.Range(-look.Above - 1, look.Lines + 1)
                            .Select(slot => Line(surface, look, LineKeys[slot + 5].ToString(), slot, frame, f => f.At(slot))),
                        Logo(frame, look),
                    ],
                },
            },
        ],
    };

    // Four decimals are far below a pixel; a full fraction is 17 digits, and one travels for every word and line in each
    // update, which must stay under the size limit.
    private static double Short(double value) => Math.Round(value, 4);

    // The client draws the way to each new value at its own frame rate, and leaves it out when the device asks for
    // reduced motion.
    private static readonly UiTransition Slide = UiTransition.Of(TimeSpan.FromSeconds(Lyrics.SlideSeconds), UiComponentEasings.EaseOut);
    private static readonly UiTransition LogoChange = UiTransition.Of(TimeSpan.FromSeconds(Lyrics.SlideSeconds), UiComponentEasings.EaseInOut);

    // The plugin's own mark (the same as Assets/icon.svg): three lyric lines on a dark tile, the middle one lit.
    // Our own art, because Spotify's logo may not be redrawn, zoomed or turned. Drawn as shapes so nothing is uploaded.
    // With reduced motion it only fades; the zoom and turn are left out.
    private static UiTransform Logo(Func<LyricsFrame> frame, Look look) => new()
    {
        Key = "logo",
        Zoom = UiValue.From(() => look.Still || frame().Logo ? 1 : 0.55),
        // The turn upright makes "nothing is playing" read as a change of state, not a cut (see DESIGN.md, Motion).
        Rotation = UiValue.From(() => look.Still || frame().Logo ? 0.0 : -25),
        Transition = look.Still ? UiValue.None<UiTransition>() : UiValue.Of(LogoChange),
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
                        Opacity = UiValue.From(() => frame().Logo ? 1.0 : 0),
                        Transition = look.Fades ? UiValue.Of(LogoChange) : UiValue.None<UiTransition>(),
                        // The logo is how the widget says nothing is playing, so screen readers are told that while it shows.
                        AccessibilityLabel = UiText.Optional(() => frame().Logo ? UiText.Of("Nothing is playing on Spotify") : UiText.None()),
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
        double Offset() => !look.Still && frame().Arriving ? slot + 1 : slot;

        // None while the line is put one slot low: it must be there at once, or it would slide down first.
        UiValue<UiTransition> Motion() => !look.Still && frame().Arriving ? UiValue.None<UiTransition>() : UiValue.Of(Slide);

        var (mainRole, mainColour) = slot == 0
            ? (UiComponentTextRoles.Primary, look.Primary)
            : (UiComponentTextRoles.Secondary, look.Secondary);

        double Strength(double offset) => Fade(Math.Abs(offset), slot < 0 ? look.Above : look.Below);

        // Worked out again only when the line changes, not each frame.
        LyricText? zoomedFor = null;
        double zoomed = 1;
        double LineZoom()
        {
            var line = text(frame());
            if (!ReferenceEquals(line, zoomedFor))
            {
                (zoomedFor, zoomed) = (line, look.AdLibZoom(line, slot));
            }

            return zoomed;
        }

        return new UiTransform
        {
            Key = key,
            // Every line also lifts away while the logo takes its place.
            OffsetY = UiValue.From(() => Short(look.Position(Offset()) + look.Middle - (!look.Still && frame().Logo ? 0.15 : 0))),
            Transition = look.Still ? UiValue.None<UiTransition>() : UiValue.Optional(Motion),
            // The current line stands out by size as well as colour.
            Zoom = UiValue.From(() => Short(look.Zoom(slot, Math.Abs(Offset())) * LineZoom())),
            // Lyrics lined up on one side shrink towards that side, so the lines keep one edge.
            OriginX = look.Align == UiComponentAlignments.Start ? UiValue.Of(0.0)
                : look.Align == UiComponentAlignments.End ? UiValue.Of(1.0) : UiValue.None<double>(),
            Children =
            [
                new UiModifier
                {
                    Key = "f",
                    // And fades away with the lift.
                    Opacity = UiValue.From(() => Strength(Offset()) * (frame().Logo ? 0 : 1)),
                    // Only the lines at the edges change strength as they jump; for the others, switching the transition
                    // off and on would only fill the update.
                    Transition = !look.Fades ? UiValue.None<UiTransition>()
                        : Strength(slot) == Strength(slot + 1) ? UiValue.Of(Slide) : UiValue.Optional(Motion),
                    // Wrapped text does not shrink, so the first layout that needs no ellipsis is drawn.
                    Child = new UiFirstFit
                    {
                        Key = "t",
                        // Sizes are fractions of the tile, so a bigger tile gets bigger text; each step trades size
                        // or a line for room, so a long line shrinks instead of being cut (see DESIGN.md, Type).
                        // A line drawn word by word cannot wrap, so it is split into rows: one row at the large size first.
                        // Rows are split evenly, so a size gets its two-row layout before three rows: three rows of a
                        // line that fits in two left a word alone in the middle and pushed into the next line.
                        // The other lines are never drawn word by word, so their text wraps by itself, without rows.
                        Children = slot == 0
                            ? [.. look.Current.Select(l => Text(l.Key, l.Size, l.Rows, l.Rows))]
                            : [.. look.Around.Select(l => Text(l.Key, l.Size, l.Rows, 0))],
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
                    Content = () => Run("m", t => t.Main, fontSize, maxLines, mainRole, mainColour),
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
                    Content = () => Run("a", t => t.AdLib, fontSize * AdLibSize, 2, UiComponentTextRoles.Secondary, look.Secondary),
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
                    Content = () => Run("l", t => t.AdLib, fontSize, maxLines, mainRole, mainColour),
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

            // Words say neither that they stay on one line nor how many lines they take: that is what text does anyway, and
            // a hundred of them travel with a new line.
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
                MainSize = Short(fontSize * 1.15),
                // Chinese and Japanese put no space between words, so their characters sit side by side.
                Gap = UiSize.From(() => UiLength.OfBasis(Items().Any(w => Lyrics.IsCjk(w.Text[0])) ? 0 : Short(fontSize * 0.3))),
                Children =
                [
                    .. look.Align == UiComponentAlignments.Start ? [] : new[] { SpareRun("y") },
                    .. Enumerable.Range(0, Lyrics.MaxWordsByWord).Select(slot => new UiWhen
                    {
                        Key = $"s{slot}",
                        Condition = () => slot < Items().Count,
                        Content = () => Word($"g{slot}", () => Items()[slot], fontSize, Scale),
                    }),
                    .. look.Align == UiComponentAlignments.End ? [] : new[] { SpareRun("z") },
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
                        Size = UiSize.From(() => UiLength.OfBasis(Short(fontSize * share * Spare()))),
                        Weight = UiComponentTextWeights.Bold,
                        FontFace = look.Font is { } face ? UiValue.Of(face) : UiValue.None<string>(),
                        Color = UiValue.Of("#00000000"),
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
                Size = UiSize.From(() => UiLength.OfBasis(Short(fontSize * (1 + (WordGrowth * Growth(word()) * scale()))))),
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
            };
        }

        UiTextRun Run(string runKey, Func<LyricText, string> part, double fontSize, int maxLines, string role, string? colour) => new()
        {
            Key = runKey,
            Text = UiText.From(() => part(text(frame()))),
            Size = Short(fontSize),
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

    // Full strength up to the last slot shown on that side; only a line leaving or arriving beyond it fades.
    private static double Fade(double distance, int shown) => distance <= shown ? 1 : Math.Max(0, shown + 1 - distance);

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
