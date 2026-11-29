using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ReyEngine.Core.Decoding;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// Loads the atlases a HUD layout refers to, by the path the layout names (<c>assets/ux/lol/clarity_hudatlas.tex</c>),
/// straight out of the game's UI WAD, and caches them as bitmaps for the frame loop.
///
/// <para>One WAD handle stays open for the life of the object: a HUD references a dozen atlases and reopening a
/// 400 MB archive per texture would be the whole frame budget. The archives themselves are owned by
/// <see cref="GameContent"/>, so they are opened once for the whole program.</para>
/// </summary>
internal sealed class HudAtlasLoader
{
    /// <summary>Where a layout's atlases can live, most likely first. The minimap's pre-rendered background is a
    /// Map11 asset, which is why the map WAD is on the list at all; the champion art never comes from here.</summary>
    private static readonly string[] AtlasWads =
    [
        "UI.wad.client",
        "DATA.wad.client",
        "Global.wad.client",
        Path.Combine("Maps", "Shipping", "Map11.wad.client"),
    ];
    private readonly GameContent? _content;
    private readonly Dictionary<string, Bitmap?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public HudAtlasLoader(GameContent? content) => _content = content;

    /// <summary>The atlas as a bitmap, decoded from whichever of the game WADs holds it. Null when none does.</summary>
    public Bitmap? Get(string? path)
    {
        if (string.IsNullOrEmpty(path) || _content is null) return null;
        if (_cache.TryGetValue(path, out var cached)) return cached;

        Bitmap? bitmap = null;
        foreach (string wadName in AtlasWads)
        {
            if (_content.Read(wadName, path) is not { Length: > 0 } bytes) continue;
            try
            {
                var image = TextureDecoder.Decode(bytes);
                bitmap = ToBitmap(image.Width, image.Height, image.Rgba);
            }
            catch { bitmap = null; }
            break;
        }
        _cache[path] = bitmap;
        return bitmap;
    }

    private static Bitmap ToBitmap(int width, int height, byte[] rgba)
    {
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        for (int y = 0; y < height; y++)
            System.Runtime.InteropServices.Marshal.Copy(rgba, y * width * 4, buffer.Address + y * buffer.RowBytes, width * 4);
        return bitmap;
    }

    /// <summary>The atlases are owned by <see cref="GameContent"/>; only the decoded bitmaps belong here.</summary>
    public void Dispose() => _cache.Clear();
}
