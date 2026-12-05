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
    [Info("NightshadeDeathBox", "Nightshade", "1.0.8")]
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

        private const string PermUse = "nightshadedeathbox.use";
        private const string PermAdmin = "nightshadedeathbox.admin";
        private const string DataPath = "Nightshade/NightshadeDeathBox/boxes";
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
        private static readonly System.Version PluginVersion = new System.Version(1, 0, 8);

        private PluginConfig _config;
        private Store _store;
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
            public List<LoggedItem> Items = new List<LoggedItem>();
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
            cmd.AddChatCommand("deathbox", this, nameof(CmdDeathBoxChat));
            cmd.AddConsoleCommand("deathbox", this, nameof(CmdDeathBoxConsole));
            cmd.AddConsoleCommand("nsdeathbox.status", this, nameof(CmdStatusConsole));
            cmd.AddConsoleCommand("nsdeathbox.list", this, nameof(CmdListConsole));
            cmd.AddConsoleCommand("nsdeathbox.tp", this, nameof(CmdTpConsole));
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
                + " Bag file log: " + BagLogStatus() + ".");
        }

        private void Unload()
        {
            FlushDeathLogs();
            _maintainTimer?.Destroy();
            RestoreNpcImmunity();
            KillAllMarkers();
            if (_worldReady) SaveData();
            _npcImmunity = null;
        }

        private void OnServerSave()
        {
            if (_worldReady) SaveData();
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
                    existing.Snapshot = TakeDeathSnapshot(player, info);
                return;
            }

            DeathSnapshot snapshot = TakeDeathSnapshot(player, info);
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
                Snapshot = snapshot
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
                drop.playerName = TrimName(session.Name) + NameSuffix;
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
                GroupId = session.GroupId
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
                drop.playerName = TrimName(session.Name) + NameSuffix;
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
                GroupId = session.GroupId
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
            if (!_config.RemoveWhenEmpty || entity == null || entity.IsDestroyed) return;
            if (!IsTracked(entity)) return;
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

                if (_config.RemoveWhenEmpty && EntityEmpty(entity))
                {
                    remove.Add(entity);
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
                bool expired = lifeHours > 0d && !EntityEmpty(entity);
                if (expired && TryRecord(entity, out record)) expiredOwners.Add(record.OwnerId);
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
                name = name.Substring(0, name.Length - NameSuffix.Length);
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
            marker.markerShopName = TrimName(session.Name) + " Death Box";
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
                PendingDeath session = new PendingDeath
                {
                    UserId = pair.Value.OwnerId,
                    Name = pair.Value.OwnerName,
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
                + ". owner " + OwnerText(record)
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
                Snapshot = snapshot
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
                AppendBagLog("created victim " + victim + " (" + id + ")"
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
            return "death player " + OneLine(name, 32) + " (" + id + ")"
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
                }
            }
            catch (Exception ex)
            {
                snapshot.Error = ex.Message;
            }
            return snapshot;
        }

        private static void CollectContainer(ItemContainer container, string slot, List<LoggedItem> items, int depth)
        {
            if (container == null || container.itemList == null || items == null || depth > 3) return;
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
