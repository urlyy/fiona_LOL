using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using ReyEngine.Core.Build;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// Builds the self-contained content folder the shipped program reads: a copy of the game data, trimmed to
/// exactly the files this program asks for, laid out the way the client lays it out
/// (<c>content/DATA/FINAL/…/*.wad.client</c>).
///
/// <para><b>Why copy instead of reference.</b> Reading the installed client made this a tool for people who already
/// had League installed at a path it guessed. Packing the used subset in means the shipped folder is the whole
/// program: no install, no drive letters, no patch drift.</para>
///
/// <para><b>How the subset is chosen.</b> Not by a hand-written list — that drifts the moment a code path starts
/// reading something new. Instead the run that produces the pack is a normal stage load with
/// <see cref="AssetReader.Observer"/> recording every chunk it extracts, so the pack holds what the program actually
/// read, plus <see cref="Extras"/> for the few things a single load never touches.</para>
/// </summary>
internal static class ContentPacker
{
    /// <summary>The cooked shader cache is copied whole: the material pipeline can ask for any permutation of any
    /// shader at load time, and it is only 46 MB.</summary>
    private const string ShaderCache = "ShaderCache.dx11.wad.client";

    /// <summary>
    /// Entries a single load does not necessarily read, added per source WAD: assets only touched when a particular
    /// spell is cast, and the shader definition table (read through LeagueToolkit, past the observer).
    /// </summary>
    private static readonly Dictionary<string, string[]> Extras = new(StringComparer.OrdinalIgnoreCase)
    {
        // the whole base skin and its HUD art: switching skin number, or catching a clip this run did not play
        ["Fiora.wad.client"] =
        [
            "assets/characters/fiora/skins/base/",
            "assets/characters/fiora/hud/",
            "data/characters/fiora/",
            "assets/sounds/wwise2016/sfx/characters/fiora/",
        ],
        // the practice dummy and the two tower skins the map actually places
        ["Map11.wad.client"] =
        [
            "assets/characters/practicetool_targetdummy/",
            "data/characters/practicetool_targetdummy/",
            "assets/characters/turret/skins/base/",
            "assets/characters/turret/skins/skin02/",
        ],
        // every CustomShaderDef: the material pipeline reads it to pick permutation defaults
        ["Global.wad.client"] = ["data/shaders/shaders.bin"],
    };

    /// <summary>Written into <c>content/manifest.json</c> so a pack can be identified without opening a WAD.</summary>
    private sealed record Manifest(string Tool, string CreatedUtc, string Source, IReadOnlyList<ManifestWad> Wads);

    private sealed record ManifestWad(string Name, int Entries, long Bytes);

    /// <summary>
    /// Packs the recorded set into <paramref name="outputGameDirectory"/>. Runs on a worker thread after the stage
    /// load that called it has finished, so the only live readers are the ones passed in. Returns false when any
    /// WAD failed to pack, which the caller turns into a non-zero exit code.
    /// </summary>
    public static bool Run(string outputGameDirectory, GameContent source, ChampionVfx? vfx,
        IReadOnlyDictionary<string, HashSet<string>> recorded, string? overrideRoot, Action<string> log)
    {
        // every sprite the loaded effect definitions can ask for, so a spell this run never cast is still packed
        if (vfx is not null)
        {
            var missing = vfx.WarmReferences();
            log($"pack: effect references warmed, {missing.Count} unresolvable");
            foreach (string path in missing.Take(10)) log("  pack: unresolved: " + path);
        }

        string finalDirectory = Path.Combine(outputGameDirectory, "DATA", "FINAL");
        Directory.CreateDirectory(finalDirectory);

        bool ok = true;
        var written = new List<ManifestWad>();
        // every chunk path that ends up in content/: the runtime dictionary only has to name these
        var packedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolver = new WadPathResolver(source.Hashes);
        // staging lives inside the output folder: it is the one place we know is writable, and it never ships
        // because it is packed and deleted before the manifest is written.
        string stagingRoot = Path.Combine(outputGameDirectory, ".staging-" + Guid.NewGuid().ToString("n"));
        try
        {
            foreach (var (sourceWad, recordedPaths) in recorded.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                // one unreadable archive must not abandon the other seven
                try
                {
                    ok &= PackOne(sourceWad, recordedPaths, source, finalDirectory, stagingRoot, resolver, overrideRoot, written, packedPaths, log);
                }
                catch (Exception ex)
                {
                    ok = false;
                    log($"pack: {Path.GetFileName(sourceWad)} FAILED - {ex.GetType().Name}: {ex.Message}");
                }
            }

            CopyShaderCache(source, finalDirectory, written, log);
            WriteManifest(outputGameDirectory, source, written, log);
            WriteTrimmedHashes(packedPaths, log);
        }
        finally
        {
            try { Directory.Delete(stagingRoot, recursive: true); } catch { }
        }
        return ok;
    }

    /// <summary>Extracts one source WAD's recorded set, overlays the skin project, packs it. False on a bad pack.</summary>
    private static bool PackOne(string sourceWad, HashSet<string> recorded, GameContent source, string finalDirectory,
        string stagingRoot, WadPathResolver resolver, string? overrideRoot, List<ManifestWad> written,
        HashSet<string> packedPaths, Action<string> log)
    {
        string actual = RealFileName(sourceWad);
        string relative = Path.GetRelativePath(source.FinalDirectory, actual).Replace('\\', '/');
        string name = Path.GetFileName(actual);
        var wanted = new HashSet<string>(recorded, StringComparer.OrdinalIgnoreCase);
        string staging = Path.Combine(stagingRoot, name);

        using (var archive = WadArchive.Open(sourceWad, resolver))
        {
            foreach (string prefix in Extras.GetValueOrDefault(name) ?? Array.Empty<string>())
                foreach (var entry in archive.Entries)
                    if (entry.IsResolved && entry.Path.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        wanted.Add(entry.Path.Replace('\\', '/'));

            int extracted = 0;
            foreach (string assetPath in wanted)
            {
                ulong hash = HashAlgorithms.WadPath(assetPath);
                if (!archive.TryGetEntry(hash, out var entry)) continue;
                string destination = StagingPath(staging, assetPath, hash);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, AssetReader.Read(archive, entry));
                packedPaths.Add(assetPath);
                extracted++;
            }
            log($"pack: {relative} <- {extracted} entr{(extracted == 1 ? "y" : "ies")}");
        }

        // the replacement model is part of the pack, not an outside folder
        int overlaid = Overlay(relative, name, staging, overrideRoot, log);

        string output = Path.Combine(finalDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
        var report = WadPackService.Pack(staging, output);
        if (!report.Success)
        {
            log($"pack: {name} FAILED - {report.Validation} {string.Join("; ", report.Warnings)}");
            return false;
        }
        written.Add(new ManifestWad(relative, report.Chunks, report.OutputBytes));
        log($"pack: {relative} -> {report.Chunks} chunk(s), {report.OutputBytes / 1048576.0:0.0} MB"
            + (overlaid > 0 ? $", {overlaid} override file(s)" : ""));
        return true;
    }

    /// <summary>
    /// Writes the small dictionary the shipped program actually needs, replacing the 255 MB one.
    ///
    /// <para>The full CommunityDragon dictionary exists to name every file in the whole client — 2.5 million WAD
    /// paths and 573 thousand bin names. This program ships 8 trimmed WADs, so of the paths it needs a few
    /// thousand; of the bin names it needs nearly all of them, because material and HUD resolution look names up
    /// by hash and there is no cheap way to know in advance which ones a given asset will ask for.</para>
    ///
    /// <para>So the split is: <b>every packed path</b> (exact, from the pack itself) plus <b>the whole bin-name
    /// table</b> (safe, 20 MB instead of 255). The engine merges a loose <c>.txt</c> from <c>data/hashes</c>
    /// automatically — the format is <c>&lt;hex&gt; &lt;name&gt;</c>, 8 hex digits for a bin name and 16 for a WAD
    /// path, which is how one file can carry both.</para>
    /// </summary>
    private static void WriteTrimmedHashes(HashSet<string> packedPaths, Action<string> log)
    {
        string directory = ReyEngine.Core.ReyPaths.HashesDir;
        string target = Path.Combine(directory, "practice.hashes.txt");
        Directory.CreateDirectory(directory);

        int paths = 0, names = 0;
        var buffer = new System.Text.StringBuilder(24 * 1024 * 1024);
        buffer.AppendLine("# Generated by --pack: only what this program's content needs.");
        buffer.AppendLine("# <hex> <name>; 16 hex digits = WAD chunk path, 8 = bin class/field/enum name.");
        foreach (string path in packedPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            buffer.Append(HashAlgorithms.WadPath(path).ToString("x16")).Append(' ').AppendLine(path);
            paths++;
        }

        // the bin-name half comes out of the full cache, which is the only copy of it; a machine without that
        // cache can still pack content, it just cannot regenerate this half
        foreach (var (hash, name) in ReadBinNames(ReyEngine.Core.ReyPaths.MergedCache, log))
        {
            buffer.Append(hash.ToString("x8")).Append(' ').AppendLine(name);
            names++;
        }

        File.WriteAllText(target, buffer.ToString(), new System.Text.UTF8Encoding(false));
        var info = new FileInfo(target);
        log($"pack: dictionary -> {target} ({paths:n0} paths + {names:n0} bin names, {info.Length / 1048576.0:0.0} MB)");
    }

    /// <summary>Every bin name in the merged hash cache, in the cache's own layout: magic, the WAD table, then the
    /// bin table. Reads forward because the strings are variable-length; the WAD half is skipped.</summary>
    private static IEnumerable<(uint Hash, string Name)> ReadBinNames(string cachePath, Action<string> log)
    {
        if (!File.Exists(cachePath))
        {
            log("pack: no merged_hashes.cache, so the trimmed dictionary carries paths only");
            yield break;
        }

        using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 0x31424852) { log("pack: hash cache has an unknown layout"); yield break; }

        int wadCount = reader.ReadInt32();
        for (int i = 0; i < wadCount; i++) { reader.ReadUInt64(); reader.ReadString(); }

        int binCount = reader.ReadInt32();
        for (int i = 0; i < binCount; i++)
        {
            uint hash = reader.ReadUInt32();
            yield return (hash, reader.ReadString());
        }
    }

    /// <summary>The source WAD's name as it is spelled on disk. Callers ask for "fiora.wad.client" while the file is
    /// "Fiora.wad.client"; a pack that copied the requested spelling would extract to the wrong name on a
    /// case-sensitive file system.</summary>
    private static string RealFileName(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (directory is not null && Directory.Exists(directory))
                foreach (string candidate in Directory.EnumerateFiles(directory))
                    if (string.Equals(Path.GetFileName(candidate), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                        return candidate;
        }
        catch { }
        return path;
    }

    /// <summary>
    /// Where a chunk is staged inside the packer's working folder.
    ///
    /// <para>Normally the chunk's own path, because the packer turns a relative path back into a chunk hash. A few
    /// champion bins resolve to bare names over 300 characters long (Riot's multi-skin containers), which no Windows
    /// file system accepts — for those the packer's documented loose form is used instead: a file named
    /// <c>&lt;16 hex digits&gt;.bin</c> at the folder root, which carries the hash itself and needs no name.</para>
    /// </summary>
    private static string StagingPath(string staging, string assetPath, ulong hash)
    {
        if (IsUsableFileName(assetPath))
        {
            string candidate = Path.Combine(staging, assetPath.Replace('/', Path.DirectorySeparatorChar));
            if (candidate.Length <= 240) return candidate;
        }
        return Path.Combine(staging, hash.ToString("x16") + ".bin");
    }

    private static bool IsUsableFileName(string assetPath)
    {
        foreach (string part in assetPath.Split('/'))
        {
            if (part.Length is 0 or > 120) return false;
            if (part is "." or "..") return false;
            if (part.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0) return false;
        }
        return true;
    }

    /// <summary>Copies the configured skin project over the staged champion WAD, so the pack carries the model.
    /// Returns how many files it replaced.</summary>
    private static int Overlay(string relativeWad, string wadName, string staging, string? projectRoot, Action<string> log)
    {
        // "Champions/Fiora.wad.client" -> champion folder "fiora", project sub-folder "Fiora"
        string? champion = relativeWad.StartsWith("Champions/", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(relativeWad))
            : null;
        if (champion is null || projectRoot is not { Length: > 0 }) return 0;

        string overlayRoot = Path.Combine(projectRoot, champion);
        if (!Directory.Exists(overlayRoot)) return 0;

        int copied = 0;
        foreach (string file in Directory.EnumerateFiles(overlayRoot, "*", SearchOption.AllDirectories))
        {
            string assetPath = Path.GetRelativePath(overlayRoot, file).Replace('\\', '/');
            string destination = Path.Combine(staging, assetPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
            copied++;
        }
        if (copied > 0) log($"pack: {wadName} <- {copied} file(s) from the skin project");
        return copied;
    }

    /// <summary>The shader cache has to be copied as a whole file — it is opened with a memory map, so the packer
    /// must not be holding it while it writes.</summary>
    private static void CopyShaderCache(GameContent source, string finalDirectory, List<ManifestWad> written, Action<string> log)
    {
        if (source.WadPath(ShaderCache) is not { } from) { log("pack: no shader cache in the source"); return; }
        string to = Path.Combine(finalDirectory, ShaderCache);
        File.Copy(from, to, overwrite: true);
        var info = new FileInfo(to);
        written.Add(new ManifestWad(ShaderCache, 0, info.Length));
        log($"pack: {ShaderCache} copied, {info.Length / 1048576.0:0.0} MB");
    }

    private static void WriteManifest(string outputGameDirectory, GameContent source, List<ManifestWad> wads, Action<string> log)
    {
        var manifest = new Manifest(
            Tool: "Fiona_LOL --pack",
            CreatedUtc: DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Source: source.FinalDirectory,
            Wads: wads.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList());

        string path = Path.Combine(outputGameDirectory, "manifest.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        long total = wads.Sum(w => w.Bytes);
        log($"pack: {wads.Count} WAD(s), {total / 1048576.0:0.0} MB -> {outputGameDirectory}");
        log("pack: manifest written to " + path);
    }
}
