using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using LeagueToolkit.Core.Meta.Properties;
using ReyEngine.Formats.Meta;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The bundled LXGW WenKai face and the client's per-style HUD sizes and shadow offsets.
/// </summary>
internal static class GameFonts
{
    public static FontFamily Hud { get; } = new("avares://Fiona_LOL/Assets/Fonts#LXGW WenKai");
    public static FontFamily Damage => Hud;
    public static bool IsAvailable { get; private set; }

    internal readonly record struct Style(double Size, double ShadowX, double ShadowY);
    private static readonly Dictionary<uint, Style> Styles = new();
    internal static Style? Get(uint id) => Styles.TryGetValue(id,out var style) ? style : null;

    public static void Initialize(byte[]? fontTable, Action<string> log)
    {
        if (fontTable is { Length: > 0 })
        {
            var objects = SafeBinTree.Parse(fontTable).Objects;
            foreach (var (id, obj) in objects)
            {
                if (obj.Properties.GetValueOrDefault(0x11413a17u) is not BinTreeObjectLink link ||
                    !objects.TryGetValue(link.Value,out var resolution) ||
                    resolution.Properties.GetValueOrDefault(0xde214652u) is not BinTreeContainer locales) continue;
                var locale = locales.Elements.OfType<BinTreeStruct>().FirstOrDefault(x =>
                    x.Properties.GetValueOrDefault(0x1a9f4554u) is BinTreeString s && s.Value == "zh_cn")
                    ?? locales.Elements.OfType<BinTreeStruct>().FirstOrDefault();
                if (locale?.Properties.GetValueOrDefault(0xd78560b4u) is not BinTreeContainer sizes) continue;
                var record = sizes.Elements.OfType<BinTreeStruct>().FirstOrDefault();
                if (record?.Properties.GetValueOrDefault(0x28c538e1u) is not BinTreeU32 size) continue;
                Styles[id] = new Style(size.Value,
                    record.Properties.GetValueOrDefault(0x18a801bau) is BinTreeI32 dx ? dx.Value : 0,
                    record.Properties.GetValueOrDefault(0x19a8034du) is BinTreeI32 dy ? dy.Value : 0);
            }
        }
        var face = new Typeface(Hud, FontStyle.Normal, FontWeight.Regular);
        IsAvailable = FontManager.Current.TryGetGlyphTypeface(face,out var glyph) && glyph.FamilyName is "LXGW WenKai" or "霞鹜文楷";
        log($"HUD font resolved: {glyph?.FamilyName}, {glyph?.Weight}");
    }
}
