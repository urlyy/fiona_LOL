using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ReyEngine.Core.Assets;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The game's own Wwise audio, played over the Windows waveOut API: the shipped event banks are read out
/// of DATA/FINAL, events are resolved through the HIRC graph (see <see cref="WwiseAudio"/>), the WEM bytes
/// are decoded to wav with vgmstream-cli and cached under
/// <c>%LOCALAPPDATA%\LolPracticeTool\audio\</c>, then played as one voice per sound so several can overlap.
///
/// <para>WHY WAVEOUT AND NOT NAUDIO. NAudio is not a dependency of this project (the csproj references
/// Avalonia + the four ReyEngine libraries only), and this milestone may not touch existing files, so
/// playback is a ~150-line waveOut layer here instead of <c>WaveOutEvent</c> + <c>AudioFileReader</c>.
/// waveOut is the same WinMM backend NAudio.WinMM wraps: one device handle per voice, a prepared WAVEHDR,
/// and gain applied to the PCM before it is handed to the driver (so the volume argument is per play and
/// never touches the system mixer).</para>
///
/// <para>WHAT IS LOADED AT START. The shared HUD banks in Maps/Shipping/Common.wad.client, plus the base
/// SFX and localized VO banks of <see cref="DefaultChampion"/> - the champion this tool stages. Any other
/// champion's banks are opened on first use, keyed by the champion token in the event name
/// (<c>Play_sfx_&lt;Champion&gt;_...</c>), so <see cref="Play"/> is not limited to that one champion.
/// A missing WAD/bank is not an error, it just means the event has nothing to play.</para>
///
/// <para>WHAT IS NOT DONE. Skin-specific banks (<c>skins/&lt;skin&gt;/</c>) and non-base champions' VO
/// packs are not preloaded; the champion token is taken from the event name, so a skin event that only
/// exists under a skin bank is silent. Wwise's per-event volume/attenuation, random weights and switch
/// states are not modelled - one alternative per container is picked uniformly. Voices are not looped and
/// not stopped by a newer instance of the same event.</para>
/// </summary>
internal sealed class GameAudio : IDisposable
{
    /// <summary>The champion this tool stages. Its banks are opened during Initialize; other champions
    /// load lazily from the token in an event name.</summary>
    private const string DefaultChampion = "Fiora";

    /// <summary>Upper bound on overlapping voices; Wwise itself would mix far more, but a runaway caller
    /// should not be able to open one waveOut handle per call.</summary>
    private const int MaxVoices = 24;

    private readonly Action<string> _log;
    private readonly string _finalDirectory;
    private readonly string _cacheDirectory;
    private readonly string? _vgmstream;
    private readonly HashDatabase? _hashes;
    private readonly WavPlayer _player;

    private readonly object _sync = new();
    private readonly Dictionary<string, WadArchive> _wads = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<WwiseAudio.Bank> _banks = new();
    private readonly List<WwiseAudio.Pack> _packs = new();
    private readonly List<WwiseAudio.Pack> _voicePacks = new();
    private readonly HashSet<string> _champions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<uint> _loggedMisses = new();

    private readonly object _decodeLock = new();
    private int _voices;
    private int _voiceEventActive;
    private readonly Dictionary<uint, Queue<uint>> _voiceHistory = new();
    private int _disposed;

    /// <summary>True when there is at least one readable bank and a vgmstream to decode with.</summary>
    public bool IsAvailable
    {
        get
        {
            lock (_sync) return _banks.Count > 0 && _vgmstream is not null;
        }
    }

    private GameAudio(string finalDirectory, HashDatabase? hashes, Action<string> log)
    {
        _finalDirectory = finalDirectory;
        _hashes = hashes;
        _log = log;
        _cacheDirectory = CacheDirectory();
        _vgmstream = WwiseAudio.FindVgmstream();
        _player = new WavPlayer(Log);
        Log($"audio: vgmstream {_vgmstream ?? "(not found)"} ({WwiseAudio.VgmstreamVersion}), " +
            $"wav cache {_cacheDirectory}");
    }

    /// <summary>
    /// Open the shared HUD banks and Fiora's base SFX/VO banks from the installed client. Returns null when
    /// there is no League install to read (audio simply stays off); a missing vgmstream keeps the returned
    /// instance but <see cref="IsAvailable"/> is false. Everything the caller needs to see is reported
    /// through <paramref name="log"/>.
    /// </summary>
    public static GameAudio? Initialize(string? gameDirectory, HashDatabase hashes, Action<string> log)
    {
        log ??= _ => { };
        string? final = GameReferenceLibrary.FindFinalDirectory(gameDirectory);
        if (final is null)
        {
            log($"audio: no League DATA/FINAL found from \"{gameDirectory ?? "(null)"}\"; audio stays off.");
            return null;
        }

        try
        {
            var audio = new GameAudio(final, hashes, log);
            audio.LoadSharedBanks();
            audio.LoadChampionBanks(DefaultChampion);
            audio.LogSummary();
            return audio;
        }
        catch (Exception ex)
        {
            log($"audio: initialization failed ({ex.Message}); audio stays off.");
            return null;
        }
    }

    /// <summary>Play a Wwise event by its full name, e.g. "Play_sfx_Fiora_FioraQ_OnCast". Fire and forget:
    /// resolution, decoding (on a cache miss) and playback all happen on a worker thread, so a UI caller
    /// never waits for vgmstream. Silent when the event is unknown or its media is not in a loaded bank.</summary>
    public void Play(string eventName, float volume = 1f) => PlayInternal(eventName, volume, voice: false);

    /// <summary>Play a localized voice line by event name, e.g. "Play_vo_Fiora_Move2DStandard". Prefers the
    /// WEM that lives in the loaded locale VO pack, so the zh_CN client speaks Chinese even though the bank
    /// path inside that WAD still says en_us.</summary>
    public bool PlayVoice(string eventName) => PlayInternal(eventName, 1f, voice: true);

    // ---------------------------------------------------------------- initialization

    private void LoadSharedBanks()
    {
        string common = Path.Combine(_finalDirectory, "Maps", "Shipping", "Common.wad.client");
        if (!File.Exists(common))
        {
            Log("audio: Maps/Shipping/Common.wad.client is missing; HUD sounds will be silent.");
            return;
        }
        LoadBank(common, "assets/sounds/wwise2016/sfx/shared/hud_global_events.bnk");
        LoadBank(common, "assets/sounds/wwise2016/sfx/shared/hud_global_audio.bnk");
        // level-up and gold acquisition live in their own shared bank, not in hud_global
        LoadBank(common, "assets/sounds/wwise2016/sfx/shared/misc_gameplay_sfx_events.bnk");
        LoadBank(common, "assets/sounds/wwise2016/sfx/shared/misc_gameplay_sfx_audio.bnk");
    }

    /// <summary>Open a champion's base-skin banks (SFX events + audio, VO events + locale wpk). Idempotent
    /// per champion and silent when the champion has no shipped WAD - an unknown token is not an error.</summary>
    private void LoadChampionBanks(string champion)
    {
        string key = champion.ToLowerInvariant();
        lock (_sync)
        {
            if (!_champions.Add(key)) return;
        }

        string? baseWad = ChampionWadPath(champion);
        if (baseWad is null) return;   // not a shipped champion (or not this install): nothing to load

        string folder = champion.ToLowerInvariant();
        LoadBank(baseWad, $"assets/sounds/wwise2016/sfx/characters/{folder}/skins/base/{folder}_base_sfx_events.bnk");
        LoadBank(baseWad, $"assets/sounds/wwise2016/sfx/characters/{folder}/skins/base/{folder}_base_sfx_audio.bnk");

        string? localeWad = LocaleWadPath(champion);
        if (localeWad is null) return;
        // Verified on the zh_CN client: the VO bank path inside Fiora.zh_CN.wad.client still says en_us.
        string voStem = $"assets/sounds/wwise2016/vo/en_us/characters/{folder}/skins/base/{folder}_base_vo";
        LoadBank(localeWad, voStem + "_events.bnk");
        LoadPack(localeWad, voStem + "_audio.wpk", voice: true);
    }

    private string? ChampionWadPath(string champion)
    {
        string dir = Path.Combine(_finalDirectory, "Champions");
        if (!Directory.Exists(dir)) return null;
        string exact = Path.Combine(dir, champion + ".wad.client");
        if (File.Exists(exact)) return exact;
        try
        {
            string wanted = champion + ".wad.client";
            foreach (var file in Directory.EnumerateFiles(dir, "*.wad.client"))
                if (string.Equals(Path.GetFileName(file), wanted, StringComparison.OrdinalIgnoreCase))
                    return file;
        }
        catch { }
        return null;
    }

    /// <summary>The champion's locale WAD: zh_CN first (this tool's voice language), then any other locale.</summary>
    private string? LocaleWadPath(string champion)
    {
        string dir = Path.Combine(_finalDirectory, "Champions");
        if (!Directory.Exists(dir)) return null;
        foreach (string locale in new[] { "zh_CN", "zh_TW", "en_US" })
        {
            string p = Path.Combine(dir, $"{champion}.{locale}.wad.client");
            if (File.Exists(p)) return p;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, champion + ".*.wad.client"))
            {
                string name = Path.GetFileName(file);
                if (name.Count(c => c == '.') == 3) return file;   // Champion.Locale.wad.client
            }
        }
        catch { }
        return null;
    }

    private void LoadBank(string wadPath, string assetPath)
    {
        var wad = OpenWad(wadPath);
        if (wad is null) return;
        var bank = WwiseAudio.LoadBank(wad, assetPath, Log);
        if (bank is null) return;
        lock (_sync) _banks.Add(bank);
        Log($"audio: {bank.Label} v{bank.Version} from {Path.GetFileName(wadPath)}: " +
            $"{bank.EventIds.Count} event(s), {bank.MediaCount} embedded WEM(s)");
    }

    private void LoadPack(string wadPath, string assetPath, bool voice)
    {
        var wad = OpenWad(wadPath);
        if (wad is null) return;
        var pack = WwiseAudio.LoadPack(wad, assetPath, Log);
        if (pack is null) return;
        lock (_sync)
        {
            _packs.Add(pack);
            if (voice) _voicePacks.Add(pack);
        }
        Log($"audio: {pack.Label} from {Path.GetFileName(wadPath)}: {pack.MediaCount} WEM(s)");
    }

    private WadArchive? OpenWad(string path)
    {
        lock (_sync)
            if (_wads.TryGetValue(path, out var existing)) return existing;

        WadArchive wad;
        try
        {
            wad = WadArchive.Open(path, _hashes is null ? null : new WadPathResolver(_hashes));
        }
        catch (Exception ex)
        {
            Log($"audio: {Path.GetFileName(path)} would not open ({ex.Message})");
            return null;
        }

        lock (_sync)
        {
            if (_wads.TryGetValue(path, out var raced)) { wad.Dispose(); return raced; }
            _wads[path] = wad;
        }
        return wad;
    }

    /// <summary>The acceptance line: how many banks, how many WEMs are resolvable, and which vgmstream.</summary>
    private void LogSummary()
    {
        WwiseAudio.Bank[] banks;
        WwiseAudio.Pack[] packs;
        int wadCount;
        lock (_sync)
        {
            banks = _banks.ToArray();
            packs = _packs.ToArray();
            wadCount = _wads.Count;
        }

        int events = 0, resolved = 0, media = banks.Sum(b => b.MediaCount) + packs.Sum(p => p.MediaCount);
        foreach (var bank in banks)
        {
            foreach (uint id in bank.EventIds)
            {
                events++;
                if (bank.Resolve(id).Count > 0) resolved++;
            }
        }

        Log($"audio: {banks.Length} bnk + {packs.Length} wpk from {wadCount} WAD(s); " +
            $"{events} event(s), {resolved} resolve to WEM; {media} WEM(s) available; " +
            $"vgmstream {_vgmstream ?? "(not found)"} ({WwiseAudio.VgmstreamVersion}); cache {_cacheDirectory}");
        if (_vgmstream is null)
            Log("audio: vgmstream-cli.exe is missing - decode is impossible, so Play/PlayVoice are silent.");
    }

    // ---------------------------------------------------------------- playback

    private bool PlayInternal(string eventName, float volume, bool voice)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(eventName)) return false;

            uint eventId = ParseEventId(eventName);
            var groups = Resolve(eventId);
            if (groups.Count == 0)
            {
                // Play_sfx_<Champion>_... (or Play_vo_...) against a champion we have not opened yet.
                if (ChampionToken(eventName) is { } champion)
                {
                    LoadChampionBanks(champion);
                    groups = Resolve(eventId);
                }
            }
            if (groups.Count == 0)
            {
                LogMiss(eventId, eventName);
                return false;
            }

            var chosen = new List<uint>(groups.Count);
            foreach (var alternatives in groups)
            {
                var playable = alternatives.Where(HasMedia).ToList();
                if (voice)
                {
                    var localized = alternatives.Where(HasVoiceMedia).ToList();
                    if (localized.Count > 0) playable = localized;
                }
                if (playable.Count == 0) continue;
                if (!voice) chosen.Add(playable[Random.Shared.Next(playable.Count)]);
                else
                {
                    // The six supported Fiora VO events each play one random container.
                    // Keep its alternatives together until the voice channel accepts the request.
                    chosen.AddRange(playable);
                    break;
                }
            }
            if (chosen.Count == 0) { LogMiss(eventId, eventName); return false; }

            if (voice)
            {
                if (Interlocked.CompareExchange(ref _voiceEventActive, 1, 0) != 0) return false;
                try
                {
                    // avoid_repeat_count and the W play action's DelayTime from Fiora's skin0 VO BNK.
                    int avoidRepeat = eventName switch
                    {
                        "Play_vo_Fiora_Move2DStandard" => 8,
                        "Play_vo_Fiora_Attack2DGeneral" => 6,
                        _ => 2
                    };
                    if (!_voiceHistory.TryGetValue(eventId, out var recent))
                        _voiceHistory[eventId] = recent = new Queue<uint>();
                    var candidates = chosen.Distinct().Except(recent).ToList();
                    while (candidates.Count == 0 && recent.Count > 0)
                    {
                        recent.Dequeue();
                        candidates = chosen.Distinct().Except(recent).ToList();
                    }
                    uint source = candidates[Random.Shared.Next(candidates.Count)];
                    recent.Enqueue(source);
                    while (recent.Count > avoidRepeat) recent.Dequeue();

                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        try
                        {
                            if (eventName == "Play_vo_Fiora_FioraW_cast3D")
                                await System.Threading.Tasks.Task.Delay(200).ConfigureAwait(false);
                            PlayWem(source, volume);
                        }
                        finally { Volatile.Write(ref _voiceEventActive, 0); }
                    });
                }
                catch
                {
                    Volatile.Write(ref _voiceEventActive, 0);
                    throw;
                }
                return true;
            }
            foreach (uint wemId in chosen.Distinct())
            {
                float gain = Math.Clamp(volume, 0f, 1f);
                uint id = wemId;
                ThreadPool.QueueUserWorkItem(_ => PlayWem(id, gain));
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"audio: Play(\"{eventName}\") failed ({ex.Message})");
            return false;
        }
    }

    private void PlayWem(uint wemId, float volume)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Increment(ref _voices) > MaxVoices) { Interlocked.Decrement(ref _voices); return; }
        try
        {
            byte[]? wem = FindWem(wemId);
            if (wem is null) return;   // media streamed from a bank that is not loaded

            string? wav;
            lock (_decodeLock)
                wav = WwiseAudio.DecodeToWav(wemId, wem, _cacheDirectory, _vgmstream, Log);
            if (wav is null) return;

            if (Volatile.Read(ref _disposed) == 0) _player.Play(wav, volume);
        }
        catch (Exception ex)
        {
            Log($"audio: playing wem {wemId} failed ({ex.Message})");
        }
        finally
        {
            Interlocked.Decrement(ref _voices);
        }
    }

    private List<List<uint>> Resolve(uint eventId)
    {
        WwiseAudio.Bank[] banks;
        lock (_sync) banks = _banks.ToArray();
        var groups = new List<List<uint>>();
        foreach (var bank in banks) groups.AddRange(bank.Resolve(eventId));
        return groups;
    }

    private bool HasMedia(uint wemId) => FindWem(wemId) is not null;

    private bool HasVoiceMedia(uint wemId)
    {
        WwiseAudio.Pack[] packs;
        lock (_sync) packs = _voicePacks.ToArray();
        return packs.Any(p => p.GetWem(wemId) is not null);
    }

    /// <summary>WEM bytes by id: embedded bank media first, then the locale VO packs. Null when no loaded
    /// bank carries it (a bank that was never opened, or an id that belongs to another skin).</summary>
    private byte[]? FindWem(uint wemId)
    {
        WwiseAudio.Bank[] banks;
        WwiseAudio.Pack[] packs;
        lock (_sync)
        {
            banks = _banks.ToArray();
            packs = _packs.ToArray();
        }
        foreach (var bank in banks)
            if (bank.HasMedia && bank.GetWem(wemId) is { } data) return data;
        foreach (var pack in packs)
            if (pack.GetWem(wemId) is { } data) return data;
        return null;
    }

    private static uint ParseEventId(string eventName) =>
        uint.TryParse(eventName, out uint numeric) ? numeric : WwiseAudio.EventId(eventName);

    /// <summary>"Play_sfx_Fiora_FioraQ_OnCast" -&gt; "Fiora". Null for anything that is not a
    /// Play_&lt;kind&gt;_&lt;Champion&gt;_... event name.</summary>
    private static string? ChampionToken(string eventName)
    {
        string[] parts = eventName.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !parts[0].Equals("Play", StringComparison.OrdinalIgnoreCase)) return null;
        string token = parts[2];
        if (token.Length is < 2 or > 32) return null;
        foreach (char c in token)
            if (!char.IsLetterOrDigit(c)) return null;
        return token;
    }

    private void LogMiss(uint eventId, string eventName)
    {
        bool first;
        lock (_sync)
        {
            if (_loggedMisses.Count >= 64) return;
            first = _loggedMisses.Add(eventId);
        }
        if (first)
            Log($"audio: event \"{eventName}\" (0x{eventId:x8}) is not in any loaded bank; nothing to play.");
    }

    private void Log(string message)
    {
        try { _log(message); } catch { /* a UI logger must never take the audio thread down */ }
    }

    private static string CacheDirectory()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        foreach (string candidate in new[]
                 {
                     Path.Combine(root, "LolPracticeTool", "audio"),
                     Path.Combine(AppContext.BaseDirectory, "cache", "audio"),
                     Path.Combine(Path.GetTempPath(), "LolPracticeTool", "audio"),
                 })
        {
            // writability, not just existence: a cache folder left behind by another account looks fine and then
            // fails on the first decoded sample, which is how a skill sound goes missing for no visible reason
            try
            {
                Directory.CreateDirectory(candidate);
                string probe = Path.Combine(candidate, ".probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return candidate;
            }
            catch { }
        }
        return Path.GetTempPath();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _player.Dispose(); } catch { }

        WadArchive[] wads;
        lock (_sync)
        {
            wads = _wads.Values.ToArray();
            _wads.Clear();
            _banks.Clear();
            _packs.Clear();
            _voicePacks.Clear();
        }
        foreach (var wad in wads)
        {
            try { wad.Dispose(); } catch { }
        }
    }

    // ---------------------------------------------------------------- waveOut playback

    /// <summary>One waveOut device handle per voice, PCM gain applied in memory. A voice is a prepared
    /// WAVEHDR whose buffer is freed only after WOM_DONE (signalled through a Win32 event), so the
    /// unmanaged memory is never handed back to the allocator while the driver still reads it.</summary>
    private sealed class WavPlayer : IDisposable
    {
        private const uint WaveMapper = 0xFFFFFFFFu;
        private const uint CallbackEvent = 0x00050000u;

        private readonly List<IntPtr> _handles = new();
        private readonly HashSet<string> _reported = new();
        private readonly object _lock = new();
        private readonly Action<string> _log;
        private bool _closed;

        public WavPlayer(Action<string> log) => _log = log;

        public void Play(string wavPath, float volume)
        {
            if (_closed) return;
            var clip = WavClip.Load(wavPath);
            if (clip is null) return;

            byte[] data = new byte[clip.DataLength];
            Buffer.BlockCopy(clip.Raw, clip.DataOffset, data, 0, clip.DataLength);
            float gain = Math.Clamp(volume, 0f, 1f);
            if (gain < 0.999f) ApplyGain(data, clip.FormatTag, clip.BitsPerSample, gain);

            var format = new WaveFormatEx
            {
                wFormatTag = clip.FormatTag == 0xFFFE ? (ushort)(clip.BitsPerSample == 32 ? 3 : 1) : clip.FormatTag,
                nChannels = clip.Channels,
                nSamplesPerSec = clip.SampleRate,
                nAvgBytesPerSec = clip.AvgBytesPerSec,
                nBlockAlign = clip.BlockAlign,
                wBitsPerSample = clip.BitsPerSample,
                cbSize = 0,
            };

            using var done = new ManualResetEvent(false);
            int openResult = waveOutOpen(out IntPtr handle, WaveMapper, ref format,
                done.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (openResult != 0 || handle == IntPtr.Zero)
            {
                // No audio device (or a format it refuses): a missing sound must never throw.
                Report("waveOutOpen", openResult != 0 ? openResult : -1);
                return;
            }

            lock (_lock)
            {
                if (_closed) { waveOutClose(handle); return; }
                _handles.Add(handle);
            }

            IntPtr header = IntPtr.Zero, buffer = IntPtr.Zero;
            int headerSize = Marshal.SizeOf<WaveHdr>();
            bool prepared = false;
            try
            {
                buffer = Marshal.AllocHGlobal(data.Length);
                Marshal.Copy(data, 0, buffer, data.Length);
                header = Marshal.AllocHGlobal(headerSize);
                Marshal.StructureToPtr(new WaveHdr { lpData = buffer, dwBufferLength = (uint)data.Length }, header, false);

                int prepareResult = waveOutPrepareHeader(handle, header, (uint)headerSize);
                if (prepareResult != 0) { Report("waveOutPrepareHeader", prepareResult); return; }
                prepared = true;
                int writeResult = waveOutWrite(handle, header, (uint)headerSize);
                if (writeResult != 0) { Report("waveOutWrite", writeResult); return; }

                double seconds = format.nAvgBytesPerSec > 0 ? data.Length / (double)format.nAvgBytesPerSec : 5.0;
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while ((Marshal.PtrToStructure<WaveHdr>(header).dwFlags & 1u) == 0)
                {
                    if (deadline.Elapsed.TotalSeconds > seconds + 5) { waveOutReset(handle); break; }
                    done.WaitOne(100);
                }
            }
            finally
            {
                int unprepareResult = 0;
                if (prepared) unprepareResult = waveOutUnprepareHeader(handle, header, (uint)headerSize);
                lock (_lock) _handles.Remove(handle);
                waveOutClose(handle);
                if (header != IntPtr.Zero && unprepareResult == 0) Marshal.FreeHGlobal(header);
                // A header the driver still owns must keep its buffer: freeing it would be a use-after-free.
                if (buffer != IntPtr.Zero && unprepareResult == 0) Marshal.FreeHGlobal(buffer);
            }
        }

        public void Dispose()
        {
            IntPtr[] live;
            lock (_lock)
            {
                _closed = true;
                live = _handles.ToArray();
            }
            // Reset only: each voice's own thread still has to unprepare/close its handle.
            foreach (var handle in live)
            {
                try { waveOutReset(handle); } catch { }
            }
        }

        private void Report(string what, int code)
        {
            lock (_lock)
                if (!_reported.Add(what + ":" + code)) return;
            try { _log($"audio: {what} failed with waveOut error {code}"); } catch { }
        }

        private static void ApplyGain(byte[] data, ushort tag, ushort bits, float gain)
        {
            if ((tag == 1 || tag == 0xFFFE) && bits == 16)
            {
                for (int i = 0; i + 1 < data.Length; i += 2)
                {
                    short sample = (short)(data[i] | data[i + 1] << 8);
                    int scaled = (int)MathF.Round(sample * gain);
                    if (scaled > short.MaxValue) scaled = short.MaxValue;
                    else if (scaled < short.MinValue) scaled = short.MinValue;
                    data[i] = (byte)scaled;
                    data[i + 1] = (byte)(scaled >> 8);
                }
            }
            else if (tag == 3 && bits == 32)
            {
                for (int i = 0; i + 3 < data.Length; i += 4)
                    BitConverter.TryWriteBytes(data.AsSpan(i, 4), BitConverter.ToSingle(data, i) * gain);
            }
        }

        private static bool TryReadWav(string path, out WavClip clip)
        {
            clip = default!;
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (raw.Length < 44) return false;
                if (raw[0] != 'R' || raw[1] != 'I' || raw[2] != 'F' || raw[3] != 'F') return false;
                if (raw[8] != 'W' || raw[9] != 'A' || raw[10] != 'V' || raw[11] != 'E') return false;

                ushort tag = 0, channels = 0, blockAlign = 0, bits = 0;
                uint rate = 0, avgBytes = 0;
                int dataOffset = -1, dataLength = 0;
                int pos = 12;
                while (pos + 8 <= raw.Length)
                {
                    string id = Encoding.ASCII.GetString(raw, pos, 4);
                    int size = BitConverter.ToInt32(raw, pos + 4);
                    int body = pos + 8;
                    if (id == "data")
                    {
                        if (size <= 0) return false;
                        dataOffset = body;
                        dataLength = Math.Min(size, raw.Length - body);
                        break;
                    }
                    if (size < 0 || body + size > raw.Length) break;
                    if (id == "fmt " && size >= 16)
                    {
                        tag = BitConverter.ToUInt16(raw, body);
                        channels = BitConverter.ToUInt16(raw, body + 2);
                        rate = BitConverter.ToUInt32(raw, body + 4);
                        avgBytes = BitConverter.ToUInt32(raw, body + 8);
                        blockAlign = BitConverter.ToUInt16(raw, body + 12);
                        bits = BitConverter.ToUInt16(raw, body + 14);
                    }
                    pos = body + size + (size & 1);
                }
                if (dataOffset < 0 || dataLength <= 0 || channels == 0 || rate == 0) return false;

                clip = new WavClip(raw, dataOffset, dataLength, tag, channels, rate, avgBytes, blockAlign, bits);
                return true;
            }
            catch { return false; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHdr
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        private sealed class WavClip
        {
            public byte[] Raw { get; }
            public int DataOffset { get; }
            public int DataLength { get; }
            public ushort FormatTag { get; }
            public ushort Channels { get; }
            public uint SampleRate { get; }
            public uint AvgBytesPerSec { get; }
            public ushort BlockAlign { get; }
            public ushort BitsPerSample { get; }

            public WavClip(byte[] raw, int dataOffset, int dataLength, ushort formatTag, ushort channels,
                uint sampleRate, uint avgBytesPerSec, ushort blockAlign, ushort bitsPerSample)
            {
                Raw = raw;
                DataOffset = dataOffset;
                DataLength = dataLength;
                FormatTag = formatTag;
                Channels = channels;
                SampleRate = sampleRate;
                AvgBytesPerSec = avgBytesPerSec;
                BlockAlign = blockAlign;
                BitsPerSample = bitsPerSample;
            }

            public static WavClip? Load(string path) =>
                TryReadWav(path, out var clip) ? clip : null;
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr hWaveOut, uint uDeviceId, ref WaveFormatEx format,
            IntPtr callback, IntPtr instance, uint flags);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr header, uint size);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr header, uint size);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr header, uint size);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);
    }
}


