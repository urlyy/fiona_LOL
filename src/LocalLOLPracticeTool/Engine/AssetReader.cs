using System;
using System.IO;
using ReyEngine.Core.Assets;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The single place this program pulls a chunk out of a game WAD.
///
/// <para>Every asset read goes through here for one practical reason: <c>--pack</c> has to know exactly which files
/// the program uses, and it can only know that if the reads pass through one door. <see cref="Observer"/> is set by
/// the packer and left null otherwise, so nothing pays for it at run time.</para>
///
/// <para>Try* returns null where the asset is genuinely optional (a missing HUD atlas is a plain tile, not a crash);
/// <see cref="Read"/> throws where the caller has already established the chunk exists.</para>
/// </summary>
internal static class AssetReader
{
    /// <summary>(WAD file path, asset path) for every chunk read. Set only while building a content pack.</summary>
    public static Action<string, string>? Observer;

    /// <summary>Reads a chunk already looked up by the caller.</summary>
    public static byte[] Read(WadArchive wad, WadAssetEntry entry) => Track(wad, entry.Path, () => wad.Extract(entry));

    /// <summary>Reads by path hash; null when this archive does not hold the chunk.</summary>
    public static byte[]? TryRead(WadArchive wad, ulong hash, string pathForRecord)
        => wad.TryGetEntry(hash, out var entry) ? Track(wad, pathForRecord, () => wad.Extract(entry)) : null;

    /// <summary>Reads by in-game path; null when this archive does not hold the chunk.</summary>
    public static byte[]? TryRead(WadArchive wad, string assetPath)
        => TryRead(wad, HashAlgorithms.WadPath(assetPath), assetPath);

    private static byte[] Track(WadArchive wad, string assetPath, Func<byte[]> read)
    {
        byte[] bytes = read();
        if (Observer is { } observer && !string.IsNullOrEmpty(assetPath) && !assetPath.StartsWith("0x", StringComparison.Ordinal))
            observer(wad.FilePath, assetPath.Replace('\\', '/'));
        return bytes;
    }
}
