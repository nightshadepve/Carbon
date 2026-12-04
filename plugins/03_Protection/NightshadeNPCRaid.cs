using System;
using System.Collections.Generic;
using System.Globalization;
#if !NIGHTSHADE_NPC_RAID_TESTS
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;
#endif

namespace Oxide.Plugins
{
    // Decisions that do not need the Rust host. A bot owner id is nonzero and below the
    // Steam64 floor. Player bases use a Steam64 owner or a tool cupboard that authorizes one.
    public static class NightshadeNpcRaidRules
    {
        public const ulong SteamIdMin = 76561197960265728UL;
        public const string ConfigVersionText = "1.0.0";

        public static bool IsSteamId(ulong id)
        {
            return id >= SteamIdMin;
        }

        public static bool IsBotOwnerId(ulong id)
        {
            return id != 0UL && id < SteamIdMin;
        }

        public struct CupboardFacts
        {
            public bool Found;
            public bool SteamOwner;
            public bool SteamAuth;
            public bool NonSteamAuth;
        }

        // A Steam64 cupboard owner or auth entry means a real player has a claim on this building.
        public static bool CupboardHasSteamPlayer(CupboardFacts facts)
        {
            return facts.Found && (facts.SteamOwner || facts.SteamAuth);
        }

        // No Steam64 id on the cupboard. An empty auth list still counts: nothing authorized is a player.
        public static bool CupboardOnlyNonSteam(CupboardFacts facts)
        {
            return facts.Found && !facts.SteamOwner && !facts.SteamAuth;
        }

        public static bool HasPrefixFilter(IList<string> prefixes)
        {
            if (prefixes == null) return false;
            for (int i = 0; i < prefixes.Count; i++)
            {
                string entry = prefixes[i];
                if (string.IsNullOrEmpty(entry)) continue;
                if (entry.Trim().Length > 0) return true;
            }
            return false;
        }

        // Empty filter matches every bot id. Otherwise the decimal id or the live display name must start with one entry.
        public static bool PrefixAllows(ulong ownerId, string displayName, IList<string> prefixes)
        {
            if (!HasPrefixFilter(prefixes)) return true;
            string idText = ownerId.ToString(CultureInfo.InvariantCulture);
            for (int i = 0; i < prefixes.Count; i++)
            {
                string entry = prefixes[i];
                if (string.IsNullOrEmpty(entry)) continue;
                string prefix = entry.Trim();
                if (prefix.Length == 0) continue;
                if (idText.StartsWith(prefix, StringComparison.Ordinal)) return true;
                if (!string.IsNullOrEmpty(displayName) && displayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public struct Decision
        {
            public bool Enabled;
            public bool AllowOnPveDays;
            public bool PveDay;
            public bool RealPlayer;
            public bool RaidableTarget;
            public bool DecayDamage;
            public bool Shielded;
            public ulong OwnerId;
            public string OwnerName;
            public IList<string> Prefixes;
            public CupboardFacts Cupboard;
        }

        // True only for a real player's hit on a bot-owned raidable entity. Never used as a deny.
        public static bool ForceDamage(Decision decision)
        {
            if (!decision.Enabled || decision.DecayDamage || decision.Shielded) return false;
            if (decision.PveDay && !decision.AllowOnPveDays) return false;
            if (!decision.RealPlayer || !decision.RaidableTarget) return false;
            if (!IsBotOwnerId(decision.OwnerId)) return false;
            if (!PrefixAllows(decision.OwnerId, decision.OwnerName, decision.Prefixes)) return false;
            if (CupboardHasSteamPlayer(decision.Cupboard)) return false;
            return true;
        }

        // Storage loot uses the same owner and cupboard tests. Shields are a damage decision.
        public static bool AllowLoot(Decision decision, bool storage)
        {
            if (!storage || !decision.Enabled) return false;
            if (decision.PveDay && !decision.AllowOnPveDays) return false;
            if (!decision.RealPlayer) return false;
            if (!IsBotOwnerId(decision.OwnerId)) return false;
            if (!PrefixAllows(decision.OwnerId, decision.OwnerName, decision.Prefixes)) return false;
            if (CupboardHasSteamPlayer(decision.Cupboard)) return false;
            return true;
        }

        // 1 leaves the hit alone. 0 and negative values also leave it alone so a blank multiplier cannot erase the raid.
        public static float DamageScale(float multiplier)
        {
            if (float.IsNaN(multiplier) || float.IsInfinity(multiplier)) return 1f;
            if (multiplier <= 0f) return 1f;
            if (multiplier > 100f) return 100f;
            return multiplier;
        }

        public static bool ConfigVersionIsCurrent(string text)
        {
            System.Version have;
            System.Version need;
            if (!TryPluginVersion(text, out have)) return false;
            if (!TryPluginVersion(ConfigVersionText, out need)) return false;
            return have >= need;
        }

        public static bool TryPluginVersion(string text, out System.Version version)
        {
            version = null;
            if (string.IsNullOrEmpty(text)) return false;
            string trimmed = text.Trim();
            int dots = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] == '.') dots++;
            }
            while (dots < 2)
            {
                trimmed = trimmed + ".0";
                dots++;
            }
            // System.Version, not the plugin Version property on BaseHookable.
            return System.Version.TryParse(trimmed, out version);
        }
    }

#if !NIGHTSHADE_NPC_RAID_TESTS
    [Info("NightshadeNPCRaid", "Nightshade", "1.0.0")]
    [Description("Lets real players damage and loot bases owned by Roaming NPCs bots. Player Steam64 bases stay on the existing TruePVE and Nightshade rules.")]
    public class NightshadeNPCRaid : RustPlugin
    {
        private const string PermAdmin = "nightshadenpcraid.admin";

        private PluginConfig _config;
        private int _modeFrame = -1;
        private bool _modeIsPve;
        private bool _warned;

        [PluginReference] private Plugin NightshadePVPWeekend;
        [PluginReference("Nightshade Purge Status")] private Plugin PurgeStatus;

        private class PluginConfig
        {
            [JsonProperty("Config Version")]
            public string ConfigVersion = NightshadeNpcRaidRules.ConfigVersionText;

            [JsonProperty("Enabled")]
            public bool Enabled = true;

            [JsonProperty("Allow raiding bot bases on PvE days")]
            public bool AllowRaidOnPveDays = true;

            [JsonProperty("Raid damage multiplier")]
            public float RaidDamageMultiplier = 1f;

            [JsonProperty("RoamingNPCs bot name or id prefixes", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> Prefixes = new List<string>();
        }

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
            }
            catch (Exception ex)
            {
                PrintWarning("NightshadeNPCRaid config could not be read (" + ex.Message + "). Using defaults.");
                _config = null;
            }
            if (_config == null) _config = new PluginConfig();
            if (_config.Prefixes == null) _config.Prefixes = new List<string>();
            bool current = NightshadeNpcRaidRules.ConfigVersionIsCurrent(_config.ConfigVersion);
            _config.ConfigVersion = NightshadeNpcRaidRules.ConfigVersionText;
            if (!current) SaveConfig();
        }

        protected override void SaveConfig()
        {
            Config.WriteObject(_config, true);
        }

        private void Init()
        {
            // Registered only. This permission is not granted to any group.
            permission.RegisterPermission(PermAdmin, this);
        }

        // TruePVE reads this before its ruleset. true forces the hit through. null leaves the hit alone.
        // This method never returns false, so a player base cannot be denied from here.
        private object CanEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            try
            {
                if (!AllowBotHit(entity, info)) return null;
                return true;
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return null;
            }
        }

        private void OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            try
            {
                if (_config == null || info == null || info.damageTypes == null) return;
                float scale = NightshadeNpcRaidRules.DamageScale(_config.RaidDamageMultiplier);
                if (scale == 1f) return;
                if (!AllowBotHit(entity, info)) return;
                info.damageTypes.ScaleAll(scale);
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
            }
        }

        // Carbon treats a non-null CanLootEntity result as "do not open". Returning null is the allow.
        // NightshadeLootProtection and NightshadeLocker skip their own deny when API_CanLootBotContainer is true.
        [HookMethod("API_CanLootBotContainer")]
        public bool API_CanLootBotContainer(BasePlayer player, BaseEntity entity)
        {
            try
            {
                return AllowBotLoot(player, entity);
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return false;
            }
        }

        // Key locks and code locks on bot boxes, stashes, and tool cupboards. Doors stay locked.
        private object CanUseLockedEntity(BasePlayer player, BaseLock baseLock)
        {
            try
            {
                if (player == null || baseLock == null) return null;
                BaseEntity parent = baseLock.GetParentEntity();
                if (!(parent is StorageContainer)) return null;
                if (!AllowBotLoot(player, parent)) return null;
                return true;
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return null;
            }
        }

        // Opening the cupboard is allowed. Authorizing onto it is not, so a player claim cannot turn the bot base into a protected player base.
        private object OnCupboardAuthorize(BuildingPrivlidge privilege, BasePlayer player)
        {
            try
            {
                if (!AllowBotLoot(player, privilege)) return null;
                return true;
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return null;
            }
        }

        [ChatCommand("npcraid")]
        private void CmdChat(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!MayInspect(player, null))
            {
                player.ChatMessage("Raiding a bot base needs no permission. /npcraid is for nightshadenpcraid.admin.");
                return;
            }
            player.ChatMessage(Inspect(player, LookTarget(player)));
        }

        // F1 console args are Facepunch.StringView[] on Carbon. Read them with HasArgs and GetString.
        [ConsoleCommand("npcraid")]
        private void CmdConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null) return;
            BasePlayer player = arg.Connection == null ? null : arg.Connection.player as BasePlayer;
            if (player == null)
            {
                arg.ReplyWith(StatusLine());
                return;
            }
            if (!MayInspect(player, arg))
            {
                arg.ReplyWith("Raiding a bot base needs no permission. npcraid is for nightshadenpcraid.admin.");
                return;
            }
            string text = Inspect(player, LookTarget(player));
            arg.ReplyWith(text);
            player.ChatMessage(text);
        }

        private bool MayInspect(BasePlayer player, ConsoleSystem.Arg arg)
        {
            if (arg != null && arg.Connection == null) return true;
            if (player == null) return false;
            return permission.UserHasPermission(player.UserIDString, PermAdmin);
        }

        private string StatusLine()
        {
            if (_config == null) return "NightshadeNPCRaid has no config.";
            return "NightshadeNPCRaid enabled=" + _config.Enabled.ToString()
                + " pveDays=" + _config.AllowRaidOnPveDays.ToString()
                + " multiplier=" + NightshadeNpcRaidRules.DamageScale(_config.RaidDamageMultiplier).ToString("0.##", CultureInfo.InvariantCulture)
                + " pveNow=" + IsPveDay().ToString()
                + " prefixes=" + _config.Prefixes.Count.ToString(CultureInfo.InvariantCulture);
        }

        private string Inspect(BasePlayer player, BaseCombatEntity entity)
        {
            if (entity == null) return StatusLine() + " Look at a block, door, or container.";
            ulong ownerId = entity.OwnerID;
            NightshadeNpcRaidRules.Decision decision = Build(entity, RealPlayer(player), IsRaidableTarget(entity), false);
            bool damage = NightshadeNpcRaidRules.ForceDamage(decision);
            bool loot = NightshadeNpcRaidRules.AllowLoot(decision, entity is StorageContainer);
            string ownerKind = ownerId == 0UL ? "none" : NightshadeNpcRaidRules.IsSteamId(ownerId) ? "steam" : "bot";
            string cupboard = !decision.Cupboard.Found ? "none" : NightshadeNpcRaidRules.CupboardHasSteamPlayer(decision.Cupboard) ? "steam" : "non-steam";
            return entity.ShortPrefabName
                + " owner=" + ownerId.ToString(CultureInfo.InvariantCulture)
                + " (" + ownerKind + ")"
                + " cupboard=" + cupboard
                + " shield=" + decision.Shielded.ToString()
                + " damage=" + (damage ? "allow" : "leave")
                + " loot=" + (loot ? "allow" : "leave")
                + " | " + StatusLine();
        }

        private bool AllowBotHit(BaseCombatEntity entity, HitInfo info)
        {
            if (_config == null || !_config.Enabled || entity == null || info == null) return false;
            if (!NightshadeNpcRaidRules.IsBotOwnerId(entity.OwnerID)) return false;
            if (!IsRaidableTarget(entity) || IsDecay(info) || !RealAttacker(info)) return false;
            // Build asks NightshadePVPWeekend only after the owner id is already a bot.
            NightshadeNpcRaidRules.Decision decision = Build(entity, true, true, false);
            return NightshadeNpcRaidRules.ForceDamage(decision);
        }

        private bool AllowBotLoot(BasePlayer player, BaseEntity entity)
        {
            if (_config == null || !_config.Enabled || player == null || entity == null) return false;
            if (!(entity is StorageContainer)) return false;
            if (!NightshadeNpcRaidRules.IsBotOwnerId(entity.OwnerID) || !RealPlayer(player)) return false;
            BaseCombatEntity combat = entity as BaseCombatEntity;
            if (combat == null) return false;
            NightshadeNpcRaidRules.Decision decision = Build(combat, true, true, false);
            return NightshadeNpcRaidRules.AllowLoot(decision, true);
        }

        private NightshadeNpcRaidRules.Decision Build(BaseCombatEntity entity, bool realPlayer, bool raidable, bool decay)
        {
            NightshadeNpcRaidRules.Decision decision = new NightshadeNpcRaidRules.Decision();
            decision.Enabled = _config != null && _config.Enabled;
            decision.AllowOnPveDays = _config != null && _config.AllowRaidOnPveDays;
            decision.PveDay = IsPveDay();
            decision.RealPlayer = realPlayer;
            decision.RaidableTarget = raidable;
            decision.DecayDamage = decay;
            decision.OwnerId = entity != null ? entity.OwnerID : 0UL;
            decision.Prefixes = _config != null ? _config.Prefixes : null;
            decision.OwnerName = OwnerLabel(decision.OwnerId, decision.Prefixes);
            decision.Cupboard = ReadCupboard(entity);
            decision.Shielded = IsShielded(entity);
            return decision;
        }

        private static bool IsRaidableTarget(BaseCombatEntity entity)
        {
            if (entity == null || entity is BasePlayer) return false;
            if (entity is BuildingBlock || entity is Door || entity is StorageContainer || entity is DecayEntity)
                return true;
            string prefab = entity.ShortPrefabName;
            if (string.IsNullOrEmpty(prefab)) return false;
            if (prefab.IndexOf("deployed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (prefab.IndexOf("deployable", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static bool IsDecay(HitInfo info)
        {
            if (info == null || info.damageTypes == null) return false;
            return info.damageTypes.Has(Rust.DamageType.Decay);
        }

        private static bool RealAttacker(HitInfo info)
        {
            if (info == null) return false;
            if (RealPlayer(info.InitiatorPlayer)) return true;
            BasePlayer direct = info.Initiator as BasePlayer;
            if (direct != null) return RealPlayer(direct);
            if (ExplosiveFromPlayer(info.Initiator)) return true;
            return ExplosiveFromPlayer(info.WeaponPrefab);
        }

        // Rockets and timed charges are not players. Their creator, or a Steam64 OwnerID, is.
        // An NPC creator does not count, even when the prefab also carries an owner id.
        private static bool ExplosiveFromPlayer(BaseEntity entity)
        {
            if (entity == null) return false;
            BasePlayer creator = entity.creatorEntity as BasePlayer;
            if (creator != null) return RealPlayer(creator);
            return NightshadeNpcRaidRules.IsSteamId(entity.OwnerID);
        }

        private static bool RealPlayer(BasePlayer player)
        {
            if (player == null || player.IsNpc) return false;
            return NightshadeNpcRaidRules.IsSteamId(player.userID);
        }

        private static string OwnerLabel(ulong ownerId, IList<string> prefixes)
        {
            if (!NightshadeNpcRaidRules.HasPrefixFilter(prefixes) || ownerId == 0UL) return null;
            BasePlayer owner = BasePlayer.FindByID(ownerId);
            if (owner == null) owner = BasePlayer.FindSleeping(ownerId);
            if (owner == null) return null;
            return owner.displayName;
        }

        private static NightshadeNpcRaidRules.CupboardFacts ReadCupboard(BaseEntity entity)
        {
            NightshadeNpcRaidRules.CupboardFacts facts = new NightshadeNpcRaidRules.CupboardFacts();
            DecayEntity decay = entity as DecayEntity;
            if (decay == null || decay.buildingID == 0u || BuildingManager.server == null)
                return facts;
            BuildingManager.Building building = BuildingManager.server.GetBuilding(decay.buildingID);
            if (building == null || building.buildingPrivileges == null)
                return facts;
            foreach (BuildingPrivlidge privilege in building.buildingPrivileges)
            {
                if (privilege == null || privilege.IsDestroyed) continue;
                if (privilege.buildingID != decay.buildingID) continue;
                facts.Found = true;
                if (NightshadeNpcRaidRules.IsSteamId(privilege.OwnerID))
                    facts.SteamOwner = true;
                if (privilege.authorizedPlayers == null) continue;
                foreach (ulong authId in privilege.authorizedPlayers)
                {
                    if (authId == 0UL) continue;
                    if (NightshadeNpcRaidRules.IsSteamId(authId)) facts.SteamAuth = true;
                    else facts.NonSteamAuth = true;
                }
            }
            return facts;
        }

        private bool IsPveDay()
        {
            int frame = Time.frameCount;
            if (frame == _modeFrame) return _modeIsPve;
            _modeFrame = frame;
            _modeIsPve = !WeekendOn() && !PurgeOn();
            return _modeIsPve;
        }

        private bool WeekendOn()
        {
            Plugin plugin = NightshadePVPWeekend;
            if (plugin == null || !plugin.IsLoaded) return false;
            try
            {
                object value = plugin.Call("API_IsPvPActive");
                return value is bool && (bool)value;
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return false;
            }
        }

        // 1.1.4: API_IsPurgeActive is the manual /purge toggle only.
        // API_IsPurgePeriod is that toggle, the wipe-week window, or the TruePVE purge ruleset.
        // A purge period is not a PvE day, even when the manual toggle is off.
        private bool PurgeOn()
        {
            Plugin plugin = PurgePlugin();
            if (plugin == null) return false;
            try
            {
                object period = plugin.Call("API_IsPurgePeriod");
                if (period is bool) return (bool)period;
                object active = plugin.Call("API_IsPurgeActive");
                return active is bool && (bool)active;
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return false;
            }
        }

        private Plugin PurgePlugin()
        {
            if (PurgeStatus != null && PurgeStatus.IsLoaded) return PurgeStatus;
            Plugin found = plugins.Find("Nightshade Purge Status");
            if (found != null && found.IsLoaded) return found;
            found = plugins.Find("NightshadePurgeStatus");
            if (found != null && found.IsLoaded) return found;
            return null;
        }

        // Attacker 0 is an outsider, so cupboard auth cannot clear NightshadePVPWeekend's block.
        private bool IsShielded(BaseEntity entity)
        {
            if (entity == null) return false;
            Plugin plugin = NightshadePVPWeekend;
            if (plugin == null || !plugin.IsLoaded) return false;
            try
            {
                object value = plugin.Call("API_IsEntityProtected", entity, 0UL);
                return value is bool && (bool)value;
            }
            catch (Exception ex)
            {
                WarnOnce(ex);
                return false;
            }
        }

        private BaseCombatEntity LookTarget(BasePlayer player)
        {
            if (player == null || player.eyes == null) return null;
            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, 6f)) return null;
            if (hit.collider == null) return null;
            return hit.collider.GetComponentInParent<BaseCombatEntity>();
        }

        private void WarnOnce(Exception ex)
        {
            if (_warned || ex == null) return;
            _warned = true;
            PrintWarning("NightshadeNPCRaid left that hit to the other plugins: " + ex.Message);
        }
    }
#endif

#if NIGHTSHADE_NPC_RAID_TESTS
    public static class NightshadeNpcRaidRulesTest
    {
        public static int Main()
        {
            int failed = 0;
            failed += Expect(false, NightshadeNpcRaidRules.IsBotOwnerId(0UL), "zero is not a bot");
            failed += Expect(false, NightshadeNpcRaidRules.IsBotOwnerId(NightshadeNpcRaidRules.SteamIdMin), "steam floor is not a bot");
            failed += Expect(true, NightshadeNpcRaidRules.IsBotOwnerId(NightshadeNpcRaidRules.SteamIdMin - 1UL), "just under steam floor is a bot");
            failed += Expect(true, NightshadeNpcRaidRules.IsBotOwnerId(123456789UL), "nine digit npc id is a bot");
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(BaseHit()), "bot block with no cupboard");
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(WithOwner(BaseHit(), NightshadeNpcRaidRules.SteamIdMin)), "steam owner stays protected");
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(WithOwner(BaseHit(), 0UL)), "unowned stays with TruePVE");
            NightshadeNpcRaidRules.Decision pveOff = BaseHit();
            pveOff.AllowOnPveDays = false;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(pveOff), "pve day can be turned off");
            NightshadeNpcRaidRules.Decision weekend = pveOff;
            weekend.PveDay = false;
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(weekend), "weekend still raids when pve toggle is off");
            NightshadeNpcRaidRules.Decision npc = BaseHit();
            npc.RealPlayer = false;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(npc), "npc attacker does not force damage");
            NightshadeNpcRaidRules.Decision other = BaseHit();
            other.RaidableTarget = false;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(other), "players and animals are not raid targets");
            NightshadeNpcRaidRules.Decision decay = BaseHit();
            decay.DecayDamage = true;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(decay), "decay is not a raid");
            NightshadeNpcRaidRules.Decision off = BaseHit();
            off.Enabled = false;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(off), "disabled plugin does nothing");
            NightshadeNpcRaidRules.Decision steamAuth = BaseHit();
            steamAuth.Cupboard.Found = true;
            steamAuth.Cupboard.SteamAuth = true;
            steamAuth.Cupboard.NonSteamAuth = true;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(steamAuth), "steam auth keeps the building");
            NightshadeNpcRaidRules.Decision steamOwner = BaseHit();
            steamOwner.Cupboard.Found = true;
            steamOwner.Cupboard.SteamOwner = true;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(steamOwner), "steam cupboard owner keeps the building");
            NightshadeNpcRaidRules.Decision botTc = BaseHit();
            botTc.Cupboard.Found = true;
            botTc.Cupboard.NonSteamAuth = true;
            failed += Expect(true, NightshadeNpcRaidRules.CupboardOnlyNonSteam(botTc.Cupboard), "bot auth is the extra signal");
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(botTc), "bot-only cupboard can be raided");
            NightshadeNpcRaidRules.Decision emptyTc = BaseHit();
            emptyTc.Cupboard.Found = true;
            failed += Expect(true, NightshadeNpcRaidRules.CupboardOnlyNonSteam(emptyTc.Cupboard), "empty cupboard has no steam id");
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(emptyTc), "empty cupboard does not protect a bot owner");
            NightshadeNpcRaidRules.Decision shield = BaseHit();
            shield.Shielded = true;
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(shield), "raid shield is left to NightshadePVPWeekend");
            failed += Expect(true, NightshadeNpcRaidRules.AllowLoot(shield, true), "loot does not use the damage shield flag");
            failed += Expect(false, NightshadeNpcRaidRules.AllowLoot(BaseHit(), false), "doors are not storage");
            failed += Expect(true, NightshadeNpcRaidRules.AllowLoot(botTc, true), "bot box can be looted");
            failed += Expect(false, NightshadeNpcRaidRules.AllowLoot(steamAuth, true), "player cupboard storage stays private");
            List<string> prefixes = new List<string>();
            prefixes.Add("12345");
            NightshadeNpcRaidRules.Decision prefixed = BaseHit();
            prefixed.Prefixes = prefixes;
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(prefixed), "id prefix matches");
            prefixed.OwnerId = 999UL;
            prefixed.OwnerName = "Scout";
            failed += Expect(false, NightshadeNpcRaidRules.ForceDamage(prefixed), "prefix miss");
            prefixed.OwnerName = "raider bob";
            prefixes.Add("Raid");
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(prefixed), "name prefix matches");
            List<string> blanks = new List<string>();
            blanks.Add("  ");
            NightshadeNpcRaidRules.Decision blank = BaseHit();
            blank.Prefixes = blanks;
            failed += Expect(true, NightshadeNpcRaidRules.ForceDamage(blank), "blank prefixes are not a filter");
            failed += Expect(true, Close(NightshadeNpcRaidRules.DamageScale(1f), 1f), "multiplier 1");
            failed += Expect(true, Close(NightshadeNpcRaidRules.DamageScale(2f), 2f), "multiplier 2");
            failed += Expect(true, Close(NightshadeNpcRaidRules.DamageScale(0f), 1f), "multiplier 0 stays 1");
            failed += Expect(true, Close(NightshadeNpcRaidRules.DamageScale(-3f), 1f), "negative multiplier stays 1");
            failed += Expect(true, Close(NightshadeNpcRaidRules.DamageScale(float.NaN), 1f), "nan multiplier stays 1");
            failed += Expect(true, Close(NightshadeNpcRaidRules.DamageScale(1000f), 100f), "multiplier caps at 100");
            failed += Expect(true, NightshadeNpcRaidRules.ConfigVersionIsCurrent("1.0.0"), "current config");
            failed += Expect(true, NightshadeNpcRaidRules.ConfigVersionIsCurrent("1"), "short version");
            failed += Expect(false, NightshadeNpcRaidRules.ConfigVersionIsCurrent("0.9.0"), "old config");
            failed += Expect(false, NightshadeNpcRaidRules.ConfigVersionIsCurrent(""), "blank config version");
            if (failed != 0)
            {
                System.Console.Error.WriteLine(failed.ToString(CultureInfo.InvariantCulture) + " NightshadeNPCRaid rule checks failed");
                return 1;
            }
            System.Console.WriteLine("ok");
            return 0;
        }

        private static NightshadeNpcRaidRules.Decision BaseHit()
        {
            NightshadeNpcRaidRules.Decision decision = new NightshadeNpcRaidRules.Decision();
            decision.Enabled = true;
            decision.AllowOnPveDays = true;
            decision.PveDay = true;
            decision.RealPlayer = true;
            decision.RaidableTarget = true;
            decision.OwnerId = 123456789UL;
            return decision;
        }

        private static NightshadeNpcRaidRules.Decision WithOwner(NightshadeNpcRaidRules.Decision decision, ulong ownerId)
        {
            decision.OwnerId = ownerId;
            return decision;
        }

        private static bool Close(float value, float expected)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return false;
            return Math.Abs(value - expected) < 0.001f;
        }

        private static int Expect(bool expected, bool actual, string name)
        {
            if (expected == actual) return 0;
            System.Console.Error.WriteLine("FAIL " + name);
            return 1;
        }
    }
#endif
}
