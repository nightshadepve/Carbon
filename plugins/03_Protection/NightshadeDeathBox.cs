using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("NightshadeDeathBox", "Nightshade", "1.1.1")]
    [Description("Puts a player's death loot in owner-only containers during the PvP weekend.")]
    public class NightshadeDeathBox : RustPlugin
    {
        // Default container is a saved 48-slot item_drop_backpack. It looks like the
        // vanilla death bag. "Container Prefab" can be a storage entity such as
        // assets/prefabs/deployable/large wood storage/box.wooden.large.prefab or
        // assets/prefabs/deployable/small stash/small_stash_deployed.prefab.
        // Carbon's CanLootEntity patch on PlayerOpenLoot treats any non-null hook
        // result as "do not open". Returning true does not mean allow. This plugin
        // returns null to allow and true to deny. TruePVE 2.4.4 uses that same
        // true when "Prevent non-ally from looting backpacks" is on, and only
        // looks at DroppedItemContainer.playerSteamID. A zero id makes TruePVE
        // return null, so owner, team, and admin are not blocked by it and the
        // two plugins do not disagree. NightshadeLootProtection would
        // otherwise return false for a player-owned wooden box when the looter is
        // not the owner, the team, or a server admin (nightshadedeathbox.admin is
        // not enough). Load order puts that false last. Loot protection 1.3.1
        // returns null when API_IsNightshadeDeathBox is true, so this plugin's
        // null/false is the only opinion. needsBuildingPrivilegeToUse is cleared
        // on storage containers so another player's tool cupboard does not block
        // the owner. The marker skin is not a workshop skin; the model stays the
        // prefab default.
        // ResetRemovalTime keeps backpacks from despawning while they still have
        // items. Storage prefabs have their Decay component removed instead.
        // RestoreUponDeath removes the items it will give back before the corpse
        // is filled, so only what actually lands in the corpse or a Backpacks bag
        // is moved. CreateCorpse copies that inventory before OnPlayerCorpseSpawned.
        // NPC damage (Bradley cannon, rockets, coax, patrol heli, CH47, scientists,
        // NPC turrets, and a projectile whose creator is an NPC or whose OwnerID is 0)
        // is cancelled with true. TruePVE cancels OnEntityTakeDamage with that same
        // true, so the two results are not a hook conflict. CanEntityTakeDamage
        // returns false, which is what makes TruePVE cancel instead of letting the
        // weekend "anything can hurt anything" ruleset through. A real player's hit
        // is still cancelled and the attacker is still told. While Block NPC Damage
        // is on, the container protection is replaced so a blast that never enters
        // the hook still does not destroy the loot.
        // Every real player death gets an increasing id stored in
        // carbon/data/Nightshade/NightshadeDeathBox/counter.json. The same moment
        // writes a restore record (deaths.json) with the inventory. nsdeathbox.restore
        // spawns that inventory into a large wood box. nsdeathbox.importlog reads
        // 1.0.8 daily logs that have no id yet. The id counter is not cleared on wipe.

        private const string PermUse = "nightshadedeathbox.use";
        private const string PermAdmin = "nightshadedeathbox.admin";
        private const string DataPath = "Nightshade/NightshadeDeathBox/boxes";
        private const string DeathsDataPath = "Nightshade/NightshadeDeathBox/deaths";
        private const string CounterDataPath = "Nightshade/NightshadeDeathBox/counter";
        private const string RestorePrefab = "assets/prefabs/deployable/large wood storage/box.wooden.large.prefab";
        private const string ImportSource = "Imported from log";
        private const float RestoreAheadMeters = 2f;
        private const int ImportDefaultCount = 5;
        private const int ImportMaxCount = 200;
        private const string BackpackPrefab = "assets/prefabs/misc/item drop/item_drop_backpack.prefab";
        private const string MarkerPrefab = "assets/prefabs/deployable/vendingmachine/vending_mapmarker.prefab";
        private const string LootPanel = "generic_resizable";
        private const ulong MarkerSkin = 29485761021UL;
        private const string NameSuffix = "'s Death Box";
        private const int BoxSlots = 48;
        private const float HoldSeconds = 86400f;
        private const float PendingSeconds = 8f;
        private const int DecisionLimit = 20;
        private const string RaidbaseZonePrefix = "nightshade_raidbase";
        // Inclusive Steam64 floor. Carbon's IsSteamId is strictly above this value.
        private const ulong SteamIdMin = 76561197960265728UL;
        private static readonly System.Version PluginVersion = new System.Version(1, 1, 1);

        private PluginConfig _config;
        private Store _store;
        private DeathFile _deaths;
        private IdCounter _counter;
        private readonly Dictionary<long, DeathRecord> _deathById = new Dictionary<long, DeathRecord>();
        private bool _deathsReady;
        private Timer _maintainTimer;
        private bool _wipeNoted;
        private bool _raidWarned;
        private bool _worldReady;
        private long _nextGroup = 1;

        private readonly Dictionary<ulong, BoxRecord> _byNet = new Dictionary<ulong, BoxRecord>();
        private readonly Dictionary<ulong, PendingDeath> _pending = new Dictionary<ulong, PendingDeath>();
        private readonly Dictionary<long, ulong> _markerByGroup = new Dictionary<long, ulong>();
        private readonly HashSet<ulong> _seenSources = new HashSet<ulong>();
        private readonly List<RecentSource> _recent = new List<RecentSource>();
        private readonly HashSet<ulong> _announce = new HashSet<ulong>();
        private readonly Dictionary<ulong, float> _nextTell = new Dictionary<ulong, float>();
        private readonly List<DeathDecision> _decisions = new List<DeathDecision>();
        private readonly Dictionary<ulong, List<ulong>> _listedNets = new Dictionary<ulong, List<ulong>>();
        private readonly Dictionary<ulong, string> _removeReason = new Dictionary<ulong, string>();
        private readonly Dictionary<int, ProtectionProperties> _previousProtection = new Dictionary<int, ProtectionProperties>();
        private readonly Dictionary<ulong, float> _npcBlockLog = new Dictionary<ulong, float>();
        private readonly object _logSync = new object();
        private ProtectionProperties _npcImmunity;
        private TimeZoneInfo _logZone;
        private string _logZoneId;
        private bool _logZoneWarned;
        private bool _logPathWarned;

        [PluginReference] private Plugin NightshadePVPWeekend;

        // plugins.Find avoids a missing-plugin warning after the rename. The old name still answers if it is loaded.
        private Plugin WeekendPlugin()
        {
            if (NightshadePVPWeekend != null && NightshadePVPWeekend.IsLoaded) return NightshadePVPWeekend;
            Plugin legacy = plugins.Find("NightshadeRaidProtection");
            if (legacy != null && legacy.IsLoaded) return legacy;
            return null;
        }
        [PluginReference] private Plugin Backpacks;
        [PluginReference] private Plugin RaidableBases;
        [PluginReference] private Plugin AbandonedBases;
        [PluginReference] private Plugin DungeonEvents;
        [PluginReference] private Plugin ZoneManager;

        private class PluginConfig
        {
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Block NPC Damage")] public bool BlockNpcDamage = true;
            [JsonProperty("Only During PvP Weekend")] public bool OnlyDuringPvpWeekend = true;
            [JsonProperty("Allow Team To Loot")] public bool AllowTeamToLoot = true;
            [JsonProperty("Map Marker")] public bool MapMarker = true;
            [JsonProperty("Max Lifetime Hours")] public float MaxLifetimeHours = 0f;
            [JsonProperty("Remove protected boxes after the owner empties them")] public bool RemoveWhenEmpty = true;
            [JsonProperty("Convert disconnected sleepers")] public bool ConvertDisconnectedSleepers = true;
            [JsonProperty("Convert connected sleeping players")] public bool ConvertConnectedSleepers = true;
            [JsonProperty("Convert awake players")] public bool ConvertAwakePlayers = true;
            [JsonProperty("Protect suicide deaths")] public bool ProtectSuicideDeaths = false;
            [JsonProperty("Skip safe zone deaths")] public bool SkipSafeZones = true;
            [JsonProperty("Skip event and raid zone deaths")] public bool SkipEventZones = true;
            [JsonProperty("Convert separately dropped Backpacks plugin bags")] public bool ConvertSeparateBackpacks = true;
            [JsonProperty("Force Backpacks plugin bags to drop on death (overrides keep-on-death)")] public bool ForceBackpackDrop = true;
            [JsonProperty("Maximum 48-slot boxes per death")] public int MaxBoxesPerDeath = 5;
            [JsonProperty("Vertical spawn offset in meters")] public float VerticalOffset = 0.06f;
            [JsonProperty("Box spacing meters")] public float BoxSpacing = 0.75f;
            [JsonProperty("Log successful conversions")] public bool LogConversions = true;
            [JsonProperty("Log backpack conversion diagnostics")] public bool LogBackpackDiagnostics = false;
            [JsonProperty("Debug Logging")] public bool DebugLogging = true;
            [JsonProperty("Log bag creation to file")] public bool LogBagCreation = true;
            [JsonProperty("Log bag removal to file")] public bool LogBagRemoval = true;
            [JsonProperty("Log player death inventory to file")] public bool LogDeathInventory = true;
            [JsonProperty("Log time zone id")] public string LogTimeZoneId = "America/New_York";
            [JsonProperty("Container Prefab")] public string ContainerPrefab = BackpackPrefab;
            [JsonProperty("Restore records keep days")] public int RestoreKeepDays = 14;
            [JsonProperty("Restore box lifetime hours")] public float RestoreBoxLifetimeHours = 0f;
        }

        private class Store
        {
            public string SaveId;
            public long NextGroupId = 1;
            public List<BoxRecord> Boxes = new List<BoxRecord>();
        }

        private class BoxRecord
        {
            public ulong NetId;
            public ulong OwnerId;
            public string OwnerName;
            public float X;
            public float Y;
            public float Z;
            public long CreatedUtcTicks;
            public long GroupId;
            public long DeathId;
            public bool Restore;
        }

        private class PendingDeath
        {
            public ulong UserId;
            public string Name;
            public Vector3 Position;
            public long GroupId;
            public int Spawned;
            public int ItemsMoved;
            public float Until;
            public bool Convert;
            public DeathDecision Decision;
            public List<ulong> CreatedNets = new List<ulong>();
            public List<VanillaMark> Vanilla = new List<VanillaMark>();
            public string Cause;
            public DeathSnapshot Snapshot;
            public bool DeathLogged;
            public long DeathId;
        }

        // Copied at the death hook, before CreateCorpse or this plugin moves items.
        private class DeathSnapshot
        {
            public ulong UserId;
            public string Name;
            public Vector3 Position;
            public string Grid;
            public string Cause;
            public string Killer;
            public string Error;
            public long DeathId;
            public List<LoggedItem> Items = new List<LoggedItem>();
            public List<SavedItem> Saved = new List<SavedItem>();
        }

        private class LoggedItem
        {
            public string Slot;
            public string Display;
            public string Shortname;
            public int Amount;
            public ulong Skin;
            public bool HasCondition;
            public float Condition;
            public float MaxCondition;
            public int Depth;
        }

        // Nested restore record. Live deaths fill every field that the item has.
        // A log import only has what the 1.0.8 line stored: display, shortname,
        // amount, skin, condition, and bracketed children. Name stays empty on
        // imports so the english display name is not written back as a rename.
        private class SavedItem
        {
            public string Slot;
            public int Position = -1;
            public string Shortname;
            public int ItemId;
            public int Amount;
            public ulong Skin;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Name;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Text;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Display;
            public bool HasCondition;
            public float Condition;
            public float MaxCondition;
            public bool Blueprint;
            public int BlueprintTarget;
            public int BlueprintAmount;
            public int DataInt;
            public int Flags;
            public bool HasAmmo;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string AmmoShortname;
            public int AmmoItemId;
            public int Ammo;
            public bool HasFuel;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string FuelShortname;
            public int FuelItemId;
            public int Fuel;
            public int ContentsCapacity;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public List<SavedItem> Contents;
        }

        private class IdCounter
        {
            public long NextId = 1;
        }

        private class DeathFile
        {
            public List<DeathRecord> Deaths = new List<DeathRecord>();
        }

        private class DeathRecord
        {
            public long Id;
            public long UtcTicks;
            public ulong UserId;
            public string Name;
            public float X;
            public float Y;
            public float Z;
            public string Grid;
            public string Cause;
            public string Killer;
            public string Error;
            public bool Restored;
            public ulong RestoredById;
            public string RestoredByName;
            public long RestoredUtcTicks;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Source;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string SourceTime;
            public long ImportedUtcTicks;
            public bool FailuresTracked;
            public List<SavedItem> FailedItems = new List<SavedItem>();
            public List<SavedItem> Items = new List<SavedItem>();
        }

        private class VanillaMark
        {
            public ulong NetId;
            public string Kind;
        }

        private class DeathDecision
        {
            public string AtUtc;
            public ulong UserId;
            public string Name;
            public string Place;
            public bool PvpActive;
            public string PvpDetail;
            public bool HasPermission;
            public string Reason;
            public int ItemsMoved;
            public int BoxCount;
            public string Created;
            public string Vanilla;
            public bool Logged;
        }

        private class RecentSource
        {
            public ulong NetId;
            public ulong OwnerId;
            public float Until;
        }

        #region Config and data

        protected override void LoadDefaultConfig()
        {
            _config = new PluginConfig();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<PluginConfig>();
                if (_config == null) throw new Exception("Config was empty.");
            }
            catch (Exception ex)
            {
                PrintWarning("Config could not be read. Loading defaults. " + ex.Message);
                LoadDefaultConfig();
            }
            if (_config.MaxBoxesPerDeath < 1) _config.MaxBoxesPerDeath = 1;
            if (_config.MaxBoxesPerDeath > 30) _config.MaxBoxesPerDeath = 30;
            if (float.IsNaN(_config.MaxLifetimeHours) || _config.MaxLifetimeHours < 0f) _config.MaxLifetimeHours = 0f;
            if (float.IsNaN(_config.VerticalOffset)) _config.VerticalOffset = 0.06f;
            if (float.IsNaN(_config.BoxSpacing) || _config.BoxSpacing < 0.2f) _config.BoxSpacing = 0.75f;
            if (string.IsNullOrWhiteSpace(_config.ContainerPrefab)) _config.ContainerPrefab = BackpackPrefab;
            else _config.ContainerPrefab = _config.ContainerPrefab.Trim();
            // Older configs have no file-log keys. Newtonsoft leaves the new bools at
            // their defaults (true) and keeps every value that is already in the file.
            if (string.IsNullOrWhiteSpace(_config.LogTimeZoneId)) _config.LogTimeZoneId = "America/New_York";
            else _config.LogTimeZoneId = _config.LogTimeZoneId.Trim();
            // 0 keeps restore records until an admin deletes the data file.
            if (_config.RestoreKeepDays < 0) _config.RestoreKeepDays = 14;
            if (float.IsNaN(_config.RestoreBoxLifetimeHours) || _config.RestoreBoxLifetimeHours < 0f)
                _config.RestoreBoxLifetimeHours = 0f;
            if (_config.RestoreBoxLifetimeHours > 8760f) _config.RestoreBoxLifetimeHours = 8760f;
            SaveConfig();
        }

        protected override void SaveConfig()
        {
            Config.WriteObject(_config, true);
        }

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Prefix"] = "<color=#c9b27c>[Death Box]</color> ",
                ["StoredOne"] = "Your loot is in a protected box at {0}. /deathbox lists it.",
                ["StoredMany"] = "Your loot is in {0} protected boxes at {1}. /deathbox lists them.",
                ["Blocked"] = "This death box belongs to {0}.",
                ["Break"] = "You cannot break this death box.",
                ["None"] = "You have no death boxes.",
                ["NoPerm"] = "You do not have permission to use death boxes.",
                ["Header"] = "Your death boxes:",
                ["AdminHeader"] = "Death boxes for {0}:",
                ["Line"] = "{0}. {1} - {2} items - {3}",
                ["More"] = "... and {0} more. Stand at a box to loot it.",
                ["Expired"] = "A death box of yours reached its time limit and was removed.",
                ["NotAdmin"] = "You need the nightshadedeathbox.admin permission to look up another player.",
                ["BadId"] = "Usage: /deathbox   or   /deathbox <steamid>"
            }, this);
        }

        private void LoadData()
        {
            try
            {
                _store = Interface.Oxide.DataFileSystem.ReadObject<Store>(DataPath) ?? new Store();
            }
            catch (Exception ex)
            {
                PrintWarning("Death box data could not be read. Starting empty. " + ex.Message);
                _store = new Store();
            }
            if (_store.Boxes == null) _store.Boxes = new List<BoxRecord>();
            if (_store.NextGroupId < 1) _store.NextGroupId = 1;
            _nextGroup = _store.NextGroupId;
        }

        private void SaveData()
        {
            if (_store == null) _store = new Store();
            _store.NextGroupId = _nextGroup;
            _store.Boxes = new List<BoxRecord>(_byNet.Values);
            Interface.Oxide.DataFileSystem.WriteObject(DataPath, _store);
        }

        #endregion

        #region Hooks

        private void Init()
        {
            permission.RegisterPermission(PermUse, this);
            permission.RegisterPermission(PermAdmin, this);
            LoadData();
            LoadDeaths();
            cmd.AddChatCommand("deathbox", this, nameof(CmdDeathBoxChat));
            cmd.AddConsoleCommand("deathbox", this, nameof(CmdDeathBoxConsole));
            cmd.AddConsoleCommand("nsdeathbox.status", this, nameof(CmdStatusConsole));
            cmd.AddConsoleCommand("nsdeathbox.list", this, nameof(CmdListConsole));
            cmd.AddConsoleCommand("nsdeathbox.tp", this, nameof(CmdTpConsole));
            cmd.AddChatCommand("nsdeathbox.restore", this, nameof(CmdRestoreChat));
            cmd.AddConsoleCommand("nsdeathbox.restore", this, nameof(CmdRestoreConsole));
            cmd.AddChatCommand("nsdeathbox.deaths", this, nameof(CmdDeathsChat));
            cmd.AddConsoleCommand("nsdeathbox.deaths", this, nameof(CmdDeathsConsole));
            cmd.AddChatCommand("nsdeathbox.view", this, nameof(CmdViewChat));
            cmd.AddConsoleCommand("nsdeathbox.view", this, nameof(CmdViewConsole));
            cmd.AddChatCommand("nsdeathbox.importlog", this, nameof(CmdImportChat));
            cmd.AddConsoleCommand("nsdeathbox.importlog", this, nameof(CmdImportConsole));
        }

        private void OnServerInitialized()
        {
            bool wiped = ApplyWipe();
            if (wiped) DestroyWorldBoxes();
            else RebindWorld();
            _worldReady = true;
            _maintainTimer = timer.Every(60f, Maintain);
            WarnMissingDefaultPermission();
            Puts("NightshadeDeathBox " + PluginVersion.ToString() + ". Debug logging is " + (_config.DebugLogging ? "on" : "off")
                + ". NPC damage block is " + (_config != null && _config.BlockNpcDamage ? "on" : "off")
                + ". Container prefab: " + ContainerPrefabPath()
                + ". New boxes follow NightshadePVPWeekend.API_IsPvPActive (Eastern weekend, test clock, and nspvp.pvpweekend)."
                + " Admin locate: nsdeathbox.list [name|steamid], nsdeathbox.tp <netId|index>."
                + " Restore: nsdeathbox.restore <id> [here|player] [force], nsdeathbox.deaths <name|steamid> [count], nsdeathbox.view <id>, nsdeathbox.importlog [count]."
                + " Bag file log: " + BagLogStatus() + ".");
        }

        private void Unload()
        {
            FlushDeathLogs();
            _maintainTimer?.Destroy();
            RestoreNpcImmunity();
            KillAllMarkers();
            if (_worldReady) SaveData();
            if (_deathsReady) SaveDeaths();
            _npcImmunity = null;
        }

        private void OnServerSave()
        {
            if (_worldReady) SaveData();
            if (_deathsReady) SaveDeaths();
        }

        private void OnNewSave(string filename)
        {
            _wipeNoted = true;
            _byNet.Clear();
            _pending.Clear();
            _announce.Clear();
            _npcBlockLog.Clear();
            _previousProtection.Clear();
            KillAllMarkers();
            if (_store == null) _store = new Store();
            _store.Boxes.Clear();
            _store.SaveId = null;
            _nextGroup = 1;
            SaveData();
            // Death ids and restore records stay across a wipe. Only placed boxes are cleared.
            Puts("Map wipe: death boxes cleared.");
        }

        // BasePlayer.Die calls this hook before DropActive and BaseCombatEntity.Die.
        // CreateCorpse has not copied the inventory yet. The method stays void: any
        // non-null OnPlayerDeath result makes Carbon skip the rest of Die.
        private void OnPlayerDeath(BasePlayer player, HitInfo info)
        {
            HandleDeath(player, info);
        }

        private void OnEntityDeath(BasePlayer player, HitInfo info)
        {
            HandleDeath(player, info);
        }

        // Safe-zone sleeper removal and some plugin kills use this instead of OnEntityDeath.
        private void OnEntityKill(BasePlayer player)
        {
            HandleDeath(player, null);
        }

        private void OnEntityKill(DroppedItemContainer container)
        {
            Forget(container);
        }

        private void OnEntityKill(LootableCorpse corpse)
        {
            Forget(corpse);
        }

        private void OnPlayerCorpseSpawned(BasePlayer player, PlayerCorpse corpse)
        {
            ScheduleCorpse(corpse);
        }

        private void OnEntitySpawned(PlayerCorpse corpse)
        {
            ScheduleCorpse(corpse);
        }

        private void OnEntitySpawned(DroppedItemContainer container)
        {
            if (container == null || container.net == null || IsOurPrefab(container)) return;
            if (!string.Equals(container.ShortPrefabName, "item_drop_backpack", StringComparison.OrdinalIgnoreCase)) return;
            NoteRecent(container, container.playerSteamID);
            NextTick(() => AbsorbVanillaBackpack(container));
        }

        private void OnBackpackDropped(ulong ownerId, List<DroppedItemContainer> containers)
        {
            if (containers == null || containers.Count == 0) return;
            List<DroppedItemContainer> copy = new List<DroppedItemContainer>(containers);
            NextTick(() => AbsorbPluginBags(ownerId, copy));
        }

        private object CanLootEntity(BasePlayer player, DroppedItemContainer container)
        {
            return LootDecision(player, container);
        }

        private object CanLootEntity(BasePlayer player, StorageContainer container)
        {
            return LootDecision(player, container);
        }

        private object CanLootEntity(BasePlayer player, LootableCorpse corpse)
        {
            return LootDecision(player, corpse);
        }

        [HookMethod("API_IsNightshadeDeathBox")]
        public bool API_IsNightshadeDeathBox(BaseEntity entity)
        {
            if (IsVehicleAttachment(entity)) return false;
            return IsTracked(entity);
        }

        private void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            if (player == null || entity == null || IsVehicleAttachment(entity) || !IsTracked(entity)) return;
            BoxRecord record;
            if (!TryRecord(entity, out record) || CanAccess(player, record)) return;
            NextTick(() => CloseLoot(player, record));
        }

        private object CanMoveItem(Item item, PlayerInventory inventory, ItemContainerId targetContainerId, int targetSlot, int amount)
        {
            if (item == null) return null;
            BaseEntity entity = item.parent == null ? null : item.parent.entityOwner;
            if (entity == null || IsVehicleAttachment(entity) || !IsTracked(entity)) return null;
            BasePlayer player = inventory == null ? null : inventory.baseEntity;
            BoxRecord record;
            if (!TryRecord(entity, out record)) return null;
            if (player != null && CanAccess(player, record)) return null;
            return false;
        }

        // Carbon calls the overload whose argument type matches the entity. A single
        // BaseCombatEntity method is not enough for a dropped backpack or a wooden
        // box, the same way CanLootEntity needs one method per container type.
        // Every overload returns the same value, so they cannot conflict with each other.
        private object OnEntityTakeDamage(BaseEntity entity, HitInfo info)
        {
            return DamageDecision(entity, info);
        }

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            return DamageDecision(entity, info);
        }

        private object OnEntityTakeDamage(DroppedItemContainer entity, HitInfo info)
        {
            return DamageDecision(entity, info);
        }

        private object OnEntityTakeDamage(StorageContainer entity, HitInfo info)
        {
            return DamageDecision(entity, info);
        }

        private object OnEntityTakeDamage(LootableCorpse entity, HitInfo info)
        {
            return DamageDecision(entity, info);
        }

        // TruePVE asks this before its ruleset. false makes TruePVE return true from
        // OnEntityTakeDamage (cancel). true would force it to allow the hit. null
        // would let the weekend ruleset apply Bradley splash. Our own hook returns
        // that same true, so the two plugins agree and Carbon has no conflict.
        // Typed overloads match the entity Carbon actually passes, same as CanLootEntity.
        private object CanEntityTakeDamage(BaseEntity entity, HitInfo info)
        {
            return NpcDamageVote(entity, info);
        }

        private object CanEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            return NpcDamageVote(entity, info);
        }

        private object CanEntityTakeDamage(DroppedItemContainer entity, HitInfo info)
        {
            return NpcDamageVote(entity, info);
        }

        private object CanEntityTakeDamage(StorageContainer entity, HitInfo info)
        {
            return NpcDamageVote(entity, info);
        }

        private object CanEntityTakeDamage(LootableCorpse entity, HitInfo info)
        {
            return NpcDamageVote(entity, info);
        }

        private object NpcDamageVote(BaseEntity entity, HitInfo info)
        {
            if (entity == null || !IsTracked(entity)) return null;
            if (ShouldBlockDamage(info)) return false;
            return null;
        }

        private object DamageDecision(BaseEntity entity, HitInfo info)
        {
            if (entity == null || !IsTracked(entity)) return null;
            if (!ShouldBlockDamage(info)) return null;
            // A real player's hit stays the previous cancel: scale to zero, tell them, return true.
            if (IsRealPlayerDamage(info))
            {
                if (info != null && info.damageTypes != null) info.damageTypes.ScaleAll(0f);
                BasePlayer attacker = info == null ? null : info.InitiatorPlayer;
                BoxRecord record;
                if (attacker != null && attacker.userID.IsSteamId() && TryRecord(entity, out record))
                    Tell(attacker, "Break", record.OwnerName);
                return true;
            }
            ZeroDamage(info);
            Repair(entity);
            if (_config != null && _config.DebugLogging && IsNpcDamage(info))
                NoteNpcBlock(entity, info);
            return true;
        }

        private object canRemove(BasePlayer player, BaseEntity entity)
        {
            if (entity != null && IsTracked(entity)) return false;
            return null;
        }

        private object CanPickupEntity(BasePlayer player, BaseCombatEntity entity)
        {
            if (entity != null && IsTracked(entity)) return false;
            return null;
        }

        private void OnItemRemovedFromContainer(ItemContainer container, Item item)
        {
            BaseEntity entity = container == null ? null : container.entityOwner;
            if (entity == null || !IsTracked(entity)) return;
            NextTick(() => TryRemoveIfEmpty(entity));
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            if (player == null) return;
            timer.Once(3f, () =>
            {
                if (player == null || !player.IsConnected) return;
                SendMarkers(player);
                Announce(player);
            });
        }

        private void OnPlayerRespawned(BasePlayer player)
        {
            if (player == null) return;
            timer.Once(1f, () =>
            {
                if (player == null || !player.IsConnected) return;
                SendMarkers(player);
                Announce(player);
            });
        }

        private void OnPlayerSleepEnded(BasePlayer player)
        {
            if (player == null) return;
            timer.Once(1f, () =>
            {
                if (player == null || !player.IsConnected) return;
                Announce(player);
            });
        }

        #endregion

        #region Death

        private void HandleDeath(BasePlayer player, HitInfo info)
        {
            if (!IsLoggedPlayer(player)) return;
            PendingDeath existing;
            if (_pending.TryGetValue(player.userID, out existing) && existing != null && existing.Until >= Time.realtimeSinceStartup)
            {
                // OnEntityDeath and OnEntityKill follow OnPlayerDeath for the same death.
                // The first snapshot is the body, taken before CreateCorpse moves items.
                if (existing.Snapshot == null)
                {
                    existing.Snapshot = TakeDeathSnapshot(player, info);
                    AssignDeathRecord(existing.Snapshot);
                    existing.DeathId = existing.Snapshot == null ? 0L : existing.Snapshot.DeathId;
                }
                return;
            }

            DeathSnapshot snapshot = TakeDeathSnapshot(player, info);
            AssignDeathRecord(snapshot);
            DeathDecision decision = new DeathDecision
            {
                UserId = player.userID,
                Name = snapshot.Name,
                Place = FormatPos(snapshot.Position)
            };
            if (!_worldReady || player.IsDestroyed)
            {
                decision.Reason = !_worldReady ? "plugin not ready" : "player entity already destroyed";
                decision.PvpDetail = "not checked";
                HoldDecision(player.userID, decision, snapshot);
                return;
            }

            if (!ShouldConvert(player, info, decision))
            {
                if (decision.Reason != "missing nightshadedeathbox.use" && decision.Reason != "pvp weekend inactive" && decision.Reason != "plugin disabled" && _config.LogConversions && !_config.DebugLogging)
                    Puts("Skipped " + decision.Name + " (" + decision.UserId + "): " + decision.Reason);
                HoldDecision(player.userID, decision, snapshot);
                return;
            }

            PendingDeath session = new PendingDeath
            {
                UserId = player.userID,
                Name = decision.Name,
                Position = snapshot.Position,
                GroupId = NextGroup(),
                Spawned = 0,
                ItemsMoved = 0,
                Until = Time.realtimeSinceStartup + PendingSeconds,
                Convert = true,
                Decision = decision,
                Cause = DescribeCause(player, info),
                Snapshot = snapshot,
                DeathId = snapshot == null ? 0L : snapshot.DeathId
            };
            _pending[player.userID] = session;
            if (_config.ForceBackpackDrop) ForceBackpack(player, session);
            ulong ownerId = player.userID;
            // CreateCorpse has already copied the inventory when OnPlayerCorpseSpawned
            // runs. NextTick still catches a bag that spawned before this hook.
            NextTick(() => DrainRecent(ownerId));
            timer.Once(PendingSeconds, () => CloseDeath(ownerId));
        }

        // Every false path sets decision.Reason. Permission and the weekend gate used
        // to leave the reason null, which produced no console line at all.
        private bool ShouldConvert(BasePlayer player, HitInfo info, DeathDecision decision)
        {
            string pvpDetail;
            bool pvp = QueryPvp(out pvpDetail);
            decision.PvpActive = pvp;
            decision.PvpDetail = pvpDetail;
            decision.HasPermission = permission.UserHasPermission(player.UserIDString, PermUse);
            if (_config == null || !_config.Enabled)
            {
                decision.Reason = "plugin disabled";
                return false;
            }
            if (_config.OnlyDuringPvpWeekend && !pvp)
            {
                decision.Reason = "pvp weekend inactive";
                return false;
            }
            if (!decision.HasPermission)
            {
                decision.Reason = "missing nightshadedeathbox.use";
                return false;
            }

            bool sleeping = player.IsSleeping();
            bool connected = player.IsConnected;
            if (sleeping && !connected)
            {
                if (!_config.ConvertDisconnectedSleepers) { decision.Reason = "disconnected sleeper"; return false; }
            }
            else if (sleeping)
            {
                if (!_config.ConvertConnectedSleepers) { decision.Reason = "connected sleeper"; return false; }
            }
            else if (!_config.ConvertAwakePlayers)
            {
                decision.Reason = "awake player";
                return false;
            }

            if (!_config.ProtectSuicideDeaths && IsExplicitSuicide(player, info))
            {
                decision.Reason = "explicit suicide";
                return false;
            }
            if (_config.SkipSafeZones && player.InSafeZone())
            {
                decision.Reason = "safe zone";
                return false;
            }
            if (_config.SkipEventZones && InEventZone(player, player.transform.position))
            {
                decision.Reason = "event or raid zone";
                return false;
            }
            decision.Reason = "accepted";
            return true;
        }

        // /kill while standing. A downed player, a bleed-out, and a sleeper are not this.
        private static bool IsExplicitSuicide(BasePlayer player, HitInfo info)
        {
            if (player == null || info == null || info.damageTypes == null) return false;
            if (player.IsSleeping() || player.IsWounded()) return false;
            if (player.HasPlayerFlag(BasePlayer.PlayerFlags.Wounded)) return false;
            if (info.damageTypes.Get(Rust.DamageType.Bleeding) > 0f) return false;
            if (info.damageTypes.GetMajorityDamageType() != Rust.DamageType.Suicide) return false;
            BasePlayer initiator = info.InitiatorPlayer;
            return initiator == null || initiator == player;
        }

        private bool QueryPvp(out string detail)
        {
            detail = "not checked";
            if (WeekendPlugin() == null || !WeekendPlugin().IsLoaded)
            {
                detail = "NightshadePVPWeekend not loaded";
                if (!_raidWarned)
                {
                    _raidWarned = true;
                    PrintWarning("NightshadePVPWeekend is not loaded. Only During PvP Weekend is on, so no new death boxes will be created.");
                }
                return false;
            }
            try
            {
                object value = WeekendPlugin().Call("API_IsPvPActive");
                if (value is bool)
                {
                    bool active = (bool)value;
                    detail = active ? "API true" : "API false";
                    return active;
                }
                detail = value == null ? "API returned null" : "API returned " + value.GetType().Name;
                return false;
            }
            catch (Exception ex)
            {
                detail = "API failed: " + ex.Message;
                PrintWarning("API_IsPvPActive failed: " + ex.Message);
                return false;
            }
        }

        private bool InEventZone(BasePlayer player, Vector3 position)
        {
            if (player != null && Interface.CallHook("isEventPlayer", player) != null) return true;
            if (CallBool(RaidableBases, "EventTerritory", position)) return true;
            if (CallBool(AbandonedBases, "EventTerritory", position)) return true;
            if (player != null && InDungeon(player)) return true;
            return InNightshadeRaidbaseZone(position);
        }

        private bool InDungeon(BasePlayer player)
        {
            if (DungeonEvents == null || !DungeonEvents.IsLoaded) return false;
            try
            {
                return DungeonEvents.Call("GetDungeonForPlayer", player) != null;
            }
            catch
            {
                return false;
            }
        }

        private bool InNightshadeRaidbaseZone(Vector3 position)
        {
            if (ZoneManager == null || !ZoneManager.IsLoaded) return false;
            string[] ids;
            try
            {
                ids = ZoneManager.Call("GetZoneIDs") as string[];
            }
            catch
            {
                return false;
            }
            if (ids == null) return false;
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i];
                if (string.IsNullOrEmpty(id) || id.IndexOf(RaidbaseZonePrefix, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (CallBool(ZoneManager, "IsPositionInZone", id, position)) return true;
            }
            return false;
        }

        private static bool CallBool(Plugin plugin, string method, params object[] args)
        {
            if (plugin == null || !plugin.IsLoaded) return false;
            try
            {
                object value = plugin.Call(method, args);
                return value is bool && (bool)value;
            }
            catch
            {
                return false;
            }
        }

        private void ForceBackpack(BasePlayer player, PendingDeath session)
        {
            if (player == null || Backpacks == null || !Backpacks.IsLoaded) 
            {
                if (_config.LogBackpackDiagnostics)
                    Puts("Backpack force skipped for " + session.UserId + ": Backpacks plugin is not loaded.");
                return;
            }
            try
            {
                object result = Backpacks.Call("API_DropBackpack", player);
                if (_config.LogBackpackDiagnostics)
                    Puts("API_DropBackpack for " + session.UserId + " returned " + (result == null ? "null" : result.GetType().Name) + ".");
            }
            catch (Exception ex)
            {
                PrintWarning("API_DropBackpack failed for " + session.UserId + ": " + ex.Message);
            }
        }

        #endregion

        #region Absorb

        private void ScheduleCorpse(PlayerCorpse corpse)
        {
            if (corpse == null || corpse.net == null) return;
            NoteRecent(corpse, corpse.playerSteamID);
            NextTick(() => AbsorbCorpse(corpse));
        }

        private void AbsorbCorpse(PlayerCorpse corpse)
        {
            if (corpse == null || corpse.IsDestroyed || corpse.net == null) return;
            PendingDeath session;
            // A skipped death stays in _pending so the decision can be logged, but Convert
            // is false. Touching that corpse deletes the vanilla loot. Only a real conversion may move items.
            if (!_pending.TryGetValue(corpse.playerSteamID, out session) || session == null || session.Until < Time.realtimeSinceStartup)
                return;
            // A skipped death still records the vanilla corpse for the death log.
            // Convert stays false, so the loot is not moved.
            if (!session.Convert)
            {
                NoteVanilla(session, corpse, "vanilla corpse");
                return;
            }
            if (corpse.containers == null)
            {
                NoteVanilla(session, corpse, "corpse with no containers");
                return;
            }
            if (IsEmptyCorpse(corpse))
            {
                // Do not mark the corpse seen. TakeFrom has normally already run, but a
                // later pass can still move items if they land after this tick.
                NoteVanilla(session, corpse, "empty corpse");
                return;
            }
            if (!_seenSources.Add(corpse.net.ID.Value)) return;
            ForgetVanilla(session, corpse.net.ID.Value);
            List<Item> items = TakeCorpseItems(corpse);
            int moved = MoveItems(session, items);
            if (moved > 0 && IsEmptyCorpse(corpse))
            {
                // DoServerDestroy spawns item_drop_backpack unless blockBagDrop is set.
                corpse.blockBagDrop = true;
                Puts("Removed vanilla corpse after moving its loot into a death box. owner " + session.Name + " (" + session.UserId.ToString(CultureInfo.InvariantCulture) + ") net " + corpse.net.ID.Value.ToString(CultureInfo.InvariantCulture) + " pos " + FormatPos(corpse.transform.position) + " grid " + GridOf(corpse.transform.position) + " items moved " + moved.ToString(CultureInfo.InvariantCulture) + ".");
                corpse.Kill();
            }
            else if (!IsEmptyCorpse(corpse))
            {
                // Cap was hit. Keep the leftover private instead of leaving a public corpse.
                TrackOverflow(session, corpse);
                HoldCorpse(corpse);
            }
            else
            {
                NoteVanilla(session, corpse, "corpse");
            }
            FinishAbsorb(session, moved, "corpse");
        }

        private void AbsorbVanillaBackpack(DroppedItemContainer container)
        {
            if (container == null || container.IsDestroyed || container.net == null) return;
            if (IsOurPrefab(container) || IsTracked(container)) return;
            if (!string.Equals(container.ShortPrefabName, "item_drop_backpack", StringComparison.OrdinalIgnoreCase)) return;
            NoteRecent(container, container.playerSteamID);
            PendingDeath session;
            if (!_pending.TryGetValue(container.playerSteamID, out session) || session == null || session.Until < Time.realtimeSinceStartup)
                return;
            if (!session.Convert)
            {
                NoteVanilla(session, container, "vanilla backpack");
                return;
            }
            if (IsEmpty(container.inventory))
            {
                NoteVanilla(session, container, "empty vanilla backpack");
                return;
            }
            if (!_seenSources.Add(container.net.ID.Value)) return;
            ForgetVanilla(session, container.net.ID.Value);
            int moved = AbsorbSource(session, container);
            if (moved <= 0) NoteVanilla(session, container, "vanilla backpack");
            FinishAbsorb(session, moved, "vanilla backpack");
        }

        private void AbsorbPluginBags(ulong ownerId, List<DroppedItemContainer> containers)
        {
            PendingDeath session;
            bool pending = _pending.TryGetValue(ownerId, out session) && session != null && session.Until >= Time.realtimeSinceStartup;
            if (pending && !session.Convert)
            {
                if (_config != null && _config.DebugLogging)
                    Puts("Left a plugin backpack untouched for " + ownerId.ToString(CultureInfo.InvariantCulture) + ". This death was skipped (" + (session.Decision == null ? "no decision" : session.Decision.Reason) + ").");
                return;
            }
            if (!pending)
            {
                if (!_config.ConvertSeparateBackpacks) return;
                BasePlayer player = FindPlayer(ownerId);
                DeathDecision separate = new DeathDecision
                {
                    UserId = ownerId,
                    Name = player == null || string.IsNullOrEmpty(player.displayName) ? ownerId.ToString() : player.displayName,
                    Place = player == null ? "unknown" : FormatPos(player.transform.position)
                };
                if (player == null || !ShouldConvert(player, null, separate))
                {
                    if (_config.LogBackpackDiagnostics)
                        Puts("Separate backpack for " + ownerId + " was not converted" + (player == null ? "." : ": " + separate.Reason));
                    return;
                }
                Vector3 where = player.transform.position;
                for (int i = 0; i < containers.Count; i++)
                {
                    if (containers[i] != null && !containers[i].IsDestroyed)
                    {
                        where = containers[i].transform.position;
                        break;
                    }
                }
                // Not stored in _pending. A manual drop must not swallow a real death in the next few seconds.
                session = new PendingDeath
                {
                    UserId = ownerId,
                    Name = string.IsNullOrEmpty(player.displayName) ? ownerId.ToString() : player.displayName,
                    Position = where,
                    GroupId = NextGroup(),
                    Spawned = 0,
                    Convert = true,
                    Until = Time.realtimeSinceStartup + PendingSeconds
                };
            }

            int moved = 0;
            for (int i = 0; i < containers.Count; i++)
            {
                DroppedItemContainer container = containers[i];
                if (container == null || container.IsDestroyed || container.net == null) continue;
                if (!_seenSources.Add(container.net.ID.Value)) continue;
                moved += AbsorbSource(session, container);
            }
            if (moved > 0) FinishAbsorb(session, moved, "plugin backpack");
        }

        private void NoteRecent(BaseEntity entity, ulong ownerId)
        {
            if (entity == null || entity.net == null || ownerId == 0UL) return;
            ulong netId = entity.net.ID.Value;
            float until = Time.realtimeSinceStartup + 5f;
            for (int i = 0; i < _recent.Count; i++)
            {
                if (_recent[i].NetId != netId) continue;
                _recent[i].Until = until;
                return;
            }
            _recent.Add(new RecentSource { NetId = netId, OwnerId = ownerId, Until = until });
        }

        private void DrainRecent(ulong ownerId)
        {
            for (int i = _recent.Count - 1; i >= 0; i--)
            {
                RecentSource source = _recent[i];
                if (source.Until < Time.realtimeSinceStartup)
                {
                    _recent.RemoveAt(i);
                    continue;
                }
                if (source.OwnerId != ownerId) continue;
                _recent.RemoveAt(i);
                BaseEntity entity = FindEntity(source.NetId);
                if (entity == null || entity.IsDestroyed) continue;
                PlayerCorpse corpse = entity as PlayerCorpse;
                if (corpse != null) AbsorbCorpse(corpse);
                else
                {
                    DroppedItemContainer drop = entity as DroppedItemContainer;
                    if (drop != null) AbsorbVanillaBackpack(drop);
                }
            }
        }

        private int AbsorbSource(PendingDeath session, DroppedItemContainer source)
        {
            List<Item> items = TakeContainer(source.inventory);
            int moved = MoveItems(session, items);
            if (IsEmpty(source.inventory))
            {
                Puts("Removed dropped backpack after moving its loot into a death box. owner " + session.Name + " (" + session.UserId.ToString(CultureInfo.InvariantCulture) + ") net " + source.net.ID.Value.ToString(CultureInfo.InvariantCulture) + " pos " + FormatPos(source.transform.position) + " grid " + GridOf(source.transform.position) + " items moved " + moved.ToString(CultureInfo.InvariantCulture) + ".");
                source.Kill();
            }
            else
            {
                TrackOverflow(session, source);
                HoldDrop(source);
            }
            return moved;
        }

        private int MoveItems(PendingDeath session, List<Item> items)
        {
            if (items == null || items.Count == 0) return 0;
            int moved = 0;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null) continue;
                BaseEntity box = FindOpenBox(session);
                if (box == null)
                {
                    if (session.Spawned >= _config.MaxBoxesPerDeath) break;
                    box = SpawnBox(session);
                }
                ItemContainer inventory = InventoryOf(box);
                if (box == null || inventory == null) break;
                if (!item.MoveToContainer(inventory))
                {
                    if (session.Spawned >= _config.MaxBoxesPerDeath) break;
                    BaseEntity next = SpawnBox(session);
                    ItemContainer nextInventory = InventoryOf(next);
                    if (next == null || nextInventory == null || !item.MoveToContainer(nextInventory))
                        break;
                }
                moved++;
            }
            session.ItemsMoved += moved;
            return moved;
        }

        private BaseEntity FindOpenBox(PendingDeath session)
        {
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record.GroupId != session.GroupId) continue;
                BaseEntity box = FindEntity(record.NetId);
                ItemContainer inventory = InventoryOf(box);
                if (box == null || inventory == null) continue;
                int count = inventory.itemList == null ? 0 : inventory.itemList.Count;
                if (count < inventory.capacity) return box;
            }
            return null;
        }

        private BaseEntity SpawnBox(PendingDeath session)
        {
            string prefab = ContainerPrefabPath();
            Vector3 position = Grounded(session.Position, session.Spawned);
            Quaternion rotation = Quaternion.Euler(0f, (session.Spawned * 35f) % 360f, 0f);
            BaseEntity entity = GameManager.server.CreateEntity(prefab, position, rotation);
            if (entity == null)
            {
                PrintWarning("Could not spawn a death box for " + session.UserId + " from " + prefab + ".");
                return null;
            }

            DroppedItemContainer drop = entity as DroppedItemContainer;
            StorageContainer storage = entity as StorageContainer;
            if (drop == null && storage == null)
            {
                entity.Kill();
                PrintWarning("Death box prefab is not a dropped backpack or a storage container: " + prefab);
                return null;
            }

            if (drop != null)
            {
                drop.lootPanelName = LootPanel;
                drop.playerName = DeathBagName(session);
                drop.playerSteamID = 0UL;
                drop.inventory = new ItemContainer();
                drop.inventory.ServerInitialize(null, BoxSlots);
                drop.inventory.GiveUID();
                drop.inventory.entityOwner = drop;
                drop.inventory.SetFlag(ItemContainer.Flag.NoItemInput, true);
            }
            else
            {
                storage.inventorySlots = BoxSlots;
                storage.dropsLoot = false;
                storage.isLockable = false;
                storage.isMonitorable = false;
                storage.needsBuildingPrivilegeToUse = false;
                storage.requireAuthIfNotLocked = false;
                storage.canBeDemolished = false;
                storage.pickup.enabled = false;
            }

            entity.OwnerID = session.UserId;
            entity.skinID = MarkerSkin;
            entity.enableSaving = true;
            StripGroundWatch(entity);
            if (storage != null)
            {
                Decay decay = storage.GetComponent<Decay>();
                if (decay != null) UnityEngine.Object.Destroy(decay);
            }
            entity.Spawn();

            if (drop != null && drop.inventory != null)
            {
                drop.inventory.entityOwner = drop;
                if (drop.inventory.capacity < BoxSlots) drop.inventory.capacity = BoxSlots;
                drop.inventory.SetFlag(ItemContainer.Flag.NoItemInput, true);
                HoldDrop(drop);
            }
            if (storage != null)
            {
                storage.dropsLoot = false;
                storage.pickup.enabled = false;
                if (storage.inventory != null)
                {
                    storage.inventory.entityOwner = storage;
                    if (storage.inventory.capacity < BoxSlots) storage.inventory.capacity = BoxSlots;
                    storage.inventory.SetFlag(ItemContainer.Flag.NoItemInput, true);
                }
                StashContainer stash = storage as StashContainer;
                if (stash != null && stash.IsHidden()) stash.SetHidden(false);
            }

            if (entity.net == null)
            {
                entity.Kill();
                PrintWarning("Death box spawned without a net id for " + session.UserId + " and was discarded.");
                return null;
            }

            BoxRecord record = new BoxRecord
            {
                NetId = entity.net.ID.Value,
                OwnerId = session.UserId,
                OwnerName = session.Name,
                X = entity.transform.position.x,
                Y = entity.transform.position.y,
                Z = entity.transform.position.z,
                CreatedUtcTicks = DateTime.UtcNow.Ticks,
                GroupId = session.GroupId,
                DeathId = session.DeathId
            };
            _byNet[record.NetId] = record;
            session.Spawned++;
            ProtectContainer(entity);
            ReleaseTruePveClaim(entity);
            NoteCreated(session, entity);
            EnsureMarker(session, entity.transform.position);
            return entity;
        }

        private void TrackOverflow(PendingDeath session, BaseEntity entity)
        {
            if (entity == null || entity.net == null) return;
            if (_byNet.ContainsKey(entity.net.ID.Value)) return;
            DroppedItemContainer drop = entity as DroppedItemContainer;
            if (drop != null)
            {
                drop.playerName = DeathBagName(session);
                drop.playerSteamID = 0UL;
                drop.OwnerID = session.UserId;
                drop.skinID = MarkerSkin;
                drop.enableSaving = true;
                if (drop.inventory != null) drop.inventory.SetFlag(ItemContainer.Flag.NoItemInput, true);
            }
            else
            {
                entity.OwnerID = session.UserId;
                SuppressDestroyLoot(entity);
                ReleaseTruePveClaim(entity);
            }
            BoxRecord record = new BoxRecord
            {
                NetId = entity.net.ID.Value,
                OwnerId = session.UserId,
                OwnerName = session.Name,
                X = entity.transform.position.x,
                Y = entity.transform.position.y,
                Z = entity.transform.position.z,
                CreatedUtcTicks = DateTime.UtcNow.Ticks,
                GroupId = session.GroupId,
                DeathId = session.DeathId
            };
            _byNet[record.NetId] = record;
            ProtectContainer(entity);
            NoteCreated(session, entity);
            if (_config.LogConversions && !_config.DebugLogging)
                Puts("Death box cap (" + _config.MaxBoxesPerDeath + ") hit for " + session.UserId + ". Leftover container kept private.");
        }

        private void FinishAbsorb(PendingDeath session, int moved, string kind)
        {
            if (session == null || moved <= 0) return;
            _announce.Add(session.UserId);
            BasePlayer online = FindPlayer(session.UserId);
            if (online != null && online.IsConnected && !online.IsDead()) Announce(online);
            SaveData();
            if (_config.LogConversions && (session.Decision == null || !_config.DebugLogging))
                Puts("Stored " + moved + " items for " + session.Name + " (" + session.UserId + ") from " + kind + " at " + GridOf(session.Position) + ".");
        }

        private static List<Item> TakeContainer(ItemContainer container)
        {
            List<Item> items = new List<Item>();
            if (container == null || container.itemList == null) return items;
            for (int i = 0; i < container.itemList.Count; i++)
            {
                Item item = container.itemList[i];
                if (item != null) items.Add(item);
            }
            return items;
        }

        private static List<Item> TakeCorpseItems(PlayerCorpse corpse)
        {
            List<Item> items = new List<Item>();
            if (corpse == null || corpse.containers == null) return items;
            for (int i = 0; i < corpse.containers.Length; i++)
            {
                List<Item> part = TakeContainer(corpse.containers[i]);
                for (int n = 0; n < part.Count; n++) items.Add(part[n]);
            }
            return items;
        }

        private static bool IsEmpty(ItemContainer container)
        {
            return container == null || container.itemList == null || container.itemList.Count == 0;
        }

        private static bool IsEmptyCorpse(PlayerCorpse corpse)
        {
            if (corpse == null || corpse.containers == null) return true;
            for (int i = 0; i < corpse.containers.Length; i++)
            {
                if (!IsEmpty(corpse.containers[i])) return false;
            }
            return true;
        }

        #endregion

        #region Protection

        // null lets the open continue. true cancels it. false would also cancel,
        // but TruePVE returns true for the same deny and Carbon treats the two
        // boxed values as a hook conflict.
        // Fuel tanks, engine parts, and storage modules are children of the car.
        // A marked death box stays protected even if something parented it to a vehicle.
        private static bool IsVehicleAttachment(BaseEntity entity)
        {
            if (entity == null || IsMarked(entity)) return false;
            BaseEntity current = entity;
            for (int i = 0; i < 6 && current != null; i++)
            {
                if (current is BaseVehicle) return true;
                BaseEntity parent = current.GetParentEntity();
                if (parent == null || parent == current) break;
                current = parent;
            }
            return false;
        }

        private object LootDecision(BasePlayer player, BaseEntity entity)
        {
            if (IsVehicleAttachment(entity)) return null;
            BoxRecord record;
            if (!TryRecord(entity, out record)) return null;
            if (player != null && CanAccess(player, record)) return null;
            if (player != null) Tell(player, "Blocked", record.OwnerName);
            return true;
        }

        // TruePVE.CanLootEntity(DroppedItemContainer) passes playerSteamID into
        // isPlayerProtected. Zero is not a steam id, so TruePVE returns null.
        private static void ReleaseTruePveClaim(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return;
            DroppedItemContainer drop = entity as DroppedItemContainer;
            if (drop != null && drop.playerSteamID != 0UL)
            {
                drop.playerSteamID = 0UL;
                drop.SendNetworkUpdate();
            }
            LootableCorpse corpse = entity as LootableCorpse;
            if (corpse != null && corpse.playerSteamID != 0UL)
            {
                corpse.playerSteamID = 0UL;
                corpse.SendNetworkUpdate();
            }
        }

        private bool CanAccess(BasePlayer player, BoxRecord record)
        {
            if (player == null || record == null) return false;
            if (permission.UserHasPermission(player.UserIDString, PermAdmin)) return true;
            if (player.userID == record.OwnerId) return true;
            if (_config.AllowTeamToLoot && SameTeam(player.userID, record.OwnerId)) return true;
            return false;
        }

        private static bool SameTeam(ulong left, ulong right)
        {
            if (left == 0UL || right == 0UL || left == right) return false;
            RelationshipManager manager = RelationshipManager.ServerInstance;
            if (manager == null) return false;
            RelationshipManager.PlayerTeam team = manager.FindPlayersTeam(left);
            return team != null && team.members != null && team.members.Contains(right);
        }

        private void CloseLoot(BasePlayer player, BoxRecord record)
        {
            if (player == null || player.inventory == null || player.inventory.loot == null) return;
            player.inventory.loot.Clear();
            player.inventory.loot.MarkDirty();
            player.inventory.loot.SendImmediate();
            if (record != null) Tell(player, "Blocked", record.OwnerName);
        }

        private void Tell(BasePlayer player, string key, string ownerName)
        {
            if (player == null) return;
            float now = Time.realtimeSinceStartup;
            float next;
            if (_nextTell.TryGetValue(player.userID, out next) && next > now) return;
            _nextTell[player.userID] = now + 2f;
            player.ChatMessage(Msg("Prefix", player.UserIDString) + Msg(key, player.UserIDString, ownerName ?? "another player"));
        }

        private bool IsTracked(BaseEntity entity)
        {
            BoxRecord ignored;
            return TryRecord(entity, out ignored);
        }

        private bool TryRecord(BaseEntity entity, out BoxRecord record)
        {
            record = null;
            if (entity == null || entity.net == null) return false;
            return _byNet.TryGetValue(entity.net.ID.Value, out record);
        }

        // Real players, including a rocket or turret they own, stay on the old path.
        // NPC Bradley/heli/CH47 shells often have a null initiator and OwnerID 0.
        private bool ShouldBlockDamage(HitInfo info)
        {
            if (IsRealPlayerDamage(info)) return true;
            if (IsNpcDamage(info)) return _config == null || _config.BlockNpcDamage;
            return true;
        }

        private static bool IsRealPlayerDamage(HitInfo info)
        {
            if (info == null) return false;
            if (IsRealPlayer(info.InitiatorPlayer)) return true;
            if (IsRealPlayerOwned(info.Initiator, 0)) return true;
            if (IsRealPlayerOwned(info.WeaponPrefab, 0)) return true;
            return IsRealPlayerOwned(info.Weapon as BaseEntity, 0);
        }

        private static bool IsNpcDamage(HitInfo info)
        {
            if (info == null || IsRealPlayerDamage(info)) return false;
            if (ChainIsNpc(info.Initiator, 0)) return true;
            if (ChainIsNpc(info.WeaponPrefab, 0)) return true;
            if (ChainIsNpc(info.Weapon as BaseEntity, 0)) return true;
            if (info.Initiator != null || !IsBlast(info)) return false;
            BaseEntity weapon = info.WeaponPrefab != null ? info.WeaponPrefab : info.Weapon as BaseEntity;
            if (weapon == null) return false;
            if (ChainIsNpc(weapon.creatorEntity, 0)) return true;
            return weapon.OwnerID == 0UL && IsProjectileOrExplosive(weapon);
        }

        private static bool ChainIsNpc(BaseEntity entity, int depth)
        {
            if (entity == null || depth > 4) return false;
            if (IsRealPlayerOwned(entity, 0)) return false;
            if (IsNpcEntity(entity) || IsNpcOwnedProjectile(entity)) return true;
            if (ChainIsNpc(entity.creatorEntity, depth + 1)) return true;
            BaseEntity parent = entity.GetParentEntity();
            if (parent != null && parent != entity) return ChainIsNpc(parent, depth + 1);
            return false;
        }

        private static bool IsNpcOwnedProjectile(BaseEntity entity)
        {
            if (!IsProjectileOrExplosive(entity) || IsRealPlayerOwned(entity, 0)) return false;
            if (IsNpcEntity(entity)) return true;
            if (entity.creatorEntity != null && IsNpcEntity(entity.creatorEntity)) return true;
            return entity.OwnerID == 0UL;
        }

        private static bool IsNpcEntity(BaseEntity entity)
        {
            if (entity == null) return false;
            if (entity is BradleyAPC || entity is PatrolHelicopter || entity is CH47Helicopter || entity is NPCAutoTurret)
                return true;
            if (entity is NPCPlayer || entity is ScientistNPC) return true;
            BasePlayer player = entity as BasePlayer;
            if (player != null && (player.IsNpc || !player.userID.IsSteamId())) return true;
            string name = entity.ShortPrefabName;
            if (string.IsNullOrEmpty(name)) return false;
            if (name.Equals("maincannonshell", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Equals("bradleyapc", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.IndexOf("patrolhelicopter", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("ch47", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.StartsWith("rocket_heli", StringComparison.OrdinalIgnoreCase)) return true;
            return name.IndexOf("heli", StringComparison.OrdinalIgnoreCase) >= 0
                && name.IndexOf("napalm", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsProjectileOrExplosive(BaseEntity entity)
        {
            if (entity == null) return false;
            if (entity is TimedExplosive || entity is FireBall) return true;
            if (!entity.IsDestroyed && entity.GetComponent<ServerProjectile>() != null) return true;
            string name = entity.ShortPrefabName;
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("rocket", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("explosive", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("grenade", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return name.IndexOf("napalm", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsBlast(HitInfo info)
        {
            if (info == null || info.damageTypes == null) return false;
            if (info.damageTypes.Has(Rust.DamageType.Explosion) || info.damageTypes.Has(Rust.DamageType.AntiVehicle))
                return true;
            Rust.DamageType majority = info.damageTypes.GetMajorityDamageType();
            return majority == Rust.DamageType.Explosion || majority == Rust.DamageType.AntiVehicle;
        }

        private static bool IsRealPlayer(BasePlayer player)
        {
            return player != null && !player.IsNpc && player.userID.IsSteamId();
        }

        private static bool IsRealPlayerOwned(BaseEntity entity, int depth)
        {
            if (entity == null || depth > 4) return false;
            if (IsRealPlayer(entity as BasePlayer)) return true;
            if (IsRealPlayer(entity.creatorEntity as BasePlayer)) return true;
            if (entity.OwnerID.IsSteamId()) return true;
            BaseEntity parent = entity.GetParentEntity();
            if (parent != null && parent != entity) return IsRealPlayerOwned(parent, depth + 1);
            return false;
        }

        private static void ZeroDamage(HitInfo info)
        {
            if (info == null) return;
            if (info.damageTypes != null)
            {
                info.damageTypes.ScaleAll(0f);
                info.damageTypes.Clear();
            }
            info.HitEntity = null;
            info.DoHitEffects = false;
            info.DidHit = false;
        }

        private static void Repair(BaseEntity entity)
        {
            BaseCombatEntity combat = entity as BaseCombatEntity;
            if (combat == null || combat.IsDestroyed) return;
            float max = combat.MaxHealth();
            if (max > 0f && combat.health < max) combat.health = max;
        }

        private void NoteNpcBlock(BaseEntity entity, HitInfo info)
        {
            if (entity == null || entity.net == null) return;
            float now = Time.realtimeSinceStartup;
            float next;
            ulong id = entity.net.ID.Value;
            if (_npcBlockLog.TryGetValue(id, out next) && next > now) return;
            if (_npcBlockLog.Count > 128) _npcBlockLog.Clear();
            _npcBlockLog[id] = now + 5f;
            Puts("Blocked NPC damage to death box net " + id.ToString(CultureInfo.InvariantCulture) + " from " + DamageSourceName(info) + ".");
        }

        private static string DamageSourceName(HitInfo info)
        {
            if (info == null) return "unknown";
            BaseEntity source = info.Initiator != null ? info.Initiator : info.WeaponPrefab;
            if (source == null) source = info.Weapon as BaseEntity;
            if (source == null) return "unknown";
            if (!string.IsNullOrEmpty(source.ShortPrefabName)) return source.ShortPrefabName;
            return source.GetType().Name;
        }

        private void ProtectContainer(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return;
            BaseCombatEntity[] parts = entity.GetComponentsInChildren<BaseCombatEntity>(true);
            if (parts == null || parts.Length == 0)
            {
                ApplyShield(entity as BaseCombatEntity);
                return;
            }
            for (int i = 0; i < parts.Length; i++) ApplyShield(parts[i]);
        }

        private void ApplyShield(BaseCombatEntity combat)
        {
            if (combat == null || combat.IsDestroyed) return;
            int id = combat.GetInstanceID();
            bool blockNpc = _config == null || _config.BlockNpcDamage;
            if (!blockNpc)
            {
                ProtectionProperties previous;
                if (_previousProtection.TryGetValue(id, out previous) && combat.baseProtection == _npcImmunity)
                    combat.baseProtection = previous;
                _previousProtection.Remove(id);
                return;
            }
            ProtectionProperties shield = NpcImmunity();
            if (shield == null || combat.baseProtection == shield) return;
            _previousProtection[id] = combat.baseProtection;
            combat.baseProtection = shield;
        }

        // The game's own full resist. Its amounts array matches every current damage type,
        // including Bradley splash, so a blast that never enters OnEntityTakeDamage still hits zero.
        private ProtectionProperties NpcImmunity()
        {
            if (_npcImmunity != null) return _npcImmunity;
            _npcImmunity = ProtectionProperties.immortalProtection;
            return _npcImmunity;
        }

        private void RestoreNpcImmunity()
        {
            List<ulong> ids = new List<ulong>(_byNet.Keys);
            for (int i = 0; i < ids.Count; i++) RestoreShield(FindEntity(ids[i]));
            _previousProtection.Clear();
        }

        private void RestoreShield(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return;
            BaseCombatEntity[] parts = entity.GetComponentsInChildren<BaseCombatEntity>(true);
            if (parts == null) return;
            for (int i = 0; i < parts.Length; i++)
            {
                BaseCombatEntity combat = parts[i];
                if (combat == null) continue;
                int id = combat.GetInstanceID();
                ProtectionProperties previous;
                if (_previousProtection.TryGetValue(id, out previous) && combat.baseProtection == _npcImmunity)
                    combat.baseProtection = previous;
                _previousProtection.Remove(id);
            }
        }

        private void DropShield(BaseEntity entity)
        {
            if (entity == null) return;
            BaseCombatEntity[] parts = entity.GetComponentsInChildren<BaseCombatEntity>(true);
            if (parts == null) return;
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] != null) _previousProtection.Remove(parts[i].GetInstanceID());
            }
        }

        private static bool IsOurPrefab(DroppedItemContainer container)
        {
            return IsMarked(container);
        }

        private static bool IsMarked(BaseEntity entity)
        {
            if (entity == null) return false;
            if (entity.skinID == MarkerSkin) return true;
            DroppedItemContainer drop = entity as DroppedItemContainer;
            if (drop == null) return false;
            string name = drop.playerName;
            return !string.IsNullOrEmpty(name) && name.EndsWith(NameSuffix, StringComparison.Ordinal);
        }

        private static ulong MarkedOwner(BaseEntity entity)
        {
            if (entity == null) return 0UL;
            DroppedItemContainer drop = entity as DroppedItemContainer;
            if (drop != null && drop.playerSteamID != 0UL) return drop.playerSteamID;
            return entity.OwnerID;
        }

        private void TryRemoveIfEmpty(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return;
            if (!IsTracked(entity)) return;
            BoxRecord known;
            bool restoreBox = TryRecord(entity, out known) && known != null && known.Restore;
            if (!restoreBox && (_config == null || !_config.RemoveWhenEmpty)) return;
            if (!EntityEmpty(entity)) return;
            SuppressDestroyLoot(entity);
            NoteRemoval(entity, "owner emptied it");
            entity.Kill();
        }

        private static bool EntityEmpty(BaseEntity entity)
        {
            DroppedItemContainer drop = entity as DroppedItemContainer;
            if (drop != null) return IsEmpty(drop.inventory);
            LootableCorpse corpse = entity as LootableCorpse;
            if (corpse != null && corpse.containers != null)
            {
                for (int i = 0; i < corpse.containers.Length; i++)
                {
                    if (!IsEmpty(corpse.containers[i])) return false;
                }
                return true;
            }
            StorageContainer storage = entity as StorageContainer;
            if (storage != null) return IsEmpty(storage.inventory);
            return false;
        }

        private void Forget(BaseEntity entity)
        {
            if (entity == null || entity.net == null) return;
            BoxRecord record;
            if (!_byNet.TryGetValue(entity.net.ID.Value, out record)) return;
            string reason;
            if (!_removeReason.TryGetValue(entity.net.ID.Value, out reason) || string.IsNullOrEmpty(reason))
                reason = "entity destroyed";
            _removeReason.Remove(entity.net.ID.Value);
            LogRemoval(record, entity, reason);
            _byNet.Remove(entity.net.ID.Value);
            DropShield(entity);
            if (!GroupHasBoxes(record.GroupId)) KillMarker(record.GroupId);
            if (_worldReady) SaveData();
        }

        private void NoteRemoval(BaseEntity entity, string reason)
        {
            if (entity == null || entity.net == null || string.IsNullOrEmpty(reason)) return;
            _removeReason[entity.net.ID.Value] = reason;
        }

        private void LogRemoval(BoxRecord record, BaseEntity entity, string reason)
        {
            ulong netId = entity != null && entity.net != null ? entity.net.ID.Value : (record == null ? 0UL : record.NetId);
            Vector3 position = entity != null && entity.transform != null
                ? entity.transform.position
                : (record == null ? Vector3.zero : new Vector3(record.X, record.Y, record.Z));
            string name = record == null || string.IsNullOrEmpty(record.OwnerName) ? "unknown" : record.OwnerName;
            string id = record == null || record.OwnerId == 0UL ? "unknown" : record.OwnerId.ToString(CultureInfo.InvariantCulture);
            Puts("Removed death container. owner " + name + " (" + id + ") net " + netId.ToString(CultureInfo.InvariantCulture) + " pos " + FormatPos(position) + " grid " + GridOf(position) + " reason " + reason + ".");
            if (_config != null && _config.LogBagRemoval)
            {
                AppendBagLog("removed victim " + OneLine(name, 32) + " (" + OneLine(id, 24) + ")"
                    + " grid " + OneLine(GridOf(position), 16)
                    + " pos " + FormatPos(position)
                    + " net " + netId.ToString(CultureInfo.InvariantCulture)
                    + " reason " + OneLine(reason, 80));
            }
        }

        private bool GroupHasBoxes(long groupId)
        {
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record.GroupId == groupId) return true;
            }
            return false;
        }

        private void Maintain()
        {
            List<BaseEntity> remove = new List<BaseEntity>();
            List<ulong> missing = new List<ulong>();
            DateTime now = DateTime.UtcNow;
            double lifeHours = _config.MaxLifetimeHours;
            foreach (KeyValuePair<ulong, BoxRecord> pair in _byNet)
            {
                BaseEntity entity = FindEntity(pair.Key);
                if (entity == null || entity.IsDestroyed)
                {
                    missing.Add(pair.Key);
                    continue;
                }
                ReleaseTruePveClaim(entity);
                DroppedItemContainer drop = entity as DroppedItemContainer;
                if (drop != null) HoldDrop(drop);
                else HoldCorpse(entity as LootableCorpse);
                StorageContainer storage = entity as StorageContainer;
                if (storage != null)
                {
                    storage.dropsLoot = false;
                    StashContainer stash = storage as StashContainer;
                    if (stash != null && stash.IsHidden()) stash.SetHidden(false);
                }

                BoxRecord tracked = pair.Value;
                bool restoreBox = tracked != null && tracked.Restore;
                if (EntityEmpty(entity) && (restoreBox || _config.RemoveWhenEmpty))
                {
                    remove.Add(entity);
                    continue;
                }
                if (restoreBox)
                {
                    float restoreHours = _config == null ? 0f : _config.RestoreBoxLifetimeHours;
                    if (restoreHours > 0f && tracked.CreatedUtcTicks > 0L)
                    {
                        DateTime born = new DateTime(tracked.CreatedUtcTicks, DateTimeKind.Utc);
                        if ((now - born).TotalHours >= restoreHours) remove.Add(entity);
                    }
                    continue;
                }
                if (lifeHours > 0d && pair.Value.CreatedUtcTicks > 0L)
                {
                    DateTime created = new DateTime(pair.Value.CreatedUtcTicks, DateTimeKind.Utc);
                    if ((now - created).TotalHours >= lifeHours) remove.Add(entity);
                }
            }
            for (int i = 0; i < missing.Count; i++)
            {
                BoxRecord record;
                if (_byNet.TryGetValue(missing[i], out record))
                {
                    LogRemoval(record, null, "entity missing");
                    _byNet.Remove(missing[i]);
                    if (record != null && !GroupHasBoxes(record.GroupId)) KillMarker(record.GroupId);
                }
            }
            HashSet<ulong> expiredOwners = new HashSet<ulong>();
            for (int i = 0; i < remove.Count; i++)
            {
                BaseEntity entity = remove[i];
                if (entity == null || entity.IsDestroyed) continue;
                BoxRecord record;
                bool expired;
                if (TryRecord(entity, out record) && record != null && record.Restore)
                    expired = _config != null && _config.RestoreBoxLifetimeHours > 0f && !EntityEmpty(entity);
                else
                    expired = lifeHours > 0d && !EntityEmpty(entity);
                if (expired && record != null) expiredOwners.Add(record.OwnerId);
                SuppressDestroyLoot(entity);
                NoteRemoval(entity, expired ? "lifetime expired" : "empty during upkeep");
                entity.Kill();
            }
            foreach (ulong ownerId in expiredOwners)
            {
                BasePlayer owner = FindPlayer(ownerId);
                if (owner != null && owner.IsConnected)
                    owner.ChatMessage(Msg("Prefix", owner.UserIDString) + Msg("Expired", owner.UserIDString));
            }
            List<ulong> stalePending = new List<ulong>();
            foreach (KeyValuePair<ulong, PendingDeath> pair in _pending)
            {
                if (pair.Value == null || pair.Value.Until < Time.realtimeSinceStartup) stalePending.Add(pair.Key);
            }
            for (int i = 0; i < stalePending.Count; i++) CloseDeath(stalePending[i]);
            if (missing.Count > 0 || remove.Count > 0) SaveData();
            if (_seenSources.Count > 4000) _seenSources.Clear();
            for (int i = _recent.Count - 1; i >= 0; i--)
            {
                if (_recent[i].Until < Time.realtimeSinceStartup) _recent.RemoveAt(i);
            }
        }

        // LootableCorpse.DoServerDestroy drops containers as a backpack unless blockBagDrop
        // is set. DroppedItemContainer has no dropsLoot field; DoServerDestroy frees its inventory.
        private static void SuppressDestroyLoot(BaseEntity entity)
        {
            LootableCorpse corpse = entity as LootableCorpse;
            if (corpse != null) corpse.blockBagDrop = true;
            StorageContainer storage = entity as StorageContainer;
            if (storage != null) storage.dropsLoot = false;
        }

        private static void HoldDrop(DroppedItemContainer container)
        {
            if (container == null || container.IsDestroyed) return;
            container.ResetRemovalTime(HoldSeconds);
        }

        private static void HoldCorpse(LootableCorpse corpse)
        {
            if (corpse == null || corpse.IsDestroyed) return;
            try
            {
                InvokeRemoval(corpse, "ResetRemovalTime");
                InvokeRemoval(corpse, "ResetCorpseRemovalTime");
            }
            catch
            {
                // The compiled ResetRemovalTime(float) is on DroppedItemContainer.
                // Corpse leftovers only exist when the 48-slot cap is hit.
            }
        }

        private static void InvokeRemoval(object target, string methodName)
        {
            MethodInfo method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (method == null) return;
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 1 && parameters[0].ParameterType == typeof(float))
                method.Invoke(target, new object[] { HoldSeconds });
            else if (parameters.Length == 0)
                method.Invoke(target, null);
        }

        private static void StripGroundWatch(BaseEntity entity)
        {
            if (entity == null) return;
            GroundWatch watch = entity.GetComponent<GroundWatch>();
            if (watch != null) UnityEngine.Object.Destroy(watch);
            DestroyOnGroundMissing missing = entity.GetComponent<DestroyOnGroundMissing>();
            if (missing != null) UnityEngine.Object.Destroy(missing);
        }

        #endregion

        #region World bind

        private bool ApplyWipe()
        {
            if (_store == null) _store = new Store();
            string current = CurrentSaveId();
            bool changed = !string.IsNullOrEmpty(_store.SaveId) && !string.IsNullOrEmpty(current)
                && !string.Equals(_store.SaveId, current, StringComparison.Ordinal);
            bool cleared = _wipeNoted || changed;
            if (cleared)
            {
                if (_store.Boxes.Count > 0 || _byNet.Count > 0)
                    Puts("Death boxes cleared because the map save changed.");
                _byNet.Clear();
                _store.Boxes.Clear();
                _nextGroup = 1;
                KillAllMarkers();
            }
            if (!string.IsNullOrEmpty(current)) _store.SaveId = current;
            _wipeNoted = false;
            SaveData();
            return cleared;
        }

        private void DestroyWorldBoxes()
        {
            List<BaseEntity> kill = new List<BaseEntity>();
            foreach (BaseNetworkable net in BaseNetworkable.serverEntities)
            {
                BaseEntity entity = net as BaseEntity;
                if (entity == null || entity.IsDestroyed) continue;
                if (!(entity is DroppedItemContainer) && !(entity is StorageContainer)) continue;
                if (IsMarked(entity)) kill.Add(entity);
            }
            for (int i = 0; i < kill.Count; i++)
            {
                NoteRemoval(kill[i], "map wipe");
                kill[i].Kill();
            }
            if (kill.Count > 0) Puts("Removed " + kill.Count + " death boxes left on the new map.");
        }

        private static string CurrentSaveId()
        {
            try
            {
                long ticks = SaveRestore.SaveCreatedTime.Ticks;
                if (ticks <= 0L) return null;
                return ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
                return null;
            }
        }

        private void RebindWorld()
        {
            List<BaseEntity> found = new List<BaseEntity>();
            foreach (BaseNetworkable net in BaseNetworkable.serverEntities)
            {
                BaseEntity entity = net as BaseEntity;
                if (entity == null || entity.IsDestroyed || entity.net == null) continue;
                if (!(entity is DroppedItemContainer) && !(entity is StorageContainer)) continue;
                if (!IsMarked(entity)) continue;
                found.Add(entity);
            }

            List<BoxRecord> unused = new List<BoxRecord>();
            long maxGroup = 0;
            if (_store.Boxes != null)
            {
                for (int i = 0; i < _store.Boxes.Count; i++)
                {
                    BoxRecord record = _store.Boxes[i];
                    if (record == null) continue;
                    unused.Add(record);
                    if (record.GroupId > maxGroup) maxGroup = record.GroupId;
                }
            }
            if (_nextGroup <= maxGroup) _nextGroup = maxGroup + 1;

            _byNet.Clear();
            for (int i = 0; i < found.Count; i++)
            {
                BaseEntity container = found[i];
                BoxRecord record = TakeMatch(container, unused);
                if (record == null) record = Adopt(container);
                if (record == null) continue;
                record.NetId = container.net.ID.Value;
                record.X = container.transform.position.x;
                record.Y = container.transform.position.y;
                record.Z = container.transform.position.z;
                if (record.OwnerId == 0UL) record.OwnerId = MarkedOwner(container);
                _byNet[record.NetId] = record;
                container.enableSaving = true;
                ReleaseTruePveClaim(container);
                DroppedItemContainer drop = container as DroppedItemContainer;
                if (drop != null) HoldDrop(drop);
                StorageContainer storage = container as StorageContainer;
                if (storage != null)
                {
                    storage.dropsLoot = false;
                    storage.needsBuildingPrivilegeToUse = false;
                    storage.pickup.enabled = false;
                    Decay decay = storage.GetComponent<Decay>();
                    if (decay != null) UnityEngine.Object.Destroy(decay);
                }
                StripGroundWatch(container);
                ProtectContainer(container);
            }
            if (unused.Count > 0)
                Puts("Dropped " + unused.Count + " death box records whose containers are gone.");
            SaveData();
            RebuildMarkers();
            Puts("Rebound " + _byNet.Count + " death boxes.");
        }

        private static BoxRecord TakeMatch(BaseEntity container, List<BoxRecord> unused)
        {
            ulong netId = container.net.ID.Value;
            for (int i = 0; i < unused.Count; i++)
            {
                if (unused[i].NetId != netId) continue;
                BoxRecord exact = unused[i];
                unused.RemoveAt(i);
                return exact;
            }
            ulong owner = MarkedOwner(container);
            Vector3 position = container.transform.position;
            int best = -1;
            float bestDistance = 3f;
            for (int i = 0; i < unused.Count; i++)
            {
                BoxRecord record = unused[i];
                if (owner != 0UL && record.OwnerId != 0UL && record.OwnerId != owner) continue;
                float distance = Vector3.Distance(position, new Vector3(record.X, record.Y, record.Z));
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
            if (best < 0) return null;
            BoxRecord match = unused[best];
            unused.RemoveAt(best);
            return match;
        }

        private BoxRecord Adopt(BaseEntity container)
        {
            ulong owner = MarkedOwner(container);
            if (owner == 0UL) return null;
            DroppedItemContainer drop = container as DroppedItemContainer;
            string name = drop == null ? null : drop.playerName;
            if (!string.IsNullOrEmpty(name) && name.EndsWith(NameSuffix, StringComparison.Ordinal))
                name = name.Substring(0, name.Length - NameSuffix.Length).Trim();
            name = StripTrailingDeathId(name);
            if (string.IsNullOrEmpty(name)) name = owner.ToString();
            return new BoxRecord
            {
                OwnerId = owner,
                OwnerName = name,
                CreatedUtcTicks = DateTime.UtcNow.Ticks,
                GroupId = NextGroup()
            };
        }

        #endregion

        #region Marker and command

        private void EnsureMarker(PendingDeath session, Vector3 position)
        {
            if (!_config.MapMarker || session == null) return;
            if (_markerByGroup.ContainsKey(session.GroupId))
            {
                BasePlayer owner = FindPlayer(session.UserId);
                if (owner != null) SendMarkers(owner);
                return;
            }
            VendingMachineMapMarker marker = GameManager.server.CreateEntity(MarkerPrefab, position) as VendingMachineMapMarker;
            if (marker == null) return;
            marker.markerShopName = MarkerTitle(session);
            marker.enableSaving = false;
            marker.limitNetworking = true;
            marker.globalBroadcast = false;
            marker.Spawn();
            if (marker.net == null)
            {
                marker.Kill();
                return;
            }
            _markerByGroup[session.GroupId] = marker.net.ID.Value;
            BasePlayer player = FindPlayer(session.UserId);
            if (player != null) SendMarker(player, marker);
        }

        private void RebuildMarkers()
        {
            KillAllMarkers();
            if (!_config.MapMarker) return;
            Dictionary<long, BoxRecord> first = new Dictionary<long, BoxRecord>();
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record == null) continue;
                if (!first.ContainsKey(record.GroupId)) first[record.GroupId] = record;
            }
            foreach (KeyValuePair<long, BoxRecord> pair in first)
            {
                if (pair.Value != null && pair.Value.Restore) continue;
                PendingDeath session = new PendingDeath
                {
                    UserId = pair.Value.OwnerId,
                    Name = pair.Value.OwnerName,
                    DeathId = pair.Value.DeathId,
                    GroupId = pair.Key,
                    Position = new Vector3(pair.Value.X, pair.Value.Y, pair.Value.Z)
                };
                EnsureMarker(session, session.Position);
            }
        }

        private void SendMarkers(BasePlayer player)
        {
            if (player == null || !player.IsConnected || !_config.MapMarker) return;
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record.OwnerId != player.userID) continue;
                ulong markerId;
                if (!_markerByGroup.TryGetValue(record.GroupId, out markerId)) continue;
                VendingMachineMapMarker marker = FindEntity(markerId) as VendingMachineMapMarker;
                if (marker != null) SendMarker(player, marker);
            }
        }

        private static void SendMarker(BasePlayer player, VendingMachineMapMarker marker)
        {
            if (player == null || marker == null || marker.IsDestroyed) return;
            if (player.Connection == null) return;
            marker.SendAsSnapshot(player.Connection);
        }

        private void KillMarker(long groupId)
        {
            ulong markerId;
            if (!_markerByGroup.TryGetValue(groupId, out markerId)) return;
            _markerByGroup.Remove(groupId);
            BaseEntity marker = FindEntity(markerId);
            if (marker != null && !marker.IsDestroyed) marker.Kill();
        }

        private void KillAllMarkers()
        {
            foreach (ulong markerId in _markerByGroup.Values)
            {
                BaseEntity marker = FindEntity(markerId);
                if (marker != null && !marker.IsDestroyed) marker.Kill();
            }
            _markerByGroup.Clear();
        }

        private void Announce(BasePlayer player)
        {
            if (player == null || !_announce.Contains(player.userID)) return;
            int count = 0;
            string grid = "";
            long newest = 0L;
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record.OwnerId != player.userID) continue;
                count++;
                if (record.CreatedUtcTicks >= newest)
                {
                    newest = record.CreatedUtcTicks;
                    grid = GridOf(new Vector3(record.X, record.Y, record.Z));
                }
            }
            if (count == 0) return;
            _announce.Remove(player.userID);
            string text = count == 1
                ? Msg("StoredOne", player.UserIDString, grid)
                : Msg("StoredMany", player.UserIDString, count, grid);
            player.ChatMessage(Msg("Prefix", player.UserIDString) + text);
        }

        private void CmdDeathBoxChat(BasePlayer player, string command, string[] args)
        {
            if (args != null && args.Length > 0 && args[0].Equals("debug", StringComparison.OrdinalIgnoreCase))
            {
                ReplyStatus(player, null);
                return;
            }
            string who = args != null && args.Length > 0 ? args[0] : null;
            ShowList(player, who);
        }

        private void CmdDeathBoxConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null) return;
            if (arg.HasArgs() && string.Equals(arg.GetString(0), "debug", StringComparison.OrdinalIgnoreCase))
            {
                ReplyStatus(arg.Player(), arg);
                return;
            }
            BasePlayer player = arg.Player();
            if (player == null)
            {
                arg.ReplyWith("Use /deathbox in chat, nsdeathbox.list [name|steamid] to locate containers, or nsdeathbox.status for the last deaths.");
                return;
            }
            string who = arg.HasArgs() ? arg.GetString(0) : null;
            ShowList(player, who);
        }

        private void CmdStatusConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null) return;
            ReplyStatus(arg.Player(), arg);
        }

        private void ShowList(BasePlayer player, string who)
        {
            if (player == null) return;
            ulong ownerId = player.userID;
            string header = Msg("Header", player.UserIDString);
            if (!string.IsNullOrEmpty(who))
            {
                if (!permission.UserHasPermission(player.UserIDString, PermAdmin))
                {
                    player.ChatMessage(Msg("Prefix", player.UserIDString) + Msg("NotAdmin", player.UserIDString));
                    return;
                }
                ulong parsed;
                if (!ulong.TryParse(who, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                {
                    player.ChatMessage(Msg("Prefix", player.UserIDString) + Msg("BadId", player.UserIDString));
                    return;
                }
                ownerId = parsed;
                header = Msg("AdminHeader", player.UserIDString, ownerId.ToString(CultureInfo.InvariantCulture));
            }
            else if (!permission.UserHasPermission(player.UserIDString, PermUse) && !OwnsAny(player.userID))
            {
                player.ChatMessage(Msg("Prefix", player.UserIDString) + Msg("NoPerm", player.UserIDString));
                return;
            }

            List<BoxRecord> rows = new List<BoxRecord>();
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record.OwnerId == ownerId) rows.Add(record);
            }
            if (rows.Count == 0)
            {
                player.ChatMessage(Msg("Prefix", player.UserIDString) + Msg("None", player.UserIDString));
                return;
            }
            rows.Sort((a, b) => b.CreatedUtcTicks.CompareTo(a.CreatedUtcTicks));
            string body = Msg("Prefix", player.UserIDString) + header;
            int shown = Math.Min(rows.Count, 12);
            for (int i = 0; i < shown; i++)
            {
                BoxRecord record = rows[i];
                BaseEntity entity = FindEntity(record.NetId);
                Vector3 position = entity != null ? entity.transform.position : new Vector3(record.X, record.Y, record.Z);
                int items = CountItems(entity);
                body += "\n" + Msg("Line", player.UserIDString, (i + 1).ToString(CultureInfo.InvariantCulture), GridOf(position), items.ToString(CultureInfo.InvariantCulture), AgeOf(record.CreatedUtcTicks));
            }
            if (rows.Count > shown)
                body += "\n" + Msg("More", player.UserIDString, (rows.Count - shown).ToString(CultureInfo.InvariantCulture));
            player.ChatMessage(body);
        }

        private bool OwnsAny(ulong ownerId)
        {
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record.OwnerId == ownerId) return true;
            }
            return false;
        }

        private static int CountItems(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return 0;
            LootableCorpse corpse = entity as LootableCorpse;
            if (corpse != null && corpse.containers != null)
            {
                int count = 0;
                for (int i = 0; i < corpse.containers.Length; i++)
                {
                    ItemContainer container = corpse.containers[i];
                    if (container != null && container.itemList != null) count += container.itemList.Count;
                }
                return count;
            }
            ItemContainer inventory = InventoryOf(entity);
            if (inventory != null && inventory.itemList != null) return inventory.itemList.Count;
            return 0;
        }

        private static string AgeOf(long ticks)
        {
            if (ticks <= 0L) return "unknown age";
            TimeSpan age = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
            if (age.TotalMinutes < 1d) return "just now";
            if (age.TotalHours < 1d) return Math.Floor(age.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m ago";
            if (age.TotalDays < 2d) return Math.Floor(age.TotalHours).ToString(CultureInfo.InvariantCulture) + "h ago";
            return Math.Floor(age.TotalDays).ToString(CultureInfo.InvariantCulture) + "d ago";
        }

        // Server console and RCON may list every tracked container. A player needs
        // nightshadedeathbox.admin, which this plugin registers and does not grant.
        // nsdeathbox.tp is player F1 only. A number inside the last list is an index.
        // Any other number is a net ID. "net" and "index" force that choice.
        private void CmdListConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null || !AllowAdminConsole(arg)) return;
            string filter = JoinFilter(arg);
            List<BoxRecord> rows = CollectBoxes(filter);
            BasePlayer player = arg.Player();
            ulong callerId = 0UL;
            if (player != null) callerId = player.userID;
            RememberList(callerId, rows);
            arg.ReplyWith(FormatBoxList(rows, filter));
        }

        private void CmdTpConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null) return;
            BasePlayer player = arg.Player();
            if (player == null || arg.IsRcon || arg.Connection == null)
            {
                arg.ReplyWith("nsdeathbox.tp only works from a player's F1 console. Server console and RCON cannot teleport.");
                return;
            }
            if (!permission.UserHasPermission(player.UserIDString, PermAdmin))
            {
                arg.ReplyWith("You need the nightshadedeathbox.admin permission.");
                return;
            }
            string mode;
            string token;
            string usage;
            if (!TryParseTeleportArg(arg, out mode, out token, out usage))
            {
                arg.ReplyWith(usage);
                return;
            }
            BoxRecord record;
            string error;
            if (!TryResolveTeleport(player, mode, token, out record, out error))
            {
                arg.ReplyWith(error);
                return;
            }
            BaseEntity entity = FindEntity(record.NetId);
            bool alive = EntityAlive(entity);
            Vector3 position = BoxPosition(record, entity);
            TeleportAdmin(player, position + new Vector3(0f, 1.5f, 0f));
            string state = alive
                ? "Entity exists."
                : "Entity is STALE (missing). This is the last known position.";
            arg.ReplyWith("Teleported to death container. owner " + OwnerText(record)
                + " net " + record.NetId.ToString(CultureInfo.InvariantCulture)
                + " pos " + FormatPos(position)
                + " grid " + GridOf(position)
                + ". " + state);
        }

        private bool AllowAdminConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null) return false;
            if (arg.IsRcon || arg.Connection == null) return true;
            BasePlayer player = arg.Player();
            if (player == null) return true;
            if (permission.UserHasPermission(player.UserIDString, PermAdmin)) return true;
            arg.ReplyWith("You need the nightshadedeathbox.admin permission.");
            return false;
        }

        private static bool TryParseTeleportArg(ConsoleSystem.Arg arg, out string mode, out string token, out string error)
        {
            mode = "auto";
            token = null;
            error = "Usage: nsdeathbox.tp <netId|index>   or   nsdeathbox.tp net <netId>   or   nsdeathbox.tp index <n>";
            if (arg == null || !arg.HasArgs()) return false;
            string first = arg.GetString(0);
            if (string.IsNullOrEmpty(first)) return false;
            first = first.Trim();
            if (arg.HasArgs(2))
            {
                if (arg.HasArgs(3)) return false;
                string second = arg.GetString(1);
                if (string.IsNullOrEmpty(second)) return false;
                second = second.Trim();
                if (first.Equals("net", StringComparison.OrdinalIgnoreCase) || first.Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    mode = "net";
                    token = second;
                    return true;
                }
                if (first.Equals("index", StringComparison.OrdinalIgnoreCase) || first.Equals("line", StringComparison.OrdinalIgnoreCase))
                {
                    mode = "index";
                    token = second;
                    return true;
                }
                return false;
            }
            if (first.Length > 1 && first[0] == '#')
            {
                mode = "index";
                token = first.Substring(1);
                return true;
            }
            token = first;
            return true;
        }

        private bool TryResolveTeleport(BasePlayer player, string mode, string token, out BoxRecord record, out string error)
        {
            record = null;
            error = "Usage: nsdeathbox.tp <netId|index>   or   nsdeathbox.tp net <netId>   or   nsdeathbox.tp index <n>";
            ulong id;
            if (string.IsNullOrEmpty(token) || !ulong.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                return false;
            List<ulong> nets = ListNetsFor(player);
            bool asIndex = mode == "index" || (mode != "net" && id >= 1UL && id <= (ulong)nets.Count);
            if (asIndex)
            {
                if (nets.Count == 0 || id < 1UL || id > (ulong)nets.Count)
                {
                    error = nets.Count == 0
                        ? "There is no list index to use. Run nsdeathbox.list [name|steamid] first."
                        : "Index " + token + " is outside the list (1-" + nets.Count.ToString(CultureInfo.InvariantCulture) + "). Run nsdeathbox.list [name|steamid].";
                    return false;
                }
                ulong netId = nets[(int)id - 1];
                BoxRecord indexed;
                if (!_byNet.TryGetValue(netId, out indexed) || indexed == null)
                {
                    error = "List index " + token + " pointed at net " + netId.ToString(CultureInfo.InvariantCulture) + ", which is no longer tracked. Run nsdeathbox.list again.";
                    return false;
                }
                record = indexed;
                error = null;
                return true;
            }
            BoxRecord direct;
            if (_byNet.TryGetValue(id, out direct) && direct != null)
            {
                record = direct;
                error = null;
                return true;
            }
            error = "No death container with net ID " + token + ". Run nsdeathbox.list [name|steamid].";
            return false;
        }

        private List<ulong> ListNetsFor(BasePlayer player)
        {
            List<ulong> nets;
            if (player != null && _listedNets.TryGetValue(player.userID, out nets) && nets != null) return nets;
            return NetIdsOf(CollectBoxes(null));
        }

        private static string JoinFilter(ConsoleSystem.Arg arg)
        {
            if (arg == null || !arg.HasArgs()) return null;
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < 16 && arg.HasArgs(i + 1); i++)
            {
                string part = arg.GetString(i);
                if (string.IsNullOrEmpty(part)) continue;
                if (builder.Length > 0) builder.Append(' ');
                builder.Append(part.Trim());
            }
            if (builder.Length == 0) return null;
            string text = builder.ToString().Trim();
            return text.Length == 0 ? null : text;
        }

        private List<BoxRecord> CollectBoxes(string filter)
        {
            List<BoxRecord> rows = new List<BoxRecord>();
            foreach (BoxRecord record in _byNet.Values)
            {
                if (record == null || !MatchesFilter(record, filter)) continue;
                rows.Add(record);
            }
            rows.Sort(CompareBoxes);
            return rows;
        }

        private int CompareBoxes(BoxRecord left, BoxRecord right)
        {
            if (left == null && right == null) return 0;
            if (left == null) return 1;
            if (right == null) return -1;
            int name = string.Compare(OwnerDisplayName(left), OwnerDisplayName(right), StringComparison.OrdinalIgnoreCase);
            if (name != 0) return name;
            int owner = left.OwnerId.CompareTo(right.OwnerId);
            if (owner != 0) return owner;
            int created = right.CreatedUtcTicks.CompareTo(left.CreatedUtcTicks);
            if (created != 0) return created;
            return left.NetId.CompareTo(right.NetId);
        }

        private bool MatchesFilter(BoxRecord record, string filter)
        {
            if (record == null) return false;
            if (string.IsNullOrEmpty(filter)) return true;
            ulong steamId;
            if (TrySteamId(filter, out steamId)) return record.OwnerId == steamId;
            if (ContainsText(OwnerDisplayName(record), filter)) return true;
            return !string.IsNullOrEmpty(record.OwnerName) && ContainsText(record.OwnerName, filter);
        }

        private static bool TrySteamId(string text, out ulong steamId)
        {
            steamId = 0UL;
            if (string.IsNullOrEmpty(text) || text.Length < 17) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < '0' || c > '9') return false;
            }
            return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out steamId);
        }

        private static bool ContainsText(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return false;
            return haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void RememberList(ulong callerId, List<BoxRecord> rows)
        {
            _listedNets[callerId] = NetIdsOf(rows);
        }

        private static List<ulong> NetIdsOf(List<BoxRecord> rows)
        {
            List<ulong> nets = new List<ulong>();
            if (rows == null) return nets;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i] != null) nets.Add(rows[i].NetId);
            }
            return nets;
        }

        private string FormatBoxList(List<BoxRecord> rows, string filter)
        {
            int count = rows == null ? 0 : rows.Count;
            if (count == 0)
            {
                if (!string.IsNullOrEmpty(filter))
                    return "No containers found for " + OneLine(filter, 64) + ". Total: 0";
                return "No active death containers. Total: 0";
            }
            StringBuilder builder = new StringBuilder();
            builder.Append("NightshadeDeathBox ").Append(PluginVersion.ToString());
            if (!string.IsNullOrEmpty(filter))
                builder.Append(" matching \"").Append(OneLine(filter, 64)).Append("\"");
            for (int i = 0; i < count; i++)
            {
                builder.Append("\n");
                builder.Append(FormatBoxLine(i + 1, rows[i]));
            }
            builder.Append("\nTotal: ").Append(count.ToString(CultureInfo.InvariantCulture));
            return builder.ToString();
        }

        private string FormatBoxLine(int index, BoxRecord record)
        {
            BaseEntity entity = record == null ? null : FindEntity(record.NetId);
            bool alive = EntityAlive(entity);
            Vector3 position = BoxPosition(record, entity);
            string items = alive ? CountItems(entity).ToString(CultureInfo.InvariantCulture) : "n/a";
            string state = alive ? "exists" : "STALE";
            return index.ToString(CultureInfo.InvariantCulture)
                + ". " + FormatDeathId(record == null ? 0L : record.DeathId)
                + " owner " + OwnerText(record)
                + " net " + (record == null ? "0" : record.NetId.ToString(CultureInfo.InvariantCulture))
                + " pos " + FormatPos(position)
                + " grid " + GridOf(position)
                + " items " + items
                + " created " + CreatedText(record == null ? 0L : record.CreatedUtcTicks)
                + " remaining " + RemainingText(record)
                + " entity " + state;
        }

        private string OwnerText(BoxRecord record)
        {
            string id = record == null || record.OwnerId == 0UL
                ? "unknown"
                : record.OwnerId.ToString(CultureInfo.InvariantCulture);
            return OwnerDisplayName(record) + " (" + id + ")";
        }

        private string OwnerDisplayName(BoxRecord record)
        {
            if (record == null) return "unknown";
            if (record.OwnerId != 0UL)
            {
                BasePlayer owner = FindPlayer(record.OwnerId);
                if (owner != null)
                {
                    string live = OneLine(owner.displayName, 32);
                    if (live != "unknown") return live;
                }
            }
            return OneLine(record.OwnerName, 32);
        }

        private string RemainingText(BoxRecord record)
        {
            float hours = _config == null ? 0f : _config.MaxLifetimeHours;
            if (hours <= 0f) return "no timed expiry or unlock";
            if (record == null || record.CreatedUtcTicks <= 0L) return "unknown";
            DateTime created = new DateTime(record.CreatedUtcTicks, DateTimeKind.Utc);
            TimeSpan left = created.AddHours(hours) - DateTime.UtcNow;
            if (left.TotalSeconds <= 0d) return "expired, awaiting removal";
            return FormatDuration(left) + " until expiry";
        }

        private static string CreatedText(long ticks)
        {
            if (ticks <= 0L) return "unknown";
            DateTime at = new DateTime(ticks, DateTimeKind.Utc);
            return at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC (" + AgeOf(ticks) + ")";
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span.TotalSeconds < 1d) return "0s";
            if (span.TotalDays >= 2d)
                return Math.Floor(span.TotalDays).ToString(CultureInfo.InvariantCulture) + "d " + span.Hours.ToString(CultureInfo.InvariantCulture) + "h";
            if (span.TotalHours >= 1d)
                return Math.Floor(span.TotalHours).ToString(CultureInfo.InvariantCulture) + "h " + span.Minutes.ToString(CultureInfo.InvariantCulture) + "m";
            if (span.TotalMinutes >= 1d)
                return Math.Floor(span.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m " + span.Seconds.ToString(CultureInfo.InvariantCulture) + "s";
            return span.Seconds.ToString(CultureInfo.InvariantCulture) + "s";
        }

        private static Vector3 BoxPosition(BoxRecord record, BaseEntity entity)
        {
            if (entity != null && !entity.IsDestroyed && entity.transform != null) return entity.transform.position;
            if (record == null) return Vector3.zero;
            return new Vector3(record.X, record.Y, record.Z);
        }

        private static bool EntityAlive(BaseEntity entity)
        {
            return entity != null && !entity.IsDestroyed;
        }

        private static string OneLine(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || max < 1) return "unknown";
            StringBuilder builder = new StringBuilder(Math.Min(text.Length, max));
            for (int i = 0; i < text.Length && builder.Length < max; i++)
            {
                char c = text[i];
                if (c < 32 || c == '{' || c == '}') builder.Append(' ');
                else builder.Append(c);
            }
            string trimmed = builder.ToString().Trim();
            return trimmed.Length == 0 ? "unknown" : trimmed;
        }

        private static void TeleportAdmin(BasePlayer player, Vector3 dest)
        {
            if (player == null) return;
            player.PauseFlyHackDetection(5f);
            player.PauseSpeedHackDetection(5f);
            player.EnsureDismounted();
            if (player.HasParent()) player.SetParent(null, true, true);
            player.Teleport(dest);
        }

        #endregion

        #region Decisions

        // Records the skip. Convert stays false, so corpse and backpack hooks must not
        // move items or kill the body while this entry is alive.
        private void HoldDecision(ulong userId, DeathDecision decision, DeathSnapshot snapshot)
        {
            PendingDeath holder = new PendingDeath
            {
                UserId = userId,
                Name = decision == null ? "unknown" : decision.Name,
                Position = snapshot == null ? Vector3.zero : snapshot.Position,
                Until = Time.realtimeSinceStartup + PendingSeconds,
                Decision = decision,
                Snapshot = snapshot,
                DeathId = snapshot == null ? 0L : snapshot.DeathId
            };
            _pending[userId] = holder;
            PushDecision(decision);
            timer.Once(PendingSeconds, () =>
            {
                PendingDeath current;
                if (!_pending.TryGetValue(userId, out current) || current == null || !object.ReferenceEquals(current, holder))
                    return;
                WriteDeathInventory(current);
                if (current.Decision != null && current.Decision.Logged)
                    _pending.Remove(userId);
            });
        }

        private void CloseDeath(ulong userId)
        {
            PendingDeath session;
            if (!_pending.TryGetValue(userId, out session) || session == null) return;
            _pending.Remove(userId);
            if (session.CreatedNets != null && session.CreatedNets.Count > 0)
                LogCreatedBags(session);
            WriteDeathInventory(session);
            DeathDecision decision = session.Decision;
            if (decision == null || decision.Logged) return;
            decision.ItemsMoved = session.ItemsMoved;
            decision.BoxCount = session.CreatedNets.Count;
            decision.Created = DescribeNets(session.CreatedNets);
            decision.Vanilla = DescribeVanilla(session);
            if (session.CreatedNets.Count > 0) decision.Reason = "protected";
            else if (decision.Reason == "accepted") decision.Reason = "no protected container";
            PushDecision(decision);
        }

        private void PushDecision(DeathDecision decision)
        {
            if (decision == null || decision.Logged) return;
            decision.Logged = true;
            decision.AtUtc = DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture);
            _decisions.Insert(0, decision);
            while (_decisions.Count > DecisionLimit) _decisions.RemoveAt(_decisions.Count - 1);
            if (_config != null && _config.DebugLogging) Puts(FormatDecision(decision));
        }

        private void NoteCreated(PendingDeath session, BaseEntity entity)
        {
            if (session == null || entity == null || entity.net == null) return;
            ulong netId = entity.net.ID.Value;
            if (!session.CreatedNets.Contains(netId)) session.CreatedNets.Add(netId);
            ForgetVanilla(session, netId);
        }

        private static void NoteVanilla(PendingDeath session, BaseEntity entity, string kind)
        {
            if (session == null || entity == null || entity.net == null) return;
            ulong netId = entity.net.ID.Value;
            if (session.CreatedNets.Contains(netId)) return;
            for (int i = 0; i < session.Vanilla.Count; i++)
            {
                if (session.Vanilla[i].NetId == netId) return;
            }
            session.Vanilla.Add(new VanillaMark { NetId = netId, Kind = kind });
        }

        private static void ForgetVanilla(PendingDeath session, ulong netId)
        {
            if (session == null) return;
            for (int i = session.Vanilla.Count - 1; i >= 0; i--)
            {
                if (session.Vanilla[i].NetId == netId) session.Vanilla.RemoveAt(i);
            }
        }

        private string DescribeNets(List<ulong> nets)
        {
            if (nets == null || nets.Count == 0) return "none";
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < nets.Count; i++)
            {
                if (i > 0) builder.Append("; ");
                builder.Append(DescribeEntity(nets[i], null));
            }
            return builder.ToString();
        }

        private string DescribeVanilla(PendingDeath session)
        {
            if (session == null || session.Vanilla.Count == 0) return "none";
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < session.Vanilla.Count; i++)
            {
                if (i > 0) builder.Append("; ");
                VanillaMark mark = session.Vanilla[i];
                builder.Append(DescribeEntity(mark.NetId, mark.Kind));
            }
            return builder.ToString();
        }

        private string DescribeEntity(ulong netId, string kind)
        {
            BaseEntity entity = FindEntity(netId);
            string prefix = string.IsNullOrEmpty(kind) ? "net " : kind + " net ";
            string id = netId.ToString(CultureInfo.InvariantCulture);
            if (entity == null || entity.IsDestroyed)
                return prefix + id + " (gone)";
            return prefix + id + " at " + FormatPos(entity.transform.position)
                + " " + entity.ShortPrefabName + " (" + CountItems(entity).ToString(CultureInfo.InvariantCulture) + " items)";
        }

        private static string FormatDecision(DeathDecision decision)
        {
            string pvp = decision.PvpActive ? "yes" : "no";
            string perm = decision.HasPermission ? "yes" : "no";
            string tail;
            if (decision.Reason == "protected")
            {
                string boxes = decision.BoxCount.ToString(CultureInfo.InvariantCulture);
                string noun = decision.BoxCount == 1 ? "container" : "containers";
                tail = "protected " + decision.ItemsMoved.ToString(CultureInfo.InvariantCulture)
                    + " items in " + boxes + " " + noun + ": " + decision.Created + ". Vanilla left: " + decision.Vanilla + ".";
            }
            else if (decision.Reason == "no protected container")
            {
                string vanilla = string.IsNullOrEmpty(decision.Vanilla) || decision.Vanilla == "none"
                    ? "Loot left vanilla."
                    : "Loot left vanilla: " + decision.Vanilla + ".";
                tail = "skipped (" + decision.Reason + "). " + vanilla;
            }
            else
            {
                tail = "skipped (" + decision.Reason + "). Inventory, corpse, and backpack were not touched.";
            }
            return decision.Name + " (" + decision.UserId.ToString(CultureInfo.InvariantCulture) + ") at " + decision.Place
                + ": pvp=" + pvp + " (" + decision.PvpDetail + ") perm=" + perm + " -> " + tail;
        }

        private void ReplyStatus(BasePlayer player, ConsoleSystem.Arg arg)
        {
            if (player != null && !player.IsAdmin && !permission.UserHasPermission(player.UserIDString, PermAdmin))
            {
                string denied = "You need nightshadedeathbox.admin to read death box decisions.";
                if (arg != null) arg.ReplyWith(denied);
                else if (player != null) player.ChatMessage(Msg("Prefix", player.UserIDString) + denied);
                return;
            }
            string text = StatusText();
            if (arg != null) arg.ReplyWith(text);
            else if (player != null) player.ChatMessage(text);
        }

        private string StatusText()
        {
            string pvpDetail;
            bool pvp = QueryPvp(out pvpDetail);
            bool granted = false;
            try { granted = permission.GroupHasPermission("default", PermUse); }
            catch { granted = false; }
            StringBuilder builder = new StringBuilder();
            builder.Append("NightshadeDeathBox ").Append(PluginVersion.ToString());
            builder.Append("\nadmin: nsdeathbox.list [name|steamid]   nsdeathbox.tp <netId|index> (player F1 only)");
            builder.Append("\nrestore: nsdeathbox.restore <id> [here|player] [force]   nsdeathbox.deaths <name|steamid> [count]   nsdeathbox.view <id>   nsdeathbox.importlog [count]");
            builder.Append("\ncontainer prefab: ").Append(ContainerPrefabPath());
            builder.Append("\ndefault group nightshadedeathbox.use: ").Append(granted ? "yes" : "NO");
            builder.Append("\npvp active: ").Append(pvp ? "yes" : "no").Append(" (").Append(pvpDetail).Append(")");
            builder.Append("\ntracked containers: ").Append(_byNet.Count.ToString(CultureInfo.InvariantCulture));
            builder.Append("\ndebug logging: ").Append(_config != null && _config.DebugLogging ? "on" : "off");
            builder.Append("\nblock npc damage: ").Append(_config != null && _config.BlockNpcDamage ? "on" : "off");
            builder.Append("\nbag log: ").Append(BagLogStatus());
            builder.Append("\nlast deaths (newest first):");
            if (_decisions.Count == 0) builder.Append("\n(none since this load)");
            for (int i = 0; i < _decisions.Count; i++)
            {
                DeathDecision decision = _decisions[i];
                builder.Append("\n").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(". ");
                builder.Append(decision.AtUtc).Append(" ").Append(FormatDecision(decision));
            }
            return builder.ToString();
        }

        private void WarnMissingDefaultPermission()
        {
            bool granted;
            try { granted = permission.GroupHasPermission("default", PermUse); }
            catch (Exception ex)
            {
                PrintWarning("Could not read the default group's permissions: " + ex.Message);
                return;
            }
            if (granted) return;
            PrintWarning("The default group does not have nightshadedeathbox.use. Deaths for players without that permission are skipped and no protected container is created. Grant it with: c.grant group default nightshadedeathbox.use");
        }

        private string ContainerPrefabPath()
        {
            if (_config == null || string.IsNullOrWhiteSpace(_config.ContainerPrefab)) return BackpackPrefab;
            return _config.ContainerPrefab.Trim();
        }

        private static string FormatPos(Vector3 position)
        {
            return "(" + position.x.ToString("0.00", CultureInfo.InvariantCulture)
                + ", " + position.y.ToString("0.00", CultureInfo.InvariantCulture)
                + ", " + position.z.ToString("0.00", CultureInfo.InvariantCulture) + ")";
        }

        private static ItemContainer InventoryOf(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return null;
            DroppedItemContainer drop = entity as DroppedItemContainer;
            if (drop != null) return drop.inventory;
            StorageContainer storage = entity as StorageContainer;
            if (storage != null) return storage.inventory;
            return null;
        }

        #endregion

        #region File log

        // Daily file from Carbon.Core.Defines.GetLogsFolder(): carbon/logs/NightshadeDeathBox/YYYY-MM-DD.txt.
        // The date and the timestamp use "Log time zone id" (default America/New_York), not the host clock.
        // Carbon's LogToFile uses the host clock and a plugin-prefixed name, so this writer
        // appends the daily file directly and creates the directory when it is missing.
        // Creation is logged when the death session closes, after loot has moved.
        // Death inventory is snapshotted in OnPlayerDeath and written when that session closes.

        private void LogCreatedBags(PendingDeath session)
        {
            if (session == null || _config == null || !_config.LogBagCreation || session.CreatedNets == null) return;
            string victim = OneLine(session.Name, 32);
            string id = session.UserId == 0UL ? "unknown" : session.UserId.ToString(CultureInfo.InvariantCulture);
            string cause = OneLine(string.IsNullOrEmpty(session.Cause) ? "unknown" : session.Cause, 160);
            string team = TeamAccessText(session.UserId);
            for (int i = 0; i < session.CreatedNets.Count; i++)
            {
                ulong netId = session.CreatedNets[i];
                BaseEntity entity = FindEntity(netId);
                Vector3 position = entity != null && entity.transform != null ? entity.transform.position : session.Position;
                string items;
                try { items = SummarizeItems(entity); }
                catch { items = "0: unknown"; }
                string deathLabel = session.DeathId > 0L
                    ? "created death #" + session.DeathId.ToString(CultureInfo.InvariantCulture) + " victim "
                    : "created victim ";
                AppendBagLog(deathLabel + victim + " (" + id + ")"
                    + " cause " + cause
                    + " grid " + OneLine(GridOf(position), 16)
                    + " pos " + FormatPos(position)
                    + " net " + netId.ToString(CultureInfo.InvariantCulture)
                    + " items " + items
                    + " team " + team);
            }
        }

        private void AppendBagLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            try
            {
                DateTime local = LogNow();
                string directory = LogDirectory();
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".txt");
                string text = local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " " + OneLine(line, 4000) + "\n";
                lock (_logSync)
                {
                    using (StreamWriter writer = new StreamWriter(path, true, new UTF8Encoding(false)))
                        writer.Write(text);
                }
            }
            catch (Exception ex)
            {
                PrintWarning("Death box log write failed. " + ex.Message);
            }
        }

        private string BagLogStatus()
        {
            bool deaths = _config == null || _config.LogDeathInventory;
            bool create = _config == null || _config.LogBagCreation;
            bool remove = _config == null || _config.LogBagRemoval;
            string zone = _config == null || string.IsNullOrWhiteSpace(_config.LogTimeZoneId)
                ? "America/New_York"
                : _config.LogTimeZoneId.Trim();
            return "death inventory " + (deaths ? "on" : "off")
                + ", creation " + (create ? "on" : "off")
                + ", removal " + (remove ? "on" : "off")
                + ", " + LogDirectory() + "/YYYY-MM-DD.txt"
                + ", zone " + zone;
        }

        private string LogDirectory()
        {
            string root = null;
            try
            {
                root = Carbon.Core.Defines.GetLogsFolder();
            }
            catch (Exception ex)
            {
                if (!_logPathWarned)
                {
                    _logPathWarned = true;
                    PrintWarning("Carbon.Core.Defines.GetLogsFolder failed. Death box logs will use carbon/logs. " + ex.Message);
                }
            }
            if (string.IsNullOrEmpty(root)) root = Path.Combine("carbon", "logs");
            return Path.Combine(root, "NightshadeDeathBox");
        }

        private DateTime LogNow()
        {
            try
            {
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc), LogZone());
            }
            catch
            {
                return DateTime.UtcNow;
            }
        }

        private TimeZoneInfo LogZone()
        {
            string id = _config == null || string.IsNullOrWhiteSpace(_config.LogTimeZoneId)
                ? "America/New_York"
                : _config.LogTimeZoneId.Trim();
            if (_logZone != null && string.Equals(_logZoneId, id, StringComparison.Ordinal)) return _logZone;
            bool fallback;
            _logZone = ResolveLogZone(id, out fallback);
            _logZoneId = id;
            if (fallback && !_logZoneWarned)
            {
                _logZoneWarned = true;
                PrintWarning("Log time zone '" + id + "' was not found. Using " + _logZone.Id + " for death box logs.");
            }
            return _logZone;
        }

        private static TimeZoneInfo ResolveLogZone(string id, out bool fallback)
        {
            fallback = false;
            TimeZoneInfo zone = TryLogZone(id);
            if (zone != null) return zone;
            fallback = true;
            string[] ids = { "America/New_York", "Eastern Standard Time", "US/Eastern" };
            for (int i = 0; i < ids.Length; i++)
            {
                if (string.Equals(ids[i], id, StringComparison.OrdinalIgnoreCase)) continue;
                zone = TryLogZone(ids[i]);
                if (zone != null) return zone;
            }
            try
            {
                TimeZoneInfo.TransitionTime start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
                TimeZoneInfo.TransitionTime end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
                TimeZoneInfo.AdjustmentRule rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2007, 1, 1), new DateTime(9999, 12, 31), TimeSpan.FromHours(1), start, end);
                return TimeZoneInfo.CreateCustomTimeZone("Nightshade-Eastern", TimeSpan.FromHours(-5), "Eastern Time (fallback)", "Eastern Standard Time", "Eastern Daylight Time", new[] { rule });
            }
            catch
            {
                return TimeZoneInfo.CreateCustomTimeZone("Nightshade-Eastern-EST", TimeSpan.FromHours(-5), "Eastern Time (fixed EST)", "EST");
            }
        }

        private static TimeZoneInfo TryLogZone(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { return null; }
            catch (InvalidTimeZoneException) { return null; }
        }

        private string DescribeCause(BasePlayer player, HitInfo info)
        {
            try
            {
                if (info == null) return DescribeWithoutHit(player);
                if (IsExplicitSuicide(player, info)) return "suicide";
                Rust.DamageType majority = Rust.DamageType.Generic;
                if (info.damageTypes != null) majority = info.damageTypes.GetMajorityDamageType();
                if (majority == Rust.DamageType.Suicide) return "suicide";

                BasePlayer killer = info.InitiatorPlayer;
                if (IsRealPlayer(killer) && (player == null || killer.userID != player.userID))
                    return "killer " + PlayerLabel(killer.userID) + CauseVia(info);
                if (IsRealPlayer(killer) && player != null && killer.userID == player.userID)
                {
                    if (majority == Rust.DamageType.Fall) return "fall";
                    return "self" + CauseVia(info);
                }

                ulong ownerId = CauseOwner(info);
                if (ownerId != 0UL && (player == null || ownerId != player.userID))
                    return "killer " + PlayerLabel(ownerId) + CauseVia(info);
                if (ownerId != 0UL) return "self" + CauseVia(info);

                if (IsNpcDamage(info) || (killer != null && (killer.IsNpc || !killer.userID.IsSteamId())))
                    return "NPC " + OneLine(DamageSourceName(info), 48);

                if (majority == Rust.DamageType.Fall) return "fall";
                if (majority == Rust.DamageType.Bleeding) return "bleed";
                if (majority == Rust.DamageType.Drowned) return "drowned";
                if (majority == Rust.DamageType.Collision) return "collision";
                if (majority == Rust.DamageType.Hunger) return "hunger";
                if (majority == Rust.DamageType.Thirst) return "thirst";
                if (majority == Rust.DamageType.Cold || majority == Rust.DamageType.ColdExposure) return "cold";
                if (majority == Rust.DamageType.Heat) return "heat";
                if (majority == Rust.DamageType.Poison) return "poison";
                if (majority == Rust.DamageType.Radiation || majority == Rust.DamageType.RadiationExposure) return "radiation";
                string kind = majority.ToString().ToLowerInvariant();
                string source = DamageSourceName(info);
                if (source == "unknown") return kind;
                return kind + " " + OneLine(source, 48);
            }
            catch
            {
                return "unknown";
            }
        }

        // OnEntityKill has no HitInfo. lastDamage is the damage type on this build, not a HitInfo.
        private static string DescribeWithoutHit(BasePlayer player)
        {
            if (player == null) return "unknown";
            string kind = DamageKind(player.lastDamage.ToString());
            BaseEntity attacker = player.lastAttacker;
            if (attacker == null) return kind;
            BasePlayer killer = attacker as BasePlayer;
            if (IsRealPlayer(killer))
                return "killer " + PlayerLabel(killer.userID) + (kind == "unknown" ? "" : " " + kind);
            if (attacker.OwnerID.IsSteamId())
                return "killer " + PlayerLabel(attacker.OwnerID) + " via " + OneLine(attacker.ShortPrefabName, 48);
            if (IsNpcEntity(attacker) || (killer != null && (killer.IsNpc || !killer.userID.IsSteamId())))
                return "NPC " + OneLine(string.IsNullOrEmpty(attacker.ShortPrefabName) ? kind : attacker.ShortPrefabName, 48);
            if (string.IsNullOrEmpty(attacker.ShortPrefabName)) return kind;
            return (kind == "unknown" ? "" : kind + " ") + OneLine(attacker.ShortPrefabName, 48);
        }

        private static string DamageKind(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "unknown";
            if (raw.Equals("Bleeding", StringComparison.OrdinalIgnoreCase)) return "bleed";
            if (raw.Equals("Drowned", StringComparison.OrdinalIgnoreCase)) return "drowned";
            if (raw.Equals("Suicide", StringComparison.OrdinalIgnoreCase)) return "suicide";
            if (raw.Equals("Fall", StringComparison.OrdinalIgnoreCase)) return "fall";
            if (raw.Equals("Cold", StringComparison.OrdinalIgnoreCase) || raw.Equals("ColdExposure", StringComparison.OrdinalIgnoreCase)) return "cold";
            if (raw.Equals("Heat", StringComparison.OrdinalIgnoreCase)) return "heat";
            if (raw.Equals("Hunger", StringComparison.OrdinalIgnoreCase)) return "hunger";
            if (raw.Equals("Thirst", StringComparison.OrdinalIgnoreCase)) return "thirst";
            if (raw.Equals("Poison", StringComparison.OrdinalIgnoreCase)) return "poison";
            if (raw.Equals("Radiation", StringComparison.OrdinalIgnoreCase) || raw.Equals("RadiationExposure", StringComparison.OrdinalIgnoreCase)) return "radiation";
            if (raw.Equals("Collision", StringComparison.OrdinalIgnoreCase)) return "collision";
            if (raw.Equals("Explosion", StringComparison.OrdinalIgnoreCase)) return "explosion";
            if (raw.Equals("Bullet", StringComparison.OrdinalIgnoreCase)) return "bullet";
            if (raw.Equals("Slash", StringComparison.OrdinalIgnoreCase)) return "slash";
            if (raw.Equals("Blunt", StringComparison.OrdinalIgnoreCase)) return "blunt";
            if (raw.Equals("Stab", StringComparison.OrdinalIgnoreCase)) return "stab";
            if (raw.Equals("Bite", StringComparison.OrdinalIgnoreCase)) return "bite";
            if (raw.Equals("Arrow", StringComparison.OrdinalIgnoreCase)) return "arrow";
            if (raw.Equals("Generic", StringComparison.OrdinalIgnoreCase)) return "unknown";
            return raw.ToLowerInvariant();
        }

        private static ulong CauseOwner(HitInfo info)
        {
            if (info == null) return 0UL;
            BaseEntity owned = info.Initiator != null ? info.Initiator : info.WeaponPrefab;
            if (owned == null) owned = info.Weapon as BaseEntity;
            if (owned == null) return 0UL;
            if (owned.OwnerID.IsSteamId()) return owned.OwnerID;
            BasePlayer creator = owned.creatorEntity as BasePlayer;
            if (IsRealPlayer(creator)) return creator.userID;
            return 0UL;
        }

        private static string CauseVia(HitInfo info)
        {
            string source = DamageSourceName(info);
            if (string.IsNullOrEmpty(source) || source == "unknown") return "";
            if (source.IndexOf("player", StringComparison.OrdinalIgnoreCase) >= 0) return "";
            return " via " + OneLine(source, 48);
        }

        private string TeamAccessText(ulong ownerId)
        {
            try
            {
                if (_config == null || !_config.AllowTeamToLoot) return "off";
                if (ownerId == 0UL) return "none";
                RelationshipManager manager = RelationshipManager.ServerInstance;
                if (manager == null) return "none";
                RelationshipManager.PlayerTeam team = manager.FindPlayersTeam(ownerId);
                if (team == null || team.members == null || team.members.Count == 0) return "none";
                StringBuilder builder = new StringBuilder();
                int shown = 0;
                for (int i = 0; i < team.members.Count; i++)
                {
                    ulong memberId = team.members[i];
                    if (memberId == 0UL || memberId == ownerId) continue;
                    if (shown >= 8)
                    {
                        builder.Append(", and more");
                        break;
                    }
                    if (shown > 0) builder.Append(", ");
                    builder.Append(PlayerLabel(memberId));
                    shown++;
                }
                if (shown == 0) return "none";
                return OneLine(builder.ToString(), 400);
            }
            catch
            {
                return "unknown";
            }
        }

        private static string PlayerLabel(ulong userId)
        {
            string id = userId.ToString(CultureInfo.InvariantCulture);
            BasePlayer player = FindPlayer(userId);
            string name = player == null || string.IsNullOrEmpty(player.displayName) ? "offline" : player.displayName;
            return OneLine(name, 32) + " (" + id + ")";
        }

        private static string SummarizeItems(BaseEntity entity)
        {
            int count = CountItems(entity);
            string countText = count.ToString(CultureInfo.InvariantCulture);
            if (entity == null || entity.IsDestroyed) return countText + ": gone";
            List<string> names = new List<string>();
            List<int> amounts = new List<int>();
            LootableCorpse corpse = entity as LootableCorpse;
            if (corpse != null && corpse.containers != null)
            {
                for (int i = 0; i < corpse.containers.Length; i++)
                    AddItems(corpse.containers[i], names, amounts, 0);
            }
            else
            {
                AddItems(InventoryOf(entity), names, amounts, 0);
            }
            if (names.Count == 0) return countText + ": none";
            StringBuilder builder = new StringBuilder();
            builder.Append(countText).Append(": ");
            int shown = 0;
            for (int i = 0; i < names.Count; i++)
            {
                if (shown >= 60)
                {
                    builder.Append(", and ").Append((names.Count - i).ToString(CultureInfo.InvariantCulture)).Append(" more");
                    break;
                }
                if (shown > 0) builder.Append(", ");
                builder.Append(names[i]).Append(" x ").Append(amounts[i].ToString(CultureInfo.InvariantCulture));
                shown++;
            }
            return builder.ToString();
        }

        private static void AddItems(ItemContainer container, List<string> names, List<int> amounts, int depth)
        {
            if (container == null || container.itemList == null || depth > 3) return;
            for (int i = 0; i < container.itemList.Count; i++)
            {
                Item item = container.itemList[i];
                if (item == null) continue;
                string shortname = "unknown";
                if (item.info != null && !string.IsNullOrEmpty(item.info.shortname)) shortname = item.info.shortname;
                int amount = item.amount < 1 ? 1 : item.amount;
                int index = -1;
                for (int n = 0; n < names.Count; n++)
                {
                    if (string.Equals(names[n], shortname, StringComparison.Ordinal))
                    {
                        index = n;
                        break;
                    }
                }
                if (index < 0)
                {
                    names.Add(shortname);
                    amounts.Add(amount);
                }
                else amounts[index] = amounts[index] + amount;
                if (item.contents != null) AddItems(item.contents, names, amounts, depth + 1);
            }
        }

        // Steam64 floor is inclusive. NPCs and bot ids below it are not logged.
        private static bool IsLoggedPlayer(BasePlayer player)
        {
            if (player == null || player.IsNpc) return false;
            ulong id = player.userID;
            return id >= SteamIdMin;
        }

        private void FlushDeathLogs()
        {
            foreach (KeyValuePair<ulong, PendingDeath> pair in _pending)
            {
                if (pair.Value != null) WriteDeathInventory(pair.Value);
            }
        }

        private void WriteDeathInventory(PendingDeath session)
        {
            if (session == null || session.DeathLogged) return;
            session.DeathLogged = true;
            if (_config != null && !_config.LogDeathInventory) return;
            DeathSnapshot snapshot = session.Snapshot;
            if (snapshot == null) return;
            List<string> lines = new List<string>();
            lines.Add(FormatDeathHeader(session, snapshot));
            if (!string.IsNullOrEmpty(snapshot.Error))
                lines.Add("death items error " + OneLine(snapshot.Error, 200));
            lines.Add(FormatSlot("main", snapshot.Items));
            lines.Add(FormatSlot("belt", snapshot.Items));
            lines.Add(FormatSlot("wear", snapshot.Items));
            int total = snapshot.Items == null ? 0 : snapshot.Items.Count;
            lines.Add("death items total " + total.ToString(CultureInfo.InvariantCulture));
            AppendDeathEntry(lines);
        }

        private string FormatDeathHeader(PendingDeath session, DeathSnapshot snapshot)
        {
            string name = snapshot == null || string.IsNullOrEmpty(snapshot.Name) ? "unknown" : snapshot.Name;
            ulong userId = snapshot == null ? 0UL : snapshot.UserId;
            string id = userId == 0UL ? "unknown" : userId.ToString(CultureInfo.InvariantCulture);
            Vector3 position = snapshot == null ? Vector3.zero : snapshot.Position;
            string grid = snapshot == null || string.IsNullOrEmpty(snapshot.Grid) ? GridOf(position) : snapshot.Grid;
            string cause = snapshot == null || string.IsNullOrEmpty(snapshot.Cause) ? "unknown" : snapshot.Cause;
            string killer = snapshot == null || string.IsNullOrEmpty(snapshot.Killer) ? "none" : snapshot.Killer;
            string deathToken = snapshot != null && snapshot.DeathId > 0L
                ? "death #" + snapshot.DeathId.ToString(CultureInfo.InvariantCulture) + " player "
                : "death player ";
            return deathToken + OneLine(name, 32) + " (" + id + ")"
                + " pos " + FormatPos(position)
                + " grid " + OneLine(grid, 16)
                + " cause " + OneLine(cause, 48)
                + " killer " + OneLine(killer, 160)
                + " loot " + OneLine(DescribeLootOutcome(session), 2000);
        }

        private string DescribeLootOutcome(PendingDeath session)
        {
            if (session == null) return "vanilla corpse left";
            StringBuilder builder = new StringBuilder();
            int parts = 0;
            if (session.CreatedNets != null)
            {
                for (int i = 0; i < session.CreatedNets.Count; i++)
                {
                    if (parts > 0) builder.Append("; ");
                    builder.Append(DescribeDeathBox(session, session.CreatedNets[i]));
                    parts++;
                }
            }
            if (session.Vanilla != null)
            {
                for (int i = 0; i < session.Vanilla.Count; i++)
                {
                    if (parts > 0) builder.Append("; ");
                    builder.Append(DescribeVanillaLeft(session.Vanilla[i]));
                    parts++;
                }
            }
            if (parts == 0) return "vanilla corpse left";
            return builder.ToString();
        }

        private string DescribeDeathBox(PendingDeath session, ulong netId)
        {
            Vector3 position = session != null ? session.Position : Vector3.zero;
            BaseEntity entity = FindEntity(netId);
            if (entity != null && !entity.IsDestroyed && entity.transform != null)
                position = entity.transform.position;
            else
            {
                BoxRecord record;
                if (_byNet.TryGetValue(netId, out record) && record != null)
                    position = new Vector3(record.X, record.Y, record.Z);
            }
            return "deathbox created net " + netId.ToString(CultureInfo.InvariantCulture)
                + " at " + FormatPos(position)
                + " grid " + OneLine(GridOf(position), 16);
        }

        private string DescribeVanillaLeft(VanillaMark mark)
        {
            if (mark == null) return "vanilla corpse left";
            string label = "vanilla corpse left";
            if (!string.IsNullOrEmpty(mark.Kind) && mark.Kind.IndexOf("backpack", StringComparison.OrdinalIgnoreCase) >= 0)
                label = "vanilla backpack left";
            string id = mark.NetId.ToString(CultureInfo.InvariantCulture);
            BaseEntity entity = FindEntity(mark.NetId);
            if (entity == null || entity.IsDestroyed || entity.transform == null)
                return label + " net " + id;
            Vector3 position = entity.transform.position;
            return label + " net " + id
                + " at " + FormatPos(position)
                + " grid " + OneLine(GridOf(position), 16);
        }

        private static string FormatSlot(string slot, List<LoggedItem> items)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append("death items ");
            builder.Append(slot);
            builder.Append(": ");
            int shown = 0;
            int index = 0;
            int count = items == null ? 0 : items.Count;
            while (index < count)
            {
                LoggedItem item = items[index];
                if (item == null || item.Depth != 0 || !string.Equals(item.Slot, slot, StringComparison.Ordinal))
                {
                    index++;
                    continue;
                }
                if (shown > 0) builder.Append(", ");
                index = AppendItemTree(builder, items, index);
                shown++;
            }
            if (shown == 0) builder.Append("none");
            return builder.ToString();
        }

        private static int AppendItemTree(StringBuilder builder, List<LoggedItem> items, int index)
        {
            LoggedItem item = items[index];
            builder.Append(OneLine(item.Display, 48));
            builder.Append(" (");
            builder.Append(OneLine(item.Shortname, 48));
            builder.Append(") x ");
            builder.Append(item.Amount.ToString(CultureInfo.InvariantCulture));
            builder.Append(" skin ");
            builder.Append(item.Skin.ToString(CultureInfo.InvariantCulture));
            if (item.HasCondition)
            {
                builder.Append(" condition ");
                builder.Append(item.Condition.ToString("0.##", CultureInfo.InvariantCulture));
                builder.Append("/");
                builder.Append(item.MaxCondition.ToString("0.##", CultureInfo.InvariantCulture));
            }
            int cursor = index + 1;
            int children = 0;
            while (cursor < items.Count)
            {
                LoggedItem next = items[cursor];
                if (next == null)
                {
                    cursor++;
                    continue;
                }
                if (next.Depth <= item.Depth || !string.Equals(next.Slot, item.Slot, StringComparison.Ordinal))
                    break;
                if (next.Depth != item.Depth + 1)
                    break;
                if (children == 0) builder.Append(" [");
                else builder.Append(", ");
                cursor = AppendItemTree(builder, items, cursor);
                children++;
            }
            if (children > 0) builder.Append("]");
            return cursor;
        }

        private void AppendDeathEntry(List<string> lines)
        {
            if (lines == null || lines.Count == 0) return;
            try
            {
                DateTime local = LogNow();
                string directory = LogDirectory();
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".txt");
                string stamp = local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                StringBuilder builder = new StringBuilder();
                for (int i = 0; i < lines.Count; i++)
                {
                    builder.Append(stamp);
                    builder.Append(' ');
                    builder.Append(OneLine(lines[i], 12000));
                    builder.Append('\n');
                }
                lock (_logSync)
                {
                    using (StreamWriter writer = new StreamWriter(path, true, new UTF8Encoding(false)))
                        writer.Write(builder.ToString());
                }
            }
            catch (Exception ex)
            {
                PrintWarning("Death box log write failed. " + ex.Message);
            }
        }

        private DeathSnapshot TakeDeathSnapshot(BasePlayer player, HitInfo info)
        {
            DeathSnapshot snapshot = new DeathSnapshot();
            if (player == null) return snapshot;
            try
            {
                snapshot.UserId = player.userID;
                snapshot.Name = string.IsNullOrEmpty(player.displayName) ? player.userID.ToString() : player.displayName;
                if (player.transform != null) snapshot.Position = player.transform.position;
                snapshot.Grid = GridOf(snapshot.Position);
                string cause;
                string killer;
                ReadDeathFacts(player, info, out cause, out killer);
                snapshot.Cause = cause;
                snapshot.Killer = killer;
                PlayerInventory inventory = player.inventory;
                if (inventory != null)
                {
                    CollectContainer(inventory.containerMain, "main", snapshot.Items, 0);
                    CollectContainer(inventory.containerBelt, "belt", snapshot.Items, 0);
                    CollectContainer(inventory.containerWear, "wear", snapshot.Items, 0);
                    if (snapshot.Saved == null) snapshot.Saved = new List<SavedItem>();
                    CollectSaved(inventory.containerMain, "main", snapshot.Saved, 0);
                    CollectSaved(inventory.containerBelt, "belt", snapshot.Saved, 0);
                    CollectSaved(inventory.containerWear, "wear", snapshot.Saved, 0);
                    // Wear slot 7 is the backpack. Its items live on that item's contents,
                    // which the wear walk already nests. This only adds a backpack that
                    // GetAnyBackpack can see but containerWear.itemList does not.
                    EnsureBackpackSnapshot(inventory, snapshot);
                }
            }
            catch (Exception ex)
            {
                snapshot.Error = ex.Message;
            }
            return snapshot;
        }

        // The backpack is wear slot 7. containerWear already includes that item and,
        // through item.contents, everything inside it. This catches a backpack
        // GetAnyBackpack returns that is missing from containerWear.itemList.
        private static void EnsureBackpackSnapshot(PlayerInventory inventory, DeathSnapshot snapshot)
        {
            if (inventory == null || snapshot == null) return;
            Item backpack = null;
            try { backpack = inventory.GetAnyBackpack(); }
            catch { return; }
            if (backpack == null) return;
            ItemContainer wear = inventory.containerWear;
            if (wear != null && wear.itemList != null)
            {
                for (int i = 0; i < wear.itemList.Count; i++)
                {
                    if (wear.itemList[i] == backpack) return;
                }
            }
            if (snapshot.Saved == null) snapshot.Saved = new List<SavedItem>();
            SavedItem saved = ReadSavedItem(backpack, "wear", 0);
            if (saved != null) snapshot.Saved.Add(saved);
            if (snapshot.Items == null) snapshot.Items = new List<LoggedItem>();
            snapshot.Items.Add(ReadLoggedItem(backpack, "wear", 0));
            if (backpack.contents != null)
                CollectContainer(backpack.contents, "wear", snapshot.Items, 1);
        }

        private static void CollectContainer(ItemContainer container, string slot, List<LoggedItem> items, int depth)
        {
            if (container == null || container.itemList == null || items == null || depth > 8) return;
            for (int i = 0; i < container.itemList.Count; i++)
            {
                Item item = container.itemList[i];
                if (item == null) continue;
                items.Add(ReadLoggedItem(item, slot, depth));
                if (item.contents != null)
                    CollectContainer(item.contents, slot, items, depth + 1);
            }
        }

        private static LoggedItem ReadLoggedItem(Item item, string slot, int depth)
        {
            LoggedItem line = new LoggedItem();
            line.Slot = slot;
            line.Depth = depth;
            line.Amount = item.amount < 0 ? 0 : item.amount;
            line.Skin = item.skin;
            line.HasCondition = item.hasCondition;
            if (line.HasCondition)
            {
                line.Condition = item.condition;
                line.MaxCondition = item.maxCondition;
            }
            string shortname = "item";
            if (item.info != null && !string.IsNullOrEmpty(item.info.shortname))
                shortname = item.info.shortname;
            line.Shortname = shortname;
            string display = null;
            if (!string.IsNullOrEmpty(item.name)) display = item.name;
            else if (item.info != null && item.info.displayName != null && !string.IsNullOrEmpty(item.info.displayName.english))
                display = item.info.displayName.english;
            if (string.IsNullOrEmpty(display)) display = shortname;
            line.Display = display;
            return line;
        }

        private void ReadDeathFacts(BasePlayer player, HitInfo info, out string cause, out string killer)
        {
            cause = "unknown";
            killer = "none";
            try
            {
                if (info == null)
                {
                    ReadFactsWithoutHit(player, out cause, out killer);
                    return;
                }
                if (IsExplicitSuicide(player, info))
                {
                    cause = "suicide";
                    killer = "self";
                    return;
                }
                Rust.DamageType majority = Rust.DamageType.Generic;
                if (info.damageTypes != null) majority = info.damageTypes.GetMajorityDamageType();
                if (majority == Rust.DamageType.Suicide)
                {
                    cause = "suicide";
                    killer = "self";
                    return;
                }
                string kind = DamageKind(majority.ToString());
                string via = CauseVia(info);
                BasePlayer killerPlayer = info.InitiatorPlayer;
                if (IsRealPlayer(killerPlayer) && (player == null || killerPlayer.userID != player.userID))
                {
                    cause = kind;
                    killer = PlayerLabel(killerPlayer.userID) + via;
                    return;
                }
                if (IsRealPlayer(killerPlayer) && player != null && killerPlayer.userID == player.userID)
                {
                    cause = majority == Rust.DamageType.Fall ? "fall" : kind;
                    killer = "self";
                    return;
                }
                ulong ownerId = CauseOwner(info);
                if (ownerId != 0UL && (player == null || ownerId != player.userID))
                {
                    cause = kind;
                    string source = DamageSourceName(info);
                    killer = (source == "unknown" ? "entity" : OneLine(source, 48)) + " owner " + PlayerLabel(ownerId);
                    return;
                }
                if (ownerId != 0UL)
                {
                    cause = kind;
                    killer = "self";
                    return;
                }
                if (IsNpcDamage(info) || (killerPlayer != null && (killerPlayer.IsNpc || !killerPlayer.userID.IsSteamId())))
                {
                    cause = kind == "unknown" ? "npc" : kind;
                    killer = "npc " + OneLine(DamageSourceName(info), 48);
                    return;
                }
                string sourceName = DamageSourceName(info);
                cause = kind;
                if (!string.IsNullOrEmpty(sourceName) && sourceName != "unknown" && sourceName.IndexOf("player", StringComparison.OrdinalIgnoreCase) < 0)
                    killer = OneLine(sourceName, 48);
                else
                    killer = "none";
            }
            catch
            {
                cause = "unknown";
                killer = "none";
            }
        }

        private static void ReadFactsWithoutHit(BasePlayer player, out string cause, out string killer)
        {
            cause = "unknown";
            killer = "none";
            if (player == null) return;
            cause = DamageKind(player.lastDamage.ToString());
            BaseEntity attacker = player.lastAttacker;
            if (attacker == null) return;
            BasePlayer killerPlayer = attacker as BasePlayer;
            if (IsRealPlayer(killerPlayer))
            {
                if (player.userID == killerPlayer.userID) killer = "self";
                else killer = PlayerLabel(killerPlayer.userID);
                return;
            }
            if (attacker.OwnerID.IsSteamId())
            {
                string prefab = string.IsNullOrEmpty(attacker.ShortPrefabName) ? "entity" : attacker.ShortPrefabName;
                killer = OneLine(prefab, 48) + " owner " + PlayerLabel(attacker.OwnerID);
                return;
            }
            if (IsNpcEntity(attacker) || (killerPlayer != null && (killerPlayer.IsNpc || !killerPlayer.userID.IsSteamId())))
            {
                string prefab = string.IsNullOrEmpty(attacker.ShortPrefabName) ? "npc" : attacker.ShortPrefabName;
                killer = "npc " + OneLine(prefab, 48);
                return;
            }
            if (!string.IsNullOrEmpty(attacker.ShortPrefabName))
                killer = OneLine(attacker.ShortPrefabName, 48);
        }

        #endregion

        #region Restore

        private static string DeathBagName(PendingDeath session)
        {
            string name = TrimName(session == null ? null : session.Name);
            if (session != null && session.DeathId > 0L)
                return name + " #" + session.DeathId.ToString(CultureInfo.InvariantCulture) + NameSuffix;
            return name + NameSuffix;
        }

        private static string MarkerTitle(PendingDeath session)
        {
            string name = TrimName(session == null ? null : session.Name);
            if (session != null && session.DeathId > 0L)
                return name + " #" + session.DeathId.ToString(CultureInfo.InvariantCulture) + " Death Box";
            return name + " Death Box";
        }

        private static string StripTrailingDeathId(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            int hash = name.LastIndexOf(" #", StringComparison.Ordinal);
            if (hash <= 0) return name;
            for (int i = hash + 2; i < name.Length; i++)
            {
                char c = name[i];
                if (c < '0' || c > '9') return name;
            }
            string trimmed = name.Substring(0, hash).Trim();
            return trimmed.Length == 0 ? name : trimmed;
        }

        private static string FormatDeathId(long id)
        {
            if (id <= 0L) return "death -";
            return "death #" + id.ToString(CultureInfo.InvariantCulture);
        }

        private void LoadDeaths()
        {
            try
            {
                _counter = Interface.Oxide.DataFileSystem.ReadObject<IdCounter>(CounterDataPath) ?? new IdCounter();
            }
            catch (Exception ex)
            {
                PrintWarning("Death id counter could not be read. Starting at 1. " + ex.Message);
                _counter = new IdCounter();
            }
            if (_counter == null) _counter = new IdCounter();
            if (_counter.NextId < 1L) _counter.NextId = 1L;
            try
            {
                _deaths = Interface.Oxide.DataFileSystem.ReadObject<DeathFile>(DeathsDataPath) ?? new DeathFile();
            }
            catch (Exception ex)
            {
                PrintWarning("Death restore records could not be read. Starting empty. " + ex.Message);
                _deaths = new DeathFile();
            }
            if (_deaths == null) _deaths = new DeathFile();
            if (_deaths.Deaths == null) _deaths.Deaths = new List<DeathRecord>();
            _deathById.Clear();
            long maxId = 0L;
            for (int i = 0; i < _deaths.Deaths.Count; i++)
            {
                DeathRecord loaded = _deaths.Deaths[i];
                if (loaded == null || loaded.Id <= 0L) continue;
                _deathById[loaded.Id] = loaded;
                if (loaded.Id > maxId) maxId = loaded.Id;
            }
            bool counterMoved = false;
            if (_counter.NextId <= maxId)
            {
                _counter.NextId = maxId + 1L;
                counterMoved = true;
            }
            int before = _deaths.Deaths.Count;
            _deathsReady = true;
            PruneDeaths();
            if (counterMoved) SaveCounter();
            if (_deaths.Deaths.Count != before) SaveDeaths();
        }

        private void SaveDeaths()
        {
            if (!_deathsReady) return;
            if (_deaths == null) _deaths = new DeathFile();
            if (_deaths.Deaths == null) _deaths.Deaths = new List<DeathRecord>();
            Interface.Oxide.DataFileSystem.WriteObject(DeathsDataPath, _deaths);
        }

        private void SaveCounter()
        {
            if (_counter == null) _counter = new IdCounter();
            if (_counter.NextId < 1L) _counter.NextId = 1L;
            Interface.Oxide.DataFileSystem.WriteObject(CounterDataPath, _counter);
        }

        private long TakeDeathId()
        {
            if (_counter == null) _counter = new IdCounter();
            if (_counter.NextId < 1L) _counter.NextId = 1L;
            long id = _counter.NextId;
            _counter.NextId = id + 1L;
            SaveCounter();
            return id;
        }

        private void PruneDeaths()
        {
            if (_deaths == null || _deaths.Deaths == null) return;
            int days = _config == null ? 14 : _config.RestoreKeepDays;
            if (days <= 0) return;
            long cutoff = DateTime.UtcNow.AddDays(-days).Ticks;
            for (int i = _deaths.Deaths.Count - 1; i >= 0; i--)
            {
                DeathRecord old = _deaths.Deaths[i];
                if (!DeathExpired(old, cutoff)) continue;
                if (old != null) _deathById.Remove(old.Id);
                _deaths.Deaths.RemoveAt(i);
            }
        }

        private static bool DeathExpired(DeathRecord record, long cutoff)
        {
            if (record == null) return true;
            if (record.ImportedUtcTicks > 0L && record.ImportedUtcTicks >= cutoff) return false;
            if (record.UtcTicks <= 0L) return false;
            return record.UtcTicks < cutoff;
        }

        private void AssignDeathRecord(DeathSnapshot snapshot)
        {
            if (snapshot == null || snapshot.DeathId > 0L) return;
            if (snapshot.UserId < SteamIdMin) return;
            long id = TakeDeathId();
            snapshot.DeathId = id;
            DeathRecord record = new DeathRecord();
            record.Id = id;
            record.UtcTicks = DateTime.UtcNow.Ticks;
            record.UserId = snapshot.UserId;
            record.Name = snapshot.Name;
            record.X = snapshot.Position.x;
            record.Y = snapshot.Position.y;
            record.Z = snapshot.Position.z;
            record.Grid = snapshot.Grid;
            record.Cause = snapshot.Cause;
            record.Killer = snapshot.Killer;
            record.Error = snapshot.Error;
            record.Items = snapshot.Saved ?? new List<SavedItem>();
            AddDeath(record);
            PruneDeaths();
            SaveDeaths();
        }

        private void AddDeath(DeathRecord record)
        {
            if (record == null) return;
            if (_deaths == null) _deaths = new DeathFile();
            if (_deaths.Deaths == null) _deaths.Deaths = new List<DeathRecord>();
            _deaths.Deaths.Add(record);
            if (record.Id > 0L) _deathById[record.Id] = record;
        }

        private DeathRecord FindDeath(long id)
        {
            DeathRecord record;
            if (id > 0L && _deathById.TryGetValue(id, out record)) return record;
            return null;
        }

        private static void CollectSaved(ItemContainer container, string slot, List<SavedItem> items, int depth)
        {
            if (container == null || container.itemList == null || items == null || depth > 8) return;
            for (int i = 0; i < container.itemList.Count; i++)
            {
                Item item = container.itemList[i];
                if (item == null) continue;
                SavedItem saved = ReadSavedItem(item, slot, depth);
                if (saved != null) items.Add(saved);
            }
        }

        private static SavedItem ReadSavedItem(Item item, string slot, int depth)
        {
            if (item == null) return null;
            SavedItem saved = new SavedItem();
            if (depth == 0) saved.Slot = slot;
            saved.Position = item.position;
            saved.Amount = item.amount < 0 ? 0 : item.amount;
            saved.Skin = item.skin;
            saved.HasCondition = item.hasCondition;
            if (saved.HasCondition)
            {
                saved.Condition = item.condition;
                saved.MaxCondition = item.maxCondition;
            }
            if (!string.IsNullOrEmpty(item.name)) saved.Name = item.name;
            if (!string.IsNullOrEmpty(item.text)) saved.Text = item.text;
            saved.Flags = (int)item.flags;
            ItemDefinition info = item.info;
            if (info != null)
            {
                saved.ItemId = info.itemid;
                if (!string.IsNullOrEmpty(info.shortname)) saved.Shortname = info.shortname;
            }
            if (string.IsNullOrEmpty(saved.Shortname)) saved.Shortname = "item";
            bool blueprint = false;
            try { blueprint = item.IsBlueprint(); }
            catch { blueprint = false; }
            if (!blueprint && info != null && string.Equals(info.shortname, "blueprintbase", StringComparison.Ordinal))
                blueprint = true;
            saved.Blueprint = blueprint;
            try
            {
                if (item.blueprintTarget != 0) saved.BlueprintTarget = item.blueprintTarget;
            }
            catch { }
            try
            {
                if (item.instanceData != null)
                {
                    saved.DataInt = item.instanceData.dataInt;
                    if (saved.BlueprintTarget == 0 && item.instanceData.blueprintTarget != 0)
                        saved.BlueprintTarget = item.instanceData.blueprintTarget;
                    if (item.instanceData.blueprintAmount != 0)
                        saved.BlueprintAmount = item.instanceData.blueprintAmount;
                }
            }
            catch { }
            ReadHeldAmmo(item, saved);
            if (item.contents != null)
            {
                saved.ContentsCapacity = item.contents.capacity;
                if (item.contents.itemList != null && item.contents.itemList.Count > 0 && depth < 8)
                {
                    saved.Contents = new List<SavedItem>();
                    CollectSaved(item.contents, slot, saved.Contents, depth + 1);
                }
            }
            return saved;
        }

        private static void ReadHeldAmmo(Item item, SavedItem saved)
        {
            if (item == null || saved == null) return;
            BaseEntity held = null;
            try { held = item.GetHeldEntity(); }
            catch { held = null; }
            if (held == null) return;
            BaseProjectile projectile = held as BaseProjectile;
            if (projectile != null && projectile.primaryMagazine != null)
            {
                saved.HasAmmo = true;
                saved.Ammo = projectile.primaryMagazine.contents;
                ItemDefinition ammo = projectile.primaryMagazine.ammoType;
                if (ammo != null)
                {
                    saved.AmmoItemId = ammo.itemid;
                    saved.AmmoShortname = ammo.shortname;
                }
                return;
            }
            FlameThrower flame = held as FlameThrower;
            if (flame != null)
            {
                saved.HasFuel = true;
                saved.Fuel = flame.ammo;
                return;
            }
            Chainsaw saw = held as Chainsaw;
            if (saw == null) return;
            saved.HasFuel = true;
            saved.Fuel = saw.ammo;
            if (saw.fuelType == null) return;
            saved.FuelItemId = saw.fuelType.itemid;
            saved.FuelShortname = saw.fuelType.shortname;
        }

        // Chat args are string[]. ConsoleSystem.Arg.Args is Facepunch.StringView[] on Carbon.
        // Console handlers read tokens with GetString and never index Args.
        private void CmdRestoreChat(BasePlayer player, string command, string[] args)
        {
            if (!AllowAdminChat(player)) return;
            player.ChatMessage(Msg("Prefix", player.UserIDString) + RunRestore(player, args));
        }

        private void CmdRestoreConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null || !AllowAdminConsole(arg)) return;
            arg.ReplyWith(RunRestore(arg.Player(), ReadCommandArgs(arg)));
        }

        private void CmdDeathsChat(BasePlayer player, string command, string[] args)
        {
            if (!AllowAdminChat(player)) return;
            player.ChatMessage(Msg("Prefix", player.UserIDString) + RunDeaths(args));
        }

        private void CmdDeathsConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null || !AllowAdminConsole(arg)) return;
            arg.ReplyWith(RunDeaths(ReadCommandArgs(arg)));
        }

        private void CmdViewChat(BasePlayer player, string command, string[] args)
        {
            if (!AllowAdminChat(player)) return;
            player.ChatMessage(Msg("Prefix", player.UserIDString) + RunView(args));
        }

        private void CmdViewConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null || !AllowAdminConsole(arg)) return;
            arg.ReplyWith(RunView(ReadCommandArgs(arg)));
        }

        private void CmdImportChat(BasePlayer player, string command, string[] args)
        {
            if (!AllowAdminChat(player)) return;
            player.ChatMessage(Msg("Prefix", player.UserIDString) + RunImport(player, args));
        }

        private void CmdImportConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null || !AllowAdminConsole(arg)) return;
            arg.ReplyWith(RunImport(arg.Player(), ReadCommandArgs(arg)));
        }

        private bool AllowAdminChat(BasePlayer player)
        {
            if (player == null) return false;
            if (permission.UserHasPermission(player.UserIDString, PermAdmin)) return true;
            player.ChatMessage(Msg("Prefix", player.UserIDString) + "You need the nightshadedeathbox.admin permission.");
            return false;
        }

        private static string[] ReadCommandArgs(ConsoleSystem.Arg arg)
        {
            if (arg == null || !arg.HasArgs()) return new string[0];
            int count = 0;
            for (int i = 0; i < 24; i++)
            {
                if (!arg.HasArgs(i + 1)) break;
                count++;
            }
            string[] tokens = new string[count];
            for (int n = 0; n < count; n++)
            {
                string part = arg.GetString(n);
                tokens[n] = part == null ? "" : part.Trim();
            }
            return tokens;
        }

        private string RunRestore(BasePlayer caller, string[] args)
        {
            if (args == null || args.Length < 1)
                return "Usage: nsdeathbox.restore <id> [here|player] [force|missing]";
            long id;
            if (!TryDeathToken(args[0], out id))
                return "Usage: nsdeathbox.restore <id> [here|player] [force|missing]";
            string mode = "here";
            bool force = false;
            bool missingOnly = false;
            for (int i = 1; i < args.Length; i++)
            {
                string token = args[i] == null ? "" : args[i].Trim();
                if (token.Length == 0) continue;
                if (token.Equals("force", StringComparison.OrdinalIgnoreCase))
                {
                    force = true;
                    continue;
                }
                if (token.Equals("missing", StringComparison.OrdinalIgnoreCase))
                {
                    missingOnly = true;
                    continue;
                }
                if (token.Equals("here", StringComparison.OrdinalIgnoreCase))
                {
                    mode = "here";
                    continue;
                }
                if (token.Equals("player", StringComparison.OrdinalIgnoreCase))
                {
                    mode = "player";
                    continue;
                }
                return "Usage: nsdeathbox.restore <id> [here|player] [force|missing]";
            }
            DeathRecord record = FindDeath(id);
            if (record == null)
                return "No restore record for death #" + id.ToString(CultureInfo.InvariantCulture) + ". Deaths from before 1.1.0 have none until nsdeathbox.importlog.";
            if (record.Restored && !force && !missingOnly)
            {
                string who = string.IsNullOrEmpty(record.RestoredByName) ? "someone" : OneLine(record.RestoredByName, 32);
                string when = record.RestoredUtcTicks > 0L ? " at " + CreatedText(record.RestoredUtcTicks) : "";
                return "Death #" + id.ToString(CultureInfo.InvariantCulture) + " was already restored by " + who + when + ". Add force to restore it again, or missing to restore only items that failed.";
            }
            BasePlayer anchor = caller;
            string where = "in front of you";
            if (mode == "player")
            {
                BasePlayer owner = FindPlayer(record.UserId);
                if (owner == null || !owner.IsConnected)
                    return "Death #" + id.ToString(CultureInfo.InvariantCulture) + " belongs to " + PlayerTag(record) + ", who is not online. Use here, or wait until they connect.";
                anchor = owner;
                where = "in front of " + OneLine(string.IsNullOrEmpty(owner.displayName) ? record.Name : owner.displayName, 32);
            }
            if (anchor == null || anchor.transform == null)
                return "here needs the admin running the command. From the server console use: nsdeathbox.restore " + id.ToString(CultureInfo.InvariantCulture) + " player";
            string missingNote;
            List<SavedItem> sourceItems = ItemsForRestore(record, missingOnly, out missingNote);
            if (sourceItems == null || CountSaved(sourceItems) == 0)
            {
                if (!string.IsNullOrEmpty(missingNote)) return missingNote;
                return "Death #" + id.ToString(CultureInfo.InvariantCulture) + " for " + PlayerTag(record) + " has no items to restore.";
            }
            bool again = record.Restored;
            RestoreBatch batch = new RestoreBatch();
            batch.Death = record;
            batch.Anchor = anchor;
            batch.Owner = OnlineOwner(record);
            batch.Boxes = new List<BaseEntity>();
            batch.GroupId = NextGroup();
            batch.Notes = new List<string>();
            batch.Failed = new List<SavedItem>();
            if (!string.IsNullOrEmpty(missingNote)) batch.Notes.Add(missingNote);
            PlaceDeathItems(batch, sourceItems);
            DropEmptyRestores(batch.Boxes);
            int liveBoxes = CountLiveBoxes(batch.Boxes);
            record.FailuresTracked = true;
            record.FailedItems = batch.Failed;
            if (batch.Placed <= 0)
            {
                SaveDeaths();
                return "Death #" + id.ToString(CultureInfo.InvariantCulture) + " could not be restored. No items were placed." + NoteText(batch.Notes);
            }
            if (!missingOnly) MarkRestored(record, caller);
            SaveDeaths();
            string adminName = caller == null || string.IsNullOrEmpty(caller.displayName) ? "console" : OneLine(caller.displayName, 32);
            string adminId = caller == null ? "0" : ((ulong)caller.userID).ToString(CultureInfo.InvariantCulture);
            AppendBagLog("restore #" + record.Id.ToString(CultureInfo.InvariantCulture)
                + " by " + adminName + " (" + adminId + ") items " + batch.Placed.ToString(CultureInfo.InvariantCulture)
                + (missingOnly ? " missing" : "")
                + NoteText(batch.Notes));
            BaseEntity first = FirstLiveBox(batch.Boxes);
            Vector3 spot = first != null && first.transform != null ? first.transform.position : anchor.transform.position;
            string imported = string.Equals(record.Source, ImportSource, StringComparison.Ordinal)
                ? " Imported from log: no magazine ammo, fuel, or custom names."
                : "";
            string againText = again && !missingOnly ? " Forced a second restore." : "";
            string whereItems = liveBoxes > 0
                ? batch.Placed.ToString(CultureInfo.InvariantCulture) + " items in "
                    + liveBoxes.ToString(CultureInfo.InvariantCulture) + (liveBoxes == 1 ? " large wood box" : " large wood boxes")
                    + " " + where
                : batch.Placed.ToString(CultureInfo.InvariantCulture) + " items placed " + where + ". No box was left.";
            return "Restored death #" + record.Id.ToString(CultureInfo.InvariantCulture)
                + " for " + PlayerTag(record)
                + ". " + whereItems
                + " at " + FormatPos(spot) + " grid " + GridOf(spot)
                + ". Owner " + record.UserId.ToString(CultureInfo.InvariantCulture)
                + ". " + DescribeRestoreNets(batch.Boxes)
                + againText
                + imported
                + NoteText(batch.Notes);
        }

        private void MarkRestored(DeathRecord record, BasePlayer caller)
        {
            if (record == null) return;
            record.Restored = true;
            record.RestoredUtcTicks = DateTime.UtcNow.Ticks;
            if (caller == null)
            {
                record.RestoredById = 0UL;
                record.RestoredByName = "console";
                return;
            }
            record.RestoredById = caller.userID;
            record.RestoredByName = string.IsNullOrEmpty(caller.displayName) ? caller.UserIDString : caller.displayName;
        }

        private string RunDeaths(string[] args)
        {
            if (args == null || args.Length < 1)
                return "Usage: nsdeathbox.deaths <player name|steamid> [count]";
            int count = 10;
            int nameParts = args.Length;
            int parsedCount;
            if (args.Length >= 2 && int.TryParse(args[args.Length - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedCount))
            {
                count = parsedCount;
                nameParts = args.Length - 1;
            }
            if (nameParts < 1) return "Usage: nsdeathbox.deaths <player name|steamid> [count]";
            if (count < 1) count = 1;
            if (count > 30) count = 30;
            StringBuilder filterBuilder = new StringBuilder();
            for (int i = 0; i < nameParts; i++)
            {
                if (string.IsNullOrEmpty(args[i])) continue;
                if (filterBuilder.Length > 0) filterBuilder.Append(' ');
                filterBuilder.Append(args[i].Trim());
            }
            string filter = filterBuilder.ToString().Trim();
            if (filter.Length == 0) return "Usage: nsdeathbox.deaths <player name|steamid> [count]";
            ulong steamId;
            bool byId = TrySteamId(filter, out steamId);
            List<DeathRecord> rows = new List<DeathRecord>();
            if (_deaths != null && _deaths.Deaths != null)
            {
                for (int n = 0; n < _deaths.Deaths.Count; n++)
                {
                    DeathRecord row = _deaths.Deaths[n];
                    if (row == null) continue;
                    if (byId)
                    {
                        if (row.UserId == steamId) rows.Add(row);
                    }
                    else if (!string.IsNullOrEmpty(row.Name) && ContainsText(row.Name, filter))
                        rows.Add(row);
                }
            }
            rows.Sort((left, right) =>
            {
                if (left == null && right == null) return 0;
                if (left == null) return 1;
                if (right == null) return -1;
                int time = right.UtcTicks.CompareTo(left.UtcTicks);
                if (time != 0) return time;
                return right.Id.CompareTo(left.Id);
            });
            if (rows.Count == 0) return "No restore records for " + OneLine(filter, 64) + ".";
            int shown = Math.Min(count, rows.Count);
            StringBuilder builder = new StringBuilder();
            builder.Append("Deaths for ").Append(OneLine(filter, 64));
            builder.Append(" (").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append("):");
            for (int s = 0; s < shown; s++)
            {
                DeathRecord shownRow = rows[s];
                builder.Append("\n#").Append(shownRow.Id.ToString(CultureInfo.InvariantCulture));
                builder.Append(" ").Append(CreatedText(shownRow.UtcTicks));
                builder.Append(" grid ").Append(string.IsNullOrEmpty(shownRow.Grid) ? "-" : shownRow.Grid);
                builder.Append(" items ").Append(CountSaved(shownRow.Items).ToString(CultureInfo.InvariantCulture));
                builder.Append(" ").Append(PlayerTag(shownRow));
                if (shownRow.Restored) builder.Append(" restored");
                if (string.Equals(shownRow.Source, ImportSource, StringComparison.Ordinal)) builder.Append(" imported");
            }
            if (rows.Count > shown)
                builder.Append("\n... ").Append((rows.Count - shown).ToString(CultureInfo.InvariantCulture)).Append(" older not shown.");
            return builder.ToString();
        }

        private string RunView(string[] args)
        {
            if (args == null || args.Length != 1) return "Usage: nsdeathbox.view <id>";
            long id;
            if (!TryDeathToken(args[0], out id)) return "Usage: nsdeathbox.view <id>";
            DeathRecord record = FindDeath(id);
            if (record == null)
                return "No restore record for death #" + id.ToString(CultureInfo.InvariantCulture) + ". Deaths from before 1.1.0 have none until nsdeathbox.importlog.";
            StringBuilder builder = new StringBuilder();
            builder.Append("death #").Append(record.Id.ToString(CultureInfo.InvariantCulture));
            builder.Append(" ").Append(PlayerTag(record));
            builder.Append(" ").Append(CreatedText(record.UtcTicks));
            builder.Append(" grid ").Append(string.IsNullOrEmpty(record.Grid) ? "-" : record.Grid);
            builder.Append(" pos ").Append(FormatPos(new Vector3(record.X, record.Y, record.Z)));
            builder.Append(" items ").Append(CountSaved(record.Items).ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(record.Cause)) builder.Append(" cause ").Append(OneLine(record.Cause, 48));
            if (record.Restored) builder.Append(" restored");
            if (!string.IsNullOrEmpty(record.Source)) builder.Append("\n").Append(record.Source);
            if (string.Equals(record.Source, ImportSource, StringComparison.Ordinal))
                builder.Append(". No magazine ammo, fuel, or custom names were in the log.");
            int lines = 70;
            AppendViewSlot(builder, record.Items, "main", ref lines);
            AppendViewSlot(builder, record.Items, "belt", ref lines);
            AppendViewSlot(builder, record.Items, "wear", ref lines);
            if (lines <= 0) builder.Append("\n... more items not shown.");
            return builder.ToString();
        }

        private string RunImport(BasePlayer caller, string[] args)
        {
            int count = ImportDefaultCount;
            if (args != null && args.Length > 1)
                return "Usage: nsdeathbox.importlog [count]";
            if (args != null && args.Length == 1 && !string.IsNullOrEmpty(args[0]))
            {
                int parsed;
                string countText = args[0].Trim();
                if (!int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) || parsed < 1 || parsed > ImportMaxCount)
                    return "Usage: nsdeathbox.importlog [count]   count is 1-" + ImportMaxCount.ToString(CultureInfo.InvariantCulture) + ", default " + ImportDefaultCount.ToString(CultureInfo.InvariantCulture) + ".";
                count = parsed;
            }
            string directory = LogDirectory();
            if (!Directory.Exists(directory))
                return "No death logs at " + directory + ".";
            List<ParsedLogDeath> found = CollectLogDeaths(count);
            if (found.Count == 0)
                return "No unnumbered deaths to import. The newest log lines already have an id, were already imported, or the log has no 'death player' entries.";
            found.Reverse();
            StringBuilder builder = new StringBuilder();
            string adminName = caller == null || string.IsNullOrEmpty(caller.displayName) ? "console" : OneLine(caller.displayName, 32);
            string adminId = caller == null ? "0" : ((ulong)caller.userID).ToString(CultureInfo.InvariantCulture);
            int imported = 0;
            for (int i = 0; i < found.Count; i++)
            {
                ParsedLogDeath source = found[i];
                DeathRecord record = ImportParsed(source);
                if (record == null) continue;
                imported++;
                int items = CountSaved(record.Items);
                if (builder.Length > 0) builder.Append('\n');
                builder.Append("#").Append(record.Id.ToString(CultureInfo.InvariantCulture));
                builder.Append(" ").Append(source.Stamp);
                builder.Append(" ").Append(OneLine(record.Name, 32));
                builder.Append(" (").Append(record.UserId.ToString(CultureInfo.InvariantCulture)).Append(")");
                builder.Append(" items ").Append(items.ToString(CultureInfo.InvariantCulture));
                AppendBagLog("import #" + record.Id.ToString(CultureInfo.InvariantCulture)
                    + " by " + adminName + " (" + adminId + ")"
                    + " player " + OneLine(record.Name, 32) + " (" + record.UserId.ToString(CultureInfo.InvariantCulture) + ")"
                    + " items " + items.ToString(CultureInfo.InvariantCulture)
                    + " time " + source.Stamp);
            }
            PruneDeaths();
            SaveDeaths();
            return "Imported " + imported.ToString(CultureInfo.InvariantCulture)
                + (imported == 1 ? " death" : " deaths")
                + " from the log. The oldest of this batch has the lowest id.\n"
                + builder.ToString();
        }

        private DeathRecord ImportParsed(ParsedLogDeath source)
        {
            if (source == null || source.UserId < SteamIdMin) return null;
            if (AlreadyImported(source.Stamp, source.UserId)) return null;
            DeathRecord record = new DeathRecord();
            record.Id = TakeDeathId();
            record.UtcTicks = LogStampToUtc(source.Stamp).Ticks;
            record.UserId = source.UserId;
            record.Name = string.IsNullOrEmpty(source.Name) ? source.UserId.ToString(CultureInfo.InvariantCulture) : source.Name;
            record.X = source.X;
            record.Y = source.Y;
            record.Z = source.Z;
            record.Grid = source.Grid;
            record.Cause = source.Cause;
            record.Killer = source.Killer;
            record.Error = source.Error;
            record.Source = ImportSource;
            record.SourceTime = source.Stamp;
            record.ImportedUtcTicks = DateTime.UtcNow.Ticks;
            record.Items = source.Items ?? new List<SavedItem>();
            AddDeath(record);
            return record;
        }

        private bool AlreadyImported(string stamp, ulong userId)
        {
            if (string.IsNullOrEmpty(stamp) || _deaths == null || _deaths.Deaths == null) return false;
            for (int i = 0; i < _deaths.Deaths.Count; i++)
            {
                DeathRecord record = _deaths.Deaths[i];
                if (record == null || record.UserId != userId) continue;
                if (!string.IsNullOrEmpty(record.SourceTime) && string.Equals(record.SourceTime, stamp, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private DateTime LogStampToUtc(string stamp)
        {
            DateTime local;
            if (!DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
                return DateTime.UtcNow;
            try
            {
                return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), LogZone());
            }
            catch
            {
                return DateTime.SpecifyKind(local, DateTimeKind.Utc);
            }
        }

        private List<ParsedLogDeath> CollectLogDeaths(int count)
        {
            List<ParsedLogDeath> gathered = new List<ParsedLogDeath>();
            List<string> files = ListLogFiles();
            for (int f = 0; f < files.Count && gathered.Count < count; f++)
            {
                List<ParsedLogDeath> inFile = ParseLogFile(files[f]);
                for (int i = inFile.Count - 1; i >= 0 && gathered.Count < count; i--)
                {
                    ParsedLogDeath death = inFile[i];
                    if (death == null || death.UserId < SteamIdMin) continue;
                    if (AlreadyImported(death.Stamp, death.UserId)) continue;
                    gathered.Add(death);
                }
            }
            return gathered;
        }

        private List<string> ListLogFiles()
        {
            List<string> files = new List<string>();
            string directory = LogDirectory();
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return files;
            string[] found;
            try { found = Directory.GetFiles(directory, "*.txt"); }
            catch { return files; }
            if (found == null) return files;
            for (int i = 0; i < found.Length; i++)
            {
                string name = Path.GetFileName(found[i]);
                if (name != null && name.Length == 14 && name.EndsWith(".txt", StringComparison.Ordinal))
                    files.Add(found[i]);
            }
            files.Sort(CompareLogPaths);
            return files;
        }

        private static int CompareLogPaths(string left, string right)
        {
            string leftName = left == null ? "" : Path.GetFileName(left);
            string rightName = right == null ? "" : Path.GetFileName(right);
            return string.Compare(rightName, leftName, StringComparison.Ordinal);
        }

        private List<ParsedLogDeath> ParseLogFile(string path)
        {
            List<ParsedLogDeath> deaths = new List<ParsedLogDeath>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return deaths;
            List<string> lines = new List<string>();
            try
            {
                lock (_logSync)
                {
                    using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false)))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null) lines.Add(line);
                    }
                }
            }
            catch (Exception ex)
            {
                PrintWarning("Could not read death log " + path + ". " + ex.Message);
                return deaths;
            }
            ParsedLogDeath open = null;
            bool skipping = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string stamp;
                string body;
                if (!TrySplitStamp(lines[i], out stamp, out body))
                {
                    if (open != null) deaths.Add(open);
                    open = null;
                    skipping = false;
                    continue;
                }
                bool numbered;
                if (IsDeathHeader(body, out numbered))
                {
                    if (open != null) deaths.Add(open);
                    open = null;
                    skipping = numbered;
                    if (numbered) continue;
                    open = ParseDeathHeader(stamp, body);
                    if (open == null) skipping = true;
                    continue;
                }
                if (skipping || open == null) continue;
                string slot;
                string payload;
                if (TrySlotPayload(body, out slot, out payload))
                {
                    List<SavedItem> parsed = ParseLoggedItems(payload, slot);
                    if (parsed.Count > 0)
                    {
                        if (open.Items == null) open.Items = new List<SavedItem>();
                        for (int n = 0; n < parsed.Count; n++) open.Items.Add(parsed[n]);
                    }
                    continue;
                }
                if (body.StartsWith("death items error", StringComparison.Ordinal))
                {
                    open.Error = body.Substring("death items error".Length).Trim();
                    continue;
                }
                if (body.StartsWith("death items ", StringComparison.Ordinal)) continue;
                deaths.Add(open);
                open = null;
                skipping = false;
            }
            if (open != null) deaths.Add(open);
            return deaths;
        }

        private class ParsedLogDeath
        {
            public string Stamp;
            public string Name;
            public ulong UserId;
            public float X;
            public float Y;
            public float Z;
            public string Grid;
            public string Cause;
            public string Killer;
            public string Error;
            public List<SavedItem> Items = new List<SavedItem>();
        }

        private class RestoreBatch
        {
            public DeathRecord Death;
            public BasePlayer Anchor;
            public BasePlayer Owner;
            public List<BaseEntity> Boxes;
            public long GroupId;
            public List<string> Notes;
            public List<SavedItem> Failed;
            public int Placed;
            public int DropSalt;
        }

        private void PlaceDeathItems(RestoreBatch batch, List<SavedItem> items)
        {
            if (batch == null || items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] == null) continue;
                PlaceSavedStack(batch, items[i]);
            }
        }

        private void PlaceSavedStack(RestoreBatch batch, SavedItem saved)
        {
            if (batch == null || saved == null) return;
            int left = saved.Amount < 1 ? 1 : saved.Amount;
            bool rich = HasRichData(saved);
            int guard = 0;
            while (left > 0 && guard < 40)
            {
                guard++;
                int ask = left;
                List<Item> loose = new List<Item>();
                Item item = BuildSavedItem(saved, ask, loose);
                for (int n = 0; n < loose.Count; n++)
                    SettleItem(batch, loose[n], ItemLabel(loose[n]));
                if (item == null)
                {
                    batch.Notes.Add(ItemLabel(saved) + " could not be created");
                    if (saved.Contents != null && saved.Contents.Count > 0)
                    {
                        for (int c = 0; c < saved.Contents.Count; c++)
                            PlaceSavedStack(batch, saved.Contents[c]);
                    }
                    else if (batch.Failed != null)
                        batch.Failed.Add(CloneSaved(saved));
                    return;
                }
                int got = item.amount < 1 ? 1 : item.amount;
                int inside = CountItemTree(item) - 1;
                string label = ItemLabel(saved);
                if (inside > 0)
                    label += " with " + inside.ToString(CultureInfo.InvariantCulture) + (inside == 1 ? " item inside" : " items inside");
                if (!SettleItem(batch, item, label))
                {
                    if (batch.Failed != null) batch.Failed.Add(CloneSaved(saved));
                    return;
                }
                if (rich || got >= ask) return;
                left -= got;
            }
        }

        // Wood boxes reject backpacks. Give the item to the dead player when they
        // are online, otherwise drop it beside the box. Contents stay on the item.
        private bool SettleItem(RestoreBatch batch, Item item, string label)
        {
            if (batch == null || item == null) return false;
            bool backpack = IsBackpackItem(item);
            bool boxed = !backpack && PutInRestoreBoxes(item, batch.Death, batch.Anchor, batch.Boxes, batch.GroupId);
            if (boxed)
            {
                batch.Placed += CountItemTree(item);
                return true;
            }
            if (batch.Owner != null && TryGivePlayer(batch.Owner, item))
            {
                batch.Placed += CountItemTree(item);
                if (batch.Notes != null) batch.Notes.Add(label + " given to player");
                return true;
            }
            Vector3 spot = DropAnchor(batch);
            batch.DropSalt++;
            if (TryDropOwned(item, spot, batch.DropSalt, batch.Death, batch.Owner))
            {
                batch.Placed += CountItemTree(item);
                if (batch.Notes != null) batch.Notes.Add(label + " dropped beside box");
                return true;
            }
            item.Remove();
            if (batch.Notes != null) batch.Notes.Add(label + " could not be placed");
            return false;
        }

        private List<SavedItem> ItemsForRestore(DeathRecord record, bool missingOnly, out string note)
        {
            note = null;
            if (record == null) return null;
            if (!missingOnly) return record.Items;
            string idText = record.Id.ToString(CultureInfo.InvariantCulture);
            if (record.FailuresTracked)
            {
                if (record.FailedItems == null || record.FailedItems.Count == 0)
                {
                    note = "Death #" + idText + " has no failed items to restore.";
                    return new List<SavedItem>();
                }
                return record.FailedItems;
            }
            List<SavedItem> backpacks = new List<SavedItem>();
            if (record.Items != null)
            {
                for (int i = 0; i < record.Items.Count; i++)
                {
                    if (IsBackpackSaved(record.Items[i])) backpacks.Add(record.Items[i]);
                }
            }
            if (backpacks.Count == 0)
            {
                note = "Death #" + idText + " was restored before failures were saved, and the record has no backpack to retry.";
                return backpacks;
            }
            note = "1.1.0 did not save which items failed. Retrying backpack items still on death #" + idText + ", including anything nested inside them.";
            return backpacks;
        }

        private BasePlayer OnlineOwner(DeathRecord death)
        {
            if (death == null) return null;
            BasePlayer owner = FindPlayer(death.UserId);
            if (owner == null || owner.IsDestroyed || !owner.IsConnected) return null;
            return owner;
        }

        private bool TryGivePlayer(BasePlayer player, Item item)
        {
            if (player == null || item == null || player.inventory == null) return false;
            if (IsBackpackItem(item))
            {
                ItemContainer wear = player.inventory.containerWear;
                int slot = ItemContainer.BackpackSlotIndex;
                if (slot < 0) slot = 7;
                if (wear != null && wear.GetSlot(slot) == null && item.MoveToContainer(wear, slot))
                    return true;
            }
            if (player.inventory.containerMain != null && item.MoveToContainer(player.inventory.containerMain))
                return true;
            if (player.inventory.containerBelt != null && item.MoveToContainer(player.inventory.containerBelt))
                return true;
            if (player.inventory.containerWear != null && !IsBackpackItem(item) && item.MoveToContainer(player.inventory.containerWear))
                return true;
            return false;
        }

        private Vector3 DropAnchor(RestoreBatch batch)
        {
            if (batch != null && batch.Boxes != null)
            {
                for (int i = 0; i < batch.Boxes.Count; i++)
                {
                    BaseEntity box = batch.Boxes[i];
                    if (box != null && !box.IsDestroyed && box.transform != null)
                        return box.transform.position;
                }
            }
            if (batch != null && batch.Anchor != null)
            {
                Vector3 spot;
                Quaternion rotation;
                if (TryRestoreSpot(batch.Anchor, 0, out spot, out rotation)) return spot;
                if (batch.Anchor.transform != null) return batch.Anchor.transform.position;
            }
            return Vector3.zero;
        }

        private static bool TryDropOwned(Item item, Vector3 boxPos, int salt, DeathRecord death, BasePlayer owner)
        {
            if (item == null) return false;
            float side = 0.35f + (salt % 5) * 0.18f;
            float depth = ((salt / 5) % 3) * 0.2f;
            Vector3 pos = boxPos + new Vector3(side, 0.25f, depth);
            try
            {
                if (owner != null) item.SetItemOwnership(owner, "death restore");
                else if (death != null && !string.IsNullOrEmpty(death.Name))
                    item.SetItemOwnership(death.Name, "death restore");
            }
            catch { }
            BaseEntity dropped = null;
            try { dropped = item.Drop(pos, new Vector3(0f, 0.6f, 0f), Quaternion.identity); }
            catch { dropped = null; }
            if (dropped == null) return false;
            if (death != null) dropped.OwnerID = death.UserId;
            return true;
        }

        private static bool IsBackpackItem(Item item)
        {
            if (item == null) return false;
            return IsBackpackDefinition(item.info, item.info == null ? null : item.info.shortname);
        }

        private static bool IsBackpackSaved(SavedItem saved)
        {
            if (saved == null) return false;
            ItemDefinition definition = null;
            if (!string.IsNullOrEmpty(saved.Shortname) && saved.Shortname != "item")
                definition = ItemManager.FindItemDefinition(saved.Shortname);
            if (definition == null && saved.ItemId != 0)
                definition = ItemManager.FindItemDefinition(saved.ItemId);
            return IsBackpackDefinition(definition, saved.Shortname);
        }

        private static bool IsBackpackDefinition(ItemDefinition definition, string shortname)
        {
            if (!string.IsNullOrEmpty(shortname) && shortname.IndexOf("backpack", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (definition == null) return false;
            try
            {
                if ((definition.flags & ItemDefinition.Flag.Backpack) != 0) return true;
            }
            catch { }
            if (definition.itemMods == null) return false;
            for (int i = 0; i < definition.itemMods.Length; i++)
            {
                if (definition.itemMods[i] is ItemModBackpack) return true;
            }
            return false;
        }

        private static string ItemLabel(SavedItem saved)
        {
            if (saved == null) return "unknown";
            if (!string.IsNullOrEmpty(saved.Shortname) && saved.Shortname != "item") return saved.Shortname;
            if (!string.IsNullOrEmpty(saved.Display)) return saved.Display;
            return "unknown";
        }

        private static string ItemLabel(Item item)
        {
            if (item == null || item.info == null || string.IsNullOrEmpty(item.info.shortname)) return "unknown";
            return item.info.shortname;
        }

        private static string NoteText(List<string> notes)
        {
            if (notes == null || notes.Count == 0) return "";
            StringBuilder builder = new StringBuilder();
            int shown = 0;
            for (int i = 0; i < notes.Count && shown < 12; i++)
            {
                if (string.IsNullOrEmpty(notes[i])) continue;
                if (shown > 0) builder.Append("; ");
                else builder.Append(" ");
                builder.Append(notes[i]);
                shown++;
            }
            if (notes.Count > shown) builder.Append("; ...");
            return builder.ToString();
        }

        private static SavedItem CloneSaved(SavedItem source)
        {
            if (source == null) return null;
            SavedItem copy = new SavedItem();
            copy.Slot = source.Slot;
            copy.Position = source.Position;
            copy.Shortname = source.Shortname;
            copy.ItemId = source.ItemId;
            copy.Amount = source.Amount;
            copy.Skin = source.Skin;
            copy.Name = source.Name;
            copy.Text = source.Text;
            copy.Display = source.Display;
            copy.HasCondition = source.HasCondition;
            copy.Condition = source.Condition;
            copy.MaxCondition = source.MaxCondition;
            copy.Blueprint = source.Blueprint;
            copy.BlueprintTarget = source.BlueprintTarget;
            copy.BlueprintAmount = source.BlueprintAmount;
            copy.DataInt = source.DataInt;
            copy.Flags = source.Flags;
            copy.HasAmmo = source.HasAmmo;
            copy.AmmoShortname = source.AmmoShortname;
            copy.AmmoItemId = source.AmmoItemId;
            copy.Ammo = source.Ammo;
            copy.HasFuel = source.HasFuel;
            copy.FuelShortname = source.FuelShortname;
            copy.FuelItemId = source.FuelItemId;
            copy.Fuel = source.Fuel;
            copy.ContentsCapacity = source.ContentsCapacity;
            if (source.Contents == null) return copy;
            copy.Contents = new List<SavedItem>();
            for (int i = 0; i < source.Contents.Count; i++)
                copy.Contents.Add(CloneSaved(source.Contents[i]));
            return copy;
        }

        private static bool HasRichData(SavedItem saved)
        {
            if (saved == null) return false;
            if (saved.HasCondition || saved.Blueprint || saved.HasAmmo || saved.HasFuel) return true;
            if (saved.DataInt != 0 || saved.Flags != 0 || saved.BlueprintTarget != 0) return true;
            if (!string.IsNullOrEmpty(saved.Name) || !string.IsNullOrEmpty(saved.Text)) return true;
            return saved.Contents != null && saved.Contents.Count > 0;
        }

        private bool PutInRestoreBoxes(Item item, DeathRecord death, BasePlayer anchor, List<BaseEntity> boxes, long groupId)
        {
            if (item == null) return false;
            BaseEntity open = FindBoxWithRoom(boxes);
            if (open == null)
            {
                open = SpawnRestoreBox(death, anchor, boxes.Count, groupId);
                if (open != null) boxes.Add(open);
            }
            ItemContainer inventory = InventoryOf(open);
            if (open != null && inventory != null)
            {
                int filled = inventory.itemList == null ? 0 : inventory.itemList.Count;
                bool hadRoom = filled < inventory.capacity;
                if (hadRoom && item.MoveToContainer(inventory)) return true;
                // Room was left and the box still refused the item. Another box will too.
                if (hadRoom) return false;
            }
            BaseEntity extra = SpawnRestoreBox(death, anchor, boxes.Count, groupId);
            if (extra != null) boxes.Add(extra);
            ItemContainer extraInventory = InventoryOf(extra);
            return extra != null && extraInventory != null && item.MoveToContainer(extraInventory);
        }

        private static BaseEntity FindBoxWithRoom(List<BaseEntity> boxes)
        {
            if (boxes == null) return null;
            for (int i = 0; i < boxes.Count; i++)
            {
                BaseEntity box = boxes[i];
                if (box == null || box.IsDestroyed) continue;
                ItemContainer inventory = InventoryOf(box);
                if (inventory == null) continue;
                int count = inventory.itemList == null ? 0 : inventory.itemList.Count;
                if (count < inventory.capacity) return box;
            }
            return null;
        }

        private BaseEntity SpawnRestoreBox(DeathRecord death, BasePlayer anchor, int index, long groupId)
        {
            if (death == null || anchor == null) return null;
            Vector3 position;
            Quaternion rotation;
            if (!TryRestoreSpot(anchor, index, out position, out rotation)) return null;
            BaseEntity entity = GameManager.server.CreateEntity(RestorePrefab, position, rotation);
            if (entity == null)
            {
                PrintWarning("Could not spawn a restore box from " + RestorePrefab + ".");
                return null;
            }
            StorageContainer storage = entity as StorageContainer;
            if (storage == null)
            {
                entity.Kill();
                PrintWarning("Restore prefab is not a storage container: " + RestorePrefab);
                return null;
            }
            storage.dropsLoot = false;
            storage.isLockable = false;
            storage.isMonitorable = false;
            storage.needsBuildingPrivilegeToUse = false;
            storage.requireAuthIfNotLocked = false;
            storage.canBeDemolished = false;
            storage.pickup.enabled = false;
            entity.OwnerID = death.UserId;
            entity.skinID = MarkerSkin;
            entity.enableSaving = true;
            StripGroundWatch(entity);
            Decay decay = storage.GetComponent<Decay>();
            if (decay != null) UnityEngine.Object.Destroy(decay);
            entity.Spawn();
            storage.dropsLoot = false;
            storage.pickup.enabled = false;
            storage.needsBuildingPrivilegeToUse = false;
            if (storage.inventory != null)
            {
                storage.inventory.entityOwner = storage;
                storage.inventory.SetFlag(ItemContainer.Flag.NoItemInput, true);
            }
            if (entity.net == null)
            {
                entity.Kill();
                PrintWarning("Restore box spawned without a net id and was discarded.");
                return null;
            }
            string ownerName = string.IsNullOrEmpty(death.Name) ? death.UserId.ToString(CultureInfo.InvariantCulture) : death.Name;
            BoxRecord record = new BoxRecord();
            record.NetId = entity.net.ID.Value;
            record.OwnerId = death.UserId;
            record.OwnerName = ownerName;
            record.X = entity.transform.position.x;
            record.Y = entity.transform.position.y;
            record.Z = entity.transform.position.z;
            record.CreatedUtcTicks = DateTime.UtcNow.Ticks;
            record.GroupId = groupId;
            record.DeathId = death.Id;
            record.Restore = true;
            _byNet[record.NetId] = record;
            ProtectContainer(entity);
            SaveData();
            return entity;
        }

        private bool TryRestoreSpot(BasePlayer player, int index, out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            if (player == null || player.transform == null) return false;
            float yaw = player.transform.eulerAngles.y;
            Vector3 forward = player.transform.forward;
            if (player.eyes != null)
            {
                yaw = player.eyes.rotation.eulerAngles.y;
                forward = player.eyes.BodyForward();
            }
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.001f) forward = Vector3.forward;
            forward.Normalize();
            rotation = Quaternion.Euler(0f, yaw, 0f);
            Vector3 right = new Vector3(forward.z, 0f, -forward.x);
            int blockMask = LayerMask.GetMask("Construction", "World", "Default");
            int groundMask = LayerMask.GetMask("Terrain", "World", "Construction", "Deployed");
            float side = index * 0.95f;
            float[] distances = new float[] { RestoreAheadMeters, 2.8f, 1.4f, 3.5f };
            float[] angles = new float[] { 0f, 24f, -24f, 48f, -48f, 80f, -80f };
            Vector3 eye = player.transform.position + new Vector3(0f, 1.4f, 0f);
            if (player.eyes != null) eye = player.eyes.position;
            for (int distanceIndex = 0; distanceIndex < distances.Length; distanceIndex++)
            {
                for (int angleIndex = 0; angleIndex < angles.Length; angleIndex++)
                {
                    Vector3 dir = Quaternion.Euler(0f, angles[angleIndex], 0f) * forward;
                    Vector3 desired = player.transform.position + dir * distances[distanceIndex] + right * side;
                    Vector3 grounded;
                    if (!TryGroundPoint(desired, groundMask, out grounded)) continue;
                    if (InsideSolid(grounded, blockMask)) continue;
                    if (BlockedRay(eye, grounded + new Vector3(0f, 0.45f, 0f), blockMask)) continue;
                    position = grounded;
                    rotation = Quaternion.Euler(0f, yaw + angles[angleIndex], 0f);
                    return true;
                }
            }
            Vector3 fallback = player.transform.position + forward * RestoreAheadMeters + right * side;
            Vector3 fallbackGround;
            if (!TryGroundPoint(fallback, groundMask, out fallbackGround))
            {
                fallbackGround = fallback;
                float terrain = fallback.y;
                try { terrain = TerrainMeta.HeightMap.GetHeight(fallback); }
                catch { terrain = fallback.y; }
                if (fallbackGround.y < terrain) fallbackGround.y = terrain;
                fallbackGround.y += 0.05f;
            }
            position = fallbackGround;
            return true;
        }

        private static bool TryGroundPoint(Vector3 desired, int mask, out Vector3 grounded)
        {
            grounded = desired;
            Vector3 origin = desired + Vector3.up * 2.5f;
            RaycastHit hit;
            if (mask != 0 && Physics.Raycast(origin, Vector3.down, out hit, 8f, mask, QueryTriggerInteraction.Ignore))
            {
                grounded = hit.point;
                grounded.y += 0.05f;
                return true;
            }
            try
            {
                float terrain = TerrainMeta.HeightMap.GetHeight(desired);
                grounded = desired;
                grounded.y = terrain + 0.05f;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool InsideSolid(Vector3 ground, int mask)
        {
            if (mask == 0) return false;
            Vector3 bottom = ground + new Vector3(0f, 0.25f, 0f);
            Vector3 top = ground + new Vector3(0f, 0.9f, 0f);
            return Physics.CheckCapsule(bottom, top, 0.45f, mask, QueryTriggerInteraction.Ignore);
        }

        private static bool BlockedRay(Vector3 from, Vector3 to, int mask)
        {
            if (mask == 0) return false;
            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance < 0.3f) return false;
            RaycastHit hit;
            return Physics.Raycast(from, delta / distance, out hit, distance - 0.2f, mask, QueryTriggerInteraction.Ignore);
        }

        private void DropEmptyRestores(List<BaseEntity> boxes)
        {
            if (boxes == null) return;
            for (int i = 0; i < boxes.Count; i++)
            {
                BaseEntity box = boxes[i];
                if (box == null || box.IsDestroyed) continue;
                if (!EntityEmpty(box)) continue;
                NoteRemoval(box, "restore box left empty");
                box.Kill();
            }
        }

        private static int CountLiveBoxes(List<BaseEntity> boxes)
        {
            if (boxes == null) return 0;
            int count = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                BaseEntity box = boxes[i];
                if (box != null && !box.IsDestroyed && !EntityEmpty(box)) count++;
            }
            return count;
        }

        private static BaseEntity FirstLiveBox(List<BaseEntity> boxes)
        {
            if (boxes == null) return null;
            for (int i = 0; i < boxes.Count; i++)
            {
                BaseEntity box = boxes[i];
                if (box != null && !box.IsDestroyed) return box;
            }
            return null;
        }

        private static string DescribeRestoreNets(List<BaseEntity> boxes)
        {
            if (boxes == null || boxes.Count == 0) return "net none";
            StringBuilder builder = new StringBuilder();
            int shown = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                BaseEntity box = boxes[i];
                if (box == null || box.IsDestroyed || box.net == null) continue;
                if (shown > 0) builder.Append(", ");
                builder.Append("net ").Append(box.net.ID.Value.ToString(CultureInfo.InvariantCulture));
                shown++;
            }
            if (shown == 0) return "net none";
            return builder.ToString();
        }

        private Item BuildSavedItem(SavedItem saved, int amount, List<Item> loose)
        {
            if (saved == null) return null;
            ItemDefinition definition = null;
            if (saved.Blueprint)
                definition = ItemManager.FindItemDefinition("blueprintbase");
            if (definition == null && !string.IsNullOrEmpty(saved.Shortname) && saved.Shortname != "item")
                definition = ItemManager.FindItemDefinition(saved.Shortname);
            if (definition == null && saved.ItemId != 0)
                definition = ItemManager.FindItemDefinition(saved.ItemId);
            if (definition == null) return null;
            int give = amount < 1 ? 1 : amount;
            ulong skin = saved.Blueprint ? 0UL : saved.Skin;
            Item item = ItemManager.Create(definition, give, skin);
            if (item == null) item = ItemManager.CreateByItemID(definition.itemid, give, skin);
            if (item == null) return null;
            if (!string.IsNullOrEmpty(saved.Name)) item.name = saved.Name;
            if (!string.IsNullOrEmpty(saved.Text)) item.text = saved.Text;
            if (saved.HasCondition)
            {
                item.maxCondition = saved.MaxCondition;
                item.condition = saved.Condition;
                if (item.maxCondition > 0f && item.condition > item.maxCondition) item.condition = item.maxCondition;
            }
            if (saved.Blueprint && saved.BlueprintTarget != 0)
            {
                try { item.blueprintTarget = saved.BlueprintTarget; }
                catch { }
            }
            try
            {
                if (saved.DataInt != 0 || saved.BlueprintTarget != 0 || saved.BlueprintAmount != 0)
                {
                    if (item.instanceData == null) item.instanceData = new ProtoBuf.Item.InstanceData();
                    item.instanceData.ShouldPool = false;
                    item.instanceData.dataInt = saved.DataInt;
                    if (saved.BlueprintTarget != 0) item.instanceData.blueprintTarget = saved.BlueprintTarget;
                    if (saved.BlueprintAmount != 0) item.instanceData.blueprintAmount = saved.BlueprintAmount;
                }
            }
            catch { }
            if (saved.Flags != 0)
            {
                try { item.flags |= (Item.Flag)saved.Flags; }
                catch { }
            }
            if (saved.Contents != null && saved.Contents.Count > 0)
            {
                EnsureItemContents(item, saved);
                for (int i = 0; i < saved.Contents.Count; i++)
                {
                    SavedItem child = saved.Contents[i];
                    if (child == null) continue;
                    int childAmount = child.Amount < 1 ? 1 : child.Amount;
                    Item childItem = BuildSavedItem(child, childAmount, loose);
                    if (childItem == null)
                    {
                        if (child.Contents != null && loose != null)
                        {
                            for (int g = 0; g < child.Contents.Count; g++)
                            {
                                SavedItem grand = child.Contents[g];
                                if (grand == null) continue;
                                int grandAmount = grand.Amount < 1 ? 1 : grand.Amount;
                                Item grandItem = BuildSavedItem(grand, grandAmount, loose);
                                if (grandItem != null) loose.Add(grandItem);
                            }
                        }
                        continue;
                    }
                    bool moved = false;
                    if (item.contents != null)
                    {
                        if (child.Position >= 0) moved = childItem.MoveToContainer(item.contents, child.Position);
                        if (!moved) moved = childItem.MoveToContainer(item.contents);
                    }
                    if (!moved && loose != null) loose.Add(childItem);
                    else if (!moved) childItem.Remove();
                }
            }
            ApplyHeldAmmo(item, saved);
            return item;
        }

        private static void EnsureItemContents(Item item, SavedItem saved)
        {
            if (item == null || saved == null) return;
            int children = saved.Contents == null ? 0 : saved.Contents.Count;
            int slots = saved.ContentsCapacity;
            if (slots < children) slots = children;
            if (slots < 1) slots = 1;
            if (item.contents == null)
            {
                item.contents = new ItemContainer();
                item.contents.ServerInitialize(item, slots);
                item.contents.GiveUID();
                return;
            }
            if (item.contents.capacity < slots) item.contents.capacity = slots;
        }

        private static void ApplyHeldAmmo(Item item, SavedItem saved)
        {
            if (item == null || saved == null) return;
            BaseEntity held = null;
            try { held = item.GetHeldEntity(); }
            catch { held = null; }
            if (held == null) return;
            BaseProjectile weapon = held as BaseProjectile;
            if (weapon != null && weapon.primaryMagazine != null && saved.HasAmmo)
            {
                try { weapon.DelayedModsChanged(); }
                catch { }
                ItemDefinition ammoDef = null;
                if (!string.IsNullOrEmpty(saved.AmmoShortname))
                    ammoDef = ItemManager.FindItemDefinition(saved.AmmoShortname);
                if (ammoDef == null && saved.AmmoItemId != 0)
                    ammoDef = ItemManager.FindItemDefinition(saved.AmmoItemId);
                if (ammoDef != null) weapon.primaryMagazine.ammoType = ammoDef;
                weapon.primaryMagazine.contents = saved.Ammo < 0 ? 0 : saved.Ammo;
                weapon.SendNetworkUpdateImmediate();
                return;
            }
            if (!saved.HasFuel) return;
            int fuel = saved.Fuel < 0 ? 0 : saved.Fuel;
            FlameThrower flame = held as FlameThrower;
            if (flame != null)
            {
                flame.ammo = fuel;
                flame.SendNetworkUpdateImmediate();
                return;
            }
            Chainsaw saw = held as Chainsaw;
            if (saw == null) return;
            saw.ammo = fuel;
            saw.SendNetworkUpdateImmediate();
        }

        private static int CountItemTree(Item item)
        {
            if (item == null) return 0;
            int count = 1;
            if (item.contents == null || item.contents.itemList == null) return count;
            for (int i = 0; i < item.contents.itemList.Count; i++)
                count += CountItemTree(item.contents.itemList[i]);
            return count;
        }

        private static int CountSaved(List<SavedItem> items)
        {
            if (items == null) return 0;
            int count = 0;
            for (int i = 0; i < items.Count; i++)
            {
                SavedItem item = items[i];
                if (item == null) continue;
                count++;
                count += CountSaved(item.Contents);
            }
            return count;
        }

        private static string PlayerTag(DeathRecord record)
        {
            string name = record == null || string.IsNullOrEmpty(record.Name) ? "unknown" : record.Name;
            string id = record == null || record.UserId == 0UL ? "unknown" : record.UserId.ToString(CultureInfo.InvariantCulture);
            return OneLine(name, 32) + " (" + id + ")";
        }

        private static bool TryDeathToken(string text, out long id)
        {
            id = 0L;
            if (string.IsNullOrEmpty(text)) return false;
            text = text.Trim();
            if (text.Length > 1 && text[0] == '#') text = text.Substring(1);
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out id) && id > 0L;
        }

        private void AppendViewSlot(StringBuilder builder, List<SavedItem> items, string slot, ref int lines)
        {
            if (builder == null || lines <= 0) return;
            builder.Append("\n").Append(slot).Append(": ");
            lines--;
            int shown = 0;
            int count = items == null ? 0 : items.Count;
            for (int i = 0; i < count; i++)
            {
                SavedItem item = items[i];
                if (item == null || !string.Equals(item.Slot, slot, StringComparison.Ordinal)) continue;
                if (lines <= 0)
                {
                    if (shown > 0) builder.Append(", ...");
                    return;
                }
                if (shown > 0) builder.Append(", ");
                AppendViewItem(builder, item, ref lines);
                shown++;
            }
            if (shown == 0) builder.Append("none");
        }

        private void AppendViewItem(StringBuilder builder, SavedItem item, ref int lines)
        {
            if (builder == null || item == null || lines <= 0) return;
            lines--;
            string label = !string.IsNullOrEmpty(item.Name) ? item.Name : (!string.IsNullOrEmpty(item.Display) ? item.Display : item.Shortname);
            builder.Append(OneLine(label, 48));
            builder.Append(" (").Append(OneLine(item.Shortname, 48)).Append(") x ");
            builder.Append(item.Amount.ToString(CultureInfo.InvariantCulture));
            builder.Append(" skin ").Append(item.Skin.ToString(CultureInfo.InvariantCulture));
            if (item.HasCondition)
            {
                builder.Append(" condition ");
                builder.Append(item.Condition.ToString("0.##", CultureInfo.InvariantCulture));
                builder.Append("/").Append(item.MaxCondition.ToString("0.##", CultureInfo.InvariantCulture));
            }
            if (item.HasAmmo)
            {
                builder.Append(" ammo ").Append(item.Ammo.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(item.AmmoShortname)) builder.Append(" ").Append(item.AmmoShortname);
            }
            if (item.HasFuel)
            {
                builder.Append(" fuel ").Append(item.Fuel.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(item.FuelShortname)) builder.Append(" ").Append(item.FuelShortname);
            }
            if (item.Contents == null || item.Contents.Count == 0) return;
            builder.Append(" [");
            for (int i = 0; i < item.Contents.Count; i++)
            {
                if (lines <= 0)
                {
                    builder.Append("...");
                    break;
                }
                if (i > 0) builder.Append(", ");
                AppendViewItem(builder, item.Contents[i], ref lines);
            }
            builder.Append("]");
        }

        private static bool TrySplitStamp(string line, out string stamp, out string body)
        {
            stamp = null;
            body = null;
            if (string.IsNullOrEmpty(line)) return false;
            if (line.Length > 0 && line[line.Length - 1] == '\r') line = line.Substring(0, line.Length - 1);
            if (line.Length < 21) return false;
            if (line[4] != '-' || line[7] != '-' || line[10] != ' ' || line[13] != ':' || line[16] != ':') return false;
            if (line[19] != ' ') return false;
            for (int i = 0; i < 19; i++)
            {
                char c = line[i];
                if (c == '-' || c == ':' || c == ' ') continue;
                if (c < '0' || c > '9') return false;
            }
            stamp = line.Substring(0, 19);
            body = line.Substring(20);
            return true;
        }

        private static bool IsDeathHeader(string body, out bool numbered)
        {
            numbered = false;
            if (string.IsNullOrEmpty(body)) return false;
            if (body.StartsWith("death #", StringComparison.Ordinal))
            {
                numbered = true;
                return body.IndexOf(" player ", StringComparison.Ordinal) > 0;
            }
            return body.StartsWith("death player ", StringComparison.Ordinal);
        }

        private static ParsedLogDeath ParseDeathHeader(string stamp, string body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            int posAt = body.IndexOf(" pos (", StringComparison.Ordinal);
            if (posAt < 0) return null;
            string left = body.Substring(0, posAt);
            int open = left.LastIndexOf('(');
            int close = left.LastIndexOf(')');
            if (open < 0 || close < open) return null;
            string idText = left.Substring(open + 1, close - open - 1).Trim();
            ulong steamId;
            if (!ulong.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out steamId)) return null;
            int playerWord = left.LastIndexOf("player ", close, StringComparison.Ordinal);
            if (playerWord < 0 || playerWord + 7 > open) return null;
            string name = left.Substring(playerWord + 7, open - (playerWord + 7)).Trim();
            int endPos = body.IndexOf(')', posAt + 5);
            if (endPos < 0) return null;
            string inside = body.Substring(posAt + 6, endPos - (posAt + 6));
            string[] parts = inside.Split(',');
            if (parts.Length != 3) return null;
            float x;
            float y;
            float z;
            if (!float.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return null;
            if (!float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return null;
            if (!float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return null;
            int gridAt = body.IndexOf(" grid ", endPos, StringComparison.Ordinal);
            if (gridAt < 0) return null;
            int causeAt = body.IndexOf(" cause ", gridAt + 6, StringComparison.Ordinal);
            string grid = causeAt < 0 ? body.Substring(gridAt + 6).Trim() : body.Substring(gridAt + 6, causeAt - (gridAt + 6)).Trim();
            string cause = null;
            string killer = null;
            int killerAt = causeAt < 0 ? -1 : body.IndexOf(" killer ", causeAt + 7, StringComparison.Ordinal);
            if (causeAt >= 0 && killerAt > causeAt)
                cause = body.Substring(causeAt + 7, killerAt - (causeAt + 7)).Trim();
            int lootAt = killerAt < 0 ? -1 : body.IndexOf(" loot ", killerAt + 8, StringComparison.Ordinal);
            if (killerAt >= 0)
            {
                int killerEnd = lootAt > killerAt ? lootAt : body.Length;
                killer = body.Substring(killerAt + 8, killerEnd - (killerAt + 8)).Trim();
            }
            ParsedLogDeath parsed = new ParsedLogDeath();
            parsed.Stamp = stamp;
            parsed.Name = name;
            parsed.UserId = steamId;
            parsed.X = x;
            parsed.Y = y;
            parsed.Z = z;
            parsed.Grid = grid;
            parsed.Cause = cause;
            parsed.Killer = killer;
            return parsed;
        }

        private static bool TrySlotPayload(string body, out string slot, out string payload)
        {
            slot = null;
            payload = null;
            const string prefix = "death items ";
            if (string.IsNullOrEmpty(body) || !body.StartsWith(prefix, StringComparison.Ordinal)) return false;
            int colon = body.IndexOf(':', prefix.Length);
            if (colon < 0) return false;
            slot = body.Substring(prefix.Length, colon - prefix.Length).Trim();
            if (slot != "main" && slot != "belt" && slot != "wear") return false;
            payload = body.Substring(colon + 1).Trim();
            return true;
        }

        private static List<SavedItem> ParseLoggedItems(string text, string slot)
        {
            List<SavedItem> items = new List<SavedItem>();
            if (string.IsNullOrEmpty(text)) return items;
            string trimmed = text.Trim();
            if (trimmed.Length == 0 || trimmed == "none") return items;
            int index = 0;
            while (index < trimmed.Length)
            {
                SkipParseSpaces(trimmed, ref index);
                if (index >= trimmed.Length) break;
                SavedItem item;
                if (!TryParseLoggedItem(trimmed, ref index, slot, 0, out item) || item == null) break;
                items.Add(item);
                SkipParseSpaces(trimmed, ref index);
                if (index < trimmed.Length && trimmed[index] == ',')
                {
                    index++;
                    continue;
                }
                break;
            }
            return items;
        }

        private static bool TryParseLoggedItem(string text, ref int index, string slot, int depth, out SavedItem item)
        {
            item = null;
            if (text == null || depth > 8) return false;
            SkipParseSpaces(text, ref index);
            if (index >= text.Length || text[index] == ']' || text[index] == ',') return false;
            int open = FindShortnameParen(text, index);
            if (open < 0) return false;
            string display = text.Substring(index, open - index).Trim();
            int close = text.IndexOf(')', open + 1);
            if (close < 0) return false;
            string shortname = text.Substring(open + 1, close - open - 1).Trim();
            index = close + 1;
            SkipParseSpaces(text, ref index);
            if (index >= text.Length || text[index] != 'x') return false;
            index++;
            SkipParseSpaces(text, ref index);
            int amount;
            if (!ReadParseInt(text, ref index, out amount)) return false;
            SkipParseSpaces(text, ref index);
            if (!ConsumeParseWord(text, ref index, "skin")) return false;
            ulong skin;
            if (!ReadParseUlong(text, ref index, out skin)) return false;
            SkipParseSpaces(text, ref index);
            bool hasCondition = false;
            float condition = 0f;
            float maxCondition = 0f;
            if (ConsumeParseWord(text, ref index, "condition"))
            {
                if (!ReadParseFloat(text, ref index, out condition)) return false;
                SkipParseSpaces(text, ref index);
                if (index >= text.Length || text[index] != '/') return false;
                index++;
                if (!ReadParseFloat(text, ref index, out maxCondition)) return false;
                hasCondition = true;
                SkipParseSpaces(text, ref index);
            }
            List<SavedItem> contents = null;
            if (index < text.Length && text[index] == '[')
            {
                index++;
                contents = new List<SavedItem>();
                while (index < text.Length)
                {
                    SkipParseSpaces(text, ref index);
                    if (index < text.Length && text[index] == ']')
                    {
                        index++;
                        break;
                    }
                    SavedItem child;
                    if (!TryParseLoggedItem(text, ref index, slot, depth + 1, out child) || child == null) break;
                    contents.Add(child);
                    SkipParseSpaces(text, ref index);
                    if (index < text.Length && text[index] == ',')
                    {
                        index++;
                        continue;
                    }
                    if (index < text.Length && text[index] == ']')
                    {
                        index++;
                        break;
                    }
                    break;
                }
            }
            item = new SavedItem();
            item.Slot = depth == 0 ? slot : null;
            item.Position = -1;
            item.Display = display;
            item.Shortname = shortname;
            item.Amount = amount;
            item.Skin = skin;
            item.HasCondition = hasCondition;
            item.Condition = condition;
            item.MaxCondition = maxCondition;
            item.Contents = contents;
            return true;
        }

        private static int FindShortnameParen(string text, int start)
        {
            for (int i = start; i < text.Length; i++)
            {
                if (text[i] != '(') continue;
                if (i == 0 || text[i - 1] != ' ') continue;
                int close = text.IndexOf(')', i + 1);
                if (close < 0) return -1;
                if (!IsShortnameToken(text, i + 1, close)) continue;
                int after = close + 1;
                while (after < text.Length && text[after] == ' ') after++;
                if (after < text.Length && text[after] == 'x')
                {
                    int afterX = after + 1;
                    if (afterX >= text.Length || text[afterX] == ' ') return i;
                }
            }
            return -1;
        }

        private static bool IsShortnameToken(string text, int start, int end)
        {
            if (end <= start || end - start > 64) return false;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        private static void SkipParseSpaces(string text, ref int index)
        {
            while (index < text.Length && text[index] == ' ') index++;
        }

        private static bool ConsumeParseWord(string text, ref int index, string word)
        {
            SkipParseSpaces(text, ref index);
            if (index + word.Length > text.Length) return false;
            if (!string.Equals(text.Substring(index, word.Length), word, StringComparison.Ordinal)) return false;
            int after = index + word.Length;
            if (after < text.Length && text[after] != ' ' && text[after] != '/') return false;
            index = after;
            SkipParseSpaces(text, ref index);
            return true;
        }

        private static bool ReadParseInt(string text, ref int index, out int value)
        {
            value = 0;
            SkipParseSpaces(text, ref index);
            int start = index;
            if (index < text.Length && text[index] == '-') index++;
            bool any = false;
            while (index < text.Length && text[index] >= '0' && text[index] <= '9')
            {
                any = true;
                index++;
            }
            if (!any) return false;
            return int.TryParse(text.Substring(start, index - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool ReadParseUlong(string text, ref int index, out ulong value)
        {
            value = 0UL;
            SkipParseSpaces(text, ref index);
            int start = index;
            bool any = false;
            while (index < text.Length && text[index] >= '0' && text[index] <= '9')
            {
                any = true;
                index++;
            }
            if (!any) return false;
            return ulong.TryParse(text.Substring(start, index - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static bool ReadParseFloat(string text, ref int index, out float value)
        {
            value = 0f;
            SkipParseSpaces(text, ref index);
            int start = index;
            if (index < text.Length && (text[index] == '-' || text[index] == '+')) index++;
            bool dot = false;
            bool any = false;
            while (index < text.Length)
            {
                char c = text[index];
                if (c >= '0' && c <= '9')
                {
                    any = true;
                    index++;
                    continue;
                }
                if (c == '.' && !dot)
                {
                    dot = true;
                    index++;
                    continue;
                }
                break;
            }
            if (!any) return false;
            return float.TryParse(text.Substring(start, index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        #endregion


        #region Helpers

        private long NextGroup()
        {
            long id = _nextGroup;
            _nextGroup++;
            if (_store != null) _store.NextGroupId = _nextGroup;
            return id;
        }

        private Vector3 Grounded(Vector3 death, int index)
        {
            Vector3 origin = death + Vector3.up * 0.75f;
            int mask = LayerMask.GetMask("Terrain", "World", "Construction", "Deployed");
            Vector3 point = death;
            RaycastHit hit;
            if (mask != 0 && Physics.Raycast(origin, Vector3.down, out hit, 8f, mask, QueryTriggerInteraction.Ignore))
            {
                if (death.y - hit.point.y <= 4f) point = hit.point;
            }
            else
            {
                float terrain = TerrainMeta.HeightMap.GetHeight(death);
                if (death.y < terrain) point.y = terrain;
            }
            point.y += _config.VerticalOffset;
            float step = _config.BoxSpacing;
            point.x += (index % 3) * step;
            point.z += (index / 3) * step;
            return point;
        }

        private static string GridOf(Vector3 position)
        {
            try
            {
                string grid = MapHelper.PositionToString(position);
                if (!string.IsNullOrEmpty(grid)) return grid;
            }
            catch
            {
                // Map helper can throw before the terrain is ready.
            }
            return Math.Round(position.x).ToString(CultureInfo.InvariantCulture) + " " + Math.Round(position.z).ToString(CultureInfo.InvariantCulture);
        }

        private static string TrimName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Player";
            StringBuilder builder = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length && builder.Length < 24; i++)
            {
                char c = name[i];
                if (c >= 32 && c != '{' && c != '}') builder.Append(c);
            }
            string trimmed = builder.ToString().Trim();
            return trimmed.Length == 0 ? "Player" : trimmed;
        }

        private string Msg(string key, string userId, params object[] args)
        {
            string text = lang.GetMessage(key, this, userId);
            if (args != null && args.Length > 0)
            {
                try { text = string.Format(CultureInfo.InvariantCulture, text, args); }
                catch { }
            }
            return text;
        }

        private static BasePlayer FindPlayer(ulong userId)
        {
            BasePlayer player = BasePlayer.FindByID(userId);
            if (player != null) return player;
            return BasePlayer.FindSleeping(userId);
        }

        private static BaseEntity FindEntity(ulong netId)
        {
            if (netId == 0UL) return null;
            BaseNetworkable net = BaseNetworkable.serverEntities.Find(new NetworkableId(netId));
            return net as BaseEntity;
        }

        private static DroppedItemContainer FindDrop(ulong netId)
        {
            return FindEntity(netId) as DroppedItemContainer;
        }

        #endregion
    }
}
