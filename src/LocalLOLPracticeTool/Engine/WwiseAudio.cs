using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;
using ReyEngine.Formats.Audio;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// Reads the shipped League client's Wwise 2016 audio: event name -&gt; event id -&gt; HIRC graph -&gt; WEM,
/// pulls the WEM bytes out of the game's own WADs, and decodes them to PCM wav with vgmstream-cli.
///
/// <para>WHERE THE EVENT ID COMES FROM. Wwise hashes the lowercased event name with FNV-1 32-bit
/// (multiply first, then xor; offset basis 2166136261, prime 16777619) - NOT FNV-1a, which is what
/// <see cref="HashAlgorithms.Fnv1a"/> implements and what every .bin name in League uses. Verified
/// against the installed client (16.23.840.6595): "Play_sfx_Fiora_FioraQ_OnCast" -&gt; 4120880885
/// (0xf59fa6f5) and "Play_vo_Fiora_Move2DStandard" -&gt; 2177925324 (0x81d080cc), both found in the
/// HIRC Event section of the corresponding events.bnk.</para>
///
/// <para>WHERE THE WEMS COME FROM. The event-&gt;WEM mapping is the general Wwise graph walk over
/// <see cref="BnkFile"/>'s parsed HIRC, not a table: Event -&gt; Action -&gt; target, where the target is
/// a Sound (one WEM) or a RandomOrSequenceContainer / SwitchContainer whose children are alternative
/// WEMs (one is chosen per play, which is how Wwise randomises variation and VO lines). Verified:
/// that Q-cast event resolves to the four WEMs 1069034273 / 4179099 / 296982738 / 1008513625, all
/// present in fiora_base_sfx_audio.bnk, and the move VO resolves to nine WEMs of which 1173909283
/// lives in the zh_CN vo audio wpk. Media is looked up in the bank's own DIDX section and in the
/// sibling .wpk packs (<see cref="WpkFile"/>).</para>
///
/// <para>LIMITS. Only base-skin banks are probed (<c>.../skins/base/...</c>); skin variants ship
/// their own banks under <c>skins/&lt;skin&gt;/</c> and are not loaded. Only the fields
/// <see cref="BnkFile"/> parses take part, so a target that is a MusicSegment/BlendContainer or a
/// sound whose media is streamed from a bank we never opened resolves to nothing and is skipped. A
/// container is treated as a set of alternatives; Wwise's weight/mode (random vs. sequence) is not
/// read, so a sequence container would step to a random child instead of cycling.</para>
/// </summary>
internal static class WwiseAudio
{
    /// <summary>Version of the vgmstream-cli binary that is expected beside the game install or under
    /// <c>tools\vgmstream\</c>. ISC-licensed, so it ships with the program. Recorded here because a
    /// decode bug is almost always a version difference (Wwise Vorbis support is stable since r1700).</summary>
    public const string VgmstreamVersion = "r2168";

    /// <summary>The FNV-1 32-bit Wwise event id of an event name (lowercased first).</summary>
    public static uint EventId(string eventName)
    {
        const uint prime = 16777619u;
        uint hash = 2166136261u;
        foreach (byte b in Encoding.UTF8.GetBytes(eventName.ToLowerInvariant()))
        {
            hash *= prime;
            hash ^= b;
        }
        return hash;
    }

    // ---------------------------------------------------------------- vgmstream discovery

    /// <summary>Find vgmstream-cli.exe: the copy shipped beside the program, ReyEngine's first-run install,
    /// the LtMAO copy, an env override, then PATH. Null when none exists - audio is then unavailable
    /// rather than broken.</summary>
    public static string? FindVgmstream()
    {
        var candidates = new List<string>();
        string? env = Environment.GetEnvironmentVariable("VGMSTREAM_CLI");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "vgmstream", "vgmstream-cli.exe"));

        // .../Fiona_LOL/tools/vgmstream while running from src/.../bin/<config>/
        for (string? dir = AppContext.BaseDirectory; dir is not null;)
        {
            string probe = Path.Combine(dir, "tools", "vgmstream", "vgmstream-cli.exe");
            if (!candidates.Contains(probe, StringComparer.OrdinalIgnoreCase)) candidates.Add(probe);
            var parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (parent is null || parent == dir) break;
            dir = parent;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
            candidates.Add(Path.Combine(appData, "ReyEngine", "tools", "vgmstream", "vgmstream-cli.exe"));
        candidates.Add(@"D:\LeagueTools\LtMAO\res\tools\vgmstream\vgmstream-cli.exe");

        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return Path.GetFullPath(c); } catch { }
        }

        try
        {
            var psi = new ProcessStartInfo("where.exe", "vgmstream-cli.exe")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p is not null)
            {
                string? line = p.StandardOutput.ReadLine();
                p.WaitForExit(2000);
                if (!string.IsNullOrWhiteSpace(line) && File.Exists(line)) return line;
            }
        }
        catch { }
        return null;
    }

    // ---------------------------------------------------------------- bank / pack reading

    /// <summary>One parsed .bnk: the HIRC graph (event -&gt; action -&gt; sound/container) plus whatever
    /// media it embeds. An events.bnk has the graph and no media; its audio.bnk sibling has the media
    /// and no graph, which is why resolution and byte lookup are separate concerns.</summary>
    internal sealed class Bank
    {
        public string Label { get; }
        public string AssetPath { get; }
        public BnkFile File { get; }
        public uint Version => File.Version;
        public IReadOnlyCollection<uint> EventIds { get; }
        public int MediaCount => File.Wems.Count;
        public bool HasMedia => File.HasEmbeddedWems;

        internal Bank(string assetPath, BnkFile file)
        {
            AssetPath = assetPath;
            Label = Path.GetFileName(assetPath);
            File = file;
            EventIds = file.Events.Keys.ToArray();
        }

        public byte[]? GetWem(uint wemId) => File.GetWemData(wemId);

        /// <summary>The WEMs an event plays, grouped: one group per action, and the ids inside a group are
        /// alternatives (a random/switch container picks one). Empty when the event is not in this bank or
        /// its targets are object types the reader does not model.</summary>
        public List<List<uint>> Resolve(uint eventId)
        {
            var groups = new List<List<uint>>();
            if (!File.Events.TryGetValue(eventId, out var actions)) return groups;
            foreach (uint action in actions)
            {
                if (!File.ActionTargets.TryGetValue(action, out uint target)) continue;   // set-switch etc.
                var alternatives = new List<uint>(4);
                CollectWems(target, alternatives, 0);
                if (alternatives.Count > 0) groups.Add(alternatives);
            }
            return groups;
        }

        private void CollectWems(uint objectId, List<uint> alternatives, int depth)
        {
            if (depth > 8 || alternatives.Count >= 64) return;
            if (File.Sounds.TryGetValue(objectId, out uint wem))
            {
                if (!alternatives.Contains(wem)) alternatives.Add(wem);
                return;
            }
            if (File.RanSeqContainers.TryGetValue(objectId, out var ranSeq))
            {
                foreach (uint child in ranSeq) CollectWems(child, alternatives, depth + 1);
                return;
            }
            if (File.SwitchContainers.TryGetValue(objectId, out var switchKids))
                foreach (uint child in switchKids) CollectWems(child, alternatives, depth + 1);
        }
    }

    /// <summary>One parsed .wpk (the "r3d2" WEM pack that carries localized VO media).</summary>
    internal sealed class Pack
    {
        public string Label { get; }
        public string AssetPath { get; }
        public WpkFile File { get; }
        public int MediaCount => File.Wems.Count;

        internal Pack(string assetPath, WpkFile file)
        {
            AssetPath = assetPath;
            Label = Path.GetFileName(assetPath);
            File = file;
        }

        public byte[]? GetWem(uint wemId) => File.GetWemData(wemId);
    }

    /// <summary>Open one bank out of a WAD by its asset path. Null (with a log line) when it is missing,
    /// unreadable, or a version <see cref="BnkFile"/> does not parse.</summary>
    public static Bank? LoadBank(WadArchive wad, string assetPath, Action<string>? log)
    {
        try
        {
            ulong hash = HashAlgorithms.WadPath(assetPath);
            if (!wad.TryGetEntry(hash, out _))
            {
                log?.Invoke($"audio: {Path.GetFileName(assetPath)} not in {wad.Name}");
                return null;
            }
            var bank = BnkFile.Parse(AssetReader.TryRead(wad, hash, assetPath)!);
            if (bank is null)
            {
                log?.Invoke($"audio: {Path.GetFileName(assetPath)} could not be parsed as a Wwise bank");
                return null;
            }
            return new Bank(assetPath, bank);
        }
        catch (Exception ex)
        {
            log?.Invoke($"audio: {Path.GetFileName(assetPath)} failed to read ({ex.Message})");
            return null;
        }
    }

    /// <summary>Open one .wpk out of a WAD by its asset path.</summary>
    public static Pack? LoadPack(WadArchive wad, string assetPath, Action<string>? log)
    {
        try
        {
            ulong hash = HashAlgorithms.WadPath(assetPath);
            if (!wad.TryGetEntry(hash, out _)) return null;
            var pack = WpkFile.Parse(AssetReader.TryRead(wad, hash, assetPath)!);
            if (pack is null)
            {
                log?.Invoke($"audio: {Path.GetFileName(assetPath)} could not be parsed as a wem pack");
                return null;
            }
            return new Pack(assetPath, pack);
        }
        catch (Exception ex)
        {
            log?.Invoke($"audio: {Path.GetFileName(assetPath)} failed to read ({ex.Message})");
            return null;
        }
    }

    // ---------------------------------------------------------------- decoding

    /// <summary>Decode a WEM to a wav in <paramref name="cacheDirectory"/>, reusing an earlier result.
    /// The decode is the expensive part of playing a line (~50-200 ms) and vgmstream is a process, so the
    /// cache makes repeated casts free. Callers serialise this; the cache is keyed by WEM id alone because
    /// Wwise source ids are content hashes and do not collide across banks.</summary>
    public static string? DecodeToWav(uint wemId, byte[] wem, string cacheDirectory, string? vgmstream,
        Action<string>? log)
    {
        if (string.IsNullOrEmpty(vgmstream)) return null;
        string finalWav = Path.Combine(cacheDirectory, wemId + ".wav");
        if (IsUsableWav(finalWav)) return finalWav;

        string stem = Path.Combine(cacheDirectory, wemId + "." + Guid.NewGuid().ToString("N")[..8]);
        string wemPath = stem + ".wem";
        string tempWav = stem + ".wav";
        try
        {
            Directory.CreateDirectory(cacheDirectory);
            File.WriteAllBytes(wemPath, wem);
            var psi = new ProcessStartInfo(vgmstream)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.WorkingDirectory = cacheDirectory;
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(Path.GetFileName(wemPath));

            using var process = Process.Start(psi);
            if (process is null) return null;
            var errors = process.StandardError.ReadToEndAsync();
            using (var output = File.Create(tempWav)) process.StandardOutput.BaseStream.CopyTo(output);
            bool exited = process.WaitForExit(15000);
            string stderr = errors.GetAwaiter().GetResult();
            if (!exited) { try { process.Kill(true); } catch { } return null; }
            if (process.ExitCode != 0 || !IsUsableWav(tempWav))
            {
                log?.Invoke($"audio: vgmstream could not decode wem {wemId}" +
                            (string.IsNullOrWhiteSpace(stderr) ? "" : $": {FirstLine(stderr)}"));
                return null;
            }
            try { File.Move(tempWav, finalWav, overwrite: true); }
            catch (IOException) when (IsUsableWav(finalWav)) { /* another voice won the race */ }
            return IsUsableWav(finalWav) ? finalWav : null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"audio: decoding wem {wemId} failed ({ex.Message})");
            return null;
        }
        finally
        {
            TryDelete(wemPath);
            TryDelete(tempWav);
        }
    }

    private static bool IsUsableWav(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 44) return false;
            using var stream = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            return stream.Read(magic) == 4 && magic[0] == 'R' && magic[1] == 'I' && magic[2] == 'F' && magic[3] == 'F';
        }
        catch { return false; }
    }

    private static string FirstLine(string text)
    {
        int newline = text.IndexOfAny(new[] { '\r', '\n' });
        return (newline < 0 ? text : text[..newline]).Trim();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
