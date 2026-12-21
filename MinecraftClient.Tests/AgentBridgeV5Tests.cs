using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MinecraftClient.ChatBots;
using MinecraftClient.Protocol.Handlers;
using MinecraftClient.Protocol.Message;

namespace MinecraftClient.Tests;

/// <summary>
/// The agent bridge's version 5 (docs/agent-bridge.md, "Version 5"): the server's resource packs (<c>pack</c> events)
/// and the fonts of a window title (<c>titleFonts</c> of <c>win_open</c>).
/// </summary>
public sealed class AgentBridgeV5Tests
{
    private const string Url = "https://cdn.example.net/packs/menus.zip";
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private static readonly Guid Id = Guid.Parse("6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b");

    private const int Modern = Protocol18Handler.MC_26_3_Version;
    private const int V1_16_5 = 754;
    private const int V1_15_2 = 578;

    private static string Render(AgentBridgePacks.PackEvent pack)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            AgentBridgePacks.Write(writer, pack);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static List<string> Events(Guid? id, string url, string hash, bool forced, bool configuration) =>
        AgentBridgePacks.Push(id, url, hash, forced, configuration).Select(Render).ToList();

    // ---- pack events ----

    [Theory]
    [InlineData(true, "cfg")]
    [InlineData(false, "play")]
    public void APushFrom1_20_3IsOnePushWithItsId(bool configuration, string phase)
    {
        Assert.Equal(
            ["{\"op\":\"push\",\"phase\":\"" + phase + "\",\"id\":\"6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b\",\"url\":\"" + Url
             + "\",\"hash\":\"" + Hash + "\",\"forced\":true}"],
            Events(Id, Url, Hash, forced: true, configuration));

        Assert.Equal(
            ["{\"op\":\"push\",\"phase\":\"" + phase + "\",\"id\":\"6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b\",\"url\":\"" + Url
             + "\",\"hash\":\"\",\"forced\":false}"],
            Events(Id, Url, "", forced: false, configuration));
    }

    [Theory]
    [InlineData(true, "cfg")]
    [InlineData(false, "play")]
    public void ARemovalIsAPopOrWithoutAnIdAClear(bool configuration, string phase)
    {
        Assert.Equal("{\"op\":\"pop\",\"phase\":\"" + phase + "\",\"id\":\"6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b\"}",
            Render(AgentBridgePacks.Pop(Id, configuration)));
        Assert.Equal("{\"op\":\"clear\",\"phase\":\"" + phase + "\",\"id\":null}",
            Render(AgentBridgePacks.Pop(null, configuration)));
    }

    [Theory]
    [InlineData(false, "play")] // 1.8 to 1.20.1, and 1.20.2 in play
    [InlineData(true, "cfg")] // 1.20.2 in the configuration phase
    public void BeforeOnePointTwentyThreeAPushReplacesTheOnePack(bool configuration, string phase)
    {
        Assert.Equal(
            [
                "{\"op\":\"clear\",\"phase\":\"" + phase + "\",\"id\":null}",
                "{\"op\":\"push\",\"phase\":\"" + phase + "\",\"id\":null,\"url\":\"" + Url + "\",\"hash\":\"" + Hash
                + "\",\"forced\":false}",
            ],
            Events(null, Url, Hash.ToUpperInvariant(), forced: false, configuration));
    }

    [Fact]
    public void PacksHaveIdsFrom1_20_3()
    {
        Assert.Null(AgentBridgePacks.PushId(Protocol18Handler.MC_1_20_2_Version, Guid.Empty));
        Assert.Null(AgentBridgePacks.PushId(Protocol18Handler.MC_1_8_Version, Guid.Empty));
        Assert.Equal(Id, AgentBridgePacks.PushId(Protocol18Handler.MC_1_20_4_Version, Id));
        Assert.Equal(Id, AgentBridgePacks.PushId(Modern, Id));
    }

    [Fact]
    public void TheHashIsTheGamesOrNone()
    {
        Assert.Equal(Hash, AgentBridgePacks.Hash(Hash.ToUpperInvariant()));
        Assert.Equal(string.Empty, AgentBridgePacks.Hash(""));
        Assert.Equal(string.Empty, AgentBridgePacks.Hash(null));
        Assert.Equal(string.Empty, AgentBridgePacks.Hash("not-a-hash"));
        Assert.Equal(string.Empty, AgentBridgePacks.Hash(Hash + "8"));
        Assert.Equal(string.Empty, AgentBridgePacks.Hash(Hash[..39] + "g"));
    }

    [Fact]
    public void APushTheGameWouldRefuseGivesNoEvent()
    {
        // MCC answers a push with a 40 digit hash whatever its address; the game keeps its packs for these.
        foreach (string url in new[] { "level://world/resources.zip", "ftp://cdn.example.net/p.zip", "http://",
                     "cdn.example.net/p.zip", "", "  " })
        {
            Assert.Empty(AgentBridgePacks.Push(Id, url, Hash, false, false));
            Assert.Empty(AgentBridgePacks.Push(null, url, Hash, false, false));
        }

        // The game trims what is up to a space at either end and takes the scheme in any case.
        JsonNode trimmed = JsonNode.Parse(Render(AgentBridgePacks.Push(Id, " \t" + Url + "\r\n", Hash, false, false).Single()))!;
        Assert.Equal(Url, (string)trimmed["url"]!);
        Assert.Equal("HTTP://cdn.example.net/p.zip",
            (string)JsonNode.Parse(Render(AgentBridgePacks.Push(Id, "HTTP://cdn.example.net/p.zip", Hash, false, false)[0]))!["url"]!);

        // A token in the address goes to the host as sent.
        string tokened = Url + "?token=a1b2&player=Steve";
        Assert.Equal(tokened, (string)JsonNode.Parse(Render(AgentBridgePacks.Push(Id, tokened, "", true, true)[0]))!["url"]!);
    }

    [Fact]
    public void AnAddressLongerThanTheLimitIsNotReported()
    {
        string longest = "https://cdn.example.net/" + new string('a', AgentBridgePacks.MaxUrlLength - 24);
        Assert.Equal(AgentBridgePacks.MaxUrlLength, longest.Length);
        Assert.Single(AgentBridgePacks.Push(Id, longest, Hash, false, false));

        string tooLong = longest + "b";
        Assert.Empty(AgentBridgePacks.Push(Id, tooLong, Hash, false, false));
        // Before 1.20.3 the game still replaces its one pack with it: only the clear is reported.
        Assert.Equal(["{\"op\":\"clear\",\"phase\":\"play\",\"id\":null}"], Events(null, tooLong, Hash, false, false));
    }

    [Fact]
    public void PackEventsAreOnlyForAHostThatNamesThem()
    {
        Assert.Equal(AgentBridge.EventGroups.Pack, AgentBridge.ParseEventGroups("pack"));
        Assert.Equal(AgentBridge.EventGroups.Windows | AgentBridge.EventGroups.Pack, AgentBridge.ParseEventGroups("win, pack"));
        Assert.Equal(AgentBridge.EventGroups.None, AgentBridge.ParseEventGroups("PACK"));
        Assert.Equal(0, (int)(AgentBridge.EventGroups.All & AgentBridge.EventGroups.Pack));
        Assert.Equal(0, (int)(AgentBridge.ParseEventGroups(null) & AgentBridge.EventGroups.Pack));
        Assert.Equal(AgentBridge.EventGroups.All | AgentBridge.EventGroups.Auto,
            AgentBridge.ReportedGroups(null, movement: false, auto: true));
        Assert.Equal(AgentBridge.EventGroups.Pack | AgentBridge.EventGroups.Auto,
            AgentBridge.ReportedGroups("pack", movement: false, auto: true));
        Assert.Equal("pack", AgentBridgePacks.EventName);
    }

    [Fact]
    public void HelloSaysVersionFiveOnlyToAHostThatAskedForPacks()
    {
        Assert.Equal(5, AgentBridge.PackProtocolVersion);
        Assert.Equal(2, AgentBridge.HelloVersion(pack: false, auto: false, movement: false));
        Assert.Equal(3, AgentBridge.HelloVersion(pack: false, auto: false, movement: true));
        Assert.Equal(4, AgentBridge.HelloVersion(pack: false, auto: true, movement: true));
        Assert.Equal(5, AgentBridge.HelloVersion(pack: true, auto: false, movement: false));
        Assert.Equal(5, AgentBridge.HelloVersion(pack: true, auto: true, movement: true));

        Assert.Null(AgentBridge.HelloFeatures(AgentFeatures.Move, pack: false, auto: false));
        Assert.Equal(["fish"], AgentBridge.HelloFeatures(AgentFeatures.Fish, pack: false, auto: true));
        Assert.Equal(["pack"], AgentBridge.HelloFeatures(AgentFeatures.None, pack: true, auto: false));
        Assert.Equal(["move", "fish", "mine", "pack"],
            AgentBridge.HelloFeatures(AgentFeatures.Move | AgentFeatures.Fish | AgentFeatures.Mine, pack: true, auto: true));
    }

    // ---- titleFonts ----

    /// <summary>A window title as the client reads it: the plain title "win_open" carries, and the raw component.</summary>
    private static (string Title, object Raw) ReadTitle(int protocol, Dictionary<string, object> nbt)
    {
        DataTypes data = new(protocol);
        string rendered = data.ReadNextChat(new Queue<byte>(data.GetNbt(nbt)), null, out object raw);
        return (AgentBridgeItems.Plain(ChatParser.ParseText(rendered)), raw);
    }

    private static (string Title, object Raw) ReadTitle(int protocol, string json)
    {
        DataTypes data = new(protocol);
        string rendered = data.ReadNextChat(new Queue<byte>(data.GetString(json)), null, out object raw);
        return (AgentBridgeItems.Plain(ChatParser.ParseText(rendered)), raw);
    }

    private static List<(int Count, string Font)>? Fonts((string Title, object Raw) read, int protocol = Modern)
    {
        List<(int Count, string Font)>? fonts = AgentBridgeText.TitleFonts(read.Raw, read.Title, protocol);
        if (fonts is not null)
        {
            // The runs cover the whole title, in code points.
            Assert.Equal(read.Title.EnumerateRunes().Count(), fonts.Sum(run => run.Count));
            Assert.All(fonts, run => Assert.True(run.Count > 0));
        }

        return fonts;
    }

    private static Dictionary<string, object> Text(string text, string? font = null, params object[] extra)
    {
        Dictionary<string, object> part = new() { ["text"] = text };
        if (font is not null)
            part["font"] = font;
        if (extra.Length > 0)
            part["extra"] = extra;
        return part;
    }

    [Fact]
    public void ChildrenInheritTheirParentsFont()
    {
        // 26.3, an ItemsAdder-like menu: a negative space, the background glyph (its child inherits the font), the name.
        var read = ReadTitle(Modern, Text("", null,
            Text("\uF801", "projects:space"),
            Text("\uE001", "projects:gui", Text("\uE002"), Text("x", "minecraft:default"), Text("\uE003", "menu")),
            Text("Kitler")));
        Assert.Equal("\uF801\uE001\uE002x\uE003Kitler", read.Title);
        Assert.Equal(
            [(1, "projects:space"), (2, "projects:gui"), (1, "minecraft:default"), (1, "minecraft:menu"), (6, "minecraft:default")],
            Fonts(read));

        // A font on the root covers every part; formatting codes keep it.
        var root = ReadTitle(Modern, Text("§f\uE001§6Kit", "projects:gui", Text("ler")));
        Assert.Equal("\uE001Kitler", root.Title);
        Assert.Equal([(7, "projects:gui")], Fonts(root));
    }

    [Fact]
    public void JsonTitlesBefore1_20_3HaveFontsFrom1_16()
    {
        const string json = "{\"text\":\"\",\"extra\":[{\"text\":\"\\uE001\\uF801\",\"font\":\"projects:gui\",\"color\":\"white\","
                            + "\"extra\":[\"\\uE002\"]},{\"text\":\"Market\",\"font\":null}]}";
        var read = ReadTitle(V1_16_5, json);
        Assert.Equal("\uE001\uF801\uE002Market", read.Title);
        Assert.Equal([(3, "projects:gui"), (6, "minecraft:default")], Fonts(read, V1_16_5));

        // Before 1.16 a component had no fonts: none, whatever it names.
        Assert.Null(AgentBridgeText.TitleFonts(ReadTitle(V1_15_2, json).Raw, ReadTitle(V1_15_2, json).Title, V1_15_2));
    }

    [Fact]
    public void PrivateUseGlyphsAndSurrogatePairsCountAsOneCodePointEach()
    {
        // Supplementary Private Use Area glyphs (U+F0001, U+F0002) and an emoji are two UTF-16 units each.
        var read = ReadTitle(Modern, Text("", null,
            Text("\U000F0001\U000F0002\uE000", "projects:big"),
            Text("😀 Menü")));
        Assert.Equal(12, read.Title.Length);
        Assert.Equal([(3, "projects:big"), (6, "minecraft:default")], Fonts(read));
        Assert.Equal(3, AgentBridgeText.CodePoints("\U000F0001\U000F0002\uE000", 0, 5));
    }

    [Fact]
    public void FontsCoverTheTitleAsItWasCut()
    {
        // 250 glyphs, then the name: the title is cut at 256 UTF-16 units.
        var cut = ReadTitle(Modern, Text("", null, Text(new string('\uE000', 250), "projects:gui"), Text("Market Menüsü")));
        Assert.Equal(AgentBridgeItems.MaxTextLength, cut.Title.Length);
        Assert.Equal([(250, "projects:gui"), (6, "minecraft:default")], Fonts(cut));

        // 255 units and an emoji: the cut never keeps half a pair, and the emoji's font goes with it.
        var pair = ReadTitle(Modern, Text("", null, Text(new string('x', 255), "projects:gui"), Text("😀", "projects:emoji")));
        Assert.Equal(255, pair.Title.Length);
        Assert.Equal([(255, "projects:gui")], Fonts(pair));

        // Only emoji: 128 of 200 are left, 256 units.
        var emoji = ReadTitle(Modern, Text(string.Concat(Enumerable.Repeat("😀", 200)), "projects:emoji"));
        Assert.Equal(256, emoji.Title.Length);
        Assert.Equal([(128, "projects:emoji")], Fonts(emoji));

        // What is left of the title is all default: none.
        Assert.Null(Fonts(ReadTitle(Modern, Text("", null, Text(new string('y', 260)), Text("\uE001", "projects:gui")))));
    }

    [Fact]
    public void AllDefaultTitlesHaveNoFonts()
    {
        Assert.Null(Fonts(ReadTitle(Modern, Text("Sandık"))));
        Assert.Null(Fonts(ReadTitle(Modern, Text("Sandık", "minecraft:default"))));
        Assert.Null(Fonts(ReadTitle(Modern, Text("Sandık", "default"))));
        Assert.Null(Fonts(ReadTitle(V1_16_5, "{\"text\":\"Sandık\",\"font\":\"minecraft:default\"}"), V1_16_5));
        Assert.Null(Fonts(ReadTitle(V1_16_5, "\"Sandık\""), V1_16_5));
        Assert.Null(Fonts(ReadTitle(Modern, Text("", "projects:gui"))));
    }

    [Fact]
    public void UnknownOrMalformedComponentsNeverBreakTheEvent()
    {
        Assert.Null(AgentBridgeText.TitleFonts(null, "Sandık", Modern));
        Assert.Null(AgentBridgeText.TitleFonts(42, "Sandık", Modern));
        Assert.Null(AgentBridgeText.TitleFonts(new object[] { "a" }, "a", Modern));
        Assert.Null(AgentBridgeText.TitleFonts("{\"text\":\"a\",\"font\":", "{\"text\":\"a\",\"font\":", V1_16_5));
        Assert.Null(AgentBridgeText.TitleFonts("{\"text\":\"a\",\"font\":\"projects:gui\"}", "", V1_16_5));

        // A title that is not the walk's text (ChatParser read it otherwise): none rather than wrong runs.
        Assert.Null(AgentBridgeText.TitleFonts(Text("\uE001Market", "projects:gui"), "Market", Modern));

        // A font that is not a resource location: the game refuses the text, so no fonts.
        Assert.Null(Fonts(ReadTitle(Modern, Text("\uE001", "Projects:GUI"))));
        Assert.Null(Fonts(ReadTitle(Modern, Text("\uE001", "projects:my gui"))));
        Assert.Null(AgentBridgeText.TitleFonts(new Dictionary<string, object>
        {
            ["text"] = "\uE001",
            ["font"] = new Dictionary<string, object> { ["id"] = "projects:gui" },
        }, "\uE001", Modern));
        Assert.Null(Fonts(ReadTitle(V1_16_5, "{\"text\":\"\\uE001\",\"font\":5}"), V1_16_5));
        Assert.Null(Fonts(ReadTitle(V1_16_5, "{\"text\":\"\\uE001\",\"font\":\"" + new string('a', 300) + "\"}"), V1_16_5));
        // ... unless a valid one covers every part it would draw.
        Assert.Equal([(1, "projects:gui")],
            Fonts(ReadTitle(Modern, Text("", "Bad Font", Text("\uE001", "projects:gui")))));

        // Nesting deeper than the walk goes: none, and no exception.
        Dictionary<string, object> deep = Text("\uE001", "projects:gui");
        for (int i = 0; i < 80; i++)
            deep = Text("", null, deep);
        Assert.Null(AgentBridgeText.TitleFonts(deep, "\uE001", Modern));
    }

    [Fact]
    public void FontNamesAreResourceLocations()
    {
        Assert.Equal("minecraft:gui", AgentBridgeText.FontName("gui"));
        Assert.Equal("minecraft:gui", AgentBridgeText.FontName(":gui"));
        Assert.Equal("projects:menus/shop_1.bg-2", AgentBridgeText.FontName("projects:menus/shop_1.bg-2"));
        Assert.Equal(AgentBridgeText.BadFont, AgentBridgeText.FontName("a:b:c"));
        Assert.Equal(AgentBridgeText.BadFont, AgentBridgeText.FontName("projects:"));
        Assert.Equal(AgentBridgeText.BadFont, AgentBridgeText.FontName("pro/jects:gui"));
        Assert.Equal(AgentBridgeText.BadFont, AgentBridgeText.FontName(""));
        Assert.Equal(AgentBridgeText.BadFont, AgentBridgeText.FontName(7));
    }

    [Fact]
    public void FontsLeaveNameSpansAsTheyWere()
    {
        // Spans carry no font: a font changes neither their lengths nor their codes.
        Dictionary<string, object> withFonts = Text("", null,
            new Dictionary<string, object> { ["text"] = "\uE001", ["font"] = "projects:gui", ["color"] = "gold" },
            new Dictionary<string, object> { ["text"] = "Kılıç", ["font"] = "minecraft:default", ["color"] = "gold" });
        Assert.Equal([(6, "6")], AgentBridgeText.Spans(withFonts, AgentBridgeText.Look.None, "\uE001Kılıç"));
    }

    [Fact]
    public void TitleFontsAreWrittenAsCountAndFont()
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
            AgentBridgeText.WriteSpans(writer, [(3, "projects:gui"), (6, "minecraft:default")]);
        Assert.Equal("[[3,\"projects:gui\"],[6,\"minecraft:default\"]]", Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}
