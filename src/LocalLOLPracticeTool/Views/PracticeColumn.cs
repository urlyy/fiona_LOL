using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LocalLOLPracticeTool.Engine;

namespace LocalLOLPracticeTool.Views;

/// <summary>
/// The practice tool column: the game's own cheat-menu frame and slot buttons out of
/// <c>practicetool/uibase</c> + <c>practicetoolatlas.tex</c>, stacked down the left edge the way the client stacks them.
///
/// <para>The layout ships one slot button and the frame; the client repeats the slot down the column for the cheats of
/// the current page. This does the same: the frame is drawn once, the slot template is repeated, and a click reports the
/// slot index so the window can run the matching action.</para>
/// </summary>
internal sealed class PracticeColumn : Control
{
    private readonly List<(HudLayout.Element Element, Bitmap Atlas)> _frame = new();
    private readonly List<(HudLayout.Element Element, Bitmap Atlas)> _icons = new();
    private readonly List<(HudLayout.Element Element, Bitmap Atlas)> _slot = new();
    private readonly string[] _labels;

    private double _scale = 1, _offsetX, _offsetY;
    private int _hovered = -1;
    private int _pressed = -1;

    /// <summary>How many slots the column offers, and where they start, both taken from the layout's own slot element.</summary>

    private static readonly string[] FirstPage = ["ResetCooldown", "ResetHP", "ResetPAR", "IncGold", "IncLevel", "LockLevel", "Teleport", "Revive", "PracticeToolSuicide", "TurretInv", "ToggleTurrets", "ToggleMinions", "IncGameClock", "IncGameClock600Seconds", "ResetGame", "WinTheGame"];
    private const int SlotCount = 16;

    public event Action<int>? SlotClicked;

    public PracticeColumn(HudLayout layout, HudAtlasLoader atlases, IReadOnlyList<string> labels)
    {

        _labels = labels.ToArray();
        IsHitTestVisible = true;

        foreach (var element in layout.Elements)
        {
            if (!element.HasPicture) continue;
            if (element.Name.EndsWith("CheatMenuFrame", StringComparison.OrdinalIgnoreCase))
                _frame.Add((element, atlases.Get(element.TexturePath)));          // keep the atlas with the element
            else if (element.Name.EndsWith("CheatMenuSlot_ButtonDefault", StringComparison.OrdinalIgnoreCase) ||
                     element.Name.EndsWith("CheatMenuSlot_ButtonHover", StringComparison.OrdinalIgnoreCase) ||
                     element.Name.EndsWith("CheatMenuSlot_ButtonClicked", StringComparison.OrdinalIgnoreCase))
                _slot.Add((element, atlases.Get(element.TexturePath)));
            else if (element.Name.EndsWith("CheatMenuNext_ButtonDefault", StringComparison.OrdinalIgnoreCase) ||
                     element.Name.EndsWith("CheatMenuPrev_ButtonDefault", StringComparison.OrdinalIgnoreCase))
                _frame.Add((element, atlases.Get(element.TexturePath)));
            else if (element.Name.EndsWith("_Icon", StringComparison.OrdinalIgnoreCase))
                _icons.Add((element, atlases.Get(element.TexturePath)));   // the cheat icons, UVs included in the layout
        }
        _frame.RemoveAll(f => f.Atlas is null);
        _slot.RemoveAll(s => s.Atlas is null);
        _icons.RemoveAll(icon => icon.Atlas is null);
    }

    private HudLayout.Element? _frameElement => _frame.Count > 0 ? _frame[0].Element : null;
    private HudLayout.Element? _slotDefault => _slot.FirstOrDefault(s => s.Element.Name.EndsWith("_ButtonDefault", StringComparison.OrdinalIgnoreCase)).Element;
    private HudLayout.Element? _slotHover => _slot.FirstOrDefault(s => s.Element.Name.EndsWith("_ButtonHover", StringComparison.OrdinalIgnoreCase)).Element;
    private HudLayout.Element? _slotClicked => _slot.FirstOrDefault(s => s.Element.Name.EndsWith("_ButtonClicked", StringComparison.OrdinalIgnoreCase)).Element;

    /// <summary>Where slot <paramref name="index"/> lands in reference space: the layout's slot plus the column pitch.</summary>
    private Rect SlotRect(int index)
    {
        if (_slotDefault is not { } slot) return default;
        double pitch = slot.Size.Y + 7;      // measured pitch of the client's column
        return new Rect(slot.Position.X, slot.Position.Y + index * pitch, slot.Size.X, slot.Size.Y);
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width, height = Bounds.Height;
        if (width < 200 || height < 150) return;

        _scale = height / 1200.0;
        _offsetX = 0;
        _offsetY = height - 1200 * _scale;

        foreach (var (element, atlas) in _frame)
            context.DrawImage(atlas, Crop(element, atlas), Map(element.Position, element.Size));

        for (int i = 0; i < SlotCount; i++)
        {
            var element = i == _pressed && _slotClicked is { } clicked ? clicked
                : i == _hovered && _slotHover is { } hover ? hover
                : _slotDefault;
            if (element is not { } slotElement) continue;
            var atlas = _slot.FirstOrDefault(s => ReferenceEquals(s.Element, slotElement)).Atlas;
            if (atlas is null) continue;
            var slot = SlotRect(i);
            var rect = Map(new System.Numerics.Vector2((float)slot.X, (float)slot.Y), new System.Numerics.Vector2(slotElement.Size.X, slotElement.Size.Y));
            context.DrawImage(atlas, Crop(slotElement, atlas), rect);
            var icon = _icons.FirstOrDefault(x => x.Element.Name.EndsWith("/" + FirstPage[i] + "_Icon", StringComparison.OrdinalIgnoreCase));
            if (icon.Atlas != null)
            {

                context.DrawImage(icon.Atlas!, Crop(icon.Element, icon.Atlas!), rect);
            }
        }
    }

    private Rect Map(System.Numerics.Vector2 position, System.Numerics.Vector2 size)
        => new(_offsetX + position.X * _scale, _offsetY + position.Y * _scale, size.X * _scale, size.Y * _scale);

    private static Rect Crop(HudLayout.Element element, Bitmap atlas)
    {
        var uv = element.Uv;
        if (uv.Z <= uv.X || uv.W <= uv.Y) return new Rect(0, 0, atlas.PixelSize.Width, atlas.PixelSize.Height);
        return new Rect(uv.X, uv.Y, uv.Z - uv.X, uv.W - uv.Y);
    }

    /// <summary>The atlas rectangle of a cheat icon. The icons are laid out five to a row from (216,321) in 51-pixel
    /// cells, in the order the client lists the cheats.</summary>
    private static Rect IconCell(int index)
    {
        const double originX = 216, originY = 321, cell = 51, step = 59;
        int column = index % 5, row = index / 5;
        return new Rect(originX + column * step, originY + row * step, cell, cell);
    }
    private int HitTest(Point point)
    {
        for (int i = 0; i < SlotCount; i++)
        {
            var slot = SlotRect(i);
            var rect = Map(new System.Numerics.Vector2((float)slot.X, (float)slot.Y), new System.Numerics.Vector2((float)slot.Width, (float)slot.Height));
            if (rect.Contains(point)) return i;
        }
        return -1;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        int hovered = HitTest(e.GetPosition(this));
        if (hovered == _hovered) return;
        _hovered = hovered;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        _hovered = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        int slot = HitTest(e.GetPosition(this));
        if (slot < 0) return;
        _pressed = slot;
        e.Handled = true;
        SlotClicked?.Invoke(slot);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_pressed < 0) return;
        _pressed = -1;
        InvalidateVisual();
    }
}