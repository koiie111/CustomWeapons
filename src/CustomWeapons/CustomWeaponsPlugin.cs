using System.Diagnostics;
using System.Globalization;
using System.Net;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Menu;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Core.Capabilities;
using CustomWeapons.Hud.Api;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using CustomWeapons.Core;
using Microsoft.Extensions.Logging;

namespace CustomWeapons;

[MinimumApiVersion(375)]
public sealed partial class CustomWeaponsPlugin : BasePlugin, IPluginConfig<PluginConfig>
{
    public override string ModuleName => "CustomWeapons";
    public override string ModuleVersion => "1.0.5-skins3d.7-hud.finish.8";
    public override string ModuleAuthor => "koiie111";
    public override string ModuleDescription => "Custom weapon models with MySQL access and local selections";
    public PluginConfig Config { get; set; } = new();

    private sealed class Session(string steamId, uint controller)
    {
        public string SteamId { get; } = steamId;
        public uint Controller { get; } = controller;
        public AccessState Access { get; } = new();
        public double NextChange { get; set; }
        public InventorySnapshot Inventory { get; } = new();
        public List<uint> InventoryScratch { get; } = [];
        public double NextSweep { get; set; }
        public HeldCheck? HeldCheck { get; set; }
        public HeldRefresh? HeldRefresh { get; set; }
        public Dictionary<uint, (uint Pawn, string? Model, ushort Definition)> HeldModels { get; } = [];
        public int Team, AppliedTeam = -1;
        public double NextWebsiteRefresh;
        public readonly Dictionary<(int Team, string Weapon), WebsiteSelection> WebsiteOverrides = [];
        public readonly Dictionary<(int Team, string Weapon), string?> WebsiteEffective = [];
        public readonly Dictionary<(int Team, string Weapon), string> WebsitePending = [];
        public readonly HashSet<string> WebsiteWrites = [];
        public string? UiError; public bool UiAwaitingSnapshot, UiNeedsPaint;
    }
    private sealed record Applied(string OriginalModel, string Model, ushort OriginalKnife = 0, ushort Knife = 0);
    private readonly Dictionary<int, Session> _sessions = new();
    private readonly HashSet<int> _grenadeHolders = [];
    private readonly Dictionary<uint, Applied> _applied = new();
    private readonly Dictionary<uint, (ulong SteamId, uint Pawn)> _issuedWeapons = new();
    private readonly Dictionary<uint, WeaponState.Decorations> _decorations = new();
    private readonly Dictionary<uint, (ulong Item, int Attributes, int Dynamic)> _decorationItems = new();
    private readonly Dictionary<uint, IMenuInstance> _menus = new();
    private readonly HashSet<string> _precached = new(StringComparer.Ordinal);
    private readonly HashSet<string> _modelWarnings = new(StringComparer.Ordinal);
    private readonly GrenadeTracker _grenades = new();
    private readonly CancellationTokenSource _stop = new();
    private SelectionStore _selections = null!;
    private IAccessRepository _repository = null!;
    private DatabaseSnapshot? _catalog;
    private RuntimeLifecycle? _lifecycle;
    private volatile bool _active;
    private bool _refreshRunning;
    private bool _refreshAgain;
    private int _mapGeneration;
    private bool _trackGrenades;
    private bool _weaponGrantHooked;
    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    private const string MapResourceHandoff = "4ill.CustomWeapons.MapResourceHandoff";

    private bool RestoreMapResources()
    {
        // The handoff is a snapshot of the outgoing plugin's resource manifest
        // for this process and map. It cannot add models to the engine manifest.
        // The tuple contains only shared runtime types, so it does not retain the old plugin context.
        var data = AppDomain.CurrentDomain.GetData(MapResourceHandoff);
        AppDomain.CurrentDomain.SetData(MapResourceHandoff, null);
        if (data is not ValueTuple<string, int, float, double, string[]> handoff) return false;
        var (map, tick, mapTime, engineTime, models) = handoff;
        if (map != Server.MapName || tick > Server.TickCount || !float.IsFinite(mapTime) || mapTime > Server.CurrentTime ||
            !double.IsFinite(engineTime) || Server.EngineTime - engineTime is < 0 or > 60 || models is not { Length: > 0 })
            return false;
        var previous = models.ToHashSet(StringComparer.Ordinal);
        foreach (var model in Config.Weapons.Values.SelectMany(weapon => weapon.Skins.Values).Select(skin => skin.Model))
            if (previous.Contains(model)) _precached.Add(model);
        if (_precached.Count > 0) RebuildHudModels();
        return _precached.Count > 0;
    }

    public void OnConfigParsed(PluginConfig config)
    {
        if (!double.IsFinite(config.CooldownSeconds) || config.CooldownSeconds < 0 ||
            !float.IsFinite(config.RefreshIntervalSeconds) || config.RefreshIntervalSeconds < 5)
            throw new ArgumentException("CooldownSeconds must be >= 0; RefreshIntervalSeconds must be >= 5");
        ArgumentNullException.ThrowIfNull(config.Database);
        ArgumentNullException.ThrowIfNull(config.Weapons);
        SkinRules.ValidateWeapons(config.Weapons);
        _trackGrenades = config.Weapons.Keys.Any(WeaponNames.IsProjectileWeapon);
        Config = config;
        RebuildHudModels();
    }

    public override void Load(bool hotReload)
    {
        _repository = new MySqlRepository(Config.Database, Config.WebsiteSelectionsEnabled,
            Config.CustomFinishesEnabled || Config.CustomFinishPilotSteamId.Length == 17);
        _selections = new SelectionStore(Path.Combine(ModuleDirectory, "data", "selections.json"), Config.SaveSelections,
            ex => Logger.LogError("Selection storage error ({Type}). Check data directory permissions and backups.", ex.GetType().Name));
        _active = true;
        var carriedResources = hotReload && RestoreMapResources();
        _lifecycle = new RuntimeLifecycle(InitializeRuntime, RefreshPlayers);
        RegisterListener<Listeners.OnMapStart>(_ => _lifecycle.MapStarted());
        RegisterListener<Listeners.OnServerPrecacheResources>(manifest =>
        {
            _precached.Clear();
            foreach (var model in Config.Weapons.Values.SelectMany(w => w.Skins.Values).Select(s => s.Model).Distinct())
            {
                manifest.AddResource(model);
                _precached.Add(model);
            }
            RebuildHudModels();
        });
        RegisterListener<Listeners.OnMapEnd>(() =>
        {
            _lifecycle.MapEnded();
            _mapGeneration++;
            _hudDatabaseReady = false;
            CancelHudWaiters();
            _applied.Clear();
            _issuedWeapons.Clear();
            _decorations.Clear(); _decorationItems.Clear();
            _precached.Clear();
            RebuildHudModels();
            _modelWarnings.Clear();
            _grenades.Clear();
            _grenadeHolders.Clear();
            ClearHeldRefreshes(false);
        });
        AddCommand("css_cw", "Открыть меню CustomWeapons", (player, _) => OpenWeapons(player));
        AddCommand("css_customweapons", "Открыть меню CustomWeapons", (player, _) => OpenWeapons(player));
        // Do not enumerate players or register game events in cold Load. If Load fails,
        // CSS 375 can retain pending native event hooks after freeing their delegates.
        _lifecycle.Load(hotReload, callback => Server.NextWorldUpdate(callback));
        Capabilities.RegisterPluginCapability(new PluginCapability<IHudBridge>(HudBridgeRegistry.CapabilityName), HudBridgeRegistry.Provider);
        _hudBridge = new HudBridge(this);
        HudBridgeRegistry.Instance.SetCurrent(_hudBridge);
        if (hotReload && !carriedResources) Logger.LogWarning("CustomWeapons loaded mid-map: change map to precache custom models before applying skins.");
        if (carriedResources) Logger.LogInformation("Recovered {Count} precached CustomWeapons models for the current map.", _precached.Count);
#if FOURILL_CUSTOM
        _unified = FourIll.UI.Contracts.Ui.RegisterCustomSkin(SelectFromUi);
#endif
        Logger.LogInformation("CustomWeapons {Version} loaded; waiting for map readiness.", ModuleVersion);
    }

    private void InitializeRuntime()
    {
        if (Config.WebsiteSelectionsEnabled) RegisterWebsiteRefreshListeners();
        RegisterListener<Listeners.OnClientDisconnect>(slot =>
        {
            _grenadeHolders.Remove(slot);
            if (_sessions.Remove(slot, out var session))
            {
                CancelHeldRefresh(session, false);
                _selections.Disconnect(session.SteamId);
                _menus.Remove(session.Controller);
            }
        });
        RegisterListener<Listeners.OnClientAuthorized>((slot, _) => Server.NextWorldUpdate(() =>
        {
            if (_active && _lifecycle?.MapReady == true) { EnsureSession(Utilities.GetPlayerFromSlot(slot)); RequestRefresh(); }
        }));
        RegisterEventHandler<EventPlayerConnectFull>((ev, _) =>
        {
            EnsureSession(ev.Userid); RequestRefresh(); return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerSpawn>((ev, _) =>
        {
            if (EnsureSession(ev.Userid) is {} session) {
                CancelHeldRefresh(session, false);
                if (session.UiNeedsPaint) Server.NextFrame(() => {
                    var current = new CHandle<CCSPlayerController>(session.Controller).Value;
                    if (_active && current is { IsValid:true } && _sessions.TryGetValue(current.Slot,out var live)
                        && ReferenceEquals(live,session)) RefreshUiPaint(current,session);
                });
            }
            Schedule(ev.Userid); return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerDeath>((ev, _) =>
        {
            if (ev.Userid != null && _sessions.TryGetValue(ev.Userid.Slot, out var session)) CancelHeldRefresh(session, false);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundStart>((_, _) => { ClearHeldRefreshes(false); return HookResult.Continue; });
        RegisterEventHandler<EventRoundEnd>((_, _) => { ClearHeldRefreshes(false); return HookResult.Continue; });
        RegisterEventHandler<EventItemPickup>((ev, _) =>
        {
            Schedule(ev.Userid);
            QueueHeldCheck(ev.Userid, false, ev.Defindex);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventItemEquip>((ev, _) =>
        {
            if (_trackGrenades && EnsureSession(ev.Userid) is not null) _grenadeHolders.Add(ev.Userid!.Slot);
            QueueHeldCheck(ev.Userid);
            return HookResult.Continue;
        });
        RegisterListener<Listeners.OnEntityDeleted>(entity =>
        {
            var raw = entity.EntityHandle.Raw;
            _applied.Remove(raw);
            _issuedWeapons.Remove(raw);
            _decorations.Remove(raw); _decorationItems.Remove(raw);
            // Retiring a weapon is expected: the replacement callback waits for
            // this complete handle to become invalid before granting the new one.
        });
        // Projectile tracking cannot apply a model without a configured grenade skin.
        // Avoid entering managed code for every entity spawn in gun-only configurations.
        if (_trackGrenades)
        {
            RegisterListener<Listeners.OnEntitySpawned>(OnEntitySpawned);
            RegisterListener<Listeners.OnTick>(ObserveHeldGrenades);
        }
        VirtualFunctions.GiveNamedItemFunc.Hook(RecordWeaponGrant, HookMode.Post);
        _weaponGrantHooked = true;
        AddTimer(Config.RefreshIntervalSeconds, RequestRefresh, TimerFlags.REPEAT);
        // Covers weapons granted by other plugins and joins while an earlier DB read was pending.
        AddTimer(0.5f, () =>
        {
            if (!_active || _lifecycle?.MapReady != true) return;
            foreach (var player in Utilities.GetPlayers())
            {
                var existed = _sessions.ContainsKey(player.Slot);
                if (EnsureSession(player) is not null)
                {
                    var session = _sessions[player.Slot];
                    var now = Now;
                    if (InventoryChanged(player, session) || now >= session.NextSweep || Config.WebsiteSelectionsEnabled && session.AppliedTeam != session.Team)
                    {
                        ApplyInventory(player);
                        session.NextSweep = now + 5;
                    }
                    if (!existed) RequestRefresh();
                }
            }
            _grenades.Prune(Now);
        }, TimerFlags.REPEAT);
    }

    private void RefreshPlayers()
    {
        foreach (var player in Utilities.GetPlayers())
            if (EnsureSession(player) is not null && _trackGrenades) _grenadeHolders.Add(player.Slot);
        RequestRefresh();
        Logger.LogInformation("CustomWeapons runtime ready; player access refresh started.");
    }

    private Session? EnsureSession(CCSPlayerController? player)
    {
        if (!_active || _lifecycle?.MapReady != true) return null;
        if (player is not { IsValid: true, IsBot: false, IsHLTV: false } || player.SteamID == 0) return null;
        var steamId = player.SteamID.ToString(CultureInfo.InvariantCulture);
        if (_sessions.TryGetValue(player.Slot, out var existing) && existing.SteamId == steamId &&
            existing.Controller == player.EntityHandle.Raw)
        {
            if (Config.WebsiteSelectionsEnabled) existing.Team = player.TeamNum is 2 or 3 ? player.TeamNum : existing.Team;
            return existing;
        }
        if (existing != null)
        {
            CancelHeldRefresh(existing, false);
            _selections.Disconnect(existing.SteamId);
            _menus.Remove(existing.Controller);
            _grenadeHolders.Remove(player.Slot);
        }
        var session = new Session(steamId, player.EntityHandle.Raw);
        if (Config.WebsiteSelectionsEnabled) session.Team = player.TeamNum is 2 or 3 ? player.TeamNum : 0;
        session.NextSweep = Now + 5 + player.Slot % 10 * 0.5;
        _sessions[player.Slot] = session;
        return session;
    }

    private bool InventoryChanged(CCSPlayerController player, Session session)
    {
        var current = session.InventoryScratch;
        current.Clear();
        var hasGrenade = false;
        var pawn = player.PlayerPawn.Value;
        if (pawn is { IsValid: true } && player.PawnIsAlive && pawn.WeaponServices?.MyWeapons is { } weapons)
            foreach (var handle in weapons)
                if (handle.Value is { IsValid: true } weapon)
                {
                    current.Add(weapon.EntityHandle.Raw);
                    if (_trackGrenades && WeaponNames.IsProjectileWeapon(weapon.DesignerName)) hasGrenade = true;
                }
        if (_trackGrenades)
        {
            if (hasGrenade) _grenadeHolders.Add(player.Slot);
            else _grenadeHolders.Remove(player.Slot);
        }
        return session.Inventory.Update(current);
    }

    private void RefreshUiPaint(CCSPlayerController player, Session session)
    {
#if FOURILL_CUSTOM
        if (!session.UiNeedsPaint || session.UiAwaitingSnapshot || !player.PawnIsAlive ||
            player.TeamNum is not (2 or 3) || !session.Access.Ready) return;
        if (FourIll.UI.Contracts.Ui.ReloadAppearance?.Invoke(new(player.SteamID,player.Slot,session.Controller)) == true)
            session.UiNeedsPaint = false;
#endif
    }

    private void RequestRefresh()
    {
        if (!_active || _lifecycle?.MapReady != true) return;
        if (_refreshRunning) { _refreshAgain = true; return; }
        _refreshRunning = true;
        var hudSequence = ++_hudSequence;
        var generation = _mapGeneration;
        var sessions = _sessions.ToArray();
        var ids = sessions.Select(x => x.Value.SteamId).Distinct().ToArray();
        var legacy = Config.WebsiteSelectionsEnabled ? sessions.SelectMany(pair => Config.Weapons.Keys.Select(weapon =>
            (weapon, saved: _selections.Get(pair.Value.SteamId, weapon))).Where(choice => choice.saved != null)
            .Select(choice => new WebsiteSelection(pair.Value.SteamId, choice.weapon, choice.saved!, 1))).ToArray() : [];
        _ = Task.Run(async () =>
        {
            DatabaseSnapshot? result = null;
            Exception? failure = null;
            try
            {
                result = await _repository.ReadAsync(ids, _stop.Token);
                if (Config.WebsiteSelectionsEnabled && _repository is IWebsiteSelectionRepository writer)
                {
                    var missing = legacy.Where(row => !result.WebsiteSelections.ContainsKey((row.SteamId, 0, row.Weapon))).ToArray();
                    if (missing.Length > 0) { await writer.ImportSelectionsAsync(missing, _stop.Token); result = await _repository.ReadAsync(ids, _stop.Token); }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex) { result = null; failure = ex; }
            if (!_active) return;
            Server.NextWorldUpdate(() =>
            {
                if (!_active) return;
                _refreshRunning = false;
                // A read started on the previous map must not publish its catalog/access
                // or apply models on the new one. MapStarted may already have requested
                // another refresh while this read was in flight.
                if (generation != _mapGeneration || _lifecycle?.MapReady != true)
                {
                    _refreshAgain = false;
                    RequestRefresh();
                    return;
                }
                _hudDatabaseReady = result is { DatabaseServerUuid.Length: > 0, DatabaseName.Length: > 0 };
                if (result != null)
                {
                    _catalog = result;
                    foreach (var id in result.Conflicts) Logger.LogWarning("Conflicting cw_skins rows for {Skin}; disabled.", id);
                }
                else Logger.LogWarning("MySQL refresh failed ({Type}); new private applications denied. Retrying in {Seconds}s.",
                    failure?.GetType().Name, Config.RefreshIntervalSeconds);
                foreach (var (slot, session) in sessions)
                {
                    if (!_sessions.TryGetValue(slot, out var current) || !ReferenceEquals(current, session)) continue;
                    if (result != null) session.Access.Succeed(result); else session.Access.Fail();
                    // A snapshot started before the finish commit is not its confirmation.
                    if (!_refreshAgain) session.UiAwaitingSnapshot = false;
                    if (_lifecycle?.MapReady != true) continue;
                    var player = new CHandle<CCSPlayerController>(session.Controller).Value;
                    if (player is { IsValid: true })
                    {
                        if (Config.WebsiteSelectionsEnabled) ApplyWebsiteChanges(player, session);
                        else ApplyInventory(player);
                        if (result != null) RefreshUiPaint(player,session);
                    }
                }
                CompleteHudRefresh(hudSequence, generation, result);
                if (_refreshAgain) { _refreshAgain = false; RequestRefresh(); }
            });
        });
    }

    private bool Allowed(Session session, string id, SkinDefinition skin) =>
        SkinRules.CanApply(skin, id, session.SteamId, Config.ServerId, DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            session.Access.Ready, session.Access.Snapshot ?? _catalog);

    private string? Selected(Session session, string weapon) =>
        SelectionRules.Resolve(Config.WebsiteSelectionsEnabled ? WebsiteModel(session, session.Team, weapon) : _selections.Get(session.SteamId, weapon), Config.Weapons[weapon],
            (id, skin) => Allowed(session, id, skin) && _precached.Contains(skin.Model));

    private void OpenWeapons(CCSPlayerController? player)
    {
#if FOURILL_CUSTOM
        if (player is { IsValid: true, IsBot: false } && FourIll.UI.Contracts.Ui.Host?.Open(player.SteamID, "shop2") == true) return;
#endif
        var session = EnsureSession(player);
        if (session == null || player == null) return;
        if (!session.Access.Ready) RequestRefresh();
        var menu = new CenterHtmlMenu("CustomWeapons — оружие", this);
        foreach (var (weapon, definition) in Config.Weapons)
            menu.AddMenuOption(Html(string.IsNullOrWhiteSpace(definition.Name) ? weapon : definition.Name),
                (p, _) => OpenSkins(p, weapon));
        foreach (var group in FinishOptions(session).Where(f => !Config.Weapons.ContainsKey(f.Weapon)).GroupBy(f => f.Weapon))
            menu.AddMenuOption(Html(group.First().WeaponLabel), (p, _) => OpenSkins(p, group.Key));
        ShowMenu(player, menu);
    }

    private static string Html(string text) => WebUtility.HtmlEncode(text);
    private void ShowMenu(CCSPlayerController player, CenterHtmlMenu menu)
    {
        // Callbacks navigate to new menus themselves; do not let the old instance reset them.
        menu.PostSelectAction = PostSelectAction.Nothing;
        menu.Open(player);
        if (MenuManager.GetActiveMenu(player) is { } instance) _menus[player.EntityHandle.Raw] = instance;
    }
    private void OpenSkins(CCSPlayerController player, string weapon)
    {
        var session = EnsureSession(player);
        if (session == null) return;
        var finishes = FinishOptions(session).Where(finish => finish.Weapon == weapon).ToArray();
        Config.Weapons.TryGetValue(weapon, out var definition);
        if (definition == null && finishes.Length == 0) return;
        var menu = new CenterHtmlMenu(Html(definition?.Name ?? finishes[0].WeaponLabel), this);
        var selected = definition == null ? null : Selected(session, weapon);
        var selectedFinish = string.IsNullOrEmpty(selected) ? SelectedFinish(session, finishes) : null;
        if (definition != null)
        {
            menu.AddMenuOption(string.IsNullOrEmpty(selected) && selectedFinish == null ? "✓ Стандартная модель" : "Стандартная модель",
                (p, _) => Select(p, weapon, null));
            foreach (var (id, skin) in definition.Skins)
            {
                if (_catalog?.Catalog.TryGetValue(id, out var row) == true && !row.Active) continue;
                var allowed = Allowed(session, id, skin);
                if (!allowed && skin.Hide) continue;
                var label = Html(SkinRules.DisplayName(skin, id, _catalog));
                if (selected == id) label = "✓ " + label;
                if (!allowed) label += " — нет доступа";
                else if (!_precached.Contains(skin.Model)) label += " — после смены карты";
                menu.AddMenuOption(label, (p, _) => Select(p, weapon, id), !allowed || !_precached.Contains(skin.Model));
            }
        }
        foreach (var finish in finishes)
            menu.AddMenuOption((finish == selectedFinish ? "\u2713 " : "") + Html(finish.Name), (p, _) => SelectFinish(p, finish));
        menu.AddMenuOption("← Назад", (p, _) => OpenWeapons(p));
        ShowMenu(player, menu);
    }

    private void Select(CCSPlayerController player, string weapon, string? id)
    {
        if (TrySelect(player, weapon, id) is { } failure)
        {
            Tell(player, failure);
            return;
        }
        if (Config.WebsiteSelectionsEnabled) return;
        Tell(player, "Выбор сохранён. Он применяется к вашему оружию этого типа.");
        OpenSkins(player, weapon);
    }

    private string? TrySelect(CCSPlayerController player, string weapon, string? id)
    {
        var session = EnsureSession(player);
        if (session == null || !Config.Weapons.TryGetValue(weapon, out var definition)) return "Модель недоступна.";
        if (session.NextChange > Now) return $"Подождите {Math.Ceiling(session.NextChange - Now)} сек.";
        if (id != null && (!definition.Skins.TryGetValue(id, out var skin) || !Allowed(session, id, skin) || !_precached.Contains(skin.Model)))
            return "Скин недоступен или ещё не загружен в ресурсы карты.";
        if (Config.WebsiteSelectionsEnabled)
        {
            SelectWebsite(player, session, weapon, id);
            return null;
        }
        _selections.Set(session.SteamId, weapon, id);
        session.NextChange = Now + Config.CooldownSeconds;
        ApplyInventory(player, weapon);
        QueueHeldCheck(player, true, changedCategory: weapon);
        return null;
    }

    private static void Tell(CCSPlayerController player, string text) => player.PrintToChat($"[CustomWeapons] {text}");

    private HookResult RecordWeaponGrant(DynamicHook hook)
    {
        if (!_active || _lifecycle?.MapReady != true) return HookResult.Continue;
        var weapon = hook.GetReturn<CBasePlayerWeapon>();
        if (weapon is not { IsValid: true } || weapon.DesignerName?.StartsWith("weapon_", StringComparison.Ordinal) != true)
            return HookResult.Continue;
        var pawn = hook.GetParam<CCSPlayer_ItemServices>(0)?.Pawn.Value;
        if (pawn is not { IsValid: true } ||
            pawn.Controller.Value?.As<CCSPlayerController>() is not { IsValid: true, IsBot: false, SteamID: > 0 } player)
            return HookResult.Continue;

        _issuedWeapons.TryAdd(weapon.EntityHandle.Raw, (player.SteamID, pawn.EntityHandle.Raw));
        return HookResult.Continue;
    }

    private bool IsPersonalWeapon(CCSPlayerController player, CBasePlayerWeapon weapon, uint pawn)
    {
        if (weapon.OwnerEntity.Raw != pawn ||
            !_issuedWeapons.TryGetValue(weapon.EntityHandle.Raw, out var recipient) ||
            recipient != (player.SteamID, pawn))
            return false;

        var previous = weapon.As<CCSWeaponBase>().PrevOwner.Raw;
        return previous is 0 or uint.MaxValue;
    }

    private void Schedule(CCSPlayerController? player)
    {
        var session = EnsureSession(player);
        if (session == null) return;
        if (_trackGrenades) _grenadeHolders.Add(player!.Slot);
        var generation = _mapGeneration;
        Server.NextFrame(() =>
        {
            if (!_active || _lifecycle?.MapReady != true || generation != _mapGeneration) return;
            var current = new CHandle<CCSPlayerController>(session.Controller).Value;
            if (current is { IsValid: true } && _sessions.TryGetValue(current.Slot, out var live) && ReferenceEquals(live, session))
                ApplyInventory(current);
        });
    }

    private void ApplyInventory(CCSPlayerController player, string? forceWeapon = null)
    {
        var session = EnsureSession(player);
        if (session == null) return;
        var pawn = player.PlayerPawn.Value;
        if (pawn is not { IsValid: true } || !player.PawnIsAlive) return;
        var weapons = pawn.WeaponServices?.MyWeapons;
        if (weapons == null) return;
        var forceTeam = Config.WebsiteSelectionsEnabled && session.AppliedTeam != session.Team;
        foreach (var handle in weapons)
        {
            var weapon = handle.Value;
            if (weapon is not { IsValid: true } || !IsPersonalWeapon(player, weapon, pawn.EntityHandle.Raw)) continue;
            var raw = weapon.EntityHandle.Raw;
            if (forceWeapon == null && !forceTeam && _applied.TryGetValue(raw, out var applied) &&
                (applied.Knife == 0 || weapon.AttributeManager.Item.ItemDefinitionIndex == applied.Knife))
            {
                if (Config.WebsiteSelectionsEnabled)
                {
                    try { HideCustomDecorations(weapon); }
                    catch (Exception error) { if (_modelWarnings.Add("decorations")) Logger.LogWarning("Decoration reconciliation failed ({Type}).", error.GetType().Name); }
                }
                continue;
            }
            var category = WeaponNames.Resolve(weapon.DesignerName, weapon.AttributeManager.Item.ItemDefinitionIndex, Config.Weapons.Keys);
            if (category == null || forceWeapon != null && category != forceWeapon) continue;
            var selected = Selected(session, category);
            if (string.IsNullOrEmpty(selected))
            {
                if ((forceWeapon != null || forceTeam) && _applied.ContainsKey(raw))
                {
                    Revert(raw);
                    // The player can revert an inactive gun. Remember that it
                    // still needs a deploy even though _applied no longer owns it.
                    RememberHeldModel(session, pawn.EntityHandle.Raw, weapon, null);
                }
                continue;
            }
            if (Config.Weapons[category].Skins.TryGetValue(selected, out var skin) && Allowed(session, selected, skin))
                if (ApplyModel(weapon, skin.Model, KnifeBase(selected, session.Team))) QueueHeldCheck(player);
        }
        session.AppliedTeam = session.Team;
        if (forceTeam)
        {
            // Forced checks require the category whose choice changed, including
            // a replacement already retiring when the player changes sides.
            var active = pawn.WeaponServices?.ActiveWeapon.Value;
            var category = session.HeldRefresh?.Category ?? (active is { IsValid: true }
                ? WeaponNames.Resolve(active.DesignerName, active.AttributeManager.Item.ItemDefinitionIndex, Config.Weapons.Keys) : null);
            if (category != null) QueueHeldCheck(player, true, changedCategory: category);
        }
    }

    private static ushort KnifeBase(string? model, int team) => model switch
    {
        "knife_midas" => 515,
        "knife_wolfeyes" or "advent_2026_knife_blue" or "advent_2026_knife_red" => team == 2 ? (ushort)59 : (ushort)42,
        _ => 0
    };

    private static void SetKnifeBase(CBasePlayerWeapon weapon, ushort definition)
    {
        var item = weapon.AttributeManager.Item;
        if (definition == 0 || item.ItemDefinitionIndex == definition) return;
        weapon.AcceptInput("ChangeSubclass", value: definition.ToString(System.Globalization.CultureInfo.InvariantCulture));
        item.ItemDefinitionIndex = definition;
        Utilities.SetStateChanged(weapon, nameof(CEconEntity), "m_AttributeManager");
    }

    private bool ApplyModel(CBaseModelEntity entity, string model, ushort knife = 0)
    {
        if (!_precached.Contains(model) || !entity.IsValid) return false;
        var raw = entity.EntityHandle.Raw;
        _applied.TryGetValue(raw, out var old);
        var original = old?.OriginalModel ?? entity.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState.ModelName;
        if (string.IsNullOrWhiteSpace(original))
        {
            if (_modelWarnings.Add(model)) Logger.LogWarning("Cannot capture original model for {Model}; application skipped.", model);
            return false;
        }
        if (Config.WebsiteSelectionsEnabled && entity.DesignerName.StartsWith("weapon_", StringComparison.Ordinal))
        {
            try { HideCustomDecorations(entity.As<CBasePlayerWeapon>()); }
            catch (Exception error)
            {
                if (_modelWarnings.Add(model)) Logger.LogWarning("Cannot safely hide unsupported custom decorations ({Type}); model skipped.", error.GetType().Name);
                return false;
            }
        }
        ushort originalKnife = old?.OriginalKnife ?? 0;
        var baseChanged = false;
        if (knife != 0 || originalKnife != 0)
        {
            var weapon = entity.As<CBasePlayerWeapon>();
            var definition = weapon.AttributeManager.Item.ItemDefinitionIndex;
            if (originalKnife == 0) originalKnife = definition;
            var target = knife == 0 ? originalKnife : knife;
            baseChanged = target != definition;
            SetKnifeBase(weapon, target);
        }
        if (old?.Model == model && !baseChanged) return false;
        entity.SetModel(model);
        _applied[raw] = new(original, model, originalKnife, knife);
        return true;
    }

    private void Revert(uint raw)
    {
        if (!_applied.TryGetValue(raw, out var applied)) return;
        var entity = new CHandle<CBaseModelEntity>(raw).Value;
        if (entity is { IsValid: true })
        {
            if (Config.WebsiteSelectionsEnabled) HideCustomDecorations(entity.As<CBasePlayerWeapon>());
            if (_decorations.TryGetValue(raw, out var saved))
            {
                WeaponState.RestoreDecorations(entity.As<CBasePlayerWeapon>(), saved);
                _decorations.Remove(raw);
            }
            if (applied.OriginalKnife != 0) SetKnifeBase(entity.As<CBasePlayerWeapon>(), applied.OriginalKnife);
            entity.SetModel(applied.OriginalModel);
        }
        else _decorations.Remove(raw);
        _applied.Remove(raw); _decorationItems.Remove(raw);
    }

    private void HideCustomDecorations(CBasePlayerWeapon weapon)
    {
        var raw = weapon.EntityHandle.Raw;
        var item = weapon.AttributeManager.Item;
        var itemId = item.ItemID;
        var counts = (itemId, item.AttributeList.Attributes.Count, item.NetworkedDynamicAttributes.Attributes.Count);
        if (_decorationItems.TryGetValue(raw, out var checkedState) && checkedState == counts) return;
        // WeaponPaints changes ItemID on every complete repaint, including an
        // empty decoration choice. A new identity invalidates the full snapshot;
        // same-identity partial writes continue to merge by attribute ID.
        if (_decorationItems.TryGetValue(raw, out var prior) && prior.Item != itemId) _decorations.Remove(raw);
        if (WeaponState.SuppressDecorations(weapon) is {} saved)
        {
            if (_decorations.TryGetValue(raw, out var before)) saved = new(
                before.Attributes.Concat(saved.Attributes).GroupBy(a => a.Index).Select(g => g.Last()).ToArray(),
                before.Dynamic.Concat(saved.Dynamic).GroupBy(a => a.Index).Select(g => g.Last()).ToArray(),
                saved.CustomFinish ?? before.CustomFinish);
            _decorations[raw] = saved;
        }
        _decorationItems[raw] = (itemId, item.AttributeList.Attributes.Count, item.NetworkedDynamicAttributes.Attributes.Count);
    }

    private void ObserveHeldGrenades()
    {
        if (!_trackGrenades || !_active || _lifecycle?.MapReady != true) return;
        var now = Now;
        foreach (var slot in _grenadeHolders)
        {
            if (!_sessions.TryGetValue(slot, out var session)) continue;
            var player = new CHandle<CCSPlayerController>(session.Controller).Value;
            if (player is { IsValid: true } && player.Slot == slot) ObserveHeldGrenade(player, now);
        }
    }

    private void ObserveHeldGrenade(CCSPlayerController player, double now)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn is not { IsValid: true }) return;
        var weapon = pawn.WeaponServices?.ActiveWeapon.Value;
        if (weapon is not { IsValid: true }) return;
        var name = weapon.DesignerName;
        if (!WeaponNames.IsProjectileWeapon(name)) return;
        var pawnRaw = pawn.EntityHandle.Raw;
        if (!_applied.TryGetValue(weapon.EntityHandle.Raw, out var applied) && !_grenades.HasSample(pawnRaw)) return;
        _grenades.Observe(pawnRaw, name, applied?.Model, now);
    }

    private void OnEntitySpawned(CEntityInstance entity)
    {
        if (!_active || _lifecycle?.MapReady != true) return;
        if (!entity.IsValid || !WeaponNames.Projectiles.TryGetValue(entity.DesignerName, out var candidates)) return;
        var raw = entity.EntityHandle.Raw;
        var generation = _mapGeneration;
        // Capture before the throwing weapon is removed; resolve owner/projectile after spawn completes.
        // Event ordering can put a newly granted grenade ahead of the next inventory sweep.
        // This cold path keeps the pre-removal capture independent of holder discovery.
        if (_trackGrenades)
        {
            var now = Now;
            foreach (var player in Utilities.GetPlayers()) ObserveHeldGrenade(player, now);
        }
        Server.NextFrame(() =>
        {
            if (!_active || _lifecycle?.MapReady != true || generation != _mapGeneration) return;
            var projectile = new CHandle<CBaseCSGrenadeProjectile>(raw).Value;
            if (projectile is not { IsValid: true }) return;
            var thrower = projectile.Thrower.IsValid ? projectile.Thrower.Raw : projectile.OriginalThrower.Raw;
            var model = _grenades.Find(thrower, candidates, Now);
            if (model != null) ApplyModel(projectile, model);
        });
    }

    public override void Unload(bool hotReload)
    {
#if FOURILL_CUSTOM
        _unified?.Dispose();
        _unified = null;
#endif
        _active = false;
        if (_weaponGrantHooked)
        {
            VirtualFunctions.GiveNamedItemFunc.Unhook(RecordWeaponGrant, HookMode.Post);
            _weaponGrantHooked = false;
        }
        _issuedWeapons.Clear();
        if (_hudBridge != null) HudBridgeRegistry.Instance.ClearCurrent(_hudBridge);
        CancelHudWaiters();
        var mapReady = _lifecycle?.MapReady == true;
        _lifecycle?.Stop();
        _stop.Cancel();
        foreach (var raw in _applied.Keys.ToArray())
        {
            try { if (mapReady) Revert(raw); }
            catch (Exception ex) { Logger.LogWarning("Failed to restore entity {Handle}: {Type}", raw, ex.GetType().Name); }
        }
        ClearHeldRefreshes(mapReady);
        foreach (var player in mapReady ? Utilities.GetPlayers() : [])
            if (_menus.TryGetValue(player.EntityHandle.Raw, out var menu) && ReferenceEquals(MenuManager.GetActiveMenu(player), menu))
                MenuManager.CloseActiveMenu(player);
        _menus.Clear();
        if (_selections != null) _selections.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _sessions.Clear();
        _grenades.Clear();
        _grenadeHolders.Clear();
    }
}
