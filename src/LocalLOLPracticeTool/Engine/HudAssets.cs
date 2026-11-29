using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using ReyEngine.Core.Assets;
using ReyEngine.Core.Decoding;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The HUD's own artwork, taken from Riot's files so the training ground looks like the game rather than like a
/// programmer's rectangle.
///
/// <para>Ability icons are <c>assets/characters/&lt;champion&gt;/hud/icons2d/*.dds</c> inside the champion WAD; the
/// portrait is the same skin's square HUD image. Both are decoded through the same texture path the 3D scene uses, so
/// a skin that ships its own HUD art gets it for free.</para>
/// </summary>
internal sealed class HudAssets
{
    /// <summary>One decoded image, ready to hand to the UI.</summary>
    public sealed record Picture(int Width, int Height, byte[] Rgba);

    public IReadOnlyList<Picture?> AbilityIcons => _icons;
    public Picture? Portrait { get; private set; }

    /// <summary>The game HUD atlas: the ability-bar frame, its slot cells and the panels. UI.wad.client.</summary>
    public Picture? HudAtlas { get; private set; }

    /// <summary>The unit health-bar atlas: the team badge, the bar frame and the fill strips.</summary>
    public Picture? UnitBars { get; private set; }

    /// <summary>The CURRENT HUD atlases (the "clarity" set the live client draws with): the player frame and ability
    /// panel, the ability slot frames, the bar fills and the level-up chevrons.</summary>
    public Picture? ClarityHud { get; private set; }
    public Picture? ClarityAbility { get; private set; }
    public Picture? ClarityResource { get; private set; }
    public Picture? ClarityLevelUp { get; private set; }

    /// <summary>The practice tool column buttons (assets/ux/gamemodes/practicetoolatlas.tex).</summary>
    public Picture? PracticeTool { get; private set; }

    private readonly Picture?[] _icons = new Picture?[4];

    public Picture?[] ExtraIcons { get; } = new Picture?[3];

    private static readonly Lazy<Picture> PosterPortrait = new(() =>
    {
        using var stream = typeof(HudAssets).Assembly.GetManifestResourceStream("Fiora.PortraitPoster.jpg")
            ?? throw new FileNotFoundException("Fiora portrait poster");
        using var image = Image.Load<Rgba32>(stream);
        image.Mutate(edit => edit.Crop(new Rectangle(481, 122, 278, 278)).Resize(256, 256));
        var pixels = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(pixels);
        return new Picture(image.Width, image.Height, pixels);
    });

    private HudAssets() { }

    /// <summary>Loads the icons for a champion folder (e.g. <c>fiora</c>). Missing art is null, never a throw: the HUD
    /// draws a plain tile instead.</summary>
    public static HudAssets Load(string? gameDirectory, GameContent? content, string championFolder, HashDatabase hashes,
        Action<string> log)
    {
        var assets = new HudAssets();
        if (championFolder.Equals("fiora", StringComparison.OrdinalIgnoreCase)) assets.Portrait = PosterPortrait.Value;
        string? final = GameReferenceLibrary.FindFinalDirectory(gameDirectory);
        string wadPath = final is null ? "" : Path.Combine(final, "Champions", $"{championFolder}.wad.client");
        if (!File.Exists(wadPath)) { log("hud: no champion WAD for " + championFolder); return assets; }

        using var wad = WadArchive.Open(wadPath, new WadPathResolver(hashes));
        Picture? Read(string path)
        {
            ulong hash = HashAlgorithms.WadPath(path);
            if (!wad.TryGetEntry(hash, out var entry)) return null;
            try
            {
                var decoded = TextureDecoder.Decode(AssetReader.Read(wad, entry));
                return new Picture(decoded.Width, decoded.Height, decoded.Rgba);
            }
            catch (Exception ex) { log($"hud: {path}: {ex.Message}"); return null; }
        }

        string dir = $"assets/characters/{championFolder}/hud/";
        string[] names = ["q", "w", "e", "r"];
        for (int i = 0; i < names.Length; i++)
            assets._icons[i] = Read(dir + $"icons2d/{championFolder}_{names[i]}.dds");

        assets.ExtraIcons[0] = Read(dir + $"icons2d/{championFolder}_p.dds");
        // the two summoner spells the HUD slot beside the abilities: Flash and Ignite (data/spells/icons2d)
        if (content is not null)
        {
            string[] spells = ["summoner_flash", "summonerignite"];
            for (int i = 0; i < spells.Length; i++)
            {
                if (content.Read("DATA.wad.client", $"data/spells/icons2d/{spells[i]}.dds") is not { Length: > 0 } bytes) continue;
                try
                {
                    var decoded = TextureDecoder.Decode(bytes);
                    assets.ExtraIcons[i + 1] = new Picture(decoded.Width, decoded.Height, decoded.Rgba);
                }
                catch (Exception ex) { log($"hud: {spells[i]}: {ex.Message}"); }
            }
        }
        assets.Portrait ??= Read(dir + $"{championFolder}_square.dds") ?? Read(dir + $"{championFolder}_square.tex");

        // ---- the HUD chrome itself, which lives in the shared UI WAD rather than in a champion WAD
        if (content?.Archive("UI.wad.client") is { } ui)
        {
            Picture? ReadUi(string path)
            {
                ulong hash = HashAlgorithms.WadPath(path);
                if (!ui.TryGetEntry(hash, out var entry)) return null;
                try
                {
                    var decoded = TextureDecoder.Decode(AssetReader.Read(ui, entry));
                    return new Picture(decoded.Width, decoded.Height, decoded.Rgba);
                }
                catch (Exception ex) { log($"hud: {path}: {ex.Message}"); return null; }
            }
            assets.HudAtlas = ReadUi("assets/ux/jade/hud/hudatlas.tex");
            assets.UnitBars = ReadUi("assets/ux/jade/hud/healthbarsdefault.tex");
            assets.ClarityHud = ReadUi("assets/ux/lol/clarity_hudatlas.tex");
            assets.ClarityAbility = ReadUi("assets/ux/lol/clarity_abilityatlas.tex");
            assets.ClarityResource = ReadUi("assets/ux/lol/clarity_resourceatlas.tex");
            assets.ClarityLevelUp = ReadUi("assets/ux/lol/clarity_levelupatlas.tex");
            assets.PracticeTool = ReadUi("assets/ux/gamemodes/practicetoolatlas.tex");
            log($"hud: clarity hud {(assets.ClarityHud is null ? "missing" : "loaded")}, ability {(assets.ClarityAbility is null ? "missing" : "loaded")}, "
                + $"resource {(assets.ClarityResource is null ? "missing" : "loaded")}, level-up {(assets.ClarityLevelUp is null ? "missing" : "loaded")}, "
                + $"practice tool {(assets.PracticeTool is null ? "missing" : "loaded")}");
        }
        else log("hud: UI.wad.client is not in this install, so the HUD falls back to plain tiles");
        log($"hud: {assets._icons.Count(i => i is not null)}/4 ability icon(s), portrait {(assets.Portrait is null ? "missing" : "loaded")}");
        return assets;
    }
}
