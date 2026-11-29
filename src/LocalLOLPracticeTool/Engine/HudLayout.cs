using System;
using System.Collections.Generic;
using System.Numerics;
using LeagueToolkit.Core.Meta;
using LeagueToolkit.Core.Meta.Properties;
using ReyEngine.Core.Hashing;
using ReyEngine.Formats.Meta;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The game's own HUD layout: one entry per element of a <c>…/uibase</c> PROP bin, with the rectangle the designers
/// authored, the layer it draws on, and the atlas chunk plus pixel rectangle its picture is cut from.
///
/// <para>This is the data the client itself lays the HUD out with, so the training ground draws the interface at the
/// positions Riot authored instead of at positions measured by hand. The reader models only what the HUD needs and
/// walks the nested structs (<c>Position.UIRect</c>, <c>TextureData</c>) because the flat reader drops them: the texture
/// reference is a <c>BinTreeWadChunkLink</c>, not a string.</para>
/// </summary>
internal sealed class HudLayout
{
    /// <summary>One element: where it goes (reference pixels), how it layers, and what picture it uses.</summary>
    public sealed record Element(
        string Name,
        string ClassName,
        int Layer,
        bool Enabled,
        Vector2 Position,
        Vector2 Size,
        int RefWidth,
        int RefHeight,
        ulong TextureHash,
        string? TexturePath,
        Vector4 Uv)
    {
        public uint FontDescription { get; init; }
        public bool FullTexture { get; init; }
        public bool HasPicture => TextureHash != 0 && Size.X > 0 && Size.Y > 0;
        public bool HasRect => Size.X > 0 && Size.Y > 0;
    }

    public IReadOnlyList<Element> Elements => _elements;
    private readonly List<Element> _elements = new();

    /// <summary>The reference resolution the rectangles are authored in (1600x1200 in this build).</summary>
    public int RefWidth { get; private set; } = 1600;
    public int RefHeight { get; private set; } = 1200;

    public static HudLayout? Load(byte[] bytes, HashDatabase hashes, Func<ulong, string?> resolveWadPath, Action<string> log)
    {
        BinTree tree;
        try { tree = SafeBinTree.Parse(bytes); } catch { return null; }

        var layout = new HudLayout();
        var resVotes = new Dictionary<(int, int), int>();

        foreach (var (objectHash, obj) in tree.Objects)
        {
            string className = Name(hashes, obj.ClassHash);
            if (!className.Contains("Element", StringComparison.OrdinalIgnoreCase) &&
                !className.Contains("Scene", StringComparison.OrdinalIgnoreCase)) continue;

            string name = Str(obj.Properties, hashes, "name") ?? Name(hashes, objectHash);
            bool enabled = Bool(obj.Properties, hashes, "Enabled") ?? true;
            int layer = (int)(U32(obj.Properties, hashes, "Layer") ?? 0);

            var position = Struct(obj.Properties, hashes, "Position") is { } pos
                ? Struct(pos, hashes, "UIRect") ?? Struct(pos, hashes, "Rect")
                : null;


            var offset = Vec4(position, hashes, "Position");
            var size = Vec2(position, hashes, "Size");
            int refW = (int)(U32(position, hashes, "SourceResolutionWidth") ?? 0);
            int refH = (int)(U32(position, hashes, "SourceResolutionHeight") ?? 0);
            if (refW > 0 && refH > 0) resVotes[(refW, refH)] = resVotes.GetValueOrDefault((refW, refH)) + 1;

            ulong textureHash = 0;
            var uv = Vector4.Zero;
            bool fullTexture = false;
            if (Struct(obj.Properties, hashes, "TextureData") is { } texture)
            {
                textureHash = WadLink(texture, hashes, "mTextureName") ?? WadLink(texture, hashes, "fileName") ?? 0;
                if (textureHash == 0 && WadLink(texture, hashes, "TextureName") is { } full) { textureHash = full; fullTexture = true; }
                uv = Vec4(texture, hashes, "mTextureUV") ?? Vector4.Zero;
            }

            // Cheat icons are atlas templates; the slot supplies their destination rectangle.
            if (name.Contains("/CheatMenu/Icons/") && uv.Z > uv.X && uv.W > uv.Y)
            {
                offset ??= Vector4.Zero;
                size = new Vector2(uv.Z - uv.X, uv.W - uv.Y);
            }
            if (offset is not { } at || size is not { } extent) continue;
            layout._elements.Add(new Element(
                name, className, layer, enabled,
                new Vector2(at.X, at.Y), new Vector2(extent.X, extent.Y),
                refW, refH, textureHash,
                textureHash != 0 ? resolveWadPath(textureHash) : null,
                uv) { FullTexture = fullTexture, FontDescription = Find(obj.Properties, hashes, "FontDescription") is BinTreeObjectLink font ? font.Value : 0 });
        }

        // the reference resolution is the one most elements vote for
        int best = 0;
        foreach (var (key, votes) in resVotes)
        {
            if (votes <= best) continue;
            best = votes;
            layout.RefWidth = key.Item1;
            layout.RefHeight = key.Item2;
        }

        log($"hud layout: {layout._elements.Count} element(s), reference {layout.RefWidth}x{layout.RefHeight}, "
            + $"{layout._elements.FindAll(e => e.HasPicture).Count} with a picture");
        return layout;
    }

    // ================================================================ typed readers over the bin property soup

    private static string Name(HashDatabase hashes, uint hash)
        => hashes.TryGetBinName(hash, out string name) ? name : $"0x{hash:x8}";

    private static bool Has(HashDatabase hashes, uint hash, string wanted)
        => hashes.TryGetBinName(hash, out string name) && name.Equals(wanted, StringComparison.OrdinalIgnoreCase);

    private static BinTreeProperty? Find(IReadOnlyDictionary<uint, BinTreeProperty>? properties, HashDatabase hashes, string wanted)
    {
        if (properties is null) return null;
        foreach (var (hash, value) in properties)
            if (Has(hashes, hash, wanted)) return value;
        // some names arrive hash-qualified ("UIRect/Position"), so fall back to a suffix match
        foreach (var (hash, value) in properties)
            if (hashes.TryGetBinName(hash, out string name) && name.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static IReadOnlyDictionary<uint, BinTreeProperty>? Properties(BinTreeProperty? property)
        => property switch
        {
            BinTreeStruct s => s.Properties,
            _ => null,
        };

    private static IReadOnlyDictionary<uint, BinTreeProperty>? Struct(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Properties(Find(props, hashes, wanted));

    private static string? Str(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Find(props, hashes, wanted) switch
        {
            BinTreeString s => s.Value,
            _ => null,
        };

    private static bool? Bool(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Find(props, hashes, wanted) switch
        {
            BinTreeBool b => b.Value,
            _ => null,
        };

    private static uint? U32(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Find(props, hashes, wanted) switch
        {
            BinTreeU32 u => u.Value,
            _ => null,
        };

    private static Vector4? Vec4(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Find(props, hashes, wanted) switch
        {
            BinTreeVector2 v2 => new Vector4(v2.Value.X, v2.Value.Y, 0f, 0f),
            BinTreeVector4 v4 => v4.Value,
            _ => null,
        };

    private static Vector2? Vec2(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Find(props, hashes, wanted) switch
        {
            BinTreeVector2 v2 => v2.Value,
            _ => null,
        };

    private static ulong? WadLink(IReadOnlyDictionary<uint, BinTreeProperty> props, HashDatabase hashes, string wanted)
        => Find(props, hashes, wanted) switch
        {
            BinTreeWadChunkLink link => link.Value,
            _ => null,
        };
}
