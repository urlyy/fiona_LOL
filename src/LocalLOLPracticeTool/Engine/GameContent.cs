using System;
using System.Collections.Generic;
using System.IO;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// A read-only view of the game data folder the program runs on.
///
/// <para>The shipped program carries its own copy of every file it needs (<c>content/DATA/FINAL</c>), so this
/// normally opens that. The same class works against an installed League client, which is what the packer reads
/// from and what a developer can point the program at to compare. Each archive is opened once, on first use,
/// and kept for the life of the process.</para>
/// </summary>
internal sealed class GameContent : IDisposable
{
    /// <summary>WADs to search, in order, when a caller only knows an asset's in-game path. Champion WADs are
    /// not in this list because there is one per champion and the caller always knows which it wants.</summary>
    private static readonly string[] SearchOrder =
    [
        "Global.wad.client",
        "DATA.wad.client",
        "UI.wad.client",
        Path.Combine("Maps", "Shipping", "Map11.wad.client"),
        Path.Combine("Maps", "Shipping", "Common.wad.client"),
    ];

    private readonly string _finalDirectory;
    private readonly HashDatabase _hashes;
    private readonly Dictionary<string, WadArchive?> _archives = new(StringComparer.OrdinalIgnoreCase);

    private GameContent(string finalDirectory, HashDatabase hashes)
    {
        _finalDirectory = finalDirectory;
        _hashes = hashes;
    }

    /// <summary>The folder the program reads from: <c>content/DATA/FINAL</c> or an install's.</summary>
    public string FinalDirectory => _finalDirectory;

    /// <summary>The hash dictionary this view resolves chunk paths with.</summary>
    public HashDatabase Hashes => _hashes;

    /// <summary>True when the folder on disk is the program's own bundled content rather than an install.</summary>
    public bool IsBundled { get; private init; }

    /// <summary>Opens the data folder. Null when <paramref name="gameDirectory"/> holds no <c>DATA/FINAL</c>, which
    /// is the one condition the program cannot work around.</summary>
    public static GameContent? Open(string? gameDirectory, HashDatabase hashes, Action<string> log)
    {
        string? final = ReyEngine.Core.Assets.GameReferenceLibrary.FindFinalDirectory(gameDirectory);
        if (final is null)
        {
            log($"content: no DATA/FINAL under \"{gameDirectory ?? "(none configured)"}\"");
            return null;
        }
        bool bundled = final.Replace('\\', '/').Contains("/content/DATA/FINAL", StringComparison.OrdinalIgnoreCase);
        return new GameContent(final, hashes) { IsBundled = bundled };
    }

    /// <summary>Path of a WAD inside the data folder, or null when this copy does not ship it.</summary>
    public string? WadPath(string wadName)
    {
        string path = Path.Combine(_finalDirectory, wadName.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? path : null;
    }

    /// <summary>Opens (once) and returns a WAD from the data folder. Null when it is not there.</summary>
    public WadArchive? Archive(string wadName)
    {
        if (_archives.TryGetValue(wadName, out var known)) return known;
        WadArchive? archive = null;
        if (WadPath(wadName) is { } path)
        {
            try { archive = WadArchive.Open(path, new WadPathResolver(_hashes)); }
            catch { archive = null; }
        }
        _archives[wadName] = archive;
        return archive;
    }

    /// <summary>Reads one asset by its in-game path from a named WAD, e.g. <c>("UI.wad.client", "ux/fonts")</c>.</summary>
    public byte[]? Read(string wadName, string assetPath)
    {
        if (Archive(wadName) is not { } archive) return null;
        ulong hash = HashAlgorithms.WadPath(assetPath);
        if (!archive.TryGetEntry(hash, out var entry)) return null;
        try { return AssetReader.Read(archive, entry); } catch { return null; }
    }

    /// <summary>Reads one asset by path from the first archive in <see cref="SearchOrder"/> that holds it. Used for
    /// shared assets a champion's own WAD does not carry (particle sprites, spell icons).</summary>
    public byte[]? ReadAny(string assetPath)
    {
        ulong hash = HashAlgorithms.WadPath(assetPath);
        foreach (string wadName in SearchOrder)
        {
            if (Archive(wadName) is not { } archive) continue;
            if (!archive.TryGetEntry(hash, out var entry)) continue;
            try { return AssetReader.Read(archive, entry); } catch { return null; }
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var archive in _archives.Values) archive?.Dispose();
        _archives.Clear();
    }
}
