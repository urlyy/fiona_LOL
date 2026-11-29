using System;
using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LocalLOLPracticeTool.Engine;

namespace LocalLOLPracticeTool.Views;

/// <summary>
/// The minimap: the frame from the game's <c>lolminimap/uibase</c>, and inside it the pre-generated map background the
/// client itself uses (<c>assets/maps/info/map11/2dlevelminimap_base_baron1.tex</c>), with the champion marked on top.
///
/// <para>The layout places the content square at the bottom right of the 1600x1200 reference space, so everything here
/// is positioned from the layout rather than from numbers picked by eye.</para>
/// </summary>
internal sealed class Minimap : Control
{
    private const string BackgroundPath = "assets/maps/info/map11/2dlevelminimap_base_baron1.tex";

    /// <summary>Summoner's Rift plays inside a 14820-unit square; the background image covers exactly that, so a world
    /// position maps to a UV by dividing by this.</summary>
    private const float MapExtent = 14820f;

    private HudLayout.Element? _frame;
    private Bitmap? _frameAtlas;
    private HudLayout.Element? _content;
    private Bitmap? _background;

    private double _scale = 1, _offsetX, _offsetY;
    private Vector3 _champion;
    private bool _hasChampion;

    private static readonly IBrush Dot = new SolidColorBrush(Color.FromRgb(120, 220, 255));
    private static readonly IBrush DotRing = new SolidColorBrush(Color.FromArgb(200, 10, 30, 50));

    public void SetArt(HudLayout layout, HudAtlasLoader atlases, Bitmap? portrait)
    {
        foreach (var element in layout.Elements)
        {
            if (!element.HasRect) continue;
            if (element.Name.EndsWith("MinimapFrame", StringComparison.OrdinalIgnoreCase) && _frame is null)
            {
                _frame = element;
                _frameAtlas = atlases.Get(element.TexturePath);
            }
            else if (element.Name.EndsWith("MinimapContent", StringComparison.OrdinalIgnoreCase) && _content is null)
            {
                _content = element;   // the layout has no static texture here; the controller fills it
            }
        }
        _background = atlases.Get(BackgroundPath);
        _blueTower = atlases.Get("assets/ux/minimap/icons/icon_ui_tower_minimap.tex");
        _redTower = atlases.Get("assets/ux/minimap/icons/icon_ui_tower_minimap.tex");
        _portrait = portrait;
    }

    private Bitmap? _blueTower, _redTower, _portrait;

    public void SetChampion(System.Numerics.Vector3 position)
    {
        _champion = position;
        _hasChampion = true;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width, height = Bounds.Height;
        if (width < 200 || height < 150) return;
        if (_content is not { } content) return;

        _scale = height / 1200.0;
        _offsetX = width - (content.Position.X + content.Size.X) * _scale - 5 * _scale;
        _offsetY = height - 1212 * _scale;

        var square = new Rect(_offsetX + content.Position.X * _scale, _offsetY + content.Position.Y * _scale,
            content.Size.X * _scale, content.Size.Y * _scale);

        if (_background is { } background)
            context.DrawImage(background, new Rect(0, 0, background.PixelSize.Width, background.PixelSize.Height), square);
        else
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(230, 12, 24, 34)), null, square);


        for (int team = 0; team < DummyLoader.Towers.Length; team++)
            foreach (var site in DummyLoader.Towers[team])
                DrawTower(team == 0 ? _blueTower : _redTower, site.X / MapExtent, 1 - site.Y / MapExtent);
        void DrawTower(Bitmap? icon, double u, double v)
        {
            if (icon == null) return;
            context.DrawImage(icon, new Rect(square.X + square.Width * (u - .024), square.Y + square.Height * (v - .03), square.Width * .048, square.Height * .06));
        }
        if (_hasChampion)
        {
            float u = Math.Clamp(_champion.X / MapExtent, 0.02f, 0.98f);
            float v = 1f - Math.Clamp(_champion.Z / MapExtent, 0.02f, 0.98f);
            var at = new Point(square.X + square.Width * u, square.Y + square.Height * v);
            context.DrawEllipse(DotRing, null, at, 5, 5);
            context.DrawEllipse(Dot, null, at, 3, 3);
            if (_portrait != null)
            {
                double size = square.Width * .09;
                var rect = new Rect(at.X - size / 2, at.Y - size / 2, size, size);
                using (context.PushGeometryClip(new EllipseGeometry(rect))) context.DrawImage(_portrait, rect);
            }
        }

        if (_frame is { } frame && _frameAtlas is { } frameAtlas)
        {
            var uv = frame.Uv;
            if (uv.Z > uv.X && uv.W > uv.Y)
                context.DrawImage(frameAtlas, new Rect(uv.X, uv.Y, uv.Z - uv.X, uv.W - uv.Y),
                    new Rect(_offsetX + frame.Position.X * _scale, _offsetY + frame.Position.Y * _scale,
                        frame.Size.X * _scale, frame.Size.Y * _scale));
        }
    }
}
