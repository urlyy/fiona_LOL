using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LocalLOLPracticeTool.Engine;

namespace LocalLOLPracticeTool.Views;

/// <summary>
/// The HUD drawn FROM the game's own layout document: every element at the rectangle Riot authored, with the picture
/// cut from the atlas and pixel rectangle the layout names, sorted by the layout's own layer order.
///
/// <para>Live state is applied by element name — the same names the client uses — so the health bar is the game's
/// health bar texture cropped to the current health, the ability icons sit in the slots the layout puts them in, and
/// the cooldown text lands on the element the layout reserves for it.</para>
/// </summary>
internal sealed class LayoutHud : Control
{
    public sealed record Snapshot(
        float Health, float MaxHealth, float Mana, float MaxMana,
        IReadOnlyList<float> CooldownLeft, IReadOnlyList<float> CooldownTotal,
        Point? ChampionScreen, bool DummyVisible, Point DummyScreen, float DummyHealth, float DummyMaxHealth,
        IReadOnlyList<Number> Numbers);

    public readonly record struct Number(Point Screen, float Age, float Amount, string Source);

    private HudLayout? _layout;
    private string? _portraitFrame;
    private readonly List<(HudLayout.Element Element, Bitmap? Atlas)> _ordered = new();
    private Bitmap?[] _icons = new Bitmap?[7];
    private Bitmap? _portrait;

    private Snapshot? _snapshot;
    private Rect _panel;
    private double _scale = 1, _offsetX, _offsetY;

    private static readonly IBrush BarBack = new SolidColorBrush(Color.FromArgb(220, 6, 14, 20));
    private static readonly IBrush HealthFill = new SolidColorBrush(Color.FromRgb(24, 200, 96));
    private static readonly IBrush ManaFill = new SolidColorBrush(Color.FromRgb(36, 110, 220));
    private static readonly IBrush CooldownMask = new SolidColorBrush(Color.FromArgb(170, 4, 8, 12));
    private static readonly IBrush Gold = new SolidColorBrush(Color.FromRgb(200, 170, 110));
    private static readonly IBrush Edge = new SolidColorBrush(Color.FromArgb(200, 150, 170, 190));
    private static readonly IBrush Text = Brushes.White;

    private static readonly string[] PanelLabels = ["重置假人", "重置冷却", "无限蓝", "假人无敌"];
    private const double PanelWidth = 128, PanelRow = 26, PanelTop = 18;

    public event Action<int>? PanelClicked;
    public bool InfiniteMana { get; set; }
    internal Geometry? TargetOutline { get; set; }
    private Pen? _enemyOutline;

    internal void LoadTargetOutline(byte[] globals, double renderScale, Action<string> log)
    {
        foreach (var obj in ReyEngine.Formats.Meta.SafeBinTree.Parse(globals).Objects.Values)
        {
            // MouseOverEffectData stores the HUD team's packed color in BGRA order.
            if (obj.ClassHash != 0xf290add3 ||
                obj.Properties.GetValueOrDefault(0x267a3ffbu) is not LeagueToolkit.Core.Meta.Properties.BinTreeColor enemy ||
                obj.Properties.GetValueOrDefault(0xed149690u) is not LeagueToolkit.Core.Meta.Properties.BinTreeI32 size ||
                size.Value <= 0) continue;
            var tint = enemy.Value;
            static byte Channel(float value) => (byte)Math.Clamp(MathF.Round(value * 255), 0, 255);
            var color = Color.FromArgb(Channel(tint.A), Channel(tint.B), Channel(tint.G), Channel(tint.R));
            _enemyOutline = new Pen(new SolidColorBrush(color), size.Value / renderScale);
            log($"target outline: MouseOverEffectData enemy {color}, {size.Value}px");
            return;
        }
    }
    public bool DummyInvulnerable { get; set; }

    public LayoutHud()
    {
        IsHitTestVisible = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Light);
    }

    public void SetLayout(HudLayout layout, HudAtlasLoader atlases)
    {
        _layout = layout;
        // the layout carries two portrait frames (PortraitFrame and PortraitFrame_Default); drawing both stacked them
        _portraitFrame = layout.Elements
            .Where(e => e.HasPicture && HasUsableUv(e) && e.Name.EndsWith("PortraitFrame_Default", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Layer).Select(e => e.Name).FirstOrDefault()
            ?? layout.Elements.Where(e => e.HasPicture && HasUsableUv(e) && e.Name.EndsWith("PortraitFrame", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Layer).Select(e => e.Name).FirstOrDefault();
        _ordered.Clear();
        foreach (var element in layout.Elements.Where(e => e.HasPicture && Drawable(e) && HasUsableUv(e)).OrderBy(e => e.Layer).ThenBy(e => e.Name, StringComparer.Ordinal))
            _ordered.Add((element, atlases.Get(element.TexturePath)));
    }

    /// <summary>The floating bars above a unit: the game's own champ-bar template out of lolfloatinginfobars, so the
    /// dummy's health bar is the art the client uses instead of a rectangle this program drew.</summary>
    private readonly List<(HudLayout.Element Element, Bitmap? Atlas)> _header = new();
    private HudLayout? _inventory;
    private readonly System.Diagnostics.Stopwatch _session = new();
    private Bitmap? _goldAtlas;
    public int GoldAmount { get; private set; } = 500;
    public void AddGold() => GoldAmount += 10000;
    public double FrameRate { get; set; }
    public void SetHeader(HudLayout layout, HudAtlasLoader atlases)
    {
        foreach (var e in layout.Elements.OrderBy(e => e.Layer))
            _header.Add((e, e.HasPicture ? atlases.Get(e.TexturePath) : null));
        _session.Start();
    }

    public void SetInventory(HudLayout layout, HudAtlasLoader atlases)
    {
        _inventory = layout;
        _goldAtlas = atlases.Get("assets/ux/lol/clarity_hudatlas.tex");
        foreach (var e in layout.Elements.OrderBy(e => e.Layer))
        {
            if (!e.HasPicture || !HasUsableUv(e)) continue;
            var name = e.Name.Split('/')[^1];
            if (name is "InventoryFrame" or "Recall_Border" ||
                name.StartsWith("InventoryItem") && (name.EndsWith("_Backdrop") || name.EndsWith("_Border")))
                _ordered.Add((e, atlases.Get(e.TexturePath)));
        }
    }

    private HudLayout? _unitLayout;
    private readonly List<(HudLayout.Element Element, Bitmap Atlas)> _floating = new();
    public void SetUnitLayout(HudLayout layout, HudAtlasLoader atlases)
    {
        _unitLayout = layout;
        foreach (var element in layout.Elements)
        {
            if (!element.Name.Contains("/ChampBars/") || !element.HasPicture) continue;
            if (element.Name.Split('/')[^1] is "ChampFHB_Border_Default" or "ChampHP_BarTextureGreen" or "ChampHP_BarTextureRed" or "ChampFHB_LevelBox_Default_Red" or "ChampPAR_BarTextureBlue" or "ChampFHB_LevelBox_Default_Self")
                if (HasUsableUv(element) && atlases.Get(element.TexturePath) is { } image) _floating.Add((element,image));

        }
    }

    public void SetArt(IReadOnlyList<Bitmap?> icons, Bitmap? portrait)
    {
        for (int i = 0; i < _icons.Length; i++) _icons[i] = i < icons.Count ? icons[i] : null;
        _portrait = portrait;
    }

    public void Push(Snapshot snapshot)
    {
        _snapshot = snapshot;
        InvalidateVisual();
    }

    /// <summary>World→screen pixels come from the window; the HUD only needs the finished point.</summary>
    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width, height = Bounds.Height;
        if (_layout is not { } layout || _snapshot is not { } hud || width < 200 || height < 150) return;
        if (TargetOutline is { } outline && _enemyOutline is { } pen) context.DrawGeometry(null, pen, outline);

        // The layout is authored against 1600x1200, but the client lays that 4:3 space out inside a 16:9 screen at a
        // scale of height/1440 (measured on the reference capture) and anchors it to the bottom. Using 1200 as the
        // divisor instead drew the whole bar a fifth too large and pushed it off the bottom edge.
        _scale = height / 1200.0;
        _offsetX = (width - layout.RefWidth * _scale) / 2;
        // the authored space runs past 1200 at the bottom (the bar panel ends at 1208), so anchor on that instead
        _offsetY = height - 1212 * _scale;

        foreach (var (element, atlas) in _ordered)
        {
            var destination = Map(element.Position, element.Size);
            if (element.Name.Contains("_FullPip"))
            {
                string name = element.Name.Split('/')[^1];
                string ability = name[..name.IndexOf('_')];
                if (FindByName(ability + "_PipRect") is not { } row) continue;
                int count = ability == "Ability3" ? 3 : 5;
                int index = name[^1] - '0';
                float step = element.Size.X + 2;
                float left = row.Position.X + (row.Size.X - ((count - 1) * step + element.Size.X)) / 2;
                destination = Map(new Vector2(left + index * step,row.Position.Y),element.Size);
            }
            if (element.Name.EndsWith("_BorderAvailable") || element.Name.EndsWith("_BorderUnavailable"))
            {
                bool ready = true;
                for (int i = 0; i < 4; i++)
                    if (element.Name.Contains($"/Ability{i}/")) ready = hud.CooldownLeft[i] <= 0;
                if (ready != element.Name.EndsWith("_BorderAvailable")) continue;
            }
            if (atlas is null) continue;
            if (element.Name.Contains("BarTexture")) continue;
            var source = Crop(element, atlas);
            if (source.Width <= 0 || source.Height <= 0) continue;

            // the icon slots get the champion's own icon instead of the layout's placeholder
            int slot = SlotOf(element.Name);
            if (slot >= 0 && slot < _icons.Length && _icons[slot] is { } icon)
            {
                context.DrawImage(icon, new Rect(0, 0, icon.PixelSize.Width, icon.PixelSize.Height), destination);
                continue;
            }
            context.DrawImage(atlas, source, destination);
        }

        // the portrait goes on last, clipped to the ring hole: the ring art has a translucent interior, so drawing the
        // portrait underneath let the map show through it
        DrawPortraitImage(context);
        DrawBars(context, hud);
        DrawCooldowns(context, hud);
        for (int i = 0; i < 6; i++)
        {
            string slot = i < 4 ? $"Ability{i}" : $"Summoner{i - 4}";
            if (FindByName(slot + "_HotKey") is not { } hotkey) continue;
            var label = Map(hotkey.Position,hotkey.Size);
            var center = new Point(label.X + label.Width * .32, label.Y + label.Height * .82);
            StyledText(context,hotkey,"QWERDF"[i].ToString(),center,12,Brushes.Gold,_scale * 1.48);
        }


        // the practice tool column is its own control now (the game frame + slot buttons); this box was a stand-in
        if (hud.ChampionScreen is { } head)
            DrawUnitBar(context, head, hud.Health, hud.MaxHealth, hud.Mana / hud.MaxMana, false);
        if (hud.DummyVisible)
            DrawUnitBar(context, hud.DummyScreen, hud.DummyHealth, hud.DummyMaxHealth, 0, true);
        foreach (var (e, atlas) in _header)
        {
            double headerScale = height / 1080.0;
            var rect = new Rect(width - (1600 - e.Position.X) * headerScale, e.Position.Y * headerScale, e.Size.X * headerScale, e.Size.Y * headerScale);
            if (atlas != null && HasUsableUv(e)) context.DrawImage(atlas, Crop(e, atlas), rect);
            var label = e.Name.Split('/')[^1] switch {
                "TB_Player_KDA_Text" => "0/0/0", "TB_TeamKills_T1Score" or "TB_TeamKills_T2Score" or "TB_Player_CS_Text" => "0",
                "LatencyText" => FrameRate > 0 ? $"{1000 / FrameRate:0}ms" : "—ms",
                "FPS" => $"FPS: {FrameRate:0}", "GameTime" => $"{(int)_session.Elapsed.TotalMinutes:00}:{_session.Elapsed.Seconds:00}", _ => null };
            if (label != null)
            {
                var ink = e.Name.EndsWith("T1Score") ? Brushes.DeepSkyBlue : e.Name.EndsWith("T2Score") ? Brushes.OrangeRed :
                    e.Name.EndsWith("CS_Text") ? Brushes.Khaki : Text;
                StyledText(context,e,label,rect.Center,14,ink,headerScale * 1.28);
            }
        }
        if (_inventory != null)
        foreach (var e in _inventory.Elements)
        {
            var rect = Map(e.Position,e.Size);
            var name = e.Name.Split('/')[^1];
            if (name == "Shop_GoldText")
            {
                if (_goldAtlas != null)
                {
                    var first = _inventory.Elements.FirstOrDefault(item => item.Name.EndsWith("/InventoryItem0_Backdrop"));
                    var last = _inventory.Elements.FirstOrDefault(item => item.Name.EndsWith("/InventoryItem2_Backdrop"));
                    if (first != null && last != null)
                    {
                        var left = Map(first.Position,first.Size).X;
                        var right = Map(last.Position,last.Size).Right;
                        double stripHeight = 36 * _scale;
                        var strip = new Rect(left,rect.Center.Y - stripHeight / 2,right-left,stripHeight);
                        context.DrawImage(_goldAtlas,new Rect(6,603,198,33),strip);
                    }
                }
                StyledText(context,e,GoldAmount.ToString(),rect.Center,20,new SolidColorBrush(Color.FromRgb(255,247,153)), _scale * 1.35);
            }
        }
        DrawNumbers(context, hud);

    }

    private Rect Map(Vector2 position, Vector2 size)
        => new(_offsetX + position.X * _scale, _offsetY + position.Y * _scale, size.X * _scale, size.Y * _scale);

    /// <summary>True when the element has a real atlas rectangle. A zero rectangle means "no picture in this state":
    /// falling back to the whole atlas draws a giant stretched sheet, which is exactly the junk that appeared before.</summary>
    private static bool HasUsableUv(HudLayout.Element element)
    {
        var uv = element.Uv;
        return element.FullTexture || uv.Z > uv.X && uv.W > uv.Y;
    }

    private static Rect Crop(HudLayout.Element element, Bitmap atlas)
    {
        var uv = element.Uv;
        return element.FullTexture ? new Rect(0,0,atlas.PixelSize.Width,atlas.PixelSize.Height) : new Rect(uv.X, uv.Y, uv.Z - uv.X, uv.W - uv.Y);
    }

    /// <summary>The border drawn over an ability slot (its empty frame), which must land on top of the slot backdrop but
    /// under the champion icon.</summary>
    private static bool IsSlotBorder(string name)
        => name.EndsWith("_FrameIcon", StringComparison.OrdinalIgnoreCase);

    /// <summary>Which elements make up the resting interface. Everything else (effect shells, pips, timers, glints, the
    /// level-up flash) needs live state this program does not drive yet, and drawing it blind looks broken.</summary>
    private bool Drawable(HudLayout.Element element)
    {
        string name = element.Name;
        if (IsSlotBorder(name) || name.EndsWith("_BorderAvailable") || name.EndsWith("_BorderUnavailable")) return true;
        if (name.Contains("_FullPip") && char.IsDigit(name[^1])) return name[^1] - '0' < (name.Contains("Ability3") ? 3 : 5);
        if (name.Contains("/LevelUp/", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Contains("_FX") || name.Contains("/Pips/") || name.Contains("Attention") || name.Contains("Glint")) return false;
        if (name.Contains("Overlay") || name.Contains("Oom") || name.Contains("EmptyPip") || name.Contains("FullPip")) return false;
        // Only shapes that belong to the resting interface. The layout also carries glow shells ("available" pulses,
        // frame highlights, cost backgrounds); drawing those over the icons is what made the slots look like gold blobs.
        if (name.Contains("PortraitFrame", StringComparison.OrdinalIgnoreCase))
            return _portraitFrame is not null && name.Equals(_portraitFrame, StringComparison.OrdinalIgnoreCase);
        return name.EndsWith("_IconLoc", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("HUDCenterFrame", StringComparison.OrdinalIgnoreCase)
               || name.Contains("BarTexture", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("_ButtonDefault", StringComparison.OrdinalIgnoreCase);
    }

    private static int SlotOf(string name)
    {
        if (name.EndsWith("/Passive_IconLoc", StringComparison.OrdinalIgnoreCase)) return 4;
        if (name.EndsWith("/Summoner0_IconLoc", StringComparison.OrdinalIgnoreCase)) return 5;
        if (name.EndsWith("/Summoner1_IconLoc", StringComparison.OrdinalIgnoreCase)) return 6;
        // the layout names the four ability icon slots Ability0..Ability3_IconLoc
        if (!name.EndsWith("/Ability", StringComparison.OrdinalIgnoreCase) && !name.Contains("/Ability", StringComparison.OrdinalIgnoreCase)) return -1;
        if (!name.EndsWith("_IconLoc", StringComparison.OrdinalIgnoreCase)) return -1;
        int at = name.IndexOf("/Ability", StringComparison.OrdinalIgnoreCase) + "/Ability".Length;
        if (at + 1 >= name.Length || !char.IsDigit(name[at])) return -1;
        return name[at] - '0';
    }

    // ================================================================ live values

    private void DrawBars(DrawingContext context, Snapshot hud)
    {
        var health = FindByName("PlayerHP_BarTextureGreen");
        var mana = FindByName("PlayerPar_BarTextureBlue");
        if (health is { } hp) DrawBar(context, hp, hud.Health / MathF.Max(1f, hud.MaxHealth), HealthFill);
        if (mana is { } mp) DrawBar(context, mp, hud.Mana / MathF.Max(1f, hud.MaxMana), ManaFill);

        if (health is { } healthRect)
            StyledText(context,FindByName("PlayerHP_ValueText") ?? healthRect,$"{hud.Health:0} / {hud.MaxHealth:0}",Map(healthRect.Position,healthRect.Size).Center,14,textScale: _scale * 1.4);
        if (mana is { } manaRect)
            StyledText(context,FindByName("PlayerPar_ValueText") ?? manaRect,$"{hud.Mana:0} / {hud.MaxMana:0}",Map(manaRect.Position,manaRect.Size).Center,14,textScale: _scale * 1.4);
    }

    private void DrawBar(DrawingContext context, HudLayout.Element element, float fraction, IBrush fill)
    {
        // the layout paints the bar with its own atlas strip; the live value clips that strip from the left, the way the
        // client fills it, and the colour below makes a partial bar read at a glance
        var destination = Map(element.Position, element.Size);
        fraction = Math.Clamp(fraction, 0f, 1f);
        if (fraction <= 0f) return;
        var atlas = _ordered.FirstOrDefault(x => x.Element == element).Atlas;
        if (atlas == null) return;
        using (context.PushClip(new Rect(destination.X, destination.Y, destination.Width * fraction, destination.Height)))
            context.DrawImage(atlas, Crop(element, atlas), destination);
    }

    private void DrawCooldowns(DrawingContext context, Snapshot hud)
    {
        for (int slot = 0; slot < 4; slot++)
        {
            if (slot >= hud.CooldownLeft.Count || hud.CooldownLeft[slot] <= 0.05f) continue;
            var icon = FindByName($"Ability{slot}_IconLoc");
            if (icon is not { } element) continue;
            var destination = Map(element.Position, element.Size);
            float fraction = hud.CooldownTotal[slot] <= 0f ? 1f : Math.Clamp(hud.CooldownLeft[slot] / hud.CooldownTotal[slot], 0f, 1f);
            context.DrawRectangle(CooldownMask, null, new Rect(destination.X, destination.Y + destination.Height * (1 - fraction), destination.Width, destination.Height * fraction));
            DrawText(context, hud.CooldownLeft[slot].ToString("0", CultureInfo.InvariantCulture), destination.Center, 20 * _scale / 0.75, 1, Text, centre: true);
        }
    }

    /// <summary>The champion portrait, drawn first so the gold ring art sits on top of its edge instead of the portrait
    /// covering the ring.</summary>
    private void DrawPortraitImage(DrawingContext context)
    {
        if (_portrait is null || _layout is null || _portraitFrame is null) return;
        HudLayout.Element? frame = null;
        foreach (var element in _layout.Elements)
            if (element.HasRect && element.Name.Equals(_portraitFrame, StringComparison.OrdinalIgnoreCase)) { frame = element; break; }
        if (frame is not { } portraitFrame) return;

        var destination = Map(portraitFrame.Position, portraitFrame.Size);
        // The underlay is concentric with the aperture; the asymmetric frame also includes the level badge.
        var underlay = FindByName("PortraitFrameUnderlay");
        var center = underlay is null ? destination.Center : Map(underlay.Position, underlay.Size).Center;
        double radius = 55 * _scale;
        var inner = new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2);
        using (context.PushGeometryClip(new EllipseGeometry(inner)))
            context.DrawImage(_portrait, new Rect(0, 0, _portrait.PixelSize.Width, _portrait.PixelSize.Height), inner);
        var atlas = _ordered.FirstOrDefault(x => x.Element == portraitFrame).Atlas;
        if (atlas != null)
            using (context.PushGeometryClip(new EllipseGeometry(inner.Inflate(_scale))))
                context.DrawImage(atlas, Crop(portraitFrame, atlas), destination);
        DrawText(context, PracticeRules.Level.ToString(), new Point(destination.Center.X + destination.Width * .19, destination.Center.Y + destination.Height * .32), 16 * _scale, 1, Text, centre: true);
    }

    private HudLayout.Element? FindByName(string fragment)
    {
        if (_layout is null) return null;
        foreach (var element in _layout.Elements)
            if (element.HasRect && element.Name.EndsWith("/" + fragment, StringComparison.OrdinalIgnoreCase)) return element;
        foreach (var element in _layout.Elements)
            if (element.HasRect && element.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return element;
        return null;
    }

    // ================================================================ practice panel, numbers, unit bar

    private void DrawPanel(DrawingContext context, double width)
    {
        _panel = new Rect(width - PanelWidth - 18, PanelTop, PanelWidth, PanelLabels.Length * PanelRow + 8);
        context.DrawRectangle(BarBack, new Pen(Edge, 1), _panel);
        for (int i = 0; i < PanelLabels.Length; i++)
        {
            bool on = i switch { 2 => InfiniteMana, 3 => DummyInvulnerable, _ => false };
            var row = new Rect(_panel.X + 4, _panel.Y + 4 + i * PanelRow, _panel.Width - 8, PanelRow);
            if (on) context.DrawRectangle(new SolidColorBrush(Color.FromArgb(90, 60, 140, 220)), null, row);
            DrawText(context, PanelLabels[i], new Point(row.X + 8, row.Y + 6), 12, 0.95);
            if (i >= 2) DrawText(context, on ? "开" : "关", new Point(row.Right - 24, row.Y + 6), 12, on ? 1 : 0.5);
        }
    }

    private void DrawNumbers(DrawingContext context, Snapshot hud)
    {
        foreach (var number in hud.Numbers)
        {
            double rise = Math.Min(46, number.Age * 44);
            double fade = Math.Clamp(1.25 - number.Age / 1.2, 0.1, 1.0);
            var (description, ink) = number.Source switch
            {
                "W" => (0x4a041a1fu, Color.FromRgb(0,176,240)),
                "R" => (0x6517e0b5u, Colors.White),
                _ => (0x37ffdafcu, Color.FromRgb(255,140,52))
            };
            var style = GameFonts.Get(description) ?? new GameFonts.Style(16,1,1);
            var at = number.Screen + new Point(-8, -rise);
            var text = number.Amount.ToString("0", CultureInfo.InvariantCulture);
            DrawText(context,text,at + new Point(style.ShadowX * _scale,style.ShadowY * _scale),style.Size * _scale,fade,Brushes.Black,true);
            DrawText(context,text,at,style.Size * _scale,fade,new SolidColorBrush(ink),true);
        }
    }

    private void DrawUnitBar(DrawingContext context, Point head, float health, float maxHealth, double manaFraction, bool enemy)
    {
        string healthTexture = enemy ? "/ChampHP_BarTextureRed" : "/ChampHP_BarTextureGreen";
        var hp = _floating.FirstOrDefault(x => x.Element.Name.EndsWith(healthTexture, StringComparison.Ordinal)).Element;
        if (hp == null) return;
        foreach (var (e, atlas) in _floating.OrderBy(x => x.Element.Layer))
        {
            if (e.Name.EndsWith(enemy ? "TextureGreen" : "TextureRed") ||
                e.Name.EndsWith(enemy ? "LevelBox_Default_Self" : "LevelBox_Default_Red")) continue;
            var pos = e.Position - hp.Position;
            var dest = new Rect(head.X + (pos.X - hp.Size.X / 2) * _scale, head.Y + pos.Y * _scale, e.Size.X * _scale, e.Size.Y * _scale);
            double fraction = e == hp ? health / maxHealth : e.Name.EndsWith("TextureBlue") ? manaFraction : 1;
            if (fraction <= 0) continue;
            var source = Crop(e, atlas);
            // The enemy health sprite is authored with PerPixelUvsX.
            if (e == hp && enemy)
                source = new Rect(source.X, source.Y, e.Size.X, source.Height);
            using (context.PushClip(new Rect(dest.X, dest.Y, dest.Width * Math.Clamp(fraction, 0, 1), dest.Height)))
                context.DrawImage(atlas, source, dest);

        }
        if (_unitLayout != null)
        foreach (var region in _unitLayout.Elements.Where(e => e.Name.Contains("/ChampBars/")))
        {
            var key = region.Name.Split('/')[^1];
            var offset = region.Position - hp.Position;
            var rect = new Rect(head.X + (offset.X - hp.Size.X / 2) * _scale, head.Y + offset.Y * _scale, region.Size.X * _scale, region.Size.Y * _scale);
            if (key == "ChampFHB_Text_Name") StyledText(context,region,enemy ? "训练假人" : "无双剑姬",rect.Center,14);
            if (key == "ChampFHB_Text_Level") StyledText(context,region,(enemy ? 1 : PracticeRules.Level).ToString(CultureInfo.InvariantCulture),rect.Center,12);
            if (key is not ("ChampHP_Tick" or "ChampHP_MicroTick")) continue;
            if (enemy && key == "ChampHP_Tick") continue;
            int interval = enemy ? 1000 : 100;
            for (int value = interval; value < health; value += interval)
            {
                if (!enemy && (value % 1000 == 0) != (key == "ChampHP_Tick")) continue;
                context.DrawRectangle(Brushes.Black,null,new Rect(head.X + hp.Size.X * _scale * (value / maxHealth - .5), rect.Y, rect.Width, rect.Height));
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetPosition(this);
        if (!_panel.Contains(point)) return;
        int row = (int)((point.Y - _panel.Y - 4) / PanelRow);
        if (row < 0 || row >= PanelLabels.Length) return;
        e.Handled = true;
        if (row == 2) InfiniteMana = !InfiniteMana;
        if (row == 3) DummyInvulnerable = !DummyInvulnerable;
        PanelClicked?.Invoke(row);
        InvalidateVisual();
    }

    private void StyledText(DrawingContext context, HudLayout.Element element, string text, Point center, double fallback, IBrush? ink = null, double? textScale = null)
    {
        var style = GameFonts.Get(element.FontDescription) ?? new GameFonts.Style(fallback,1,1);
        double size = style.Size * (textScale ?? _scale);
        if (style.ShadowX != 0 || style.ShadowY != 0)
            DrawText(context,text,center + new Point(style.ShadowX * _scale,style.ShadowY * _scale),size,1,Brushes.Black,true);
        DrawText(context,text,center,size,1,ink,true);
    }

    private void DrawText(DrawingContext context, string text, Point at, double size, double opacity,
        IBrush? brush = null, bool centre = false)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(GameFonts.Hud, FontStyle.Normal, FontWeight.Regular), size, brush ?? Text);
        var origin = centre ? new Point(at.X - formatted.Width / 2, at.Y - formatted.Height / 2) : at;
        double density = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        origin = new Point(Math.Round(origin.X * density) / density, Math.Round(origin.Y * density) / density);
        using (context.PushOpacity(opacity))
            context.DrawText(formatted, origin);
    }
}
