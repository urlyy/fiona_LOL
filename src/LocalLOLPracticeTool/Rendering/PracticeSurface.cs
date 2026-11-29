using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ReyEngine.Rendering.D3D11;

namespace LocalLOLPracticeTool.Rendering;

/// <summary>
/// The program's own Direct3D 11 surface: it renders a frame off screen and hands it to the UI as a bitmap.
///
/// <para>ReyEngine draws through an offscreen target + readback rather than a swapchain (Avalonia has no D3D11 control),
/// so this is that same shape with none of the editor's scaffolding: one renderer, one bitmap, one call per frame.</para>
/// </summary>
internal sealed class PracticeSurface : IDisposable
{
    private readonly ShaderPreviewRenderer _renderer = new();
    private Bitmap? _bitmap;


    public ShaderPreviewRenderer Renderer => _renderer;

    /// <summary>The image the UI shows. Each completed frame owns its pixels.</summary>
    public Bitmap? Bitmap => _bitmap;

    /// <summary>Why the last frame produced nothing, or null when it produced one.</summary>
    public string? Error { get; private set; }

    public long Frames { get; private set; }

    /// <summary>Renders one frame at the given size. Returns false and sets <see cref="Error"/> when the renderer has
    /// nothing to draw yet (no device, no materials, no backdrop).</summary>
    public bool Render(int width, int height, PreviewSettings settings)
    {
        if (width <= 0 || height <= 0) return false;
        byte[]? pixels = _renderer.RenderFrame(width, height, settings, out string? error);
        if (pixels is null) { Error = error; return false; }
        Error = null;

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var frame = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, handle.AddrOfPinnedObject(),
                new PixelSize(width, height), new Vector(96, 96), width * 4);
            _bitmap?.Dispose();
            _bitmap = frame;
        }
        finally { handle.Free(); }
        Frames++;
        return true;
    }

    public void Dispose()
    {
        _bitmap?.Dispose();
        _renderer.Dispose();
    }
}
