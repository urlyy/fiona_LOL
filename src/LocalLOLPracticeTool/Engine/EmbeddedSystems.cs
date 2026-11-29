using System;
using System.IO;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The one effect system the game does not ship as a WAD chunk: the click-to-move indicator.
///
/// <para>The client compiles that effect from a <c>.scb</c> at build time, so <c>Global.wad.client</c> carries no
/// <c>VfxSystemDefinitionData</c> for it. <c>Assets/CursorMoveTo.bin</c> is the same definition converted to the
/// ordinary bin shape the rest of the effects use, and it is embedded in the executable so the shipped folder
/// cannot be missing it.</para>
/// </summary>
internal static class EmbeddedSystems
{
    private const string ResourceName = "Practice.CursorMoveTo.bin";

    private static byte[]? _cached;
    private static bool _loaded;

    /// <summary>The definition bytes, or an empty array when the resource is absent (the effect then simply does
    /// not play - the rest of the program is unaffected).</summary>
    public static byte[] Read()
    {
        if (_loaded) return _cached ?? Array.Empty<byte>();
        _loaded = true;
        try
        {
            using Stream? stream = typeof(EmbeddedSystems).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return Array.Empty<byte>();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            _cached = memory.ToArray();
        }
        catch { _cached = null; }
        return _cached ?? Array.Empty<byte>();
    }
}
