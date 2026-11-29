using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LocalLOLPracticeTool.Engine;
using LocalLOLPracticeTool.Rendering;
using LocalLOLPracticeTool.Views;
using ReyEngine.Core.Hashing;
using ReyEngine.Core.Wad;
using ReyEngine.Formats.Animation;
using ReyEngine.Formats.Materials;
using ReyEngine.Formats.Shaders;
using ReyEngine.Rendering;
using ReyEngine.Rendering.D3D11;

namespace LocalLOLPracticeTool;

/// <summary>
/// Fiona_LOL's only window. The program opens straight onto the stage: no editor, no project tree, no chrome — one
/// window, black until the Summoner's Rift floor is there, then the practice ground.
/// </summary>
public partial class PracticeWindow : Window
{
    /// <summary>Set by <c>Program</c> before the window is created: what this run was asked to do.</summary>
    internal static LaunchOptions Launch = new(null, 8, 0, null, false);

    /// <summary>Set by <c>--pack &lt;folder&gt;</c>: build a self-contained content pack there, then exit. The stage
    /// is loaded from the installed client first, because that is where the assets come from.</summary>
    internal static string? PackRoot;

    /// <summary>Set by <c>--source &lt;folder&gt;</c>: the installed client the packer reads from.</summary>
    internal static string? PackSource;

    private readonly PracticeSurface _surface = new();
    private readonly OrbitCamera _camera = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    /// <summary>The parsed <c>practice.json</c>: champion, skin, and which data folder to read.</summary>
    private PracticeConfig _config = new() { ConfigPath = "" };
    /// <summary>The game data folder being read: the bundled <c>content</c>, or an installed client.</summary>
    private GameContent? _content;
    /// <summary>--pack: every (wad, path) pair this run extracted, grouped by the source WAD's file path.</summary>
    private readonly Dictionary<string, HashSet<string>> _recordedReads = new(StringComparer.OrdinalIgnoreCase);
    private PracticeStageModel? _stage;
    private ChampionStage? _champion;
    private PracticeActor? _actor;
    private PracticeRules? _rules;
    private LayoutHud? _hud;
    private HudAtlasLoader? _hudAtlases;
    private HudLayout? _hudLayout;
    private PracticeColumn? _column;
    private Minimap? _minimap;
    private GameAudio? _audio;
    private ChampionVfx? _vfx;

    private HudAssets? _hudAssets;
    private Point? _cursor;
    private Cursor? _moveCursor;
    private Cursor? _enemyCursor;
    private Vector3 _dummyPoint;
    private PropInstanceData? _dummyInstance;
    private bool _dummySelected;
    private Rect _dummyScreenBounds;
    private Vector2 _dummySelection;
    private Geometry? _dummyOutline;
    private List<PreviewMaterial> _characterMaterials = new();
    private D3D11MapProps? _props;
    private ShaderCacheReader? _shaderCache;
    private ShaderPermutationIndex? _perms;
    private DispatcherTimer? _timer;
    private Image? _screen;
    private TextBlock? _status;
    private TextBlock? _hint;
    private int _rendered;
    private float _lastFrameTime;
    private string? _demoStep;
    /// <summary>Set by the demo when it wants the picture taken right now (a moment after a cast lands).</summary>
    /// <summary>When the headless demo asked for its picture, or 0. Held for a moment so the cast that was
    /// just issued is actually on screen.</summary>
    private float _shotAt;

    /// <summary>The practice stage's fixed point: open ground just south-west of the mid-lane river junction, the same
    /// spot the editor's own simulation measures (champion 7374, 7158 facing pi/4, dummy 500 units ahead).</summary>
    private static readonly Vector3 StagePoint = new(7374f, 54.34f, 7158f);

    /// <summary>Facing up the mid lane, the same yaw the editor's stage uses.</summary>
    private const float StageYaw = MathF.PI / 4f;

    public PracticeWindow()
    {
        InitializeComponent();
        _screen = this.FindControl<Image>("Screen");
        _status = this.FindControl<TextBlock>("Status");
        _hint = this.FindControl<TextBlock>("Hint");
        // the HUD sits over the 3D image inside the same grid
        _hud = new LayoutHud();
        _hud.PanelClicked += OnPanelClicked;
        if (this.FindControl<Grid>("GameLayer") is { } root) root.Children.Add(_hud);
        Opened += OnOpened;
        Closed += (_, _) => Shutdown();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, OnPointerWheelChanged, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, (_, e) => _cursor = e.GetPosition(this), RoutingStrategies.Tunnel);
        Focusable = true;
        // A Chinese IME turns every keystroke into Key.ImeProcessed before it reaches the window, which
        // silently killed Q/W/E/R. Turn the IME off here; KeyOf() below is the safety net for the same case.
        Avalonia.Input.InputMethod.SetIsInputMethodEnabled(this, false);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    // A Chinese (or Japanese/Korean) IME claims the keyboard for the window it is attached to and reports every
    // keystroke as Key.ImeProcessed — Q/W/E/R never arrive as letters. Avalonia's own switch and this Win32 call
    // together take the IME off the window entirely: this is a game window, nothing here takes text input.
    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr window, IntPtr context);

    private void DisableIme()
    {
        try
        {
            if (TryGetPlatformHandle()?.Handle is { } handle && handle != IntPtr.Zero)
                ImmAssociateContext(handle, IntPtr.Zero);
        }
        catch { /* no imm32 (or no handle yet): the Avalonia-level switch and KeyOf still cover us */ }
    }

    // ================================================================ startup

    private void OnOpened(object? sender, EventArgs e)
    {
        Focus();
        DisableIme();
        _ = LoadStageAsync();
    }

    private async Task LoadStageAsync()
    {
        try
        {
            if (!_surface.Renderer.Initialize(out string? deviceError))
            {
                Log("D3D11 device failed: " + (deviceError ?? "unknown"));
                SetStatus("D3D11 设备创建失败");
                FailAndClose(null);
                return;
            }
            Log("D3D11 device ready");

            _config = PracticeConfig.Load();
            string? game = PackRoot is { Length: > 0 }
                ? PackSource ?? _config.SourceGameDirectory
                : PracticeConfig.ResolveGameDirectory(_config);
            if (game is null)
            {
                SetStatus(PackRoot is { Length: > 0 }
                    ? "打包需要游戏安装：给 --pack 加 --source <LOL Game 目录>"
                    : "缺少游戏数据：先运行 --pack content --source <你的 LOL Game 目录>");
                Log("no game data: run --pack <league game folder>, or point practice.json \"game\" at an installed client");
                FailAndClose(null);
                return;
            }

            Log("hashes: loading"); SetStatus("正在读取哈希字典…");
            var hashes = await Task.Run(() => new HashSyncService().LoadLocal(_ => { }));
            if (hashes.IsEmpty) { SetStatus("没有哈希字典：先运行 --sync-hashes"); FailAndClose(null); return; }
            Log($"hashes: {hashes.WadCount} wad / {hashes.BinCount} bin");
            _content = GameContent.Open(game, hashes, line => Log(line));
            if (_content is null) { SetStatus("游戏数据目录里没有 DATA/FINAL"); FailAndClose(null); return; }
            Log($"content: {_content.FinalDirectory} ({(_content.IsBundled ? "bundled" : "installed client")})");
            // the packer records every chunk this run reads, so the pack holds exactly what the program uses
            if (PackRoot is { Length: > 0 }) AssetReader.Observer = RecordRead;

            Log("map: loading"); SetStatus("正在加载召唤师峡谷…");
            var stage = await Task.Run(() => PracticeStageModel.Load(game, hashes, line => Log(line)));
            if (stage is null) { SetStatus("Map11 加载失败"); FailAndClose(null); return; }
            _stage = stage;
            _surface.Renderer.SetBackdrop(stage.Backdrop);
            _surface.Renderer.SetBackdropFrame(stage.Frame);
            Log($"stage ready: {stage.Scene.GroupsDrawn} group(s) drawn, navgrid {(stage.Scene.HasNavGrid ? "yes" : "no")}");

            // ---- the character: an override project may supply the mesh and its texture; the game supplies the rest
            Log("character: loading");
            SetStatus("正在加载角色…");
            string championFolder = _config.Champion.ToLowerInvariant();
            int skinNumber = Math.Max(0, _config.Skin);
            string? projectRoot = _config.ProjectRoot;
            var champion = await Task.Run(() => ChampionStage.Load(game, projectRoot, hashes, line => Log(line), championFolder, skinNumber));
            if (champion is null) Log("character: not loaded — the stage stays empty");
            else
            {
                _champion = champion;
                _shaderCache = champion.Cache;
                _perms = champion.PermutationIndex;
                if (_shaderCache != null && Dx11SceneBuilder.LoadShadowShaders(_shaderCache) is { Length: 2 } shadows)
                    _surface.Renderer.SetShadowShaders(shadows[0], shadows[1]);
                champion.Commit(_surface.Renderer, "16.23");
                _characterMaterials = _surface.Renderer.Materials.ToList();
                Log($"character committed: {_characterMaterials.Count} material(s), {champion.Materials} slice(s), clips {string.Join("/", champion.Clips.Keys)}");
            }

            // ---- the practice dummy: Riot's own, 500 units up the lane, exactly where the editor stage puts it
            var forward = new Vector3(MathF.Sin(StageYaw), 0f, MathF.Cos(StageYaw));
            _dummyPoint = StagePoint + forward * 500f;
            var dummy = DummyLoader.Load(game, hashes, line => Log(line), out _dummySelection);
            if (dummy is not null && _shaderCache is not null)
            {
                var placement = Matrix4x4.CreateRotationY(StageYaw) * Matrix4x4.CreateTranslation(_dummyPoint);
                _props = new D3D11MapProps(_surface.Renderer, _shaderCache);
                var instances = DummyLoader.LoadTowers(game, hashes, stage.Scene.TowerPlacements).ToList();
                Log($"Map11 towers: {instances.Count} placements");
                _dummyInstance = PropInstanceData.Place(dummy, placement);
                instances.Add(_dummyInstance);
                _props.Load(new PropRenderSet(instances), PrepareDummy);
                Log($"dummy placed at {_dummyPoint}");
            }

            // the three-quarter view the game uses, framed on the champion (the viewport mirrors world X)
            _actor = new PracticeActor();
            _actor.Place(StagePoint, StageYaw);

            // ---- the rules: real cooldown/mana numbers from the champion bin, approximate damage
            _rules = new PracticeRules();
            string[] markSides = ["NW", "SE", "NE", "SW"];
            float dummyDiameter = 2 * _dummySelection.X;
            _rules.MarkStarted += () =>
            {
                var at = Matrix4x4.CreateTranslation(_dummyPoint);
                _vfx?.Spawn("Fiora_Base_R_ALL_Warning", at, boundObjectSize: dummyDiameter);
                _vfx?.Spawn("Fiora_Base_R_indicator_ring", at, held: true);
                foreach (var side in markSides)
                    _vfx?.Spawn($"Fiora_Base_R_Mark_{side}_FioraOnly", at, held: true, boundObjectSize: dummyDiameter);
            };
            _rules.VitalBroken += side =>
            {
                _vfx?.Stop($"Fiora_Base_R_Mark_{side}_FioraOnly");
                _vfx?.Spawn("Fiora_Base_R_hit_tar", Matrix4x4.CreateTranslation(_dummyPoint));
                _audio?.Play("Play_sfx_Fiora_FioraRHitSound_OnBuffActivate");
                Log($"R vital broken: {side}");
            };
            _rules.MarkEnded += () =>
            {
                foreach (var side in markSides) _vfx?.Stop($"Fiora_Base_R_Mark_{side}_FioraOnly");
                _vfx?.Stop("Fiora_Base_R_indicator_ring");
                _vfx?.Stop("Fiora_Base_R_ALL_Warning");
            };
            _rules.VitalExpired += side =>
                _vfx?.Spawn($"Fiora_Base_R_{side}_Timeout_FioraOnly", Matrix4x4.CreateTranslation(_dummyPoint), boundObjectSize: dummyDiameter);
            _rules.HealingStarted += () =>
            {
                _vfx?.Spawn("Fiora_Base_R_Heal_Zone", Matrix4x4.CreateTranslation(_dummyPoint), held: true);
                _audio?.Play("Play_sfx_Fiora_FioraRHeal_buffactivate");
                Log("R healing zone started");
            };
            _rules.HealPulse += position => _vfx?.Spawn("Fiora_Base_R_Heal_Tar", Matrix4x4.CreateTranslation(position));
            _rules.HealingEnded += () => _vfx?.Stop("Fiora_Base_R_Heal_Zone");
            if (_champion is not null)
            {
                foreach (var ability in _champion.Abilities)
                {
                    int slot = ability.Slot.ToUpperInvariant() switch { "Q" => 0, "W" => 1, "E" => 2, "R" => 3, _ => -1 };
                    if (slot < 0) continue;
                    _rules.SetSlot(slot, ability.Mana, ability.CastTimeSeconds, ability.CastRange);
                }
                Log($"rules: {string.Join("  ", Enumerable.Range(0, 4).Select(i => $"{_rules.Slots[i].Key} cd {_rules.Slots[i].Cooldown:0.#}s mana {_rules.Slots[i].Mana:0}"))}");
            }
            _actor.SwingStarted = () =>
            {
                _vfx?.Spawn("Fiora_Base_BA", Matrix4x4.CreateRotationY(_actor.Yaw) * Matrix4x4.CreateTranslation(_actor.Position));
                _audio?.Play("Play_sfx_Fiora_FioraBasicAttack_OnCast");
                CombatVoice("Play_vo_Fiora_FioraBasicAttack_cast3D", 0.18);
            };
            _actor.SwingLanded = () =>
            {
                _vfx?.Spawn("Fiora_Base_BA1_tar", Matrix4x4.CreateTranslation(_dummyPoint));
                _audio?.Play("Play_sfx_Fiora_FioraBasicAttack_OnHit");
                _rules.ApplyBasicAttack(_dummyPoint, _actor.Position, (float)_clock.Elapsed.TotalSeconds);
                Log($"damage: auto attack -> dummy {_rules.DummyHealth:0} / {PracticeRules.DummyMaxHealth:0}");
            };
            _camera.Target = Mirror(StagePoint);
            _camera.Yaw = MathF.PI;
            _camera.Pitch = 52f * MathF.PI / 180f;
            _camera.Distance = 1450f;
            _camera.Near = 5f;
            _camera.Far = 200000f;

            // the HUD artwork: Riot's own ability icons and the skin's square portrait
            // the client fonts, before any HUD text is measured
            GameFonts.Initialize(_content?.Read("UI.wad.client", "ux/fonts"), line => Log(line));
            if (_content?.Read("UI.wad.client", "ux/hud/globals") is { Length: > 0 } hudGlobals)
                _hud?.LoadTargetOutline(hudGlobals, RenderScaling, Log);
            _moveCursor = LoadGameCursor("hover_precise");
            _enemyCursor = LoadGameCursor("hover_enemy_precise");
            Cursor = _moveCursor ?? Cursor;
            _hudAssets = HudAssets.Load(game, _content, "fiora", hashes, line => Log(line));
            SetHudArt(_hudAssets);

            // the client own sounds and skill effects, loaded once the device and the stage are alive
            _audio = GameAudio.Initialize(game, hashes, line => Log(line));
            _vfx = ChampionVfx.Load(game, hashes, _surface.Renderer, _shaderCache!, line => Log(line), _content);
            if (_vfx != null) Log("effect systems: " + string.Join(", ", _vfx.Systems));

            // the HUD layout: the game own bin, so every element sits where Riot authored it
            _hudAtlases = new HudAtlasLoader(_content);
            try
            {
                if (_content?.Archive("UI.wad.client") is { } ui)
                {
                    ulong layoutHash = ReyEngine.Core.Hashing.HashAlgorithms.WadPath("clientstates/gameplay/ux/lol/playerframe/uibase");
                    if (ui.TryGetEntry(layoutHash, out var layoutEntry))
                    {
                        _hudLayout = HudLayout.Load(AssetReader.Read(ui, layoutEntry), hashes,
                            h => hashes.TryGetPath(h, out string atlasPath) ? atlasPath : null, line => Log(line));
                        if (_hudLayout is not null) _hud?.SetLayout(_hudLayout, _hudAtlases);

                        var headerHash = ReyEngine.Core.Hashing.HashAlgorithms.WadPath("clientstates/gameplay/ux/lol/lolgameheader/uibase");
                        if (ui.TryGetEntry(headerHash, out var headerEntry))
                        {
                            var header = HudLayout.Load(AssetReader.Read(ui, headerEntry), hashes, h => hashes.TryGetPath(h, out var path) ? path : null, Log);
                            if (header != null) _hud?.SetHeader(header, _hudAtlases);
                        }
                        var invHash = ReyEngine.Core.Hashing.HashAlgorithms.WadPath("clientstates/gameplay/ux/lol/playerinventory/uibase");
                        if (ui.TryGetEntry(invHash, out var invEntry))
                        {
                            var inventory = HudLayout.Load(AssetReader.Read(ui, invEntry), hashes,
                                h => hashes.TryGetPath(h, out var path) ? path : null, Log);
                            if (inventory != null) _hud?.SetInventory(inventory, _hudAtlases);
                        }
                        // the minimap: the game own frame layout plus the pre-generated map background
                        ulong minimapHash = ReyEngine.Core.Hashing.HashAlgorithms.WadPath("clientstates/gameplay/ux/lol/lolminimap/uibase");
                        if (ui.TryGetEntry(minimapHash, out var minimapEntry))
                        {
                            var minimapLayout = HudLayout.Load(AssetReader.Read(ui, minimapEntry), hashes,
                                h => hashes.TryGetPath(h, out string minimapAtlas) ? minimapAtlas : null, line => Log(line));
                            if (minimapLayout is not null)
                            {
                                _minimap = new Minimap();
                                _minimap.SetArt(minimapLayout, _hudAtlases, _hudAssets?.Portrait is { } portraitArt ? ToPictureBitmap(portraitArt) : null);
                                if (this.FindControl<Grid>("GameLayer") is { } minimapRoot) minimapRoot.Children.Add(_minimap);
                            }
                        }
                        // the practice tool column: the game own cheat menu frame and slot buttons
                        ulong columnHash = ReyEngine.Core.Hashing.HashAlgorithms.WadPath("clientstates/gameplay/ux/lol/practicetool/uibase");
                        if (ui.TryGetEntry(columnHash, out var columnEntry))
                        {
                            var columnLayout = HudLayout.Load(AssetReader.Read(ui, columnEntry), hashes,
                                h => hashes.TryGetPath(h, out string columnAtlas) ? columnAtlas : null, line => Log(line));
                            if (columnLayout is not null)
                            {
                                _column = new PracticeColumn(columnLayout, _hudAtlases, Array.Empty<string>());
                                _column.SlotClicked += OnCheatSlot;
                                if (this.FindControl<Grid>("GameLayer") is { } columnRoot) columnRoot.Children.Add(_column);
                            }
                        }
                        // the floating unit bars (the game own champ-bar template) for the dummy overhead bar
                        ulong unitHash = ReyEngine.Core.Hashing.HashAlgorithms.WadPath("clientstates/gameplay/ux/lol/lolfloatinginfobars/uibase");
                        if (ui.TryGetEntry(unitHash, out var unitEntry))
                        {
                            var unitLayout = HudLayout.Load(AssetReader.Read(ui, unitEntry), hashes,
                                h => hashes.TryGetPath(h, out string unitAtlas) ? unitAtlas : null, line => Log(line));
                            if (unitLayout is not null) _hud?.SetUnitLayout(unitLayout, _hudAtlases);
                        }
                    }
                    else Log("hud: playerframe/uibase is not in UI.wad.client");
                }
            }
            catch (Exception ex) { Log("hud layout: " + ex.Message); }

            if (_hint is not null) _hint.IsVisible = false;   // the game has no debug text line
            _lastFrameTime = (float)_clock.Elapsed.TotalSeconds;

            // --pack: the stage above is only loaded so every asset it needs is read and recorded. The pack
            // itself then copies exactly that set (plus the whole-file extras) into the output folder.
            if (PackRoot is { Length: > 0 } packDirectory)
            {
                bool ok = await Task.Run(() => ContentPacker.Run(packDirectory!, _content!, _vfx, _recordedReads, _config.ProjectRoot, line => Log(line)));
                Environment.ExitCode = ok ? 0 : 1;
                Program.EndHeadless(ok ? 0 : 1);
                return;
            }

            StartRenderLoop();
        }
        catch (Exception ex)
        {
            Log("LOAD FAILED: " + ex);
            FailAndClose(ex);
        }
    }

    /// <summary>
    /// Reports a fatal load error and then gets out of the way.
    ///
    /// <para>A window that sits on "加载失败" forever is worse than no window: a scripted run (or a double-click a
    /// day later) hangs on a program that is never going to draw anything. Headless runs close at once and set a
    /// non-zero exit code; an interactive double-click keeps the message up long enough to read, then closes.</para>
    /// </summary>
    private void FailAndClose(Exception? ex)
    {
        if (ex is not null) SetStatus("加载失败: " + ex.GetType().Name + "（详见 practice-run.log）");
        Environment.ExitCode = 1;
        bool headless = Launch.ShotPath is { Length: > 0 } || PackRoot is { Length: > 0 } || Launch.Demo;
        if (headless) { Program.EndHeadless(1); return; }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        timer.Tick += (_, _) => { timer.Stop(); Close(); };
        timer.Start();
    }

    /// <summary>Builds the dummy's own D3D11 scene: Riot's stand-in skinned pair over its mesh, with its own texture.</summary>
    private PreparedCharacterScene? PrepareDummy(PropMesh mesh)
    {
        if (mesh.SknBytes is null || _shaderCache is null) return null;
        return Dx11CharacterScene.Prepare(
            mesh.SknBytes,
            mesh.SkinBinBytes,
            _shaderCache,
            _perms,
            readAsset: _ => null,
            resolveBinName: _ => null,
            resolveWadPath: null,
            fallbackShader: "shaders/skinnedmesh/diffuse_alpha",
            decodedMesh: mesh.SknMesh);    }

    // ================================================================ config

    // ================================================================ the loop

    private void StartRenderLoop()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => RenderFrame();
        _timer.Start();
    }

    private void RenderFrame()
    {
        if (_screen is null) return;
        int width = (int)Math.Max(1, Bounds.Width);
        int height = (int)Math.Max(1, Bounds.Height);

        float now = (float)_clock.Elapsed.TotalSeconds;
        float dt = Math.Clamp(now - _lastFrameTime, 0f, 0.1f);
        if (_hud != null && now > _lastFrameTime) _hud.FrameRate += (1 / (now - _lastFrameTime) - _hud.FrameRate) * (1 - Math.Exp(-dt * 3));
        _lastFrameTime = now;

        UpdateActor(dt);
        if (_stage is not null) _surface.Renderer.SetBackdropFrame(_stage.Frame);
        _props?.Tick(now, playing: true, _camera.Position, float.MaxValue);

        var settings = new PreviewSettings
        {
            MirrorX = true,
            TransposeMatrices = true,
            Bloom = false,
            Shadows = true,
            CastAnimatedBackdropShadow = true,
            MapSunDirection = _stage?.Frame.DirectionToSun,
            AlphaBlend = true,
            DepthTest = true,
            CullBackFaces = true,
            ClearColor = new Vector4(0.039f, 0.051f, 0.075f, 1f),
            SuppliedView = _camera.View,
            SuppliedProjection = _camera.Projection((float)width / height),
            SuppliedCameraPosition = _camera.Position,
            TimeSeconds = now,
        };

        PoseCharacter(settings);

        if (_vfx is not null)
        {
            var camera = _camera.Position;
            _vfx.Tick(dt, new Vector3(-camera.X, camera.Y, camera.Z));
        }

        if (_surface.Render(width, height, settings))
        {
            _screen.Source = _surface.Bitmap;
            UpdateHud();
            if (_cursor is { } mouse && _moveCursor is not null)
            {
                Cursor = IsOverDummy(mouse) ? _enemyCursor ?? _moveCursor : _moveCursor;
            }
            if (_minimap is not null && _actor is not null) _minimap.SetChampion(_actor.Position);
            if (_rendered == 0)
            {
                this.FindControl<Grid>("GameLayer")!.IsVisible = true;
                this.FindControl<Image>("LoadingArt")!.IsVisible = false;
                SetStatus(null);
            }
            _rendered++;
            RunDemo();
            MaybeTakeShot();
        }
        else if (_surface.Error is { Length: > 0 } error) SetStatus(error);
    }

    /// <summary>Advances the champion and keeps the camera on it.</summary>
    private void UpdateActor(float dt)
    {
        if (_actor is null) return;
        var nav = _stage?.Scene.Nav;
        AdvanceRiposte(dt);
        _actor.Update(dt, nav, name => _champion?.Clip(name));
        _rules?.Update(dt, (float)_clock.Elapsed.TotalSeconds, _actor?.Position);
        // the camera follows the champion, easing so a step does not snap the view
        var target = Mirror(_actor.Position);
        _camera.Target = Vector3.Lerp(_camera.Target, target, 1f - MathF.Exp(-8f * dt));
    }

    /// <summary>The stopgap HUD until the real one: the numbers the rules layer is changing, in one line.</summary>
    private void UpdateHud()
    {
        if (_hint is null || _actor is null || _rules is null) return;
        // the bars and icons now carry the numbers, so this line is only the controls and the fight readout
        _hint.Text = $"dummy {_rules.DummyHealth:0} / {PracticeRules.DummyMaxHealth:0}   共 {_rules.TotalDamage:0} 伤害 / {_rules.HitCount} 次命中   "
                     + "右键 走/打   QWER 技能   S 停   滚轮 缩放   空格 回中   Esc 退出";

        // ---- and the drawn HUD: bars, icons, the dummy's health and the floating numbers
        if (_hud is null) return;
        // the HUD draws the game own bar textures; the panel state lives on the control
        var cooldownLeft = new float[4];
        var cooldownTotal = new float[4];
        var manaCost = new float[4];
        for (int i = 0; i < 4; i++)
        {
            cooldownLeft[i] = _rules.CooldownLeft(i);
            cooldownTotal[i] = _rules.Slots[i].Cooldown;
            manaCost[i] = _rules.Slots[i].Mana;
        }

        var dummyScreen = DummyBarAnchor();
        var numbers = new List<LayoutHud.Number>();
        float now = (float)_clock.Elapsed.TotalSeconds;
        foreach (var hit in _rules.Events)
        {
            if (Project(hit.At) is not { } at) continue;
            numbers.Add(new LayoutHud.Number(at, now - hit.Time, hit.Amount, hit.Source));
        }

        _hud.TargetOutline = _dummySelected || (_cursor is { } mouse && IsOverDummy(mouse))
            ? _dummyOutline ??= ProjectDummyOutline() : null;
        _hud.Push(new LayoutHud.Snapshot(
            _rules.Health, _rules.MaxHealth, _rules.Mana, _rules.MaxMana,
            cooldownLeft, cooldownTotal,
            Project(_actor.Position + Vector3.UnitY * 268f),
            dummyScreen is not null, dummyScreen ?? default,
            _rules.DummyHealth, PracticeRules.DummyMaxHealth,
            numbers));
    }

    /// <summary>The game's own pointer art, embedded in the executable (the client ships it as .tga, which the
    /// texture decoder does not read).</summary>
    private static Cursor? LoadGameCursor(string name)
    {
        try
        {
            var uri = new Uri($"avares://Fiona_LOL/Assets/Cursors/{name}.png");
            using Stream stream = AssetLoader.Open(uri);
            using var bitmap = new Bitmap(stream);
            var cursor = new Cursor(bitmap, new PixelPoint(1, 1));
            return cursor;
        }
        catch (Exception ex) { Log($"cursor: {name}: {ex.Message}"); return null; }
    }

    /// <summary>Records one chunk read for <c>--pack</c>. Keyed by the source WAD's own file path, so the packer
    /// writes one trimmed WAD per original.</summary>
    private void RecordRead(string wadPath, string assetPath)
    {
        lock (_recordedReads)
        {
            if (!_recordedReads.TryGetValue(wadPath, out var paths))
                _recordedReads[wadPath] = paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            paths.Add(assetPath.Replace('\\', '/'));
        }
    }

    /// <summary>Hands the HUD its champion art: the four ability icons and the skin's square portrait.</summary>
    private void SetHudArt(HudAssets assets)
    {
        var icons = new List<Bitmap?>();
        foreach (var picture in assets.AbilityIcons.Concat(assets.ExtraIcons))
            icons.Add(picture is null ? null : ToPictureBitmap(picture));
        _hud?.SetArt(icons, assets.Portrait is { } portrait ? ToPictureBitmap(portrait) : null);
    }

    private static Bitmap ToPictureBitmap(HudAssets.Picture picture)
    {
        var bitmap = new WriteableBitmap(new PixelSize(picture.Width, picture.Height), new Avalonia.Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        for (int y = 0; y < picture.Height; y++)
            System.Runtime.InteropServices.Marshal.Copy(picture.Rgba, y * picture.Width * 4, buffer.Address + y * buffer.RowBytes, picture.Width * 4);
        return bitmap;
    }
    /// <summary>World point to screen pixels with the frame's own matrices and the viewport's X mirror, or null when the
    /// point is behind the camera.</summary>
    private Point? Project(Vector3 world)
    {
        double width = Math.Max(1, Bounds.Width), height = Math.Max(1, Bounds.Height);
        var viewProjection = _camera.View * _camera.Projection((float)(width / height));
        var clip = Vector4.Transform(new Vector4(-world.X, world.Y, world.Z, 1f), viewProjection);
        if (clip.W <= 0.0001f) return null;
        float ndcX = clip.X / clip.W, ndcY = clip.Y / clip.W;
        return new Point((ndcX * 0.5f + 0.5f) * width, (1f - (ndcY * 0.5f + 0.5f)) * height);
    }

    private const string SwordGlow = "Fiora_Base_E_Sword_Glow";
    private bool _swordGlowPlaying;
    private int _weaponSlot = -1;
    private Matrix4x4 _socketBind;
    private string? _renderedClip;
    private int _renderedSwing;
    private ChampionPoseMixer? _poseMixer;
    private float? _visualYaw;
    private double _lastPoseTime;
    private double _blendStart, _blendDuration;

    /// <summary>Poses the character from the actor's state: its clip, its time, its place and its facing.</summary>
    private void PoseCharacter(PreviewSettings settings)
    {
        if (_champion is null || _actor is null) return;
        var clip = _champion.Clip(_actor.Clip) ?? _champion.Idle;
        float sampleTime = _actor.SampleTime(clip);
        // Locomotion and idle remain active for arbitrarily long orders. Sample the
        // authored loop, including when a missing clip resolves to the idle fallback.
        if (clip is { Duration: > 0f } && (_actor.Clip is "idle" or "idle3" or "run" or "runfast" || ReferenceEquals(clip, _champion.Idle)))
            sampleTime %= clip.Duration;
        _poseMixer ??= new ChampionPoseMixer(_champion.Skeleton, _champion.TuckIdleHand);
        double now = _clock.Elapsed.TotalSeconds;
        if (_renderedClip != _actor.Clip || _renderedSwing != _actor.SwingSequence)
        {
            // Fiora skin0's blend table specifies Attack1/2 -> raw idle at .4s
            // and Spell1 -> attack or idle at .1s. Run/attack orders take effect immediately.
            _blendDuration = (_renderedClip, _actor.Clip) switch
            {
                ("attack1" or "attack2", "idle" or "idle3") => 0.4,
                ("spell1", "attack1" or "attack2" or "idle" or "idle3") => 0.1,
                // This preview changes an order on a single frame. Ease into the wind-up
                // within its first three frames while the attack timer starts immediately.
                (_, "attack1" or "attack2") or ("attack1" or "attack2", "run" or "runfast") => 0.1,
                _ => 0
            };
            _blendStart = now;
            _poseMixer.BeginTransition();
            _renderedSwing = _actor.SwingSequence;
            _renderedClip = _actor.Clip;
        }
        float blend = _blendDuration > 0 ? (float)Math.Clamp((now - _blendStart) / _blendDuration, 0, 1) : 1f;
        // Ease only the fitted elbow when entering/leaving idle, even when the body cuts immediately.
        var elbowBlend = (float)Math.Clamp((now - _blendStart) / 0.10, 0, 1);
        var pose = _poseMixer.Sample(clip, sampleTime, blend, _actor.Clip is "idle" or "idle3", elbowBlend);
        float yaw = _actor.Yaw;
        if (_visualYaw is { } previous && _actor.Clip is "attack1" or "attack2" or "run" or "runfast")
        {
            float angle = MathF.IEEERemainder(yaw - previous, MathF.Tau);
            float maxTurn = 8f * MathF.PI * (float)Math.Clamp(now - _lastPoseTime, 0, 0.1);
            yaw = previous + Math.Clamp(angle, -maxTurn, maxTurn);
        }
        _visualYaw = yaw;
        _lastPoseTime = now;
        settings.BonePalette = pose;
        settings.World = Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateTranslation(_actor.Position);
        UpdateSwordGlow(pose, settings.World, (float)now);
    }

    private void UpdateSwordGlow(Matrix4x4[] pose, Matrix4x4 world, float now)
    {
        if (_vfx is null || _champion is null) return;
        if (_rules?.HasEmpoweredAttack(now) != true)
        {
            if (_swordGlowPlaying) _vfx.Stop(SwordGlow);
            _swordGlowPlaying = false;
            return;
        }

        if (_weaponSlot == -1)
        {
            var skeleton = _champion.Skeleton;
            var socket = skeleton.Joints.FirstOrDefault(j => j.Name.Equals("BUFFBONE_GLB_WEAPON_1", StringComparison.OrdinalIgnoreCase));
            _weaponSlot = -2;
            if (socket is not null && Matrix4x4.Invert(socket.InverseBindTransform, out _socketBind))
                for (int i = 0; i < skeleton.Influences.Count; i++)
                    if (skeleton.Influences[i] == socket.ParentId) { _weaponSlot = i; break; }
        }
        if ((uint)_weaponSlot >= (uint)pose.Length) return;
        // The socket is a fixed child of Weapon, whose blended palette drives the blade mesh.
        // Its +Y points down the blade, where the sheen emitters have an authored +60 offset.
        var frame = _socketBind * pose[_weaponSlot] * world;
        if (_swordGlowPlaying) _vfx.SetAttachmentTransform(SwordGlow, frame);
        else _swordGlowPlaying = _vfx.Spawn(SwordGlow, frame, held: true);
    }

    /// <summary>The viewport draws the world mirrored in X, so anything compared against camera space has to be too.</summary>
    private static Vector3 Mirror(Vector3 world) => new(-world.X, world.Y, world.Z);

    /// <summary>The practice panel: rows 0..3 are reset dummy, reset cooldowns, infinite mana, invulnerable dummy.</summary>
    /// <summary>A click on the practice tool column. The first four slots are the actions this training ground runs; the
    /// rest are the client's other cheats, which this program does not drive yet.</summary>
    private void OnCheatSlot(int slot)
    {
        switch (slot)
        {
            case 0: _rules.ResetDummy(); Log("practice tool: dummy reset"); break;
            case 1: OnPanelClicked(1); break;
            case 2: OnPanelClicked(2); break;
            case 3: _hud?.AddGold(); break;
        }
        Log($"practice tool: slot {slot}");
    }
    private void OnPanelClicked(int row)
    {
        if (_rules is null) return;
        switch (row)
        {
            case 0: _rules.ResetDummy(); Log("panel: dummy reset"); break;
            case 1: _rules.ResetCooldowns(); Log("panel: cooldowns reset"); break;
            case 2: _rules.InfiniteMana = _hud?.InfiniteMana ?? false; Log($"panel: infinite mana {_rules.InfiniteMana}"); break;
            case 3: _rules.DummyInvulnerable = _hud?.DummyInvulnerable ?? false; Log($"panel: dummy invulnerable {_rules.DummyInvulnerable}"); break;
        }
    }

    // ================================================================ input

    private Point? DummyBarAnchor()
    {
        _dummyOutline = null;
        _dummyScreenBounds = default;
        if (_dummyInstance is not { } dummy || _props?.PosedPositions(dummy.Mesh) is not { } vertices)
            return null;
        var center = Project(_dummyPoint);
        if (center == null) return null;
        var transform = dummy.Transform * Matrix4x4.CreateScale(-1, 1, 1) * _camera.View
            * _camera.Projection((float)(Bounds.Width / Bounds.Height));
        double top = double.PositiveInfinity, bottom = double.NegativeInfinity;
        double left = double.PositiveInfinity, right = double.NegativeInfinity;
        for (int i = 0; i + 2 < vertices.Length; i += 3)
        {
            var clip = Vector4.Transform(new Vector4(vertices[i], vertices[i + 1], vertices[i + 2], 1), transform);
            if (clip.W <= 0) continue;
            var x = (clip.X / clip.W + 1) * Bounds.Width / 2;
            var y = (1 - clip.Y / clip.W) * Bounds.Height / 2;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        if (!double.IsFinite(top)) return null;
        _dummyScreenBounds = new Rect(left, top, right - left, bottom - top);
        return new Point(center.Value.X, top - 18 * Bounds.Height / 1080);
    }

    private bool IsOverDummy(Point point)
    {
        if (_dummyInstance == null) return false;
        if (_dummySelection.X > 0 && _dummySelection.Y > 0 &&
            ViewRay(point) is { } ray && Math.Abs(ray.Direction.Y) > 1e-5f)
        {
            // Clip the pick ray to the cylinder's vertical span, then test its closest point in X/Z.
            Vector3 offset = Mirror(ray.Origin) - _dummyPoint;
            Vector3 direction = Mirror(ray.Direction);
            float a = -offset.Y / direction.Y, b = (_dummySelection.Y - offset.Y) / direction.Y;
            float start = Math.Max(0, Math.Min(a, b)), end = Math.Max(a, b);
            if (end >= start)
            {
                Vector2 xy = new(offset.X, offset.Z), step = new(direction.X, direction.Z);
                float t = Math.Clamp(-Vector2.Dot(xy, step) / Math.Max(1e-10f, step.LengthSquared()), start, end);
                if ((xy + t * step).LengthSquared() <= _dummySelection.X * _dummySelection.X) return true;
            }
        }
        return _dummyScreenBounds.Contains(point) && (_dummyOutline ??= ProjectDummyOutline())?.FillContains(point) == true;
    }

    private Geometry? ProjectDummyOutline()
    {
        if (_dummyInstance is not { } dummy || _props?.PosedPositions(dummy.Mesh) is not { } vertices) return null;
        var projection = _camera.View * _camera.Projection((float)(Bounds.Width / Math.Max(Bounds.Height, 1)));
        return TargetOutline.Project(dummy, vertices, projection, Bounds.Size);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_actor is null) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsRightButtonPressed && !point.Properties.IsLeftButtonPressed) return;
        if (GroundAt(point.Position) is not { } ground) return;
        _dummySelected = IsOverDummy(point.Position);
        if (!point.Properties.IsRightButtonPressed) return;
        e.Handled = true;
        var nav = _stage?.Scene.Nav;

        // a right click on the dummy is an attack; anywhere else is a walk order
        if (_dummySelected)
        {
            _actor.Attack(nav, _dummyPoint);
            AcknowledgeOrder("Play_vo_Fiora_Attack2DGeneral");
            Log("order: attack the dummy");
        }
        else
        {
            int legs = _actor.MoveTo(nav, ground);
            _vfx?.Stop("Cursor_Moveto");
            _vfx?.Spawn("Cursor_Moveto", Matrix4x4.CreateTranslation(ground + Vector3.UnitY * 2f));
            if (legs > 0) AcknowledgeOrder("Play_vo_Fiora_Move2DStandard");
            Log($"order: move to ({ground.X:0}, {ground.Z:0}), {legs} leg(s)");
        }
    }

    private double _nextOrderVoice;
    private double _nextCombatVoice;
    private double _nextVoice;

    // The bank supplies the recordings. These intervals are local practice-mode tuning.
    private void AcknowledgeOrder(string name)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now < _nextVoice || now < _nextOrderVoice) return;
        if (_audio?.PlayVoice(name) != true) return;
        _nextOrderVoice = now + Random.Shared.Next(14, 23);
        _nextVoice = now + 5;
    }

    private void CombatVoice(string name, double chance)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (now < _nextVoice || now < _nextCombatVoice || Random.Shared.NextDouble() >= chance) return;
        if (_audio?.PlayVoice(name) != true) return;
        _nextCombatVoice = now + Random.Shared.Next(9, 15);
        _nextVoice = now + 4;
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        e.Handled = true;
        // 220 lets you get right up on the champion (the near plane tracks the distance, so nothing clips);
        // the step shrinks with the distance so the last few notches are not one big jump.
        _camera.Distance = Math.Clamp(_camera.Distance - (float)e.Delta.Y * MathF.Max(28f, _camera.Distance * 0.12f), 220f, 3600f);
    }

    private WindowState _beforeFullScreen = WindowState.Normal;

    /// <summary>
    /// The key that was actually pressed.
    /// <para>With an East Asian IME active, Avalonia reports every keystroke as <see cref="Key.ImeProcessed"/> and
    /// the letter never arrives — the physical key is then the only reliable answer.</para>
    /// </summary>
    private static Key KeyOf(KeyEventArgs e)
    {
        if (e.Key != Key.ImeProcessed) return e.Key;
        return e.PhysicalKey switch
        {
            PhysicalKey.Q => Key.Q,
            PhysicalKey.W => Key.W,
            PhysicalKey.E => Key.E,
            PhysicalKey.R => Key.R,
            PhysicalKey.S => Key.S,
            PhysicalKey.F1 => Key.F1,
            PhysicalKey.F2 => Key.F2,
            PhysicalKey.F3 => Key.F3,
            PhysicalKey.F4 => Key.F4,
            PhysicalKey.F11 => Key.F11,
            PhysicalKey.Space => Key.Space,
            PhysicalKey.Enter => Key.Enter,
            PhysicalKey.Escape => Key.Escape,
            _ => e.Key,
        };
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        Key key = KeyOf(e);
        if (key == Key.F11 || (key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Alt)))
        {
            if (WindowState == WindowState.FullScreen) WindowState = _beforeFullScreen;
            else { _beforeFullScreen = WindowState; WindowState = WindowState.FullScreen; }
            e.Handled = true;
            return;
        }
        if (key == Key.Escape)
        {
            if (WindowState == WindowState.FullScreen) WindowState = _beforeFullScreen;
            else Close();
            e.Handled = true;
            return;
        }
        if (_actor is null) return;
        switch (key)
        {
            case Key.Q: Cast(0, "spell1"); break;
            case Key.W: Cast(1, "spell2_in"); break;
            case Key.E: Cast(2, null); break;
            case Key.R: Cast(3, null); break;
            case Key.S:
                _actor.Stop();
                Log("order: stop");
                e.Handled = true;
                break;
            case Key.Space:
                _camera.Target = Mirror(_actor.Position);
                e.Handled = true;
                break;
            // the practice panel, on the function keys the way the game puts its practice tool on keys
            case Key.F1: _rules?.ResetDummy(); Log("key F1: dummy reset"); break;
            case Key.F2: _rules?.ResetCooldowns(); Log("key F2: cooldowns reset"); break;
            case Key.F3:
                if (_rules is not null && _hud is not null) { _rules.InfiniteMana = !_rules.InfiniteMana; _hud.InfiniteMana = _rules.InfiniteMana; }
                Log($"key F3: infinite mana {_rules?.InfiniteMana}");
                break;
            case Key.F4:
                if (_rules is not null && _hud is not null) { _rules.DummyInvulnerable = !_rules.DummyInvulnerable; _hud.DummyInvulnerable = _rules.DummyInvulnerable; }
                Log($"key F4: dummy invulnerable {_rules?.DummyInvulnerable}");
                break;
        }
    }

    /// <summary>A key cast: the rules charge mana and start the cooldown, then the clip plays. A slot that is not ready
    /// says so and does nothing — the practice tool's job is to show the real gate, not to hide it.</summary>
    private void Cast(int slot, string? clip, Vector3? target = null)
    {
        if (_actor is null || _rules is null) return;
        var animation = clip is null ? null : _champion?.Clips.GetValueOrDefault(clip);
        if (!_rules.IsReady(slot))
        {
            Log($"cast {_rules.Slots[slot].Key}: not ready (cooldown {_rules.CooldownLeft(slot):0.0}s, mana {_rules.Mana:0}/{_rules.ManaCost(slot):0})");
            return;
        }
        Vector3 aim = target ?? (_cursor is { } cursor && GroundAt(cursor) is { } ground ? ground : _dummyPoint);
        Vector3 delta = _dummyPoint - _actor.Position;
        delta.Y = 0;
        if (slot == 3 && (_dummyInstance is null || delta.Length() > _rules.Slots[slot].Range ||
            (target is null ? _cursor is not { } mouse || !IsOverDummy(mouse) : target.Value != _dummyPoint))) return;
        if ((_actor.IsLunging || _actor.IsParrying) && slot is 0 or 1) return;
        Vector2 direction = new(aim.X - _actor.Position.X, aim.Z - _actor.Position.Z);
        bool hit = Vector2.Distance(new(_actor.Position.X, _actor.Position.Z), new(_dummyPoint.X, _dummyPoint.Z)) <= _actor.AttackRange;
        if (slot == 1)
            direction = direction.LengthSquared() > 0 ? Vector2.Normalize(direction) :
                new Vector2(MathF.Sin(_actor.Yaw), MathF.Cos(_actor.Yaw));
        _rules.Cast(slot);
        if (slot == 2 && _swordGlowPlaying)
        {
            _vfx?.Stop(SwordGlow);
            _swordGlowPlaying = false;
        }
        if (slot == 0)
        {
            float duration = animation?.Duration ?? 0.43f;
            _actor.Lunge(_stage?.Scene.Nav, aim, _rules.Slots[slot].Range, duration, OnLungeLanded);
        }
        else if (slot == 1)
        {
            _actor.BeginParry(direction, () =>
            {
                _audio?.Play("Play_sfx_Fiora_FioraWMissile_OnMissileLaunch");
                _riposteMissile = new RiposteMissile(_actor.Position, direction);
                _vfx?.Spawn(RiposteEffect, _riposteMissile.Transform, held: true);
            });
        }
        else _rules.ApplySpell(slot, _dummyPoint, _actor.Position, hit, (float)_clock.Elapsed.TotalSeconds);
        if (slot != 1 && clip is not null && animation is not null) _actor.PlayOneShot(clip, animation.Duration);

        // the client own sound and effect for this slot
        string key = _rules.Slots[slot].Key;
        if (key == "W") CombatVoice("Play_vo_Fiora_FioraW_cast3D", 0.5);
        if (key == "R") CombatVoice("Play_vo_Fiora_FioraR_cast3D", 1);
        _audio?.Play(key switch
        {
            "Q" => "Play_sfx_Fiora_FioraQ_OnCast",
            "W" => "Play_sfx_Fiora_FioraW_OnCast",
            "E" => "Play_sfx_Fiora_FioraE_OnCast",
            "R" => "Play_sfx_Fiora_FioraRMark_OnBuffActivate",
            _ => "",
        });
        if (_vfx is not null && _actor is not null)
        {
            var placement = Matrix4x4.CreateRotationY(_actor.Yaw) * Matrix4x4.CreateTranslation(key == "R" ? _dummyPoint : _actor.Position);

            foreach (string system in key switch
            {
                "Q" => new[] { "Fiora_Base_Q_Slash_cas", "Fiora_Base_Q_Dash_Trail_ground" },
                "W" => new[] { "Fiora_Base_W_Cas", "Fiora_Base_W_Telegraph" },

                _ => Array.Empty<string>(),
            })
                _vfx.Spawn(system, placement);
        }
        Log($"cast {_rules.Slots[slot].Key}: {clip} ({animation?.Duration ?? 0:0.00} s), mana {_rules.Mana:0}, "
            + $"cooldown {_rules.CooldownLeft(slot):0.0}s, dummy {_rules.DummyHealth:0}");
    }

    private const string RiposteEffect = "Fiora_Base_W_Slow_Mis";
    private RiposteMissile? _riposteMissile;

    private void AdvanceRiposte(float dt)
    {
        if (_riposteMissile is not { } missile || _actor is null || _rules is null) return;
        bool hit = missile.Advance(dt, _dummyPoint);
        _vfx?.SetAttachmentTransform(RiposteEffect, missile.Transform);
        if (hit && _dummyInstance is not null)
        {
            _rules.ApplySpell(1, _dummyPoint, _actor.Position, true, (float)_clock.Elapsed.TotalSeconds);
            _vfx?.Spawn("Fiora_Base_W_hit_tar", Matrix4x4.CreateTranslation(_dummyPoint));
            _audio?.Play("Play_sfx_Fiora_FioraWSlow_hit");
        }
        if (missile.Finished)
        {
            _vfx?.Stop(RiposteEffect);
            _riposteMissile = null;
        }
    }

    private void OnLungeLanded()
    {
        if (_actor is null || _rules is null) return;
        float distance = Vector2.Distance(new(_actor.Position.X, _actor.Position.Z), new(_dummyPoint.X, _dummyPoint.Z));
        bool hit = distance <= _actor.AttackRange;
        _rules.ApplySpell(0, _dummyPoint, _actor.Position, hit, (float)_clock.Elapsed.TotalSeconds);
        if (!hit) return;
        CombatVoice("Play_vo_Fiora_Spell3DQHit", 0.4);
        _audio?.Play("Play_sfx_Fiora_FioraQAttack_OnBuffCast");
        _vfx?.Spawn("Fiora_Base_Q_hit_tar", Matrix4x4.CreateTranslation(_dummyPoint));
    }

    /// <summary>The ground point under a screen point, through the same matrices the frame was drawn with.
    /// The world is drawn mirrored in X, so the point is mirrored back into authored space here.</summary>
    private (Vector3 Origin, Vector3 Direction)? ViewRay(Point screen)
    {
        int width = (int)Math.Max(1, Bounds.Width);
        int height = (int)Math.Max(1, Bounds.Height);

        var view = _camera.View;
        var projection = _camera.Projection((float)width / height);
        if (!Matrix4x4.Invert(view * projection, out var inverse)) return null;

        float ndcX = (float)(2.0 * screen.X / width - 1.0);
        float ndcY = (float)(1.0 - 2.0 * screen.Y / height);
        var near = Vector4.Transform(new Vector4(ndcX, ndcY, 0f, 1f), inverse);
        var far = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), inverse);
        if (MathF.Abs(near.W) < 1e-6f || MathF.Abs(far.W) < 1e-6f) return null;

        var origin = new Vector3(near.X / near.W, near.Y / near.W, near.Z / near.W);
        var end = new Vector3(far.X / far.W, far.Y / far.W, far.Z / far.W);
        return (origin, end - origin);
    }

    private Vector3? GroundAt(Point screen)
    {
        if (ViewRay(screen) is not { } ray) return null;
        var (origin, direction) = ray;
        if (MathF.Abs(direction.Y) < 1e-5f) return null;

        // the ground under the cursor: start at the champion's height and refine against the navgrid
        float groundHeight = _actor?.Position.Y ?? 0f;
        Vector3 hit = default;
        var nav = _stage?.Scene.Nav;
        for (int i = 0; i < 5; i++)
        {
            float t = (groundHeight - origin.Y) / direction.Y;
            if (t <= 0f) return null;
            hit = origin + direction * t;
            if (nav is null) break;
            float ground = ReyEngine.Formats.MapGeo.NavGridPath.GroundHeight(nav, Mirror(hit));
            if (MathF.Abs(ground - groundHeight) < 0.5f) { groundHeight = ground; break; }
            groundHeight = ground;
        }
        return new Vector3(-hit.X, groundHeight, hit.Z);   // un-mirror into authored space
    }

    // ================================================================ demo (headless check of the game layer)

    /// <summary>With <c>--demo</c>, the program drives itself: walk away from the dummy, then order an attack on it.
    /// It exists so the movement/order code can be verified without a hand on the mouse.</summary>
    private void RunDemo()
    {
        if (!Launch.Demo || _actor is null) return;
        float now = (float)_clock.Elapsed.TotalSeconds;
        if (_demoStep is null && now > 2f)
        {
            _demoStep = "move";
            var nav = _stage?.Scene.Nav;
            var target = _actor.Position + new Vector3(-420f, 0f, 260f);
            int legs = _actor.MoveTo(nav, target);
            Log($"demo: move order to ({target.X:0}, {target.Z:0}), {legs} leg(s)");
        }
        else if (_demoStep == "move" && now > 6f)
        {
            _demoStep = "attack";
            bool inRange = _actor.Attack(_stage?.Scene.Nav, _dummyPoint);
            Log($"demo: attack order (in range: {inRange}), champion at ({_actor.Position.X:0}, {_actor.Position.Z:0}), clip {_actor.Clip}");
        }
        else if (_demoStep == "attack" && now > 11f)
        {
            _demoStep = "cast";
            Log($"demo: settled at ({_actor.Position.X:0}, {_actor.Position.Z:0}), clip {_actor.Clip}, waypoints {_actor.WaypointsLeft}");
            OnPanelClicked(1);   // practice panel row 1: reset cooldowns, so Q can be cast again
            Log($"demo: before casting — dummy {_rules?.DummyHealth:0}/{PracticeRules.DummyMaxHealth:0}, damage {_rules?.TotalDamage:0} over {_rules?.HitCount} hit(s)");
            Cast(0, "spell1", _dummyPoint);
        }
        else if (_demoStep == "cast" && now > 15f)
        {
            _demoStep = "done";
            Log($"demo: after Q — dummy {_rules?.DummyHealth:0}/{PracticeRules.DummyMaxHealth:0}, damage {_rules?.TotalDamage:0} over {_rules?.HitCount} hit(s), "
                + $"mana {_rules?.Mana:0}, Q cooldown {_rules?.CooldownLeft(0):0.0}s");
            Cast(2, null, _dummyPoint);
            Cast(3, null, _dummyPoint);
            Cast(1, "spell2_in", _dummyPoint);
            _actor.Attack(_stage?.Scene.Nav, _dummyPoint);
            _shotAt = now;
            _demoStep = "shot";
        }
    }

    // ================================================================ shot mode

    /// <summary>Headless verification: once the stage has rendered its frames, write one and end the program.</summary>
    private void MaybeTakeShot()
    {
        if (Launch.ShotPath is not { Length: > 0 } path) return;
        // --frames is the plain "render N frames then shoot" rule; the demo instead asks for its picture once
        // it has finished playing, a moment later so the last cast is visible.
        bool demoDue = _shotAt > 0 && (float)_clock.Elapsed.TotalSeconds - _shotAt >= 0.6f;
        if (_rendered < Launch.Frames && !demoDue) return;
        try
        {
            string full = Path.GetFullPath(path);
            if (Path.GetDirectoryName(full) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            // The whole window, not just the 3D surface: the shot has to show the HUD too, or a HUD change cannot be
            // verified. Falls back to the surface when the window cannot be rendered (headless, or too early).
            bool captured = false;
            try
            {
                var target = new Avalonia.Media.Imaging.RenderTargetBitmap(
                    new PixelSize(Math.Max(1, (int)Bounds.Width), Math.Max(1, (int)Bounds.Height)), new Avalonia.Vector(96, 96));
                target.Render(this);
                target.Save(full);
                captured = true;
            }
            catch (Exception uiError) { Log("ui shot failed, saving the 3D surface instead: " + uiError.Message); }
            if (!captured) _surface.Bitmap?.Save(full);
            if (_actor is not null)
                Log($"at shot: champion ({_actor.Position.X:0}, {_actor.Position.Y:0}, {_actor.Position.Z:0}) clip {_actor.Clip} t={_actor.ClipTime:0.00} camera {_camera.Target} dist {_camera.Distance:0}");
            if (_props is not null) Log($"shadow casters {_surface.Renderer.ShadowDraws}, props at shot: {_props.PropInstanceCount} instance(s), report: {_props.Report}");
            Log($"shot written: {full} ({_surface.Bitmap?.PixelSize.Width}x{_surface.Bitmap?.PixelSize.Height}, {_surface.Frames} frame(s))");
        }
        catch (Exception ex) { Log("shot failed: " + ex); }
        Close();
    }

    /// <summary>A line in the run log beside the executable — a windowed program has no console to print to.</summary>
    private static void Log(string line)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "practice-run.log"),
                DateTime.Now.ToString("HH:mm:ss") + "  " + line + Environment.NewLine);
        }
        catch { }
    }

    // ================================================================ ui

    private void SetStatus(string? text)
    {
        if (_status is null) return;
        _status.Text = text ?? "";
        if (this.FindControl<Border>("StatusPanel") is { } panel) panel.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void Shutdown()
    {
        _timer?.Stop();
        _timer = null;
        Cursor = null;
        _moveCursor?.Dispose();
        _enemyCursor?.Dispose();
        _hudAtlases?.Dispose();
        _content?.Dispose();
        _surface.Dispose();
        AssetReader.Observer = null;
    }
}
