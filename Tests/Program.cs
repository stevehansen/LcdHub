using LcdHub;
using LcdHub.Client;
using static LcdHub.Rotation;

static void Check(bool result, string description)
{
    if (!result) throw new Exception(description);
    Console.WriteLine("PASS: " + description);
}

static bool Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return true; }
    return false;
}

var interval = TimeSpan.FromSeconds(10);
var early = TimeSpan.FromSeconds(3);
var late = TimeSpan.FromSeconds(10);
Offer A(string name) => new(name, false);
Offer Alert(string name) => new(name, true);
string P(Offer[] offers, string? current, TimeSpan shown, bool today = false, bool feed = false, bool locked = false, bool off = false,
    string? pin = null, string[]? elsewhere = null) =>
    Pick(offers, pin, today, feed, locked, off, current, shown, interval, elsewhere: elsewhere);

// ---- rotation ----
Check(P([], null, early) == Rotation.Today, "nothing offered → Today");
Check(P([A("a")], null, early) == "a", "first pick is the first producer");
Check(P([A("a"), A("b")], "a", early) == "a", "stays for the interval");
Check(P([A("a"), A("b")], "a", late) == "b", "moves on after the interval");
Check(P([A("a"), A("b")], "b", late) == "a", "wraps around");
Check(P([A("a")], "a", late) == "a", "a lone producer stays");
Check(P([A("a")], "a", late, today: true) == Rotation.Today, "Today takes a turn when enabled");
Check(P([A("a")], Rotation.Today, late, today: true) == "a", "and hands back");
Check(P([A("b")], "a", early) == "b", "a producer that left is replaced at once");
Check(P([A("a"), Alert("b")], "a", early) == "b", "an alert preempts mid-interval");
Check(P([Alert("a"), Alert("b")], "a", late) == "b", "alerts rotate among themselves");
Check(P([A("a"), Alert("b")], "b", late) == "b", "a lone alert stays");
Check(P([A("a")], "b", early) == "a", "after the alert clears, back to rotation");
Check(P([A("a")], null, early, feed: true) == Feed, "a feed replaces the rotation");
Check(P([Alert("a")], Feed, early, feed: true) == "a", "an alert overrides a feed");
Check(P([A("a"), A("b")], "b", late, pin: "b") == "b", "a pinned producer stays past the interval");
Check(P([A("a"), A("b")], "a", early, pin: "b") == "b", "pinning takes over mid-interval");
Check(P([A("a")], "a", late, pin: "b") == "a", "a pinned producer without a frame doesn't count");
Check(P([A("b"), Alert("a")], "b", early, pin: "b") == "a", "an alert overrides a pin");
Check(P([A("b")], null, early, locked: true, pin: "b") == Rotation.Today, "locked beats a pin");
Check(P([Alert("a")], null, early, locked: true) == Rotation.Today, "locked shows only Today");
Check(P([Alert("a")], null, early, locked: true, off: true) == Blank, "display off blanks");
Check(P([A("a"), A("b")], null, early, elsewhere: ["a"]) == "b", "a first pick skips what another region shows");
Check(P([A("a"), A("b"), A("c")], "a", late, elsewhere: ["b"]) == "c", "the rotation skips what another region shows");
Check(P([A("a"), A("b")], "a", late, elsewhere: ["b"]) == "a", "with nothing else free, it stays rather than show something twice");
Check(P([A("a")], "a", late, elsewhere: ["a"]) == "a", "a lone producer may show twice");
Check(P([A("a"), A("b")], "a", early, elsewhere: ["a"]) == "b", "it leaves at once what an earlier region switched to");
Check(P([A("a")], "a", early, elsewhere: ["a"]) == "a", "unless nothing else is free");
Check(P([A("a"), A("b")], "a", late, elsewhere: ["a", "b"]) == "b", "with everything shown elsewhere, it keeps turning");
Check(P([A("a"), A("b")], "b", late, today: true, elsewhere: [Rotation.Today]) == "a", "Today counts as shown elsewhere too");
Check(P([Alert("a"), A("b")], null, early, elsewhere: ["a"]) == "a", "an alert shows even if shown elsewhere");
Check(P([A("a"), A("b")], null, early, pin: "a", elsewhere: ["a"]) == "a", "so does a pin");

// ---- wire ----
var hello = LcdHubWire.Read(new MemoryStream(LcdHubWire.Hello("Example App")))!.Value;
Check(hello.Type == LcdHubWire.MsgHello && LcdHubWire.ParseHello(hello.Body) == (LcdHubWire.Version, "Example App"),
    "hello round-trips");

LcdHubPanel[] panels = [new("0416:5302", 1280, 480), new("0416:5408:ABC", 1920, 462)];
var p = LcdHubWire.Read(new MemoryStream(LcdHubWire.Panels(panels)))!.Value;
Check(p.Type == LcdHubWire.MsgPanels && LcdHubWire.ParsePanels(p.Body).SequenceEqual(panels), "panels round-trip");

var pixels = Enumerable.Range(0, 1280 * 480).Select(i => (uint)i * 2654435761u).ToArray();
var stream = new MemoryStream();
LcdHubWire.Write(stream, LcdHubWire.Frame("0416:5302", true, pixels));
LcdHubWire.Write(stream, LcdHubWire.Frame("x", false, [1, 2]));
stream.Position = 0;
var full = LcdHubWire.ParseFrame(LcdHubWire.Read(stream)!.Value.Body);
Check(full.PanelId == "0416:5302" && full.Alert && !full.Toast && full.LifetimeMs == 0 && full.Pixels.SequenceEqual(pixels), "a full frame round-trips");
var small = LcdHubWire.ParseFrame(LcdHubWire.Read(stream)!.Value.Body);
Check(small.PanelId == "x" && !small.Alert && small.Pixels.SequenceEqual([1u, 2u]), "messages stay framed back to back");
Check(LcdHubWire.Read(stream) is null, "clean end of stream reads null");
Check(LcdHubWire.ParseFrame(LcdHubWire.Read(new MemoryStream(LcdHubWire.Frame("x", false, [])))!.Value.Body).Pixels.Length == 0,
    "an empty frame (withdraw) round-trips");
var toast = LcdHubWire.ParseFrame(LcdHubWire.Read(new MemoryStream(LcdHubWire.Frame("x", false, [7, 8], toast: true, lifetimeMs: 5000)))!.Value.Body);
Check(toast.Toast && toast.LifetimeMs == 5000 && toast.Pixels.SequenceEqual([7u, 8u]), "a toast keeps its lifetime ahead of the pixels");
Check(LcdHubWire.Frame("x", true, [1, 2]).Length == LcdHubWire.Frame("x", true, [1, 2], lifetimeMs: 0).Length,
    "a frame without a lifetime is byte for byte what a v2 hub reads");

// The hub's read: frames straight into their pixel array, other messages as Read gives them.
stream = new MemoryStream();
LcdHubWire.WriteFrame(stream, "0416:5302", true, pixels);
LcdHubWire.Write(stream, LcdHubWire.Style(LcdHubStyle.Default));
LcdHubWire.WriteFrame(stream, "x", false, [7, 8], toast: true, lifetimeMs: 5000);
LcdHubWire.WriteFrame(stream, "y", false, []);
stream.Position = 0;
var inFull = LcdHubWire.ReadIncoming(stream)!.Value.Frame!.Value;
Check(inFull.PanelId == "0416:5302" && inFull.Alert && inFull.Pixels.SequenceEqual(pixels), "ReadIncoming reads a full frame");
var inStyle = LcdHubWire.ReadIncoming(stream)!.Value;
Check(inStyle.Frame is null && LcdHubWire.ParseStyle(inStyle.Message.Body) == LcdHubStyle.Default, "ReadIncoming passes other messages through");
var inToast = LcdHubWire.ReadIncoming(stream)!.Value.Frame!.Value;
Check(inToast.PanelId == "x" && inToast.Toast && inToast.LifetimeMs == 5000 && inToast.Pixels.SequenceEqual([7u, 8u]),
    "ReadIncoming reads a toast's lifetime");
Check(LcdHubWire.ReadIncoming(stream)!.Value.Frame!.Value.Pixels.Length == 0 && LcdHubWire.ReadIncoming(stream) is null,
    "ReadIncoming reads a withdraw, then a clean end");
var ragged = LcdHubWire.Frame("x", false, [1]);
Array.Resize(ref ragged, ragged.Length - 1);
System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(ragged, ragged.Length - 4);
Check(Throws<IOException>(() => LcdHubWire.ReadIncoming(new MemoryStream(ragged))), "ReadIncoming refuses ragged pixels");

var style = new LcdHubStyle(true, 0xF3F3F3, 0x1A1A1A, 0x0078D4);
Check(LcdHubWire.ParseStyle(LcdHubWire.Read(new MemoryStream(LcdHubWire.Style(style)))!.Value.Body) == style, "style round-trips");
Check(LcdHubWire.ParseVisibility(LcdHubWire.Read(new MemoryStream(LcdHubWire.Visibility("x", LcdHubVisibility.Next)))!.Value.Body)
      == ("x", LcdHubVisibility.Next), "visibility round-trips");
var longer = LcdHubWire.Visibility("x", LcdHubVisibility.Shown).Concat(new byte[] { 9, 9 }).ToArray();
longer[0] += 2; // the length now covers two fields a newer hub added
Check(LcdHubWire.ParseVisibility(LcdHubWire.Read(new MemoryStream(longer))!.Value.Body) == ("x", LcdHubVisibility.Shown),
    "fields a newer peer appends are ignored");

var truncated = LcdHubWire.Hello("abc")[..^1];
var threw = false;
try { LcdHubWire.Read(new MemoryStream(truncated)); } catch (IOException) { threw = true; }
Check(threw, "a truncated message throws");

Check(Throws<IOException>(() => LcdHubWire.ParsePanels([0xFF, 0xFF, 0, 0, 1, 0, 1, 0])), "a panel count the body can't hold is refused");
Check(Throws<ArgumentException>(() => LcdHubWire.ParsePanels(LcdHubWire.Panels([new("a", 480, 480)])[5..^1])),
    "a truncated panel list throws ArgumentException, which the client's reader catches");
Check(LcdHubWire.ParsePanels(LcdHubWire.Panels([new("zero", 0, 480), new("ok", 1920, 440), new("huge", 65535, 65535)])[5..])
      .SequenceEqual([new LcdHubPanel("ok", 1920, 440)]), "panels of no size or too big for a frame are left out");

var huge = new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 3 };
threw = false;
try { LcdHubWire.Read(new MemoryStream(huge)); } catch (IOException) { threw = true; }
Check(threw, "an absurd length is refused");

// ---- toasts ----
Offer Toast(string name) => new(name, false, true);
Check(P([A("a"), Toast("b")], "a", early) == "b", "a toast shows at once");
Check(P([A("a"), Toast("b")], "a", early, pin: "a") == "b", "over a pinned app");
Check(P([A("a"), Toast("b")], "a", early, feed: true) == "b", "and over a feed");
Check(P([Alert("a"), Toast("b")], "a", early) == "a", "but not over an alert");
Check(P([A("a"), Toast("b")], "b", early, locked: true) == Rotation.Today, "nor while locked");

// ---- per-app turns ----
var own = new Dictionary<string, TimeSpan> { ["a"] = TimeSpan.FromSeconds(30) };
Check(Pick([A("a"), A("b")], null, false, false, false, false, "a", late, interval, own) == "a", "an app with its own interval stays longer");
Check(Pick([A("a"), A("b")], null, false, false, false, false, "a", TimeSpan.FromSeconds(30), interval, own) == "b", "and moves on after it");
Check(Pick([A("a"), A("b")], null, false, false, false, false, "b", late, interval, own) == "a", "others keep the shared interval");
Check(Pick([A("a"), A("b")], null, false, false, false, false, "a", TimeSpan.MaxValue, interval, own) == "b", "MaxValue ends any turn");
Check(HubSettings.Parse("""{ "app_seconds": { "x": 0, "y": 20 } }""", out _) is { Problems.Count: 1 } ownSettings
      && !ownSettings.AppSeconds.ContainsKey("x") && ownSettings.AppSeconds["y"] == 20, "a bad app_seconds entry is reported and dropped");

// ---- night dimming ----
var day = new DateTime(2026, 6, 1);
DateTime? rise = day.AddHours(6), set = day.AddHours(21);
Check(Theme.Daylight(day.AddHours(12), rise, set) == 1, "full brightness by day");
Check(Theme.Daylight(day.AddHours(21).AddMinutes(20), rise, set) is > 0.4 and < 0.6, "halfway through the twilight after sunset");
Check(Theme.Daylight(day.AddHours(23), rise, set) == 0, "dark at night");
Check(Theme.Daylight(day.AddHours(2), rise, set) == 0, "dark after midnight");
Check(Theme.Daylight(day.AddHours(5).AddMinutes(50), rise, set) is > 0.7 and < 0.8, "brightening before sunrise");
Check(Theme.Daylight(day.AddHours(18), null, null) == 1 && Theme.Daylight(day.AddHours(20), null, null) == 0, "7-to-7 without sun times");
Check(Theme.Daylight(day.AddHours(12), rise!.Value.AddDays(-1), set!.Value.AddDays(-1)) == 1, "stale yesterday sun times stay daytime in Daylight");
Check(Theme.For(day.AddHours(12), 51, rise.Value.AddDays(-1), set.Value.AddDays(-1)) is { Phase: DayPhase.Day, SunProgress: > 0 and < 1 },
    "stale yesterday sun times stay daytime in Theme.For");
Check(Theme.For(day.AddHours(6), 51, rise, set).Phase == DayPhase.Dawn
      && Theme.For(day.AddHours(21), 51, rise, set).Phase == DayPhase.Dusk
      && Theme.For(day.AddHours(23), 51, rise, set).Phase == DayPhase.Night, "Theme.For phases follow sun times");
Check(Holidays.On(new DateTime(2026, 12, 25))?.Name == Strings.ChristmasDay
      && Holidays.On(new DateTime(2026, 4, 5))?.Name == Strings.Easter, "Holidays.On matches fixed and Easter dates");
Check(HubSettings.Parse("""{ "night_brightness": 150 }""", out _) is { NightBrightness: HubSettings.DefaultNightBrightness, Problems.Count: 1 },
    "night_brightness out of range is reported and reset");

// ---- settings ----
var good = HubSettings.Parse("""{ "rotate_seconds": 15, "style": { "mode": "light", "accent": "#112233" } }""", out var unreadable);
Check(!unreadable && good.Problems.Count == 0 && good.RotateSeconds == 15, "valid settings load without problems");
var typo = HubSettings.Parse("""{ "today": { "wether_location": "Antwerp" }, "colour": 1 }""", out _);
Check(typo.Problems.Count == 2 && typo.Problems.Exists(p => p.Contains("today.wether_location")), "unknown keys are reported with their path");
Check(System.Text.Json.JsonSerializer.Serialize(typo, SettingsJsonContext.Default.HubSettings).Contains("wether_location"),
    "unknown keys survive a save");
var bad = HubSettings.Parse("""{ "rotate_seconds": 0, "style": { "mode": "dim", "accent": "blue" }, "launch": [ {} ] }""", out _);
Check(bad.Problems.Count == 4 && bad.RotateSeconds == HubSettings.DefaultRotateSeconds, "bad values are reported, and repaired where needed");
var sealedNames = HubSettings.Parse("""{ "launch": [ { "path": "C:\\nope.exe", "tiresias": ["PHARE_API_KEY", "A B", "", "X,Y", "-BAD", "A\\B"] } ] }""", out _);
Check(sealedNames.Problems.Count(p => p.Contains("tiresias")) == 5 && sealedNames.Launch[0].Tiresias is ["PHARE_API_KEY"],
    "bad tiresias names are reported and dropped, so they never reach tir run");
HubSettings.Parse("{ nope", out unreadable);
Check(unreadable, "unparsable JSON is flagged, so Load keeps a copy");

// ---- layout ----
List<RegionSettings> Strips(params (string Name, string Edge, int Size)[] s) =>
    s.Select(x => new RegionSettings { Region = x.Name, Edge = x.Edge, Size = x.Size }).ToList();
Check(Layout.Carve("p", 1920, 462, [], out _) is [{ Id: "p", X: 0, Y: 0, Width: 1920, Height: 462 }], "no layout → the whole panel");
var carved = Layout.Carve("p", 1920, 462, Strips(("side", "left", 480)), out var skipped);
Check(carved is [{ Id: "p", X: 480, Width: 1440, Height: 462 }, { Id: "p/side", X: 0, Width: 480, Height: 462 }] && skipped.Count == 0,
    "a left strip; what is left keeps the panel's id");
carved = Layout.Carve("p", 1280, 480, Strips(("side", "right", 400), ("strip", "bottom", 40)), out _);
Check(carved is [{ Id: "p", X: 0, Y: 0, Width: 880, Height: 440 }, { Id: "p/side", X: 880, Y: 0, Width: 400, Height: 480 },
          { Id: "p/strip", X: 0, Y: 440, Width: 880, Height: 40 }], "strips are cut in order from what is left");
carved = Layout.Carve("p", 1280, 480, Strips(("top", "top", 100), ("big", "left", 1250)), out skipped);
Check(carved is [{ Id: "p", Y: 100, Height: 380, Width: 1280 }, { Id: "p/top" }] && skipped is [{ Region: "big" }],
    "a strip that leaves under MinSize is skipped");
var layoutBad = HubSettings.Parse("""
    { "panels": {
        "p": { "layout": [ { "region": "a", "size": 100 }, { "region": "a", "size": 100 }, { "region": "b", "edge": "middle", "size": 100 },
                           { "region": "c", "size": 10 }, { "size": 100 }, { "region": "d", "edge": "top", "size": 50 } ] },
        "p/a": { "layout": [ { "region": "x", "size": 100 } ] } } }
    """, out _);
Check(layoutBad.Problems.Count == 6 && layoutBad.Panels["p"].Layout is [{ Region: "a" }] && layoutBad.Panels["p/a"].Layout.Count == 0,
    "bad layout entries and a region's layout are reported and dropped");
var statusLayout = HubSettings.Parse("""
    { "panels": { "p": { "layout": [ { "region": "s", "edge": "bottom", "size": 30, "kind": "status" },
                                     { "region": "t", "size": 30 }, { "region": "u", "size": 100, "kind": "ticker" } ] } } }
    """, out _);
Check(statusLayout.Problems.Count == 2 && statusLayout.Panels["p"].Layout is [{ Region: "s", Kind: Layout.Status }],
    "a status strip may be thin, a rotating one may not; an unknown kind is dropped");
Check(statusLayout.Panels["p"].Layout[0].Show.SequenceEqual(StatusStrip.Parts), "a status strip shows everything by default");
var showBad = HubSettings.Parse("""{ "panels": { "p": { "layout": [ { "region": "s", "size": 30, "kind": "status", "show": ["apps", "clock", "time"] } ] } } }""", out _);
Check(showBad.Problems.Count == 1 && showBad.Panels["p"].Layout[0].Show is ["apps", "time"], "an unknown show entry is reported and dropped, the order kept");
carved = Layout.Carve("p", 1280, 480, statusLayout.Panels["p"].Layout, out _);
Check(carved is [{ Id: "p", Height: 450, Status: false }, { Id: "p/s", Y: 450, Height: 30, Status: true }], "a status strip is carved like any strip");

// ---- status strip ----
var status = LcdHubWire.ParseStatus(LcdHubWire.Read(new MemoryStream(LcdHubWire.Status("k", "Fable 7d 100%", LcdHubStatusLevel.Bad, 0x123456, 9000)))!.Value.Body);
Check(status == new LcdHubWire.StatusMessage("k", "Fable 7d 100%", LcdHubStatusLevel.Bad, 0x123456, 9000), "a status item round-trips");
status = LcdHubWire.ParseStatus(LcdHubWire.Read(new MemoryStream(LcdHubWire.Status("k", "", LcdHubStatusLevel.Info)))!.Value.Body);
Check(status is { Text: "", Color: null, LifetimeMs: 0 }, "a withdrawal has no colour or lifetime");
// The hub's pipe thread catches ArgumentOutOfRangeException, ending only that producer.
Check(Throws<ArgumentOutOfRangeException>(() => LcdHubWire.ParseStatus(new byte[4])), "a status without its level throws what the pipe thread catches");
var flowed = StatusStrip.Flow([30, 30, 30], 100, 1, 0, 10);
Check(flowed is [[[0, 1]], [[2]]], "items that don't fit a line go on the next page");
flowed = StatusStrip.Flow([30, 30, 30], 100, 2, 50, 10);
Check(flowed is [[[0], [1, 2]]], "the time takes the start of the first line");
flowed = StatusStrip.Flow([80], 100, 2, 50, 10);
Check(flowed is [[[], [0]]], "an item too wide beside the time goes under it");
flowed = StatusStrip.Flow([80, 80], 100, 1, 50, 10);
Check(flowed is [[[0]], [[1]]], "or, with one line, beside it, cut short");
Check(StatusStrip.Flow([], 100, 1, 50, 10) is [[[]]], "no items: one page, the time alone");

// ---- compose ----
var wholePixels = new uint[] { 1, 2, 3, 4, 5, 6 };
var singleComposed = Hub.Compose(3, 2, [(new RegionRect("p", 0, 0, 3, 2), wholePixels)]);
Check(ReferenceEquals(singleComposed, wholePixels), "Compose returns sole full-panel region uncopied");
var multiComposed = Hub.Compose(4, 2, [
    (new RegionRect("p", 1, 0, 3, 2), [10, 11, 12, 20, 21, 22]),
    (new RegionRect("p/side", 0, 0, 1, 2), null),
]);
Check(multiComposed.SequenceEqual([0u, 10u, 11u, 12u, 0u, 20u, 21u, 22u]),
    "Compose stitches regions at their coordinates and leaves missing regions black");

// Every settings property is in the schema an editor validates against, and nothing else.
var schemaPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "settings.schema.json"));
var schema = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(schemaPath))!;
static string[] Keys(Type t) => t.GetProperties()
    .Select(p => p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
        .Cast<System.Text.Json.Serialization.JsonPropertyNameAttribute>().FirstOrDefault()?.Name)
    .OfType<string>().Order().ToArray();
static string[] SchemaKeys(System.Text.Json.Nodes.JsonNode node) => node["properties"]!.AsObject().Select(p => p.Key).Order().ToArray();
var props = schema["properties"]!;
foreach (var (node, type) in new[] { (schema, typeof(HubSettings)), (props["today"]!, typeof(TodaySettings)), (props["style"]!, typeof(StyleSettings)),
             (props["launch"]!["items"]!, typeof(LaunchSettings)), (props["panels"]!["additionalProperties"]!, typeof(PanelSettings)),
             (props["panels"]!["additionalProperties"]!["properties"]!["layout"]!["items"]!, typeof(RegionSettings)) })
    Check(SchemaKeys(node).SequenceEqual(Keys(type)), $"settings.schema.json matches {type.Name}");

Console.WriteLine("All checks passed.");
