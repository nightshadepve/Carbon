// Requires: NPCsController
// Requires: RoamingNPCs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Facepunch;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Libraries.Covalence;
using Oxide.Core.Plugins;
using Rust;
using UnityEngine;
using static Oxide.Plugins.NPCsController;
using static Oxide.Plugins.RoamingNPCs;
using Debug = Oxide.Plugins.NPCsControllerEx.Debug;
using ItemSetup = Oxide.Plugins.NPCsController.ItemSetup;
using Path = System.IO.Path;
using PluginTask = Oxide.Plugins.NPCsControllerEx.PluginTask;

namespace Oxide.Plugins
{
    [Info("RNPCs Builders Addon", "walkinrey & Max39ru", "1.0.6")]
    public partial class RNPCsBuildersAddon : CovalencePlugin
    {
        #region Fields And Properties

        private const string FolderBuildings = "Buildings";

        private const string FolderSnapshots = "Snapshots";

        private static RNPCsBuildersAddon _instance;

        private Configuration _config;

        private readonly Dictionary<string, List<BuildingSnapshot>> _snapshots = new Dictionary<string, List<BuildingSnapshot>>();

        private bool _snapshotsLoaded;

        private readonly Dictionary<object, string> _setupToPreset = new Dictionary<object, string>();

        private readonly Dictionary<string, Blueprint> _blueprintCache = new Dictionary<string, Blueprint>();

        private readonly Dictionary<ulong, string> _entityToPreset = new Dictionary<ulong, string>();

        private Timer _baseMaintenanceTimer;

        private readonly Dictionary<ulong, DoorCloseState> _openBaseDoors = new Dictionary<ulong, DoorCloseState>();
        private readonly List<ulong> _doorCloseKeys = new List<ulong>();

        private class DoorCloseState
        {
            public Door Door;
            public string Preset;
            public float NextCheckAt;
        }

        private readonly Dictionary<RoamingBrain.RoamingFSM, BuilderStates> _fsmStates = new Dictionary<RoamingBrain.RoamingFSM, BuilderStates>();

        private struct BuilderStates
        {
            public BuilderDefendState Defend;
            public BuilderBuildState Build;
            public BuilderRepairState Repair;
            public BuilderStoreState Store;
            public BuilderCollectState Collect;
            public BuilderRelocateState Relocate;

            public FSM.BaseStatePlayerNpc[] InOrder() => Build == null
                ? new FSM.BaseStatePlayerNpc[] { Store }
                : new FSM.BaseStatePlayerNpc[] { Defend, Build, Repair, Store, Collect, Relocate };
        }

        #endregion

        #region Configuration

        public class Configuration
        {
            [JsonProperty(RU ? "Общие настройки" : "General settings", Order = 10)]
            public SetupGeneral General = new SetupGeneral();

            [JsonProperty(RU ? "Настройки строителей (ключ — имя preset из конфига RoamingNPCs)" : "Builder bot settings (key = preset name from RoamingNPCs config)", Order = 20)]
            public Dictionary<string, SetupBuildBot> bots = new Dictionary<string, SetupBuildBot>();

            public static Configuration GetDefault()
            {
                Configuration cfg = new Configuration();
                cfg.bots["bob_resources_farmer"] = SetupBuildBot.GetDefault();
                cfg.bots["john_looter"] = SetupBuildBot.GetDefault();
                cfg.bots["alfred_hunter"] = SetupBuildBot.GetDefault();
                cfg.bots["austin_fighter"] = SetupBuildBot.GetDefault();
                return cfg;
            }
        }

        public class SetupGeneral
        {
            [JsonProperty(RU ? "Префабы, которые строитель не берёт из чертежа (shortname или полный путь)" : "Prefabs builders skip from blueprints (shortname or full path)", Order = 10, ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> SkippedBlueprintPrefabs = new List<string>
            {
                "bed_deployed", "generator.small", "switch", "splitter", "electrical.branch.deployed", "electrical.combiner.deployed",
                "hbhfsensor.deployed", "andswitch.entity"
            };

            [JsonProperty(RU ? "Через сколько часов после вайпа строители начинают ставить базы (0 - сразу)" : "Hours after wipe before builders start building bases (0 - right away)", Order = 20)]
            public float HoursAfterWipe = 0f;

            [JsonProperty(RU ? "Поддержка TruePVE: игроки могут рейдить базы строителей" : "TruePVE support: players can raid builder bases", Order = 30)]
            public bool TruePVESupport = true;
        }

        public class SetupBuildBot
        {
            [JsonProperty(RU ? "Активировать preset?" : "Enable preset?", Order = 10)]
            public bool Enable = true;

            [JsonProperty(RU ? "Настройки строительства" : "Building settings", Order = 20)]
            public SetupBuilding Building = new SetupBuilding();

            [JsonProperty(RU ? "Настройки ремонта" : "Repair settings", Order = 30)]
            public SetupRepair Repair = new SetupRepair();

            [JsonProperty(RU ? "Настройки хранилища" : "Storage settings", Order = 40)]
            public SetupStorage Storage = new SetupStorage();

            [JsonProperty(RU ? "Настройки шкафа (TC)" : "Cupboard (TC) settings", Order = 45)]
            public SetupCupboard Cupboard = new SetupCupboard();

            [JsonProperty(RU ? "Настройки турелей и ловушек" : "Turrets and traps settings", Order = 48)]
            public SetupTurrets Turrets = new SetupTurrets();

            [JsonProperty(RU ? "Активная защита при рейде (Aggressive personality)" : "Aggressive personality when base is being raided", Order = 50)]
            public bool EnableAggressiveMode = true;

            [JsonProperty(RU ? "Держать режим рейда, пока нападавший ближе к базе (0 - только по свежему урону)" : "Keep raid mode while the attacker is within this distance of the base (0 = fresh damage only)", Order = 52)]
            public float RaidHoldRadius = 30f;

            [JsonProperty(RU ? "Наибольшее удержание режима рейда после последнего урона" : "Max raid mode hold in seconds after the last damage", Order = 54)]
            public float RaidHoldMaxSeconds = 180f;

            [JsonProperty(RU ? "Респавн на спальнике своей базы (если он есть в чертеже)" : "Respawn at own base sleeping bag (if present in blueprint)", Order = 60)]
            public bool UseSleepingBags = true;

            [JsonProperty(RU ? "Радиус поиска места под базу" : "Base placement search radius", Order = 70)]
            public float MaxBaseRadius = 60f;

            [JsonProperty(RU ? "Дальний радиус поиска места, если в основном не нашлось (0 или не больше основного - поиск только в основном радиусе)" : "Extended place search radius when nothing is found within the main one (0 or not above the main radius = search within the main radius only)", Order = 71)]
            public float FarPlaceSearchRadius = 300f;

            [JsonProperty(RU ? "Макс. уклон рельефа под базу, градусы" : "Max terrain slope for base", Order = 74)]
            public float MaxTerrainSlopeDeg = 25f;

            [JsonProperty(RU ? "Менять место, если площадка не находится" : "Relocate when no place is found", Order = 76)]
            public bool RelocateWhenNoPlace = true;

            [JsonProperty(RU ? "Число неудачных поисков без перемещения для смены места" : "Place search failures without movement before relocation", Order = 77)]
            public int RelocateAfterFailures = 2;

            [JsonProperty(RU ? "Мин. расстояние смены места" : "Min relocation distance", Order = 78)]
            public float RelocateMinDistance = 100f;

            [JsonProperty(RU ? "Макс. расстояние смены места" : "Max relocation distance", Order = 79)]
            public float RelocateMaxDistance = 250f;

            [JsonProperty(RU ? "Интервал постройки одного блока" : "Seconds per block placement", Order = 82)]
            public float SecondsPerBlock = 1f;

            [JsonProperty(RU ? "Автозакрытие дверей базы через (0 - выключено)" : "Auto-close base doors after (0 = off)", Order = 84)]
            public float DoorAutoCloseSeconds = 5f;

            public static SetupBuildBot GetDefault()
            {
                return new SetupBuildBot
                {
                    Enable = true,
                    Building = new SetupBuilding
                    {
                        UseResources = false,
                        BlackListItemsForBuilding = new List<string>(),
                        buildingsFiles = DefaultBaseFiles()
                    },
                    Repair = new SetupRepair
                    {
                        UseResources = false,
                        BlackListItemsForRepair = new List<string>(),
                        RepairTriggerPercent = 0.75f,
                        RestoreDestroyed = true,
                        RestoreDelaySeconds = 60f
                    },
                    Storage = new SetupStorage
                    {
                        prefabContainers = new List<string> { "box.wooden.large", "stash.small" },
                        CollectDropsInBase = true,
                        CollectDropsMargin = 5f
                    },
                    Cupboard = new SetupCupboard
                    {
                        AutoFillResources = true,
                        UseResources = false,
                        BlackListItemsForFill = new List<string>(),
                        FillRadius = 8f,
                        TickInterval = 30f
                    },
                    Turrets = new SetupTurrets
                    {
                        Weapon = new ItemSetup { Item = new BaseItemSetup("rifle.ak", 0) },
                        Ammo = new ItemSetup { Item = new BaseItemSetup("ammo.rifle", 0), Amount = new NPCsController.MinMax(128, 128) },
                        UsePeacekeeperMode = true,
                        SamAmmoAmount = new NPCsController.MinMax(24, 24),
                        SamDefenderMode = false,
                        AutoRefill = true,
                        UseResources = false,
                        RefillRadius = 30f,
                        TickInterval = 30f
                    },
                    EnableAggressiveMode = true,
                    RaidHoldRadius = 30f,
                    RaidHoldMaxSeconds = 180f,
                    UseSleepingBags = true,
                    MaxBaseRadius = 60f,
                    FarPlaceSearchRadius = 300f,
                    MaxTerrainSlopeDeg = 25f,
                    RelocateWhenNoPlace = true,
                    RelocateAfterFailures = 2,
                    RelocateMinDistance = 100f,
                    RelocateMaxDistance = 250f,
                    SecondsPerBlock = 1f,
                    DoorAutoCloseSeconds = 5f
                };
            }

            private static List<string> DefaultBaseFiles()
            {
                return new List<string> { "rnpcs_base_1", "rnpcs_base_2", "rnpcs_base_3" };
            }
        }

        public class SetupBuilding
        {
            [JsonProperty(RU ? "Использовать ресурсы из инвентаря/контейнеров?" : "Use resources from inventory/containers?", Order = 10)]
            public bool UseResources = true;

            [JsonProperty(RU ? "Список запрещённых для строительства ресурсов (shortname/itemID)" : "Blacklisted items for building (shortname/itemID)", Order = 20)]
            public List<string> BlackListItemsForBuilding = new List<string>();

            [JsonProperty(RU ? "Список файлов чертежей CopyPaste (без .json) в data/RNPCsBuildersAddon/Buildings/" : "CopyPaste blueprint file names (no .json in name) in data/RNPCsBuildersAddon/Buildings/", Order = 30)]
            public List<string> buildingsFiles = new List<string>();
        }

        public class SetupRepair
        {
            [JsonProperty(RU ? "Использовать ресурсы для ремонта?" : "Use resources for repair?", Order = 10)]
            public bool UseResources = true;

            [JsonProperty(RU ? "Список запрещённых для ремонта ресурсов" : "Blacklisted items for repair", Order = 20)]
            public List<string> BlackListItemsForRepair = new List<string>();

            [JsonProperty(RU ? "Порог HP блока ниже которого вход в ремонтное состояние" : "Block HP threshold below which repair state activates", Order = 30)]
            public float RepairTriggerPercent
            {
                get => _repairTriggerPercent;
                set => _repairTriggerPercent = Mathf.Clamp01(value);
            }

            private float _repairTriggerPercent = 0.75f;

            [JsonProperty(RU ? "Восстанавливать снесённые части базы после рейда?" : "Restore destroyed base parts after a raid?", Order = 40)]
            public bool RestoreDestroyed = true;

            [JsonProperty(RU ? "Пауза без урона по базе перед восстановлением, секунды" : "Calm time without base damage before restoring", Order = 50)]
            public float RestoreDelaySeconds = 60f;
        }

        public class SetupCupboard
        {
            [JsonProperty(RU ? "Активировать автоподачу ресурсов в TC?" : "Enable auto fill cupboard with resources?", Order = 10)]
            public bool AutoFillResources = true;

            [JsonProperty(RU ? "Брать ресурсы из инвентаря бота? (false — спавнить)" : "Take resources from bot inventory? (false — spawn)", Order = 20)]
            public bool UseResources = true;

            [JsonProperty(RU ? "Список запрещённых для подачи ресурсов" : "Blacklisted items for fill", Order = 30)]
            public List<string> BlackListItemsForFill = new List<string>();

            [JsonProperty(RU ? "Радиус подачи — бот должен быть в пределах этого расстояния до TC" : "Fill radius — bot must be within this distance from TC", Order = 40)]
            public float FillRadius = 8f;

            [JsonProperty(RU ? "Интервал проверки (не меньше 5)" : "Check interval (minimum 5)", Order = 50)]
            public float TickInterval = 30f;
        }

        public class SetupTurrets
        {
            [JsonProperty(RU ? "Оружие для автоматической турели" : "Weapon for auto turret", Order = 10)]
            public ItemSetup Weapon = new ItemSetup { Item = new BaseItemSetup("rifle.ak", 0) };

            [JsonProperty(RU ? "Патроны для турели" : "Ammo for auto turret", Order = 20)]
            public ItemSetup Ammo = new ItemSetup { Item = new BaseItemSetup("ammo.rifle", 0), Amount = new NPCsController.MinMax(128, 128) };

            [JsonProperty(RU ? "Включить мирный режим на турели" : "Enable peacekeeper mode on auto turret", Order = 30)]
            public bool UsePeacekeeperMode = true;

            [JsonProperty(RU ? "Ракеты для ПВО" : "Rockets for SAM", Order = 35)]
            public NPCsController.MinMax SamAmmoAmount = new NPCsController.MinMax(24, 24);

            [JsonProperty(RU ? "Режим защиты у ПВО: стреляет только по ракетам РСЗО, не по транспорту" : "SAM defender mode: shoots only MLRS rockets, not vehicles", Order = 40)]
            public bool SamDefenderMode = false;

            [JsonProperty(RU ? "Автоматически дозаправлять турели/ловушки базы?" : "Auto-refill base turrets/traps?", Order = 50)]
            public bool AutoRefill = true;

            [JsonProperty(RU ? "Брать оружие/боеприпасы/топливо из инвентаря бота? (false — спавнить)" : "Take weapon/ammo/fuel from bot inventory? (false — spawn)", Order = 60)]
            public bool UseResources = false;

            [JsonProperty(RU ? "Радиус дозаправки — бот обслуживает турели/ловушки в этом радиусе" : "Refill radius — bot manages turrets/traps within this range", Order = 70)]
            public float RefillRadius = 30f;

            [JsonProperty(RU ? "Интервал дозаправки (не меньше 5)" : "Refill interval (minimum 5)", Order = 80)]
            public float TickInterval = 30f;
        }

        public class SetupStorage
        {
            [JsonProperty(RU ? "Префабы контейнеров куда бот складирует добытое" : "Container prefabs to store loot in", Order = 10, ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> prefabContainers = new List<string> { "box.wooden.large", "stash.small" };

            [JsonProperty(RU ? "Собирать выпавшее в зоне базы (мешки и предметы)?" : "Collect dropped loot in the base area (bags and items)?", Order = 20)]
            public bool CollectDropsInBase = true;

            [JsonProperty(RU ? "Запас к габариту базы для поиска выпавшего" : "Extra space radius to find dropped loot", Order = 30)]
            public float CollectDropsMargin = 5f;

            [JsonProperty(RU ? "Сколько запасных больших ящиков строитель может поставить в базе, когда ящики полны (0 - не ставить)" : "How many extra large boxes the builder may place in the base when its boxes are full (0 - none)", Order = 40)]
            public int MaxExtraBoxes = 10;

            [JsonProperty(RU ? "Удалять из инвентаря лут, который некуда сложить (иначе она остаётся в инвентаре бота)?" : "Delete loot that nowhere to put from the inventory (otherwise it stays in the bot's inventory)?", Order = 50)]
            public bool DiscardWhenNoRoom = true;

            [JsonProperty(RU ? "Переплавлять руду в печах базы (руда и дерево - из инвентаря и ящиков, готовое - в ящики)?" : "Smelt ore in base furnaces (ore and wood from the inventory and boxes, output goes to the boxes)?", Order = 60)]
            public bool SmeltInFurnaces = true;

            public bool CanUseContainer(BaseEntity container)
            {
                if (container == null || prefabContainers == null || prefabContainers.Count == 0) return false;
                string shortName = container.ShortPrefabName;
                string prefab = container.PrefabName;
                string itemName = DeployItemName(prefab);
                for (int i = 0; i < prefabContainers.Count; i++)
                {
                    string p = prefabContainers[i];
                    if (string.IsNullOrEmpty(p)) continue;
                    if (p == shortName || p == prefab || p == itemName) return true;
                }
                return false;
            }
        }

        private static Dictionary<string, string> _deployItemNames;

        private static string DeployItemName(string prefab)
        {
            if (_deployItemNames == null)
            {
                _deployItemNames = new Dictionary<string, string>();
                foreach (ItemDefinition def in ItemManager.itemList)
                {
                    ItemModDeployable mod = def.GetComponent<ItemModDeployable>();
                    if (mod == null || mod.entityPrefab == null || !mod.entityPrefab.isValid) continue;
                    string path = mod.entityPrefab.resourcePath;
                    if (!_deployItemNames.ContainsKey(path)) _deployItemNames[path] = def.shortname;
                }
            }
            return _deployItemNames.TryGetValue(prefab, out string name) ? name : null;
        }

        protected override void LoadDefaultConfig() => _config = Configuration.GetDefault();

        protected override void LoadConfig()
        {
            base.LoadConfig();
            LoadConfig<RNPCsBuildersAddon, Configuration>(this, LoadDefaultConfig, ref _config);
            SaveConfig();
        }

        protected override void SaveConfig()
        {
            Config.WriteObject(_config);
            SaveDataConfig(this, _config);
        }

        #endregion

        #region Localization

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["BaseRemovedBotSearching"] = "База бота {0} снесена, бот ищет место под новую.",
                ["BaseRemovedNoBot"] = "База {0} снесена; живого бота у неё нет, слот освобождён — его займёт следующий появившийся бот.",
                ["BotNotFound"] = "Бот с preset '{0}' не найден.",
                ["BlueprintNotFound"] = "Чертёж '{0}' не найден в data/RNPCsBuildersAddon/Buildings/.",
            }, this, "ru");
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["BaseRemovedBotSearching"] = "Base of bot {0} removed, the bot is searching place for a new one.",
                ["BaseRemovedNoBot"] = "Base {0} removed; it has no live bot, the slot is freed for the next spawned bot.",
                ["BotNotFound"] = "Bot with preset '{0}' not found.",
                ["BlueprintNotFound"] = "Blueprint '{0}' not found in data/RNPCsBuildersAddon/Buildings/.",
            }, this, "en");
        }

        #endregion

        #region Data

        public class BuildingSnapshot
        {
            public string FileName;

            public uint BuildingID;

            public SerializableVector3 StartPos;

            public SerializableVector3 StartRot;

            public ulong OwnerID;

            public int Progress;

            public List<ulong> PlacedEntityIDs = new List<ulong>();

            public Dictionary<ulong, int> PlacedEntitySteps = new Dictionary<ulong, int>();

            public List<int> MissingSteps = new List<int>();

            [JsonIgnore]
            public readonly Dictionary<ulong, float> RestorePlacedTimes = new Dictionary<ulong, float>();

            [JsonIgnore]
            public readonly Dictionary<int, int> RestoreFailures = new Dictionary<int, int>();

            [JsonIgnore]
            public float LastDamageTime = float.NegativeInfinity;

            [JsonIgnore]
            public BasePlayer LastAttacker;

            [JsonIgnore]
            public bool SavePending;
            [JsonIgnore]
            public float NextSaveTime;

            public void QueueMissingStep(int step)
            {
                if (step < 0 || (RestoreFailures.TryGetValue(step, out int failures) && failures >= 3)) return;
                int index = MissingSteps.BinarySearch(step);
                if (index < 0) MissingSteps.Insert(~index, step);
            }

            public void QueueDestroyedStep(ulong netID, int step)
            {
                if (RestorePlacedTimes.TryGetValue(netID, out float placedAt) && Time.realtimeSinceStartup - placedAt < 10f)
                {
                    if (!RegisterEarlyRestoreFailure(step))
                    {
                        RestorePlacedTimes.Remove(netID);
                        return;
                    }
                }
                else RestoreFailures.Remove(step);
                RestorePlacedTimes.Remove(netID);
                QueueMissingStep(step);
            }

            public bool RegisterEarlyRestoreFailure(int step)
            {
                RestoreFailures.TryGetValue(step, out int failures);
                RestoreFailures[step] = ++failures;
                if (failures < 3) return true;
                MissingSteps.Remove(step);
                return false;
            }

            public void ClearRestoreData()
            {
                PlacedEntitySteps.Clear();
                MissingSteps.Clear();
                RestorePlacedTimes.Clear();
                RestoreFailures.Clear();
                LastDamageTime = float.NegativeInfinity;
                LastAttacker = null;
            }

            public bool IsCompleted;

            public SerializableVector3 RespawnPos;

            public int SlotIndex;

            [JsonIgnore]
            public bool IsAttached;
        }

        public struct SerializableVector3
        {
            public float x, y, z;

            public SerializableVector3(Vector3 v)
            {
                x = v.x;
                y = v.y;
                z = v.z;
            }

            public Vector3 ToVector3() => new Vector3(x, y, z);

            public static SerializableVector3 FromVector3(Vector3 v) => new SerializableVector3(v);
        }

        public class CopyPasteFile
        {
            [JsonProperty("entities")]
            public List<CopyPasteEntityData> Entities { get; set; }
        }

        public class CopyPasteEntityData
        {
            [JsonProperty("prefabname")]
            public string PrefabName { get; set; }

            [JsonProperty("skinid")]
            public ulong SkinID { get; set; }

            [JsonProperty("pos")]
            public Dictionary<string, string> Pos { get; set; }

            [JsonProperty("rot")]
            public Dictionary<string, string> Rot { get; set; }

            [JsonProperty("flags")]
            public Dictionary<string, bool> Flags { get; set; }

            [JsonProperty("grade")]
            public int? Grade { get; set; }
        }

        #endregion

        #region Init

        private void Init()
        {
            _instance = this;
        }

        private void OnServerInitialized()
        {
            _baseMaintenanceTimer ??= timer.Every(1f, TickBaseMaintenance);
            try
            {
                LoadAllSnapshots();
                WarnBuildingBlacklist();
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("OnServerInitialized: {0}", ex);
                return;
            }

            AttachSpawnedBots();
            float wait = SecondsUntilBuilding();
            if (wait > 0f)
            {
                timer.Once(wait + 1f, AttachSpawnedBots);
            }
        }

        private void AttachSpawnedBots()
        {
            var spawned = RoamingNPCs.instance?.SpawnedBots;
            if (spawned == null) return;

            foreach (var pair in spawned)
            {
                RoamingNpc bot = pair.Value;
                if (bot == null || !bot.IsAlive()) continue;
                try
                {
                    AttachControllerIfNeeded(bot);

                    if (bot.brain?.StateMachine is RoamingBrain.RoamingFSM fsm && fsm.RootIdleState != null)
                    {
                        if (!_fsmStates.ContainsKey(fsm)) RegisterBuilderStates(fsm, fsm.RootIdleState);
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError<RNPCsBuildersAddon>("AttachSpawnedBots: bot {0}: {1}", bot.displayName, ex);
                }
            }
        }

        private void Unload()
        {
            _baseMaintenanceTimer?.Destroy();
            _baseMaintenanceTimer = null;
            _openBaseDoors.Clear();
            _doorCloseKeys.Clear();
            SaveAllSnapshots();
            try
            {
                HelperBuildingNavMesh.UnwatchAll(this);
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("Unload (navmesh subscriptions): {0}", ex);
            }
            try
            {
                var keys = new List<RoamingBrain.RoamingFSM>(_fsmStates.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    UnregisterBuilderStates(keys[i]);
                }
                _fsmStates.Clear();
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("Unload (fsm cleanup): {0}", ex);
            }
            try
            {
                var spawned = RoamingNPCs.instance?.SpawnedBots;
                if (spawned != null)
                {
                    foreach (var pair in spawned)
                    {
                        BuilderController ctrl = pair.Value?.gameObject?.GetComponent<BuilderController>();
                        if (ctrl != null) DropController(pair.Value, ctrl);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("Unload (controllers cleanup): {0}", ex);
            }
            _instance = null;
        }

        private void OnServerSave() => SaveAllSnapshots();

        private void OnNewSave(string filename)
        {
            try
            {
                HelperBuildingNavMesh.UnwatchAll(this);
                foreach (var pair in _snapshots)
                    for (int i = 0; i < pair.Value.Count; i++)
                        DestroyBaseEntities(pair.Value[i]);
                _snapshots.Clear();
                _entityToPreset.Clear();
                _snapshotsLoaded = false;
                ClearSnapshotsFolder();
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("OnNewSave: {0}", ex);
            }
        }

        #endregion

        #region Hooks

        private void OnPluginLoaded(Plugin plugin)
        {
            var spawned = RoamingNPCs.instance?.SpawnedBots;
            if (spawned == null) return;
            List<string> served = ServedPresets();
            foreach (RoamingNpc bot in new List<RoamingNpc>(spawned.Values))
            {
                BuilderController ctrl = bot != null ? bot.GetComponent<BuilderController>() : null;
                if (ctrl == null) continue;
                if (Interface.CallHook("CanRNPCBuild", bot, served) is false)
                {
                    RoamingBrain.RoamingFSM fsm = bot.brain?.StateMachine as RoamingBrain.RoamingFSM;
                    if (fsm != null) UnregisterBuilderStates(fsm);
                    DropController(bot, ctrl);
                    if (fsm?.RootIdleState != null) RegisterBuilderStates(fsm, fsm.RootIdleState);
                }
                else if (plugin?.Name == "RNPCsManagerAddon") AnnounceBase(ctrl.Bot, ctrl.TC);
            }
        }

        private static void DropController(RoamingNpc bot, BuilderController ctrl)
        {
            ctrl.CancelPlaceSearch();
            if (bot.navigator != null) bot.navigator.WalkBuildings = false;
            UnityEngine.Object.DestroyImmediate(ctrl);
        }

        private void OnInitRoamingFSM(object fsmObj, object idleObj)
        {
            if (fsmObj is not RoamingBrain.RoamingFSM fsm) return;
            if (idleObj is not FSM.BaseStatePlayerNpc idle) return;
            RegisterBuilderStates(fsm, idle);
        }

        private void OnDestroyRoamingFSM(object fsmObj)
        {
            if (fsmObj is not RoamingBrain.RoamingFSM fsm) return;
            UnregisterBuilderStates(fsm);
        }

        private void RegisterBuilderStates(RoamingBrain.RoamingFSM fsm, FSM.BaseStatePlayerNpc idle)
        {
            if (fsm == null || idle == null) return;
            if (_fsmStates.ContainsKey(fsm)) return;

            string preset = (fsm.Owner as RoamingNpc)?.SetupName;
            SetupBuildBot setup = GetSetupBot(preset);
            BuilderStates states = new BuilderStates { Store = FSM.BaseStatePlayerNpc.GetPoolState<BuilderStoreState>(fsm) };
            if (setup != null && setup.Enable)
            {
                states.Defend = FSM.BaseStatePlayerNpc.GetPoolState<BuilderDefendState>(fsm);
                states.Build = FSM.BaseStatePlayerNpc.GetPoolState<BuilderBuildState>(fsm);
                states.Repair = FSM.BaseStatePlayerNpc.GetPoolState<BuilderRepairState>(fsm);
                states.Collect = FSM.BaseStatePlayerNpc.GetPoolState<BuilderCollectState>(fsm);
                states.Relocate = FSM.BaseStatePlayerNpc.GetPoolState<BuilderRelocateState>(fsm);
            }

            FSM.BaseStatePlayerNpc[] builderStates = states.InOrder();
            for (int i = 0; i < builderStates.Length; i++)
            {
                FSM.BaseStatePlayerNpc state = builderStates[i];
                idle.AddTickTransfer(state);
                state.AddTickTransfer(fsm.AttackerState);
                state.AddCompletedTransfer(idle);
                state.AddFailureTransfer(idle);
            }

            for (int i = 0; i < builderStates.Length; i++)
            {
                FSM.BaseStatePlayerNpc from = builderStates[i];
                if (fsm.HunterState != null) from.AddTickTransfer(fsm.HunterState, () => IsHitByHuntTarget(fsm));
                if (fsm.MetabolismState != null) from.AddTickTransfer(fsm.MetabolismState, () => NeedsHealing(fsm));
            }

            FSM.BaseStatePlayerNpc[] workStates = { fsm.MinerState, fsm.FullState, fsm.ResearcherState };
            for (int i = 0; i < workStates.Length; i++)
            {
                FSM.BaseStatePlayerNpc ws = workStates[i];
                if (ws == null) continue;
                for (int j = 0; j < builderStates.Length; j++) ws.AddTickTransfer(builderStates[j]);
            }

            RoamingBrain.RoamingFSM.HunterFsmState hunter = fsm.HunterState;
            if (hunter != null)
            {
                for (int i = 0; i < builderStates.Length; i++)
                {
                    FSM.BaseStatePlayerNpc state = builderStates[i];
                    hunter.AddTickTransfer(state, () => GetFightBackTarget(fsm) == null && state.HasTask);
                }
            }

            _fsmStates[fsm] = states;
        }

        private void UnregisterBuilderStates(RoamingBrain.RoamingFSM fsm)
        {
            if (fsm == null) return;
            if (!_fsmStates.TryGetValue(fsm, out BuilderStates trio)) return;
            _fsmStates.Remove(fsm);

            if (fsm is IFSM ifsm)
            {
                FSM.IStatePlayerNpc cur = ifsm.GetCurrentState();
                if (cur != null && (cur == trio.Defend || cur == trio.Build || cur == trio.Repair || cur == trio.Store || cur == trio.Collect || cur == trio.Relocate))
                {
                    fsm.SetIdleState();
                }
            }

            FSM.BaseStatePlayerNpc idle = fsm.RootIdleState;
            FSM.BaseStatePlayerNpc attacker = fsm.AttackerState;

            if (idle != null)
            {
                if (trio.Defend != null) idle.RemoveTickTransfer(trio.Defend);
                if (trio.Build != null) idle.RemoveTickTransfer(trio.Build);
                if (trio.Repair != null) idle.RemoveTickTransfer(trio.Repair);
                if (trio.Store != null) idle.RemoveTickTransfer(trio.Store);
                if (trio.Collect != null) idle.RemoveTickTransfer(trio.Collect);
                if (trio.Relocate != null) idle.RemoveTickTransfer(trio.Relocate);
            }
            if (trio.Defend != null && attacker != null) trio.Defend.RemoveTickTransfer(attacker);
            if (trio.Build != null && attacker != null) trio.Build.RemoveTickTransfer(attacker);
            if (trio.Repair != null && attacker != null) trio.Repair.RemoveTickTransfer(attacker);
            if (trio.Store != null && attacker != null) trio.Store.RemoveTickTransfer(attacker);
            if (trio.Collect != null && attacker != null) trio.Collect.RemoveTickTransfer(attacker);
            if (trio.Relocate != null && attacker != null) trio.Relocate.RemoveTickTransfer(attacker);
            FSM.BaseStatePlayerNpc[] builderStates = { trio.Defend, trio.Build, trio.Repair, trio.Store, trio.Collect, trio.Relocate };
            for (int i = 0; i < builderStates.Length; i++)
            {
                if (builderStates[i] == null) continue;
                if (fsm.HunterState != null) builderStates[i].RemoveTickTransfer(fsm.HunterState);
                if (fsm.MetabolismState != null) builderStates[i].RemoveTickTransfer(fsm.MetabolismState);
            }
            if (trio.Defend != null && idle != null) { trio.Defend.RemoveCompletedTransfer(idle); trio.Defend.RemoveFailureTransfer(idle); }
            if (trio.Build != null && idle != null) { trio.Build.RemoveCompletedTransfer(idle); trio.Build.RemoveFailureTransfer(idle); }
            if (trio.Repair != null && idle != null) { trio.Repair.RemoveCompletedTransfer(idle); trio.Repair.RemoveFailureTransfer(idle); }
            if (trio.Store != null && idle != null) { trio.Store.RemoveCompletedTransfer(idle); trio.Store.RemoveFailureTransfer(idle); }
            if (trio.Collect != null && idle != null) { trio.Collect.RemoveCompletedTransfer(idle); trio.Collect.RemoveFailureTransfer(idle); }
            if (trio.Relocate != null && idle != null) { trio.Relocate.RemoveCompletedTransfer(idle); trio.Relocate.RemoveFailureTransfer(idle); }

            FSM.BaseStatePlayerNpc[] workStates = { fsm.MinerState, fsm.FullState, fsm.ResearcherState, fsm.HunterState };
            for (int i = 0; i < workStates.Length; i++)
            {
                FSM.BaseStatePlayerNpc ws = workStates[i];
                if (ws == null) continue;
                if (trio.Defend != null) ws.RemoveTickTransfer(trio.Defend);
                if (trio.Build != null) ws.RemoveTickTransfer(trio.Build);
                if (trio.Repair != null) ws.RemoveTickTransfer(trio.Repair);
                if (trio.Store != null) ws.RemoveTickTransfer(trio.Store);
                if (trio.Collect != null) ws.RemoveTickTransfer(trio.Collect);
                if (trio.Relocate != null) ws.RemoveTickTransfer(trio.Relocate);
            }

            BuilderDefendState defend = trio.Defend;
            BuilderBuildState build = trio.Build;
            BuilderRepairState repair = trio.Repair;
            BuilderStoreState store = trio.Store;
            BuilderCollectState collect = trio.Collect;
            BuilderRelocateState relocate = trio.Relocate;
            FSM.BaseStatePlayerNpc.SetPoolState(ref defend);
            FSM.BaseStatePlayerNpc.SetPoolState(ref build);
            FSM.BaseStatePlayerNpc.SetPoolState(ref repair);
            FSM.BaseStatePlayerNpc.SetPoolState(ref store);
            FSM.BaseStatePlayerNpc.SetPoolState(ref collect);
            FSM.BaseStatePlayerNpc.SetPoolState(ref relocate);
        }

        private static BaseCombatEntity GetFightBackTarget(RoamingBrain.RoamingFSM fsm)
        {
            RoamingBrain.RoamingFSM.HunterFsmState hunter = fsm.HunterState;
            if (hunter == null) return null;
            BaseCombatEntity enemy = hunter.CurrentEnemy.Enemy;
            if (!enemy.IsValid() || !enemy.IsAlive()) return null;
            BaseBrainCustomNpc brain = fsm.Owner != null ? fsm.Owner.brain : null;
            return brain != null && brain.IsAggressiveFrom(enemy) ? enemy : null;
        }

        private static bool IsHitByHuntTarget(RoamingBrain.RoamingFSM fsm)
        {
            BaseCombatEntity enemy = GetFightBackTarget(fsm);
            if (enemy == null || !fsm.HunterState.HasTask) return false;
            return true;
        }

        private static bool NeedsHealing(RoamingBrain.RoamingFSM fsm)
        {
            BaseBrainCustomNpc brain = fsm.Owner != null ? fsm.Owner.brain : null;
            return brain != null && brain.PercentHeal() < RoamingBrain.RoamingFSM.MetabolismBattlePercent && fsm.MetabolismState.HasTask;
        }

        private void OnSpawnedRoamingNPC(RoamingNpc bot)
        {
            if (bot == null) return;
            try
            {
                AttachControllerIfNeeded(bot);
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("OnSpawnedRoamingNPC: {0}", ex);
            }
        }

        private void OnRoamingNPCKilled(RoamingNpc bot)
        {
            if (bot == null) return;
            try
            {
                BuilderController ctrl = bot.gameObject.GetComponent<BuilderController>();
                if (ctrl?.Snapshot != null)
                {
                    SaveSnapshot(ctrl.PresetName, ctrl.Snapshot);
                    if (ctrl.TC != null && !ctrl.TC.IsDestroyed && ctrl.TC.authorizedPlayers != null
                        && ctrl.TC.authorizedPlayers.Remove(bot.userID))
                        ctrl.TC.SendNetworkUpdate();
                    ctrl.SetTurretsAuthorization(bot.userID, false);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("OnRoamingNPCKilled: {0}", ex);
            }
            try
            {
                if (bot.brain?.StateMachine is RoamingBrain.RoamingFSM fsm)
                    UnregisterBuilderStates(fsm);
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("OnRoamingNPCKilled (fsm cleanup): {0}", ex);
            }
            try
            {
                BuilderController ctrl = bot.gameObject.GetComponent<BuilderController>();
                if (ctrl != null)
                {
                    ctrl.CancelPlaceSearch();
                    if (bot.navigator != null) bot.navigator.WalkBuildings = false;
                    UnityEngine.Object.DestroyImmediate(ctrl);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("OnRoamingNPCKilled (controller cleanup): {0}", ex);
            }
        }

        private void OnRoamingNPCPresetRemoved(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (!_snapshots.TryGetValue(name, out List<BuildingSnapshot> list) || list.Count == 0) return;
            for (int i = list.Count - 1; i >= 0; i--)
                PurgeBase(name, list[i]);
        }

        private void PurgeBase(string preset, BuildingSnapshot snap)
        {
            if (snap == null) return;

            if (FindBuilderController(preset, snap) != null)
            {
                DetachFromBase(preset, snap, chooseNewBlueprint: true, destroyEntities: true);
                RestartBuilderPlace(preset, snap);
                return;
            }
            UnwatchBuilding(snap.BuildingID, snap);
            DestroyBaseEntities(snap);

            string fileName = snap.FileName;
            if (_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list)) list.Remove(snap);
            DeleteSnapshotFile(preset, snap.SlotIndex);
            if (!string.IsNullOrEmpty(fileName) && !IsBlueprintInUse(fileName))
                _blueprintCache.Remove(fileName);
        }

        private bool IsBlueprintInUse(string fileName)
        {
            foreach (var pair in _snapshots)
                for (int i = 0; i < pair.Value.Count; i++)
                    if (pair.Value[i].FileName == fileName) return true;
            return false;
        }

        private void InitRoamingBots()
        {
            LoadAllSnapshots();
        }

        private Vector3? GetSleepingBagPosition(BotSetup setup)
        {
            SleepingBag ready = RespawnBag(setup, out BuildingSnapshot target);
            if (ready == null) return null;
            Vector3 at = ready.transform.position;
            NextTick(() => StartBagCooldown(target, at));
            return at + Vector3.up * 0.5f;
        }

        private static void StartBagCooldown(BuildingSnapshot snap, Vector3 at)
        {
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
            {
                if (BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i])) is not SleepingBag bag || bag.IsDestroyed) continue;
                if (Vector3.Distance(bag.transform.position, at) <= ConVar.Server.respawnresetrange)
                    bag.SetUnlockTime(now + bag.EvaluatedSecondsBetweenReuses());
            }
        }

        private SleepingBag RespawnBag(BotSetup setup, out BuildingSnapshot target)
        {
            target = null;
            if (setup == null) return null;
            if (!_setupToPreset.TryGetValue(setup, out string preset))
            {
                preset = FindPresetBySetup(setup);
                if (preset == null) return null;
                _setupToPreset[setup] = preset;
            }
            SetupBuildBot cfg = GetSetupBot(preset);
            if (cfg == null || !cfg.Enable || !cfg.UseSleepingBags) return null;
            LoadAllSnapshots();
            if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list) || list.Count == 0) return null;

            int freeCount = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].IsAttached) continue;
                freeCount++;
                target = list[i];
            }
            return freeCount == 1 ? FindReadyBag(target) : null;
        }

        private static SleepingBag FindReadyBag(BuildingSnapshot snap)
        {
            Vector3 preferred = snap.RespawnPos.ToVector3();
            float now = Time.realtimeSinceStartup;
            SleepingBag first = null;
            for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
            {
                if (BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i])) is not SleepingBag bag || bag.IsDestroyed
                    || bag.unlockTime > now) continue;
                if ((bag.transform.position - preferred).sqrMagnitude <= RespawnBagTolerance * RespawnBagTolerance) return bag;
                if (first == null) first = bag;
            }
            return first;
        }

        private string FindPresetBySetup(BotSetup setup)
        {
            RoamingNPCs.Configuration roaming = RoamingNPCs.instance?.config;
            if (setup == null || roaming == null || _config?.bots == null) return null;
            foreach (var pair in _config.bots)
                if (ReferenceEquals(roaming.GetSetup(pair.Key), setup)) return pair.Key;
            return null;
        }

        private static bool OwnsDoor(BuilderController ctrl, Door door, ulong userID)
        {
            BuildingPrivlidge tc = ctrl.TC;
            if (tc != null && !tc.IsDestroyed && door.buildingID != 0 && door.buildingID == tc.buildingID
                && tc.authorizedPlayers != null && tc.authorizedPlayers.Contains(userID))
                return true;
            return door.OwnerID != 0UL && door.OwnerID == userID;
        }

        private object CanNpcUseDoor(BaseCustomNpc npc, Door door, BaseLock lockEntity, CardReader reader, PressButton button)
        {
            if (npc == null || door == null) return null;
            BuilderController ctrl = npc.gameObject.GetComponent<BuilderController>();
            if (ctrl == null) return null;
            if (OwnsDoor(ctrl, door, npc.userID)) return true;
            return null;
        }

        private object OnNpcOpeningDoor(BaseCustomNpc npc, Door door, BaseLock lockEntity, CardReader reader, PressButton button)
        {
            if (npc == null || door == null || door.IsDestroyed) return null;
            BuilderController ctrl = npc.gameObject.GetComponent<BuilderController>();
            if (ctrl == null) return null;
            if (!OwnsDoor(ctrl, door, npc.userID)) return null;
            if (!door.IsOpen())
            {
                door.SetOpen(true);
                TrackBaseDoorOpening(door);
                if (door.GetComponentInChildren<TriggerLadder>(true) != null)
                    BuildingNavigation.NoteBlockChange(door.buildingID);
            }
            return true;
        }

        private void OnDoorOpened(Door door, BasePlayer player) => TrackBaseDoorOpening(door);

        private void OnDoorClosed(Door door, BasePlayer player)
        {
            if (door?.net != null) _openBaseDoors.Remove(door.net.ID.Value);
        }

        private void TrackBaseDoorOpening(Door door)
        {
            if (door == null || door.IsDestroyed || door.net == null) return;
            ulong id = door.net.ID.Value;
            if (!_entityToPreset.TryGetValue(id, out string preset)
                || !_snapshots.TryGetValue(preset, out var snapshots)
                || FindSnapshotByEntity(snapshots, id) == null) return;
            SetupBuildBot setup = GetSetupBot(preset);
            if (setup == null || !setup.Enable) return;
            float delay = setup.DoorAutoCloseSeconds;
            if (delay <= 0f) return;
            float now = Time.realtimeSinceStartup;
            _openBaseDoors[id] = new DoorCloseState { Door = door, Preset = preset, NextCheckAt = now + delay };
        }

        private void TickBaseMaintenance()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var pair in _snapshots)
            {
                SetupBuildBot setup = GetSetupBot(pair.Key);
                bool closeDoors = setup != null && setup.Enable && setup.DoorAutoCloseSeconds > 0f;
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    BuildingSnapshot snap = pair.Value[i];
                    if (snap.SavePending && now >= snap.NextSaveTime) SaveSnapshot(pair.Key, snap);
                    if (!closeDoors) continue;
                    for (int j = 0; j < snap.PlacedEntityIDs.Count; j++)
                    {
                        ulong id = snap.PlacedEntityIDs[j];
                        if (BaseNetworkable.serverEntities.Find(new NetworkableId(id)) is not Door door || door.IsDestroyed) continue;
                        if (!door.IsOpen()) _openBaseDoors.Remove(id);
                        else if (!_openBaseDoors.ContainsKey(id)) TrackBaseDoorOpening(door);
                    }
                }
            }

            _doorCloseKeys.Clear();
            _doorCloseKeys.AddRange(_openBaseDoors.Keys);
            for (int i = 0; i < _doorCloseKeys.Count; i++)
            {
                ulong id = _doorCloseKeys[i];
                if (!_openBaseDoors.TryGetValue(id, out DoorCloseState state)) continue;
                Door door = state.Door;
                if (door == null || door.IsDestroyed || !door.IsOpen() || !_entityToPreset.ContainsKey(id)
                    || (GetSetupBot(state.Preset)?.DoorAutoCloseSeconds ?? 0f) <= 0f)
                {
                    _openBaseDoors.Remove(id);
                    continue;
                }
                if (now < state.NextCheckAt) continue;
                if (IsDoorwayOccupied(door))
                {
                    state.NextCheckAt = now + 1f;
                    continue;
                }
                door.SetOpen(false);
                if (door.GetComponentInChildren<TriggerLadder>(true) != null)
                    BuildingNavigation.NoteBlockChange(door.buildingID);
                _openBaseDoors.Remove(id);
            }
            _doorCloseKeys.Clear();
        }

        private static readonly int DoorwayOccupantMask = LayerMask.GetMask("Player (Server)", "AI");

        private static bool IsDoorwayOccupied(Door door)
        {
            Bounds opening = door.WorldSpaceBounds().ToBounds();
            var nearby = Pool.Get<List<BasePlayer>>();
            try
            {
                Vis.Entities(opening.center, opening.extents.magnitude + 2f, nearby, DoorwayOccupantMask);
                for (int i = 0; i < nearby.Count; i++)
                {
                    BasePlayer player = nearby[i];
                    if (player == null || player.IsDestroyed || !player.IsAlive()) continue;
                    Vector3 offset = player.transform.position - opening.center;
                    if (offset.x * offset.x + offset.z * offset.z > 1.5f * 1.5f) continue;
                    Bounds body = player.WorldSpaceBounds().ToBounds();
                    if (body.max.y >= opening.min.y && body.min.y <= opening.max.y) return true;
                }
                return false;
            }
            finally
            {
                Pool.FreeUnmanaged(ref nearby);
            }
        }

        private static BuildingSnapshot FindSnapshotByEntity(List<BuildingSnapshot> list, ulong netID)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i].PlacedEntityIDs.Contains(netID)) return list[i];
            return null;
        }

        private const float RespawnBagTolerance = 0.1f;

        private static void RefreshRespawnPos(BuildingSnapshot snap)
        {
            Vector3 current = snap.RespawnPos.ToVector3();
            SleepingBag first = null;
            for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
            {
                if (BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i])) is not SleepingBag bag || bag.IsDestroyed) continue;
                if (current != Vector3.zero && (bag.transform.position - current).sqrMagnitude <= RespawnBagTolerance * RespawnBagTolerance)
                    return;
                if (first == null) first = bag;
            }
            snap.RespawnPos = first != null ? SerializableVector3.FromVector3(first.transform.position) : default;
        }

        private static bool IsPresetServed(string preset) => GetSetupBot(preset)?.Enable == true;

        private List<string> ServedPresets()
        {
            List<string> served = new List<string>();
            foreach (KeyValuePair<string, SetupBuildBot> pair in _config.bots)
                if (pair.Value?.Enable == true) served.Add(pair.Key);
            return served;
        }

        private static void AnnounceBase(RoamingNpc bot, BuildingPrivlidge tc)
        {
            if (bot != null && tc != null && !tc.IsDestroyed) Interface.CallHook("OnRNPCBaseCreated", bot, tc);
        }

        private void OnEntityKill(BaseEntity entity)
        {
            if (entity == null) return;
            ulong netID = entity.net?.ID.Value ?? 0;
            if (netID == 0) return;

            if (!_entityToPreset.TryGetValue(netID, out string preset)) return;
            _entityToPreset.Remove(netID);
            _openBaseDoors.Remove(netID);
            if (!IsPresetServed(preset)) return;
            if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list)) return;
            BuildingSnapshot snap = FindSnapshotByEntity(list, netID);
            if (snap == null) return;
            snap.PlacedEntityIDs.Remove(netID);
            bool hasStep = snap.PlacedEntitySteps.TryGetValue(netID, out int step);
            snap.PlacedEntitySteps.Remove(netID);

            bool tcDestroyed = entity is BuildingPrivlidge;
            bool willDetach = tcDestroyed || (snap.IsCompleted && snap.PlacedEntityIDs.Count == 0);
            if (tcDestroyed) DropGriefProtection(snap.BuildingID);
            if (willDetach)
            {
                DetachFromBase(preset, snap, chooseNewBlueprint: true);
                RestartBuilderPlace(preset, snap);
            }
            else
            {
                if (hasStep)
                {
                    snap.QueueDestroyedStep(netID, step);
                }
                if (entity is SleepingBag)
                {
                    RefreshRespawnPos(snap);
                }
            }
            snap.SavePending = true;
        }

        private static void DropGriefProtection(uint buildingID)
        {
            var ents = BuildingManager.server.GetBuilding(buildingID)?.decayEntities;
            if (ents == null) return;
            for (int i = 0; i < ents.Count; i++)
                ents[i].ResetUpkeepTime();
        }

        internal void DetachFromBase(string preset, BuildingSnapshot snap, bool chooseNewBlueprint = false, bool destroyEntities = false)
        {
            if (snap == null) return;
            BuilderController ctrl = FindBuilderController(preset, snap);
            if (!destroyEntities && ctrl?.Bot != null && ctrl.IsOnPlace(ctrl.Bot.transform.position)) ctrl.HoldLeftBuilding(snap.BuildingID);
            else UnwatchBuilding(snap.BuildingID, snap);
            for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
            {
                _entityToPreset.Remove(snap.PlacedEntityIDs[i]);
                _openBaseDoors.Remove(snap.PlacedEntityIDs[i]);
            }
            if (destroyEntities) DestroyBaseEntities(snap);
            Vector3 lostPlace = destroyEntities ? Vector3.zero : snap.StartPos.ToVector3();
            snap.PlacedEntityIDs.Clear();
            snap.ClearRestoreData();
            snap.Progress = 0;
            snap.BuildingID = 0;
            snap.IsCompleted = false;
            snap.StartPos = default;
            snap.StartRot = default;
            snap.RespawnPos = default;
            if (ctrl != null) ctrl.LostPlace = lostPlace;
            ctrl?.ResetBaseSearch();
            if (chooseNewBlueprint)
            {
                string oldKey = snap.FileName;
                string newKey = PickBlueprintFile(GetSetupBot(preset)?.Building);
                if (newKey != null)
                {
                    snap.FileName = newKey;
                    if (ctrl != null) ctrl.Blueprint = LoadBlueprint(newKey);
                }
                else
                {
                    Debug.LogWarning<RNPCsBuildersAddon>("[Build] Base lost, keeping previous blueprint: preset={0} slot={1} key={2} new={3}",
                        preset, snap.SlotIndex, oldKey, newKey ?? "-");
                }
            }
            snap.SavePending = true;
        }

        private void RestartBuilderPlace(string preset, BuildingSnapshot snap)
        {
            BuilderController ctrl = FindBuilderController(preset, snap);
            if (ctrl == null) return;
            ctrl.TC = null;
            ctrl.PlaceStatus = BuildPlaceStatus.NeedRevalidation;
            ctrl.StartPlaceSearch();
        }

        private static BuilderController FindBuilderController(string preset, BuildingSnapshot snap)
        {
            var spawned = RoamingNPCs.instance?.SpawnedBots;
            if (spawned == null) return null;
            foreach (var pair in spawned)
            {
                if (pair.Value == null || !pair.Value.IsAlive() || pair.Value.SetupName != preset) continue;
                BuilderController ctrl = pair.Value.gameObject?.GetComponent<BuilderController>();
                if (ctrl != null && ReferenceEquals(ctrl.Snapshot, snap)) return ctrl;
            }
            return null;
        }

        private object OnEntityTakeDamage(BaseCombatEntity target, HitInfo info)
        {
            if (target == null || info == null) return null;
            if (IsOwnBaseHarm(target, info.Initiator)) return true;
            if (info.InitiatorPlayer == null) return null;
            ulong netID = target.net?.ID.Value ?? 0;
            if (netID == 0) return null;

            if (!_entityToPreset.TryGetValue(netID, out string preset) || !IsPresetServed(preset)) return null;
            if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list)) return null;
            BuildingSnapshot snap = FindSnapshotByEntity(list, netID);
            if (snap == null) return null;
            BasePlayer attacker = info.InitiatorPlayer;
            BuilderController ctrl = FindBuilderController(preset, snap);
            if (attacker.userID == snap.OwnerID || (ctrl?.Bot != null && attacker.userID == ctrl.Bot.userID)) return null;

            snap.LastDamageTime = Time.realtimeSinceStartup;
            snap.LastAttacker = attacker;
            ctrl?.NotifyDamage(attacker);
            return null;
        }

        private object CanEntityTakeDamage(BaseCombatEntity target, HitInfo info)
        {
            if (target == null || info == null || _config?.General?.TruePVESupport != true) return null;
            ulong netID = target.net?.ID.Value ?? 0;
            if (!_entityToPreset.ContainsKey(netID) && !IsBuilderOwner(target.OwnerID)) return null;
            BasePlayer attacker = info.InitiatorPlayer ?? info.Initiator?.creatorEntity as BasePlayer;
            return attacker != null && attacker.userID.IsSteamId() ? (object)true : null;
        }

        private bool IsBuilderOwner(ulong owner)
        {
            if (owner == 0UL || owner.IsSteamId()) return false;
            foreach (List<BuildingSnapshot> list in _snapshots.Values)
            {
                for (int i = 0; i < list.Count; i++)
                    if (list[i].OwnerID == owner) return true;
            }
            return false;
        }

        private bool IsOwnBaseHarm(BaseCombatEntity target, BaseEntity initiator)
        {
            if (initiator == null || initiator is BasePlayer || !(target is BasePlayer)) return false;
            ulong id = initiator.net?.ID.Value ?? 0;
            if (id == 0 || !_entityToPreset.TryGetValue(id, out string preset)) return false;
            BuilderController ctrl = target.GetComponent<BuilderController>();
            if (ctrl == null || !_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list)) return false;
            BuildingSnapshot snap = FindSnapshotByEntity(list, id);
            return snap != null && ReferenceEquals(FindBuilderController(preset, snap), ctrl);
        }

        [HookMethod("GetPersonality")]
        public object GetPersonality(RoamingNpc bot)
        {
            if (bot == null) return null;
            BuilderController ctrl = bot.gameObject?.GetComponent<BuilderController>();
            if (ctrl == null) return null;
            if (ctrl.Setup?.EnableAggressiveMode == true && ctrl.IsUnderRaid)
                return FSM.IAttackState.PersonalityBot.Aggressive;
            return null;
        }

        [HookMethod("OnBotLootToHome")]
        public object OnBotLootToHome(RoamingNpc bot, bool request)
        {
            if (bot == null || !(bot.brain?.StateMachine is RoamingBrain.RoamingFSM fsm) || !_fsmStates.TryGetValue(fsm, out BuilderStates states)
                || states.Store == null || !states.Store.CanStoreAtHome()) return null;
            if (request) states.Store.RequestStore();
            return true;
        }

        [HookMethod("IsRNPCBuilder")]
        public object IsRNPCBuilder(RoamingNpc bot) => bot != null && bot.GetComponent<BuilderController>() != null ? (object)true : null;

        [HookMethod("GetRNPCBuildArea")]
        public object GetRNPCBuildArea(RoamingNpc bot)
        {
            BuilderController ctrl = bot != null ? bot.GetComponent<BuilderController>() : null;
            if (ctrl == null || ctrl.PlaceStatus != BuildPlaceStatus.Found || ctrl.Blueprint == null) return null;
            Bounds local = ctrl.Blueprint.LocalBounds;
            Vector3 center = ctrl.PlaceWorldPos + ctrl.PlaceRotation * local.center;
            return new Vector4(center.x, center.y, center.z, new Vector2(local.extents.x, local.extents.z).magnitude);
        }

        [HookMethod("GetRNPCBase")]
        public object GetRNPCBase(RoamingNpc bot)
        {
            BuildingPrivlidge tc = bot != null ? bot.GetComponent<BuilderController>()?.TC : null;
            return tc != null && !tc.IsDestroyed ? tc : null;
        }

        private bool TryBaseOf(BuildingPrivlidge tc, out string preset, out BuildingSnapshot snap)
        {
            snap = null;
            preset = null;
            ulong id = tc != null && tc.net != null ? tc.net.ID.Value : 0UL;
            if (id == 0UL || !_entityToPreset.TryGetValue(id, out preset) || !_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list)) return false;
            snap = FindSnapshotByEntity(list, id);
            return snap != null;
        }

        [HookMethod("GetRNPCBaseInfo")]
        public object GetRNPCBaseInfo(BuildingPrivlidge tc)
        {
            if (!TryBaseOf(tc, out string preset, out BuildingSnapshot snap)) return null;
            Blueprint bp = FindBuilderController(preset, snap)?.Blueprint ?? LoadBlueprint(snap.FileName);
            return new Dictionary<string, object>
            {
                ["preset"] = preset,
                ["slot"] = snap.SlotIndex,
                ["file"] = snap.FileName ?? "",
                ["steps"] = bp?.Entities.Count ?? 0,
                ["progress"] = snap.Progress,
                ["done"] = snap.IsCompleted,
                ["missing"] = snap.MissingSteps.Count,
                ["damageAgo"] = float.IsNegativeInfinity(snap.LastDamageTime) ? -1f : Time.realtimeSinceStartup - snap.LastDamageTime,
                ["attacker"] = snap.LastAttacker != null ? snap.LastAttacker.displayName : "",
            };
        }

        [HookMethod("RemoveRNPCBase")]
        public object RemoveRNPCBase(BuildingPrivlidge tc)
        {
            if (!TryBaseOf(tc, out string preset, out BuildingSnapshot snap)) return null;
            DemolishSlot(preset, snap);
            return true;
        }

        [HookMethod("HasRNPCBagSpawn")]
        public object HasRNPCBagSpawn(BotSetup setup) => RespawnBag(setup, out _) != null ? (object)true : null;

        [HookMethod("TakeRNPCBaseBag")]
        public object TakeRNPCBaseBag(BuildingPrivlidge tc)
        {
            if (!TryBaseOf(tc, out string preset, out BuildingSnapshot snap)) return null;
            SetupBuildBot cfg = GetSetupBot(preset);
            if (cfg == null || !cfg.Enable || !cfg.UseSleepingBags) return null;
            SleepingBag ready = FindReadyBag(snap);
            if (ready == null) return null;
            Vector3 at = ready.transform.position;
            StartBagCooldown(snap, at);
            return at + Vector3.up * 0.5f;
        }

        private object OnRoamingNPCCommand(IPlayer iPlayer, string command, string[] args)
        {
            if (command != "build") return null;
            CmdBuild(iPlayer, args);
            return true;
        }

        private void OnRoamingNPCCommandHelp(IPlayer iPlayer, List<string> lines) => lines.Add(RU
            ? "build - базы строителей: list | remove | draw"
            : "build - builder bases: list | remove | draw");

        #endregion

        #region Commands

        private void CmdBuild(IPlayer iPlayer, string[] args)
        {
            if (args.Length == 0)
            {
                iPlayer.Reply(RU
                    ? "Команды: /rnpc build list | remove <preset> [slot] | draw"
                    : "Commands: /rnpc build list | remove <preset> [slot] | draw");
                return;
            }
            switch (args[0].ToLower())
            {
                case "list":
                    ListBases(iPlayer);
                    break;
                case "remove":
                    RemoveBase(iPlayer, args);
                    break;
                case "draw":
                    ToggleDraw(iPlayer);
                    break;
                default:
                    iPlayer.Reply(RU
                        ? "Неизвестная подкоманда. Доступно: list | remove <preset> [slot] | draw"
                        : "Unknown subcommand. Available: list | remove <preset> [slot] | draw");
                    break;
            }
        }

        private void ListBases(IPlayer iPlayer)
        {
            bool any = false;
            foreach (var pair in _snapshots)
            {
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    BuildingSnapshot s = pair.Value[i];
                    any = true;
                    iPlayer.Reply($"{pair.Key}[{s.SlotIndex}]: file='{s.FileName}', id={s.BuildingID}, progress={s.Progress}, done={s.IsCompleted}, missing={s.MissingSteps.Count}, pos={s.StartPos.ToVector3()}");
                }
            }
            if (!any) iPlayer.Reply(RU ? "Активных баз нет." : "No active bases.");
        }

        private void RemoveBase(IPlayer iPlayer, string[] args)
        {
            if (args.Length < 2)
            {
                iPlayer.Reply(RU ? "Использование: /rnpc build remove <preset> [slot]" : "Usage: /rnpc build remove <preset> [slot]");
                return;
            }
            string preset = args[1];
            if (args.Length >= 3)
            {
                if (TryResolveBase(iPlayer, preset, args[2], out BuildingSnapshot target)) RemoveSlotBase(iPlayer, preset, target);
                return;
            }

            if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list) || list.Count == 0)
            {
                iPlayer.Reply(string.Format(lang.GetMessage("BotNotFound", this, iPlayer.Id), preset));
                return;
            }
            for (int i = 0; i < list.Count; i++)
                RemoveSlotBase(iPlayer, preset, list[i]);
        }

        private void RemoveSlotBase(IPlayer iPlayer, string preset, BuildingSnapshot snap)
        {
            bool searching = DemolishSlot(preset, snap);
            iPlayer.Reply(string.Format(lang.GetMessage(searching ? "BaseRemovedBotSearching" : "BaseRemovedNoBot", this, iPlayer.Id),
                $"{preset}[{snap.SlotIndex}]"));
        }

        private bool DemolishSlot(string preset, BuildingSnapshot snap)
        {
            DetachFromBase(preset, snap, chooseNewBlueprint: true, destroyEntities: true);
            RestartBuilderPlace(preset, snap);
            return FindBuilderController(preset, snap) != null;
        }

        private bool TryResolveBase(IPlayer iPlayer, string preset, string slotArg, out BuildingSnapshot snap)
        {
            snap = null;
            if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list) || list.Count == 0)
            {
                iPlayer.Reply(string.Format(lang.GetMessage("BotNotFound", this, iPlayer.Id), preset));
                return false;
            }
            if (!int.TryParse(slotArg, NumberStyles.None, CultureInfo.InvariantCulture, out int slot))
            {
                iPlayer.Reply(RU ? $"Неверный номер слота '{slotArg}': нужно целое число от 0 (номера слотов - в /rnpc build list)."
                                 : $"Invalid slot number '{slotArg}': expected a whole number from 0 (slot numbers are in /rnpc build list).");
                return false;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].SlotIndex != slot) continue;
                snap = list[i];
                return true;
            }
            iPlayer.Reply(string.Format(lang.GetMessage("BotNotFound", this, iPlayer.Id), $"{preset}[{slot}]"));
            return false;
        }

        #endregion

        #region Debug

        private const float DrawInterval = 0.2f;

        private readonly HashSet<ulong> _drawSessions = new HashSet<ulong>();

        private Timer _drawTimer;

        private void ToggleDraw(IPlayer iPlayer)
        {
            if (iPlayer.Object is not BasePlayer player)
            {
                iPlayer.Reply(RU ? "Визуализация доступна только игроку в игре." : "Visualization is available only to an in-game player.");
                return;
            }

            if (_drawSessions.Remove(player.userID))
            {
                Debug.DrawClear(player);
                iPlayer.Reply(RU ? "Визуализация выключена." : "Visualization disabled.");
                return;
            }

            _drawSessions.Add(player.userID);
            iPlayer.Reply(RU ? "Визуализация включена." : "Visualization enabled.");
            EnsureDrawTimer();
        }

        private void EnsureDrawTimer()
        {
            if (_drawTimer != null && !_drawTimer.Destroyed) return;
            _drawTimer = timer.Repeat(DrawInterval, 0, DrawTick);
        }

        private void DrawTick()
        {
            if (_drawSessions.Count == 0)
            {
                _drawTimer?.Destroy();
                _drawTimer = null;
                return;
            }

            var spawned = RoamingNPCs.instance?.SpawnedBots;
            if (spawned == null) return;

            foreach (ulong userID in _drawSessions)
            {
                BasePlayer admin = BasePlayer.FindByID(userID);
                if (admin == null || !admin.IsConnected) continue;
                DrawForAdmin(admin, spawned);
            }
        }

        private void DrawForAdmin(BasePlayer admin, IReadOnlyDictionary<ulong, RoamingNpc> spawned)
        {
            foreach (var pair in spawned)
            {
                RoamingNpc bot = pair.Value;
                if (bot == null || !bot.IsAlive()) continue;
                BuilderController ctrl = bot.gameObject?.GetComponent<BuilderController>();
                if (ctrl == null) continue;
                DrawBot(admin, bot, ctrl);
            }
        }

        private void DrawBot(BasePlayer admin, RoamingNpc bot, BuilderController ctrl)
        {
            BuildingSnapshot snap = ctrl.Snapshot;
            Blueprint bp = ctrl.Blueprint;
            if (snap == null || bp == null) return;

            float dur = DrawInterval * 1.5f;
            string who = $"{bot.displayName} [{bot.SetupName}]";
            Vector3 botTop = bot.transform.position + Vector3.up * 1.8f;

            switch (ctrl.PlaceStatus)
            {
                case BuildPlaceStatus.Searching:
                {
                    Vector3 center = ctrl.TestPosition + ctrl.TestRotation * bp.LocalBounds.center;
                    Debug.DrawBox(admin, dur, Color.yellow, center, bp.LocalBounds.size, ctrl.TestRotation.eulerAngles, 0f, true);
                    Debug.DrawText(admin, dur, Color.yellow, center + Vector3.up * (bp.LocalBounds.extents.y + 0.4f),
                        $"{who} searching: {bp.LocalBounds.size.x:F1}x{bp.LocalBounds.size.z:F1}x{bp.LocalBounds.size.y:F1}");
                    Debug.DrawLine(admin, dur, Color.yellow, botTop, center);
                    break;
                }
                case BuildPlaceStatus.Found:
                {
                    Vector3 center = ctrl.PlaceWorldPos + ctrl.PlaceRotation * bp.LocalBounds.center;
                    Debug.DrawBox(admin, dur, Color.green, center, bp.LocalBounds.size, ctrl.PlaceRotation.eulerAngles, 0f, true);
                    Debug.DrawText(admin, dur, Color.green, center + Vector3.up * (bp.LocalBounds.extents.y + 0.4f),
                        $"{who} base: {bp.LocalBounds.size.x:F1}x{bp.LocalBounds.size.z:F1}x{bp.LocalBounds.size.y:F1}");
                    Debug.DrawLine(admin, dur, Color.green, botTop, center);
                    break;
                }
                case BuildPlaceStatus.NeedRevalidation:
                {
                    Vector3 center = ctrl.PlaceWorldPos + ctrl.PlaceRotation * bp.LocalBounds.center;
                    Debug.DrawBox(admin, dur, Color.red, center, bp.LocalBounds.size, ctrl.PlaceRotation.eulerAngles, 0f, true);
                    Debug.DrawText(admin, dur, Color.red, center + Vector3.up * (bp.LocalBounds.extents.y + 0.4f),
                        $"{who}: obstacle - searching for a new place");
                    Debug.DrawLine(admin, dur, Color.red, botTop, center);
                    break;
                }
                case BuildPlaceStatus.NoPlaceAvailable:
                    Debug.DrawText(admin, dur, Color.red, bot.transform.position + Vector3.up * 2.6f,
                        "No place available");
                    break;
            }

            if (ctrl.PlaceStatus == BuildPlaceStatus.Found)
            {
                if (snap.Progress < bp.Entities.Count)
                {
                    BlueprintEntity nextEnt = bp.Entities[snap.Progress];
                    Vector3 nextPos = Blueprint.StepWorldPos(nextEnt, ctrl.PlaceWorldPos, ctrl.PlaceRotation);
                    Debug.DrawSphere(admin, dur, Color.green, nextPos, 0.3f);
                    Debug.DrawText(admin, dur, Color.green, nextPos + Vector3.up * 0.4f,
                        $"#{snap.Progress}: {PrefabShortName(nextEnt.PrefabName)}");
                }

                float threshold = ctrl.Setup?.Repair?.RepairTriggerPercent ?? 0.75f;
                for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
                {
                    BaseNetworkable net = BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i]));
                    if (net == null) continue;
                    Debug.DrawSphere(admin, dur, Color.cyan, net.transform.position, 0.1f);
                    if (net is BaseCombatEntity bce && !bce.IsDestroyed)
                    {
                        float max = bce.MaxHealth();
                        if (max > 0f && bce.Health() / max < threshold)
                            Debug.DrawSphere(admin, dur, Color.red, bce.transform.position, 0.3f);
                    }
                }
            }

            string stateName = bot.brain?.StateMachine?.CurrentStateName ?? "?";
            string toBase = ctrl.PlaceStatus == BuildPlaceStatus.Found
                ? $" - base {Vector3Ex.Distance2D(bot.transform.position, ctrl.PlaceWorldPos):0} m"
                : string.Empty;
            Debug.DrawText(admin, dur, Color.white, bot.transform.position + Vector3.up * 2.2f,
                $"{who} {stateName}{toBase}");

        }

        #endregion

        #region Static Methods

        public static SetupBuildBot GetSetupBot(string presetName)
        {
            if (_instance?._config?.bots == null || string.IsNullOrEmpty(presetName)) return null;
            return _instance._config.bots.TryGetValue(presetName, out SetupBuildBot setup) ? setup : null;
        }

        internal static string PrefabShortName(string prefab)
        {
            int slash = prefab.LastIndexOf('/');
            string name = prefab.Substring(slash + 1);
            return name.EndsWith(".prefab") ? name.Substring(0, name.Length - 7) : name;
        }

        internal static bool PrefabMatches(string key, string prefab)
        {
            return key == prefab
                || key == PrefabShortName(prefab);
        }

        public static Vector3 ParseVec3(Dictionary<string, string> dict)
        {
            if (dict == null) return Vector3.zero;
            return new Vector3(
                ParseFloat(dict.TryGetValue("x", out string x) ? x : "0"),
                ParseFloat(dict.TryGetValue("y", out string y) ? y : "0"),
                ParseFloat(dict.TryGetValue("z", out string z) ? z : "0"));
        }

        public static float ParseFloat(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }

        public static bool IsBlackListed(List<string> blackList, ItemDefinition def)
        {
            if (blackList == null || blackList.Count == 0 || def == null) return false;
            for (int i = 0; i < blackList.Count; i++)
            {
                string s = blackList[i];
                if (string.IsNullOrEmpty(s)) continue;
                if (s == def.shortname) return true;
                if (int.TryParse(s, out int id) && id == def.itemid) return true;
            }
            return false;
        }

        public static ItemDefinition FindBlackListed(List<ItemAmount> cost, List<string> blackList)
        {
            if (cost == null || blackList == null || blackList.Count == 0) return null;
            for (int i = 0; i < cost.Count; i++)
            {
                ItemAmount ia = cost[i];
                if (ia?.itemDef != null && IsBlackListed(blackList, ia.itemDef)) return ia.itemDef;
            }
            return null;
        }

        public static bool TryResolveBuildGrade(BlueprintEntity be, SetupBuilding building, out BuildingGrade.Enum grade, out List<ItemAmount> cost)
        {
            cost = be.Cost;
            if (!be.IsBuildingBlock)
            {
                grade = BuildingGrade.Enum.None;
                return true;
            }
            grade = (BuildingGrade.Enum)be.Grade.Value;
            List<string> blackList = building?.BlackListItemsForBuilding;
            List<ItemAmount>[] costs = be.GradeCosts;
            if (building == null || !building.UseResources || costs == null || be.Cost == null
                || FindBlackListed(be.Cost, blackList) == null) return true;
            for (int g = be.Grade.Value - 1; g >= 0; g--)
            {
                List<ItemAmount> lower = costs[g];
                if (lower == null || FindBlackListed(lower, blackList) != null) continue;
                grade = (BuildingGrade.Enum)g;
                cost = lower;
                return true;
            }
            return false;
        }

        private const string FoundationPrefab = "assets/prefabs/building core/foundation/foundation.prefab";

        private void WarnBuildingBlacklist()
        {
            if (_config?.bots == null) return;
            uint prefabID = StringPool.Get(FoundationPrefab);
            Construction construction = prefabID != 0 ? PrefabAttribute.server.Find<Construction>(prefabID) : null;
            List<ItemAmount> twigsCost = construction?.defaultGrade?.gradeBase?.baseCost;
            if (twigsCost == null) return;
            foreach (var pair in _config.bots)
            {
                SetupBuildBot setup = pair.Value;
                if (setup == null || !setup.Enable || setup.Building == null || !setup.Building.UseResources) continue;
                ItemDefinition forbidden = FindBlackListed(twigsCost, setup.Building.BlackListItemsForBuilding);
                if (forbidden == null) continue;
                Debug.LogWarning<RNPCsBuildersAddon>("[Config] Building blacklist of preset {0} forbids the twigs resource {1}: blocks whose blueprint grade and every lower grade cost a blacklisted resource are skipped",
                    pair.Key, forbidden.shortname);
            }
        }

        private const float ContainerScanRadius = 30f;

        private static readonly int ResourceContainerMask = LayerMask.GetMask("Deployed");

        public static bool TryConsumeResources(RoamingNpc bot, List<ItemAmount> cost, List<string> blackList, Vector3 containerScanCenter, SetupStorage storage = null)
        {
            if (cost == null || cost.Count == 0) return true;
            if (bot?.inventory == null) return false;

            List<StorageContainer> nearby = FindResourceContainers(bot, containerScanCenter, storage);
            bool ok = TryBuildRequirement(cost, blackList, out Dictionary<int, ItemAmount> required)
                && HasResources(bot, required, nearby);

            if (ok)
            {
                List<ItemAmount> consumed = new List<ItemAmount>(required.Count);
                foreach (var pair in required)
                {
                    int needed = (int)pair.Value.amount;
                    int taken = bot.inventory.Take(null, pair.Key, needed);
                    int remaining = needed - taken;
                    if (remaining > 0 && nearby != null)
                    {
                        for (int n = 0; n < nearby.Count && remaining > 0; n++)
                            remaining -= TakeFromContainer(nearby[n]?.inventory, pair.Key, remaining);
                    }
                    taken = needed - remaining;
                    if (taken > 0) consumed.Add(new ItemAmount(pair.Value.itemDef, taken));
                    if (remaining > 0)
                    {
                        Debug.LogWarning<RNPCsBuildersAddon>("[Resources] Incomplete consumption: item={0} needed={1} taken={2} - refunding operation",
                            pair.Value.itemDef.shortname, needed, taken);
                        RefundResources(bot, consumed);
                        ok = false;
                        break;
                    }
                }
            }

            if (nearby != null) Pool.FreeUnmanaged(ref nearby);
            return ok;
        }

        public static bool CanAffordResources(RoamingNpc bot, List<ItemAmount> cost, List<string> blackList, Vector3 containerScanCenter, SetupStorage storage = null)
        {
            if (cost == null || cost.Count == 0) return true;
            if (bot?.inventory == null) return false;
            if (!TryBuildRequirement(cost, blackList, out Dictionary<int, ItemAmount> required)) return false;

            List<StorageContainer> nearby = FindResourceContainers(bot, containerScanCenter, storage);
            bool ok = HasResources(bot, required, nearby);
            if (nearby != null) Pool.FreeUnmanaged(ref nearby);
            return ok;
        }

        private static bool TryBuildRequirement(List<ItemAmount> cost, List<string> blackList, out Dictionary<int, ItemAmount> required)
        {
            required = new Dictionary<int, ItemAmount>();
            for (int i = 0; i < cost.Count; i++)
            {
                ItemAmount ia = cost[i];
                if (ia?.itemDef == null) continue;
                if (IsBlackListed(blackList, ia.itemDef)) return false;
                int needed = Mathf.CeilToInt(ia.amount);
                if (needed <= 0) continue;
                if (required.TryGetValue(ia.itemDef.itemid, out ItemAmount total)) total.amount += needed;
                else required.Add(ia.itemDef.itemid, new ItemAmount(ia.itemDef, needed));
            }

            return true;
        }

        private static bool HasResources(RoamingNpc bot, Dictionary<int, ItemAmount> required, List<StorageContainer> nearby)
        {
            foreach (var pair in required)
            {
                int have = bot.inventory.GetAmount(pair.Key, false);
                if (nearby != null)
                {
                    for (int n = 0; n < nearby.Count; n++)
                    {
                        ItemContainer inv = nearby[n]?.inventory;
                        if (inv != null) have += inv.GetAmount(pair.Key, false);
                    }
                }
                if (have < pair.Value.amount) return false;
            }
            return true;
        }

        private static List<StorageContainer> FindResourceContainers(RoamingNpc bot, Vector3 containerScanCenter, SetupStorage storage)
        {
            List<StorageContainer> nearby = null;
            if (storage?.prefabContainers != null && storage.prefabContainers.Count > 0)
            {
                nearby = Pool.Get<List<StorageContainer>>();
                Vis.Entities(containerScanCenter, ContainerScanRadius, nearby, ResourceContainerMask, QueryTriggerInteraction.Ignore);
                for (int i = nearby.Count - 1; i >= 0; i--)
                {
                    StorageContainer c = nearby[i];
                    if (c == null || c.IsDestroyed || c.OwnerID != bot.userID || !storage.CanUseContainer(c))
                        nearby.RemoveAt(i);
                }
            }

            return nearby;
        }

        public static void RefundResources(RoamingNpc bot, List<ItemAmount> cost)
        {
            if (bot == null || cost == null) return;
            for (int i = 0; i < cost.Count; i++)
            {
                ItemAmount ia = cost[i];
                if (ia?.itemDef == null) continue;
                int remaining = Mathf.CeilToInt(ia.amount);
                while (remaining > 0)
                {
                    int amount = Mathf.Min(remaining, Mathf.Max(1, ia.itemDef.stackable));
                    Item item = ItemManager.CreateByName(ia.itemDef.shortname, amount);
                    if (item == null)
                    {
                        Debug.LogWarning<RNPCsBuildersAddon>("[Resources] Failed to refund: item={0} amount={1}", ia.itemDef.shortname, remaining);
                        break;
                    }
                    remaining -= amount;
                    if (bot.inventory?.containerMain != null && item.MoveToContainer(bot.inventory.containerMain)) continue;
                    if (bot.inventory?.containerBelt != null && item.MoveToContainer(bot.inventory.containerBelt)) continue;
                    if (bot.inventory?.containerWear != null && item.MoveToContainer(bot.inventory.containerWear)) continue;
                    item.Remove();
                }
            }
        }

        private static int TakeFromContainer(ItemContainer container, int itemid, int amount)
        {
            if (container?.itemList == null || amount <= 0) return 0;
            int taken = 0;
            for (int i = container.itemList.Count - 1; i >= 0 && taken < amount; i--)
            {
                Item item = container.itemList[i];
                if (item == null || item.info?.itemid != itemid) continue;
                int take = Mathf.Min(item.amount, amount - taken);
                item.UseItem(take);
                taken += take;
            }
            return taken;
        }

        #endregion

        #region Methods

        private void AttachControllerIfNeeded(RoamingNpc bot)
        {
            string preset = bot?.SetupName;
            if (string.IsNullOrEmpty(preset)) return;

            SetupBuildBot setup = GetSetupBot(preset);
            if (setup == null || !setup.Enable) return;
            if (Interface.CallHook("CanRNPCBuild", bot, ServedPresets()) is false) return;

            if (bot.ConfigNPC != null) _setupToPreset[bot.ConfigNPC] = preset;

            if (bot.gameObject.GetComponent<BuilderController>() != null) return;

            LoadAllSnapshots();

            if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list))
            {
                list = new List<BuildingSnapshot>();
                _snapshots[preset] = list;
            }
            BuildingSnapshot snap = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].IsAttached) continue;
                if (list[i].OwnerID == bot.userID)
                {
                    snap = list[i];
                    break;
                }
                if (snap == null) snap = list[i];
            }
            Vector3 lostPlace = Vector3.zero;
            if (snap != null && !BlueprintFileExists(snap.FileName))
            {
                Debug.LogWarning<RNPCsBuildersAddon>("[Init] Saved base blueprint file is gone - base left standing, slot takes another blueprint: bot={0} preset={1} slot={2} blueprint={3} placed={4}",
                    bot.displayName, preset, snap.SlotIndex, snap.FileName, snap.PlacedEntityIDs.Count);
                if (snap.PlacedEntityIDs.Count > 0) lostPlace = snap.StartPos.ToVector3();
                DetachFromBase(preset, snap, chooseNewBlueprint: true);
            }
            if ((snap == null || snap.PlacedEntityIDs.Count == 0) && SecondsUntilBuilding() > 0f) return;
            if (snap == null)
            {
                string fileName = PickBlueprintFile(setup.Building);
                if (fileName == null) return;
                snap = new BuildingSnapshot { FileName = fileName, OwnerID = bot.userID, SlotIndex = NextFreeSlotIndex(preset, list) };
                list.Add(snap);
            }

            Blueprint bp = LoadBlueprint(snap.FileName);
            if (bp == null)
            {
                Debug.LogWarning<RNPCsBuildersAddon>("[Init] Saved base blueprint could not be loaded - bot not attached, snapshot kept: bot={0} preset={1} slot={2} blueprint={3}",
                    bot.displayName, preset, snap.SlotIndex, snap.FileName);
                return;
            }

            snap.IsAttached = true;
            BuilderController ctrl = bot.gameObject.AddComponent<BuilderController>();
            ctrl.LostPlace = lostPlace;
            ctrl.OnInit(this, bot, preset, setup, bp, snap);

            WatchBase(snap);
        }

        private float SecondsUntilBuilding()
        {
            float hours = _config?.General?.HoursAfterWipe ?? 0f;
            if (hours <= 0f) return 0f;
            double left = hours * 3600.0 - (DateTime.UtcNow - SaveRestore.SaveCreatedTime.ToUniversalTime()).TotalSeconds;
            return left > 0 ? (float)left : 0f;
        }

        private string BlueprintPath(string fileName) => $"{Name}/{FolderBuildings}/{fileName}";

        private bool BlueprintFileExists(string fileName)
            => !string.IsNullOrEmpty(fileName) && Interface.Oxide.DataFileSystem.ExistsDatafile(BlueprintPath(fileName));

        private string PickBlueprintFile(SetupBuilding building)
        {
            List<string> files = building?.buildingsFiles;
            if (files == null || files.Count == 0) return null;
            int start = UnityEngine.Random.Range(0, files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                string fileName = files[(start + i) % files.Count];
                if (!BlueprintFileExists(fileName))
                {
                    Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] File '{0}' from the preset list is not in Buildings - skipped", fileName);
                    continue;
                }
                if (LoadBlueprint(fileName) != null) return fileName;
            }
            Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] No blueprint from the preset list could be loaded: files={0}", string.Join(", ", files));
            return null;
        }

        public Blueprint LoadBlueprint(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            if (_blueprintCache.TryGetValue(fileName, out Blueprint cached)) return cached;

            CopyPasteFile raw;
            try
            {
                if (!BlueprintFileExists(fileName)) return null;
                raw = Interface.Oxide.DataFileSystem.ReadObject<CopyPasteFile>(BlueprintPath(fileName));
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("LoadBlueprint('{0}'): {1}", fileName, ex);
                return null;
            }

            if (raw?.Entities == null || raw.Entities.Count == 0)
            {
                Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] File '{0}' has no entities - blueprint not loaded", fileName);
                return null;
            }

            Blueprint bp = Blueprint.FromCopyPaste(raw, fileName, _config?.General?.SkippedBlueprintPrefabs);
            if (bp.LocalBounds.size == Vector3.zero)
            {
                Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] Blueprint '{0}' has no building blocks (empty bounds) - blueprint not loaded: entities={1}",
                    fileName, bp.Entities?.Count ?? 0);
                return null;
            }
            _blueprintCache[fileName] = bp;
            return bp;
        }

        public static void ApplyFlagsToEntity(BaseEntity entity, Dictionary<string, bool> flags)
        {
            if (entity == null || flags == null || flags.Count == 0) return;
            using (var scope = entity.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate))
            {
                foreach (var pair in flags)
                {
                    if (!Enum.TryParse(pair.Key, true, out BaseEntity.Flags flag)) continue;
                    scope.Set(flag, pair.Value);
                }
            }
        }

        private void DestroyBaseEntities(BuildingSnapshot snap)
        {
            for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
                _entityToPreset.Remove(snap.PlacedEntityIDs[i]);
            Blueprint bp = null;
            if (!string.IsNullOrEmpty(snap.FileName)) _blueprintCache.TryGetValue(snap.FileName, out bp);
            Unsubscribe("OnEntityKill");
            try
            {
                for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
                {
                    BaseNetworkable net = BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i]));
                    if (net is BaseEntity ent && !ent.IsDestroyed && IsSnapshotEntity(snap, bp, ent, 0UL)) ent.Kill();
                }
            }
            finally
            {
                Subscribe("OnEntityKill");
            }
            snap.PlacedEntityIDs.Clear();
            snap.ClearRestoreData();
        }

        private static bool IsSnapshotEntity(BuildingSnapshot snap, Blueprint bp, BaseEntity entity, ulong botUserID)
            => IsSnapshotEntity(snap, bp, entity, botUserID, out _);

        private static bool IsSnapshotEntity(BuildingSnapshot snap, Blueprint bp, BaseEntity entity, ulong botUserID, out bool staleStep)
        {
            staleStep = false;
            if (snap == null || entity == null) return false;
            ulong id = entity.net?.ID.Value ?? 0UL;
            int step = -1;
            bool hasStep = bp?.Entities != null && snap.PlacedEntitySteps.TryGetValue(id, out step)
                && step >= 0 && step < bp.Entities.Count;
            if (hasStep && StandsAtStep(snap, bp.Entities[step], entity)) return true;
            bool owned = IsOwnedBySnapshot(snap, entity, botUserID);
            if (!hasStep) return owned;
            staleStep = owned || (IsInSnapshotBuilding(snap, entity) && FindBlueprintStepAt(snap, bp, entity) >= 0);
            return staleStep;
        }

        private static bool IsOwnedBySnapshot(BuildingSnapshot snap, BaseEntity entity, ulong botUserID)
        {
            ulong owner = entity.OwnerID;
            return owner != 0UL && (owner == snap.OwnerID || (botUserID != 0UL && owner == botUserID));
        }

        private static bool IsInSnapshotBuilding(BuildingSnapshot snap, BaseEntity entity)
            => snap.BuildingID != 0 && entity is DecayEntity decay && decay.buildingID == snap.BuildingID;

        private static bool StandsAtStep(BuildingSnapshot snap, BlueprintEntity be, BaseEntity entity)
        {
            if (entity.PrefabName != be.PrefabName) return false;
            Vector3 origin = snap.StartPos.ToVector3();
            return origin == Vector3.zero
                || Blueprint.StepMatchDistanceSqr(be, origin, Quaternion.Euler(snap.StartRot.ToVector3()), entity.transform.position) <= 0.3f * 0.3f;
        }

        private static int FindBlueprintStepAt(BuildingSnapshot snap, Blueprint bp, BaseEntity entity)
        {
            if (bp?.Entities == null || snap.StartPos.ToVector3() == Vector3.zero) return -1;
            int count = Mathf.Min(snap.Progress, bp.Entities.Count);
            for (int step = 0; step < count; step++)
                if (StandsAtStep(snap, bp.Entities[step], entity)) return step;
            return -1;
        }

        internal void ResetSnapshotForRelocation(BuildingSnapshot snap)
        {
            if (snap == null) return;
            UnwatchBuilding(snap.BuildingID, snap);
            DestroyBaseEntities(snap);
            snap.Progress = 0;
            snap.BuildingID = 0;
            snap.IsCompleted = false;
            snap.StartPos = default;
            snap.StartRot = default;
            snap.RespawnPos = default;
            snap.SavePending = true;
        }

        private static BuildingBlock FindAnchorBlock(BuildingSnapshot snap)
        {
            for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
            {
                if (BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i])) is BuildingBlock block
                    && !block.IsDestroyed && block.buildingID != 0)
                    return block;
            }
            return null;
        }

        internal void WatchBase(BuildingSnapshot snap)
        {
            if (snap == null) return;
            BuildingBlock anchor = FindAnchorBlock(snap);
            uint previous = snap.BuildingID;
            if (anchor != null && anchor.buildingID != previous)
            {
                bool followed = HelperBuildingNavMesh.IsWatched(anchor.buildingID);
                snap.BuildingID = anchor.buildingID;
                HelperBuildingNavMesh.Watch(snap.BuildingID, this, anchor);
                if (previous != 0 && !followed) UnwatchBuilding(previous, snap);
                return;
            }
            if (snap.BuildingID != 0) HelperBuildingNavMesh.Watch(snap.BuildingID, this, anchor);
        }

        private void UnwatchBuilding(uint buildingID, BuildingSnapshot except)
        {
            if (buildingID == 0) return;
            foreach (var pair in _snapshots)
            {
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    BuildingSnapshot other = pair.Value[i];
                    if (!ReferenceEquals(other, except) && other.BuildingID == buildingID) return;
                }
            }
            HelperBuildingNavMesh.Unwatch(buildingID, this);
        }

        private const string SlotSeparator = "__slot";

        private static string SnapshotFileName(string preset, int slot) => $"{preset}{SlotSeparator}{slot}";

        private void LoadAllSnapshots()
        {
            if (_snapshotsLoaded) return;
            _snapshotsLoaded = true;

            _snapshots.Clear();
            _entityToPreset.Clear();
            string dirPath = Path.Combine(Interface.Oxide.DataDirectory, Name, FolderSnapshots);
            if (!Directory.Exists(dirPath))
            {
                Directory.CreateDirectory(dirPath);
                return;
            }
            string[] files = Interface.Oxide.DataFileSystem.GetFiles($"{Name}/{FolderSnapshots}");
            if (files == null) return;

            for (int i = 0; i < files.Length; i++)
            {
                string path = files[i];
                if (string.IsNullOrEmpty(path) || !path.EndsWith(".json")) continue;
                string name = Path.GetFileNameWithoutExtension(path);

                int sepIdx = name.IndexOf(SlotSeparator);
                if (sepIdx <= 0 || !int.TryParse(name.Substring(sepIdx + SlotSeparator.Length), out int slot) || slot < 0) continue;
                string preset = name.Substring(0, sepIdx);

                try
                {
                    BuildingSnapshot snap = Interface.Oxide.DataFileSystem.ReadObject<BuildingSnapshot>($"{Name}/{FolderSnapshots}/{name}");
                    if (snap == null) continue;
                    snap.SlotIndex = slot;
                    if (!_snapshots.TryGetValue(preset, out List<BuildingSnapshot> list))
                    {
                        list = new List<BuildingSnapshot>();
                        _snapshots[preset] = list;
                    }
                    list.Add(snap);
                    Blueprint bp = null;
                    if (!string.IsNullOrEmpty(snap.FileName)) _blueprintCache.TryGetValue(snap.FileName, out bp);
                    for (int j = 0; j < snap.PlacedEntityIDs.Count; j++)
                    {
                        ulong id = snap.PlacedEntityIDs[j];
                        if (BaseNetworkable.serverEntities.Find(new NetworkableId(id)) is BaseEntity entity && !entity.IsDestroyed
                            && !IsSnapshotEntity(snap, bp, entity, 0UL)) continue;
                        _entityToPreset[id] = preset;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError<RNPCsBuildersAddon>("LoadSnapshot('{0}'): {1}", name, ex);
                }
            }
        }

        public void SaveSnapshot(string presetName, BuildingSnapshot snap)
        {
            if (string.IsNullOrEmpty(presetName) || snap == null) return;
            try
            {
                WriteSnapshotFile(SnapshotFilePath(presetName, snap.SlotIndex), snap);
                snap.SavePending = false;
                snap.NextSaveTime = Time.realtimeSinceStartup + 5f;
            }
            catch (Exception ex)
            {
                Debug.LogError<RNPCsBuildersAddon>("SaveSnapshot('{0}'): {1}", presetName, ex);
            }
        }

        private string SnapshotFilePath(string preset, int slot)
            => Path.Combine(Interface.Oxide.DataDirectory, Name, FolderSnapshots, SnapshotFileName(preset, slot) + ".json");

        private static void WriteSnapshotFile(string path, BuildingSnapshot snap)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + ".tmp";
            string backup = path + ".bak";
            bool written = false;
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(snap, Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, backup, true);
                else File.Move(temporary, path);
                written = true;
            }
            finally
            {
                DeleteFileQuietly(temporary);
                if (written) DeleteFileQuietly(backup);
            }
        }

        private static void DeleteFileQuietly(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Debug.LogWarning<RNPCsBuildersAddon>("Temporary snapshot file cleanup failed: file={0} errorType={1}", path, ex.GetType().Name);
            }
        }

        private int NextFreeSlotIndex(string preset, List<BuildingSnapshot> list)
        {
            for (int slot = 0; ; slot++)
            {
                bool used = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].SlotIndex != slot) continue;
                    used = true;
                    break;
                }
                if (!used && !File.Exists(SnapshotFilePath(preset, slot))) return slot;
            }
        }

        private void SaveAllSnapshots()
        {
            foreach (var pair in _snapshots)
                for (int i = 0; i < pair.Value.Count; i++)
                    SaveSnapshot(pair.Key, pair.Value[i]);
        }

        private void DeleteSnapshotFile(string presetName, int slot)
        {
            if (string.IsNullOrEmpty(presetName)) return;
            string path = $"{Name}/{FolderSnapshots}/{SnapshotFileName(presetName, slot)}";
            if (Interface.Oxide.DataFileSystem.ExistsDatafile(path))
                Interface.Oxide.DataFileSystem.DeleteDataFile(path);
        }

        private void ClearSnapshotsFolder()
        {
            if (!Directory.Exists(Path.Combine(Interface.Oxide.DataDirectory, Name, FolderSnapshots))) return;
            string[] files = Interface.Oxide.DataFileSystem.GetFiles($"{Name}/{FolderSnapshots}");
            if (files == null) return;
            for (int i = 0; i < files.Length; i++)
            {
                if (string.IsNullOrEmpty(files[i]) || !files[i].EndsWith(".json")) continue;
                string name = Path.GetFileNameWithoutExtension(files[i]);
                Interface.Oxide.DataFileSystem.DeleteDataFile($"{Name}/{FolderSnapshots}/{name}");
            }
        }

        #endregion

        #region Plugin classes

        public enum BuildPlaceStatus
        {
            None,
            Searching,
            Found,
            NeedRevalidation,
            NoPlaceAvailable,
        }

        internal enum PlaceReject
        {
            None = -1,
            OffMap,
            Topology,
            Slope,
            Water,
            Prevent,
            GroundRecheck,
            FoundationWater,
            Obstacle,
            Proximity,
            Privilege,
        }

        internal sealed class PlaceMissList
        {
            public const int Capacity = 4;

            public const float Spacing = 60f;

            private readonly float[] _excess = new float[Capacity];
            private readonly Vector3[] _center = new Vector3[Capacity];

            public int Count { get; private set; }

            public float Best => Count > 0 ? _excess[0] : float.PositiveInfinity;

            public Vector3 GetCenter(int index) => _center[index];

            public void Clear() => Count = 0;

            public void Offer(float excess, Vector3 center)
            {
                for (int i = 0; i < Count; i++)
                    if (IsNear(i, center) && _excess[i] <= excess) return;
                for (int i = Count - 1; i >= 0; i--)
                    if (IsNear(i, center)) RemoveAt(i);
                if (Count == Capacity)
                {
                    if (excess >= _excess[Capacity - 1]) return;
                    Count--;
                }
                int pos = Count;
                while (pos > 0 && _excess[pos - 1] > excess)
                {
                    _excess[pos] = _excess[pos - 1];
                    _center[pos] = _center[pos - 1];
                    pos--;
                }
                _excess[pos] = excess;
                _center[pos] = center;
                Count++;
            }

            public void CopyFrom(PlaceMissList other)
            {
                Count = other.Count;
                Array.Copy(other._excess, _excess, Capacity);
                Array.Copy(other._center, _center, Capacity);
            }

            private bool IsNear(int index, Vector3 point)
            {
                float dx = _center[index].x - point.x, dz = _center[index].z - point.z;
                return dx * dx + dz * dz < Spacing * Spacing;
            }

            private void RemoveAt(int index)
            {
                for (int i = index + 1; i < Count; i++)
                {
                    _excess[i - 1] = _excess[i];
                    _center[i - 1] = _center[i];
                }
                Count--;
            }
        }

        internal sealed class PlaceRingWalker
        {
            private const int MinRingPoints = 6;

            private Vector3 _center;

            private float _step, _farStep, _mainRadius, _maxRadius;

            private float _angle0;

            private int _index, _count;

            public float Radius { get; private set; }

            public bool InFarZone => Radius > _mainRadius + 0.01f;

            public void Reset(Vector3 center, float minRadius, float step, float farStep, float mainRadius, float maxRadius)
            {
                _center = center;
                _step = Mathf.Max(0.5f, step);
                _farStep = Mathf.Max(_step, farStep);
                _mainRadius = mainRadius;
                _maxRadius = maxRadius;
                _index = 0;
                _angle0 = 0f;
                if (minRadius > 0.01f)
                {
                    Radius = Mathf.Max(0f, minRadius - _step);
                    _count = 0;
                }
                else
                {
                    Radius = 0f;
                    _count = 1;
                }
            }

            public bool TryNext(out Vector3 point)
            {
                while (_index >= _count)
                {
                    float next = Radius + (InFarZone ? _farStep : _step);
                    if (next > _maxRadius + 0.01f)
                    {
                        point = _center;
                        return false;
                    }
                    Radius = next;
                    _count = Mathf.Max(MinRingPoints, Mathf.CeilToInt(2f * Mathf.PI * Radius / (InFarZone ? _farStep : _step)));
                    _index = 0;
                    _angle0 = UnityEngine.Random.Range(0f, 2f * Mathf.PI);
                }
                float angle = _angle0 + 2f * Mathf.PI * _index / _count;
                _index++;
                point = new Vector3(_center.x + Radius * Mathf.Cos(angle), _center.y, _center.z + Radius * Mathf.Sin(angle));
                return true;
            }
        }

        public class BuilderController : MonoBehaviour
        {
            #region Fields And Properties

            public RNPCsBuildersAddon Plugin;

            public RoamingNpc Bot;

            public string PresetName;

            public SetupBuildBot Setup;

            public const float ResourceWaitSeconds = 15f;

            public float BuildResourceWaitUntil;

            public float NextAffordCheckTime;

            public bool LastAffordCheckResult;

            public int LastAffordCheckStep = -1;

            public Blueprint Blueprint;

            public BuildingSnapshot Snapshot;

            public BuildingPrivlidge TC;

            private float _lastDamageTime = float.NegativeInfinity;

            private readonly Dictionary<int, ulong> _standingAhead = new Dictionary<int, ulong>();

            private const float RaidWindowSeconds = 30f;

            private const float RaidHoldExitMargin = 5f;

            private BasePlayer _lastAttacker;
            private bool _raidHeld;
            private float _nextRaidStateCheck;

            public Vector3 LostPlace;

            internal const float LostPlaceClearance = 100f;

            internal float PlaceSearchRange => Mathf.Max(Mathf.Max(0f, Setup.MaxBaseRadius), Setup.FarPlaceSearchRadius);

            private const float FarPlaceCheckInterval = 5f;
            private float _nextFarPlaceCheck;

            private bool LeaveFarEmptyPlace()
            {
                if (PlaceStatus != BuildPlaceStatus.Found || Snapshot.Progress > 0 || (Snapshot.PlacedEntityIDs?.Count ?? 0) > 0) return false;
                float gap = Vector3Ex.Distance2D(Bot.transform.position, PlaceWorldPos);
                if (gap <= PlaceSearchRange * 2f) return false;
                PlaceStatus = BuildPlaceStatus.NeedRevalidation;
                StartPlaceSearch();
                return true;
            }

            private uint _leftBuilding;

            private const float LeftBuildingRadius = 30f;

            internal void HoldLeftBuilding(uint buildingID)
            {
                if (_leftBuilding != 0 && _leftBuilding != buildingID) Plugin?.UnwatchBuilding(_leftBuilding, null);
                _leftBuilding = buildingID;
            }

            private void TickLeftBuilding()
            {
                if (_leftBuilding == 0 || (LostPlace != Vector3.zero && Vector3Ex.Distance2D(Bot.transform.position, LostPlace) < LeftBuildingRadius)) return;
                Plugin?.UnwatchBuilding(_leftBuilding, null);
                _leftBuilding = 0;
            }

            public bool IsUnderRaid => SecondsSinceLastDamage < RaidWindowSeconds || CanHoldRaid();

            public BasePlayer RaidAttacker => IsUnderRaid && _lastAttacker != null && !_lastAttacker.IsDestroyed && _lastAttacker.IsAlive()
                && !_lastAttacker.IsSleeping() ? _lastAttacker : null;

            private bool CanHoldRaid()
            {
                if (Setup == null || Setup.RaidHoldRadius <= 0f || SecondsSinceLastDamage >= Setup.RaidHoldMaxSeconds
                    || _lastAttacker == null || _lastAttacker.IsDestroyed || !_lastAttacker.IsAlive() || _lastAttacker.IsSleeping()
                    || Blueprint == null) return false;
                Vector3 offset = _lastAttacker.transform.position - (PlaceWorldPos + PlaceRotation * Blueprint.LocalBounds.center);
                float baseRadius = FootprintRadius(Blueprint);
                float distance = Mathf.Max(0f, Mathf.Sqrt(offset.x * offset.x + offset.z * offset.z) - baseRadius);
                return _raidHeld ? distance <= Setup.RaidHoldRadius + RaidHoldExitMargin : distance < Setup.RaidHoldRadius;
            }

            private void TickRaidState()
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextRaidStateCheck) return;
                _nextRaidStateCheck = now + 1f;
                bool fresh = SecondsSinceLastDamage < RaidWindowSeconds;
                bool held = !fresh && CanHoldRaid();
                _raidHeld = held;
            }

            public float SecondsSinceLastDamage => Time.realtimeSinceStartup - _lastDamageTime;

            public int NextBuildStep
            {
                get
                {
                    if (Blueprint == null || Snapshot == null) return -1;
                    if (Snapshot.Progress < Blueprint.Entities.Count) return Snapshot.Progress;
                    if (Setup?.Repair?.RestoreDestroyed != true || !Snapshot.IsCompleted || Snapshot.MissingSteps.Count == 0
                        || TC == null || TC.IsDestroyed || IsUnderRaid
                        || SecondsSinceLastDamage < Mathf.Max(0f, Setup.Repair.RestoreDelaySeconds)) return -1;
                    return Snapshot.MissingSteps[0];
                }
            }

            public void NotifyDamage(BasePlayer attacker)
            {
                _lastDamageTime = Time.realtimeSinceStartup;
                _lastAttacker = attacker;
                _raidHeld = false;
                if (Snapshot != null)
                {
                    Snapshot.LastDamageTime = _lastDamageTime;
                    Snapshot.LastAttacker = attacker;
                }
            }

            public bool IsBaseBuilt => Blueprint != null && Snapshot != null && Snapshot.Progress >= Blueprint.Entities.Count;

            private const float OnPlaceMarginXZ = 3f;

            private const float OnPlaceMarginY = 3f;

            public bool IsOnPlace(Vector3 pos)
            {
                if (Blueprint == null) return false;
                Bounds bounds = Blueprint.LocalBounds;
                Vector3 local = Quaternion.Inverse(PlaceRotation) * (pos - PlaceWorldPos) - bounds.center;
                Vector3 e = bounds.extents;
                return Mathf.Abs(local.x) <= e.x + OnPlaceMarginXZ
                    && Mathf.Abs(local.z) <= e.z + OnPlaceMarginXZ
                    && Mathf.Abs(local.y) <= e.y + OnPlaceMarginY;
            }

            internal bool InBlueprintPlan(Vector3 world)
            {
                Bounds plan = Blueprint.LocalBounds;
                Vector3 local = Quaternion.Inverse(PlaceRotation) * (world - PlaceWorldPos);
                return local.x >= plan.min.x && local.x <= plan.max.x && local.z >= plan.min.z && local.z <= plan.max.z;
            }

            private const float GroundExitMargin = 2.5f;

            private const int GroundExitDirections = 16;

            private const float GroundExitSnapRange = 3f;

            private const float GroundExitAboveTerrain = 0.5f;

            private const float GroundExitWorldProbe = 40f;

            private const float GroundExitWorldSnap = 6f;

            private const float GroundExitCacheSeconds = 30f;

            private const float GroundExitRetrySeconds = 10f;

            private Vector3 _groundExit;
            private Vector3 _groundExitFar;
            private Vector3 _groundExitPlace;
            private float _groundExitUntil;

            private float _groundExitRetryAt;

            private readonly Vector3[] _groundExitPoints = new Vector3[GroundExitDirections];
            private readonly Vector3[] _groundExitDirs = new Vector3[GroundExitDirections];
            private readonly float[] _groundExitSqr = new float[GroundExitDirections];

            internal bool TryGetGroundExit(INavigator navigator, Vector3 botPos, out Vector3 ground)
            {
                float now = Time.realtimeSinceStartup;
                bool samePlace = (_groundExitPlace - PlaceWorldPos).sqrMagnitude < 0.01f;
                if (samePlace && now < _groundExitUntil)
                {
                    ground = _groundExit;
                    return true;
                }
                ground = Vector3.zero;
                if (samePlace && now < _groundExitRetryAt) return false;
                Blueprint bp = Blueprint;
                if (bp == null) return false;
                _groundExitUntil = 0f;
                _groundExitPlace = PlaceWorldPos;
                _groundExitRetryAt = now + GroundExitRetrySeconds;
                Bounds plan = bp.LocalBounds;
                Vector3 center = PlaceWorldPos + PlaceRotation * plan.center;
                float radius = FootprintRadius(bp) + GroundExitMargin;
                int count = 0;
                for (int k = 0; k < GroundExitDirections; k++)
                {
                    float angle = k * Mathf.PI * 2f / GroundExitDirections;
                    Vector3 dir = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                    Vector3 probe = center + dir * radius;
                    probe.y = TerrainMeta.HeightMap.GetHeight(probe);
                    if (!navigator.GetNearestNavmeshPosition(probe, out Vector3 onMesh, GroundExitSnapRange))
                    {
                        continue;
                    }
                    if (onMesh.y - TerrainMeta.HeightMap.GetHeight(onMesh) > GroundExitAboveTerrain)
                    {
                        continue;
                    }
                    if (InBlueprintPlan(onMesh))
                    {
                        continue;
                    }
                    if (WaterLevel.GetWaterDepth(onMesh, true, false) > 0f)
                    {
                        continue;
                    }
                    if (!BuilderBuildState.BodyClearAt(onMesh))
                    {
                        continue;
                    }
                    float dx = onMesh.x - botPos.x, dz = onMesh.z - botPos.z;
                    _groundExitPoints[count] = onMesh;
                    _groundExitDirs[count] = dir;
                    _groundExitSqr[count] = dx * dx + dz * dz;
                    count++;
                }
                while (count > 0)
                {
                    int nearest = 0;
                    for (int i = 1; i < count; i++)
                        if (_groundExitSqr[i] < _groundExitSqr[nearest]) nearest = i;
                    Vector3 point = _groundExitPoints[nearest], dir = _groundExitDirs[nearest];
                    count--;
                    _groundExitPoints[nearest] = _groundExitPoints[count];
                    _groundExitDirs[nearest] = _groundExitDirs[count];
                    _groundExitSqr[nearest] = _groundExitSqr[count];
                    Vector3 far = point + dir * GroundExitWorldProbe;
                    far.y = TerrainMeta.HeightMap.GetHeight(far);
                    if (!navigator.GetNearestNavmeshPosition(far, out Vector3 farOnMesh, GroundExitWorldSnap)
                        || farOnMesh.y - TerrainMeta.HeightMap.GetHeight(farOnMesh) > GroundExitAboveTerrain)
                    {
                        continue;
                    }
                    if (!navigator.HasWorldPath(point, farOnMesh))
                    {
                        continue;
                    }
                    ground = point;
                    _groundExit = point;
                    _groundExitFar = farOnMesh;
                    _groundExitUntil = now + GroundExitCacheSeconds;
                    _groundExitRetryAt = 0f;
                    return true;
                }
                return false;
            }

            internal bool GroundExitStillConnected(INavigator navigator)
            {
                if (navigator.HasWorldPath(_groundExit, _groundExitFar)) return true;
                _groundExitUntil = 0f;
                return false;
            }

            internal void ForgetGroundExit()
            {
                _groundExitUntil = 0f;
            }

            internal const int MaxFailedReturns = 3;

            private int _failedReturns;
            private Vector3 _failedReturnsPlace;

            internal bool NoteFailedReturn(string tag)
            {
                if (Bot == null || !Bot.IsAlive() || Blueprint == null || PlaceStatus != BuildPlaceStatus.Found) return false;
                INavigator navigator = Bot.navigator;
                if (navigator == null) return false;
                if ((_failedReturnsPlace - PlaceWorldPos).sqrMagnitude >= 0.01f)
                {
                    _failedReturns = 0;
                    _failedReturnsPlace = PlaceWorldPos;
                }
                Vector3 botPos = Bot.transform.position;
                Vector3 ground = Vector3.zero;
                string skip = null;
                if (!navigator.GetNearestNavmeshPosition(botPos, out Vector3 botOnMesh, PlaceReachBotSnap)) skip = "bot is off game navmesh";
                else if (!TryGetGroundExit(navigator, botPos, out ground)) skip = "no ground exit near the base";
                if (skip != null)
                {
                    return false;
                }
                string way = navigator.HasWorldPath(botOnMesh, ground) ? "game navmesh path"
                    : navigator.HasRouteBetween(botPos, ground, out _) ? "route through navigation layers" : null;
                if (way != null)
                {
                    _failedReturns = 0;
                    return false;
                }
                if (!GroundExitStillConnected(navigator))
                {
                    return false;
                }
                _failedReturns++;
                if (_failedReturns < MaxFailedReturns) return false;
                if (!BuilderBuildState.BodyClearAt(ground))
                {
                    ForgetGroundExit();
                    Debug.LogWarning<RNPCsBuildersAddon>("{0} Ground exit near the base is blocked by a part or deployable - move to the base waits for the next failed return: bot={1} pos={2} ground={3}",
                        tag, Bot.displayName, botPos, ground);
                    return false;
                }
                _failedReturns = 0;
                navigator.Warp(ground);
                return true;
            }

            private void TickFailedReturns()
            {
                if ((_failedReturnsPlace - PlaceWorldPos).sqrMagnitude < 0.01f && !IsOnPlace(Bot.transform.position)) return;
                _failedReturns = 0;
            }

            private const float HouseNavmeshWaitLimit = 60f;

            private float _houseNavmeshWaitSince = -1f;

            private bool _houseNavmeshWaitExpired;

            public bool IsHouseNavmeshPending()
            {
                uint id = Snapshot != null ? Snapshot.BuildingID : 0;
                if (id == 0 || !HelperBuildingNavMesh.IsWatched(id) || HelperBuildingNavMesh.Instance.TryGet(id, out _))
                {
                    _houseNavmeshWaitSince = -1f;
                    _houseNavmeshWaitExpired = false;
                    return false;
                }
                if (_houseNavmeshWaitSince < 0f)
                {
                    _houseNavmeshWaitSince = Time.realtimeSinceStartup;
                    return true;
                }
                if (Time.realtimeSinceStartup - _houseNavmeshWaitSince < HouseNavmeshWaitLimit) return true;
                if (!_houseNavmeshWaitExpired)
                {
                    _houseNavmeshWaitExpired = true;
                }
                return false;
            }

            private const int StoreFailStreakLimit = 3;

            private const float StoreBackoffBase = 60f;

            private const float StoreBackoffMax = 600f;

            public readonly StoreLedger Ledger = new StoreLedger();

            public sealed class StoreLedger
            {
                public bool Requested;

                public int FailStreak { get; private set; }

                public float ResumeAt { get; private set; }

                public void NoteFailure()
                {
                    Requested = false;
                    FailStreak++;
                    if (FailStreak % StoreFailStreakLimit != 0) return;
                    int series = FailStreak / StoreFailStreakLimit;
                    ResumeAt = Time.realtimeSinceStartup + Mathf.Min(StoreBackoffMax, StoreBackoffBase * Mathf.Pow(2f, series - 1));
                }

                public void NoteSuccess()
                {
                    FailStreak = 0;
                    ResumeAt = 0f;
                }
            }

            public float CollectResumeAt;

            public int CollectFailStreak { get; private set; }

            public void NoteCollectFailure(float retryDelay)
            {
                CollectFailStreak++;
                float pause = retryDelay;
                if (CollectFailStreak % StoreFailStreakLimit == 0)
                {
                    int series = CollectFailStreak / StoreFailStreakLimit;
                    pause = Mathf.Max(retryDelay, Mathf.Min(StoreBackoffMax, StoreBackoffBase * Mathf.Pow(2f, series - 1)));
                }
                CollectResumeAt = Time.realtimeSinceStartup + pause;
            }

            public void NoteCollectSuccess()
            {
                CollectFailStreak = 0;
            }

            internal float NextSnapshotSaveTime;

            private float _nextCupboardTime;

            private float _nextTurretTime;

            private const float RetryCooldownSeconds = 30f;

            internal const float PlaceNavSampleRange = 3f;

            internal const float PlaceReachBotSnap = 3f;

            public BuildPlaceStatus PlaceStatus = BuildPlaceStatus.None;

            public Vector3 PlaceWorldPos;

            public Quaternion PlaceRotation = Quaternion.identity;

            public Vector3 TestPosition;

            public Quaternion TestRotation = Quaternion.identity;

            private CancellationTokenSource _searchCts;

            private float _nextRetryAt;

            internal const float StillFailureRadius = 30f;
            private const float RelocateFailurePause = 20f;
            private const int RecentRelocationLimit = 4;
            private const float RecentRelocationRadius = 60f;
            private int _stillFailCount;
            private Vector3 _lastFailurePosition;
            private bool _hasLastFailurePosition;
            private readonly List<Vector3> _recentRelocations = new List<Vector3>(RecentRelocationLimit);
            private readonly PlaceMissList _lastMisses = new PlaceMissList();
            private Blueprint _lastMissesBlueprint;

            internal PlaceMissList RelocationMisses => _lastMisses.Count > 0 && _lastMissesBlueprint != null
                && ReferenceEquals(_lastMissesBlueprint, Blueprint) ? _lastMisses : null;

            public float RelocateResumeAt;

            public bool NeedsRelocation => Setup != null && Setup.RelocateWhenNoPlace
                && PlaceStatus == BuildPlaceStatus.NoPlaceAvailable
                && _stillFailCount >= Mathf.Max(1, Setup.RelocateAfterFailures);

            public void NotePlaceSearchFailed(Vector3 botPos)
            {
                Vector3 gap = botPos - _lastFailurePosition;
                if (_hasLastFailurePosition && gap.x * gap.x + gap.z * gap.z >= StillFailureRadius * StillFailureRadius)
                    _stillFailCount = 1;
                else
                    _stillFailCount++;
                _lastFailurePosition = botPos;
                _hasLastFailurePosition = true;
            }

            public void NotePlaceFound()
            {
                _lastMisses.Clear();
                _lastMissesBlueprint = null;
                ResetStillFailures();
            }

            public void ResetBaseSearch()
            {
                CancelPlaceSearch();
                NotePlaceFound();
                _nextRetryAt = 0f;
                _recentRelocations.Clear();
                RelocateResumeAt = 0f;
                _houseNavmeshWaitSince = -1f;
                _houseNavmeshWaitExpired = false;
                Ledger.NoteSuccess();
                NoteCollectSuccess();
                CollectResumeAt = 0f;
            }

            private void ResetStillFailures()
            {
                _stillFailCount = 0;
                _lastFailurePosition = Vector3.zero;
                _hasLastFailurePosition = false;
            }

            public bool IsRecentRelocation(Vector3 candidate)
            {
                for (int i = 0; i < _recentRelocations.Count; i++)
                {
                    Vector3 gap = candidate - _recentRelocations[i];
                    if (gap.x * gap.x + gap.z * gap.z < RecentRelocationRadius * RecentRelocationRadius)
                        return true;
                }
                return false;
            }

            public void FinishRelocation(bool arrived, Vector3 destination)
            {
                ResetStillFailures();
                if (_recentRelocations.Count >= RecentRelocationLimit) _recentRelocations.RemoveAt(0);
                _recentRelocations.Add(destination);
                if (arrived)
                    _nextRetryAt = 0f;
                else
                    RelocateResumeAt = Time.realtimeSinceStartup + RelocateFailurePause;
            }

            private const float OwnershipCheckInterval = 10f;
            private float _nextOwnershipCheck;

            #endregion

            #region Unity Callbacks

            private void Update()
            {
                if (Bot == null || !Bot.IsAlive() || Setup == null) return;
                TickRaidState();
                TickLeftBuilding();
                TickBaseCompletion();
                if (_failedReturns > 0) TickFailedReturns();
                if (Time.realtimeSinceStartup >= _nextFarPlaceCheck)
                {
                    _nextFarPlaceCheck = Time.realtimeSinceStartup + FarPlaceCheckInterval;
                    LeaveFarEmptyPlace();
                }
                if ((PlaceStatus == BuildPlaceStatus.NoPlaceAvailable || PlaceStatus == BuildPlaceStatus.NeedRevalidation)
                    && Time.realtimeSinceStartup >= _nextRetryAt)
                    StartPlaceSearch();
                if (CheckBaseOwnership()) return;
                TickCupboard();
                TickDefenses();
            }

            private bool CheckBaseOwnership()
            {
                if (!IsBaseBuilt || TC == null || TC.IsDestroyed) return false;
                if (Time.realtimeSinceStartup < _nextOwnershipCheck) return false;
                _nextOwnershipCheck = Time.realtimeSinceStartup + OwnershipCheckInterval;
                if (TC.authorizedPlayers != null && TC.authorizedPlayers.Contains(Bot.userID)) return false;
                Plugin?.DetachFromBase(PresetName, Snapshot, chooseNewBlueprint: true);
                TC = null;
                PlaceStatus = BuildPlaceStatus.NeedRevalidation;
                StartPlaceSearch();
                return true;
            }

            private void TickCupboard()
            {
                if (Setup.Cupboard == null || !Setup.Cupboard.AutoFillResources || TC == null || TC.IsDestroyed) return;
                if (Time.realtimeSinceStartup < _nextCupboardTime) return;

                _nextCupboardTime = Time.realtimeSinceStartup + Mathf.Max(5f, Setup.Cupboard.TickInterval);

                float r = Setup.Cupboard.FillRadius;
                if ((TC.transform.position - Bot.transform.position).sqrMagnitude > r * r) return;

                if (Setup.Cupboard.UseResources) FillFromInventory();
                else FillFromAir();
            }

            private void TickDefenses()
            {
                SetupTurrets cfg = Setup.Turrets;
                if (cfg == null || !cfg.AutoRefill) return;
                if (Snapshot?.PlacedEntityIDs == null || Snapshot.PlacedEntityIDs.Count == 0) return;
                if (Time.realtimeSinceStartup < _nextTurretTime) return;

                _nextTurretTime = Time.realtimeSinceStartup + Mathf.Max(5f, cfg.TickInterval);

                float rSqr = cfg.RefillRadius * cfg.RefillRadius;
                Vector3 botPos = Bot.transform.position;
                for (int i = 0; i < Snapshot.PlacedEntityIDs.Count; i++)
                {
                    BaseNetworkable net = BaseNetworkable.serverEntities.Find(new NetworkableId(Snapshot.PlacedEntityIDs[i]));
                    if (net == null || (net.transform.position - botPos).sqrMagnitude > rSqr) continue;
                    if (IsBaseLight(net)) PowerLight((IOEntity)net);
                    else if (net is BaseFuelLightSource lamp) LightLamp(lamp, cfg);
                    else RefillDefenseEntity(net as BaseEntity);
                }
            }

            private const int LampFuel = 20;

            internal void LightLamp(BaseFuelLightSource lamp, SetupTurrets cfg)
            {
                if (lamp == null || lamp.IsDestroyed || lamp.inventory == null || lamp.IsOn()) return;
                if (lamp.FindBurnable() == null)
                {
                    ItemDefinition fuelDef = lamp.fuelType != null ? lamp.fuelType : LowGradeFuel;
                    Item fuel = MakeAmmo(fuelDef, LampFuel, cfg != null && cfg.UseResources);
                    if (fuel == null) return;
                    if (!fuel.MoveToContainer(lamp.inventory)) { DiscardUnplaced(fuel, cfg != null && cfg.UseResources); return; }
                }
                lamp.StartCooking();
            }

            internal static bool IsBaseLight(BaseNetworkable entity) => entity is SimpleLight || entity is CeilingLight;

            internal static void PowerLight(IOEntity light)
            {
                if (light == null || light.IsDestroyed || (light.IsOn() && light.IsPowered())) return;
                using (var scope = light.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate))
                {
                    scope.Set(BaseEntity.Flags.Reserved8, true);
                    scope.Set(BaseEntity.Flags.On, true);
                }
                if (light is CeilingLight ceiling) ceiling.LightsOn();
            }

            #endregion

            #region Methods

            private void FillFromInventory()
            {
                ItemContainer src = Bot.inventory?.containerMain;
                if (src?.itemList == null || TC.inventory == null) return;
                List<ItemAmount> upkeep = Pool.Get<List<ItemAmount>>();
                TC.CalculateUpkeepCostAmounts(upkeep);
                for (int i = 0; i < upkeep.Count && !TC.inventory.IsFull(); i++)
                {
                    ItemAmount ia = upkeep[i];
                    if (ia?.itemDef == null) continue;
                    if (IsBlackListed(Setup.Cupboard.BlackListItemsForFill, ia.itemDef)) continue;
                    int missing = Mathf.CeilToInt(ia.amount * 2f) - TC.inventory.GetAmount(ia.itemDef.itemid, false);
                    for (int n = src.itemList.Count - 1; n >= 0 && missing > 0; n--)
                    {
                        Item item = src.itemList[n];
                        if (item?.info == null || item.info.itemid != ia.itemDef.itemid) continue;
                        int take = Mathf.Min(item.amount, missing);
                        Item part = take < item.amount ? item.SplitItem(take) : item;
                        if (part == null) continue;
                        if (part.MoveToContainer(TC.inventory))
                        {
                            missing -= take;
                            continue;
                        }
                        missing -= take - part.amount;
                        if (part != item)
                        {
                            item.amount += part.amount;
                            item.MarkDirty();
                            part.Remove();
                        }
                        break;
                    }
                }
                Pool.FreeUnmanaged(ref upkeep);
            }

            private void FillFromAir()
            {
                if (TC.inventory == null) return;
                List<ItemAmount> upkeep = Pool.Get<List<ItemAmount>>();
                TC.CalculateUpkeepCostAmounts(upkeep);
                for (int i = 0; i < upkeep.Count; i++)
                {
                    ItemAmount ia = upkeep[i];
                    if (ia?.itemDef == null) continue;
                    if (IsBlackListed(Setup.Cupboard.BlackListItemsForFill, ia.itemDef)) continue;
                    int needed = Mathf.CeilToInt(ia.amount * 2f);
                    int have = TC.inventory.GetAmount(ia.itemDef.itemid, false);
                    int missing = needed - have;
                    if (missing <= 0) continue;
                    Item created = ItemManager.CreateByItemID(ia.itemDef.itemid, missing);
                    if (created == null) continue;
                    if (!created.MoveToContainer(TC.inventory)) created.Remove();
                    if (TC.inventory.IsFull()) break;
                }
                Pool.FreeUnmanaged(ref upkeep);
            }

            #endregion

            #region Defense entities

            private static ItemDefinition _lowGradeFuel;
            private static ItemDefinition LowGradeFuel => _lowGradeFuel != null ? _lowGradeFuel : (_lowGradeFuel = ItemManager.FindItemDefinition("lowgradefuel"));

            public void RefillDefenseEntity(BaseEntity entity)
            {
                SetupTurrets cfg = Setup?.Turrets;
                if (cfg == null || entity == null) return;
                if (entity is AutoTurret turret) RefillTurret(turret, cfg);
                else if (entity is GunTrap gunTrap) RefillGunTrap(gunTrap, cfg);
                else if (entity is FlameTurret flame) RefillFlameTurret(flame, cfg);
                else if (entity is SamSite sam) RefillSamSite(sam, cfg);
            }

            internal void SetTurretsAuthorization(ulong userID, bool authorized)
            {
                if (Snapshot?.PlacedEntityIDs == null) return;
                for (int i = 0; i < Snapshot.PlacedEntityIDs.Count; i++)
                {
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(Snapshot.PlacedEntityIDs[i])) is not AutoTurret turret
                        || turret.IsDestroyed || turret.authorizedPlayers == null) continue;
                    bool changed = authorized ? turret.authorizedPlayers.Add(userID) : turret.authorizedPlayers.Remove(userID);
                    if (changed) turret.SendNetworkUpdate();
                }
            }

            private void RefillTurret(AutoTurret turret, SetupTurrets cfg)
            {
                if (turret == null || turret.IsDestroyed || turret.inventory == null) return;
                bool changed = false;

                if (turret.authorizedPlayers != null && !turret.authorizedPlayers.Contains(Bot.userID))
                {
                    turret.authorizedPlayers.Add(Bot.userID);
                    changed = true;
                }

                if (turret.PeacekeeperMode() != cfg.UsePeacekeeperMode)
                {
                    turret.SetPeacekeepermode(cfg.UsePeacekeeperMode);
                    changed = true;
                }

                bool armed = false;
                if (turret.GetAttachedWeapon() == null)
                {
                    Item weapon = MakeWeapon(cfg.Weapon, cfg.UseResources);
                    if (weapon != null)
                    {
                        if (!cfg.UseResources && weapon.GetHeldEntity() is BaseProjectile fresh) fresh.SetAmmoCount(0);
                        if (weapon.MoveToContainer(turret.inventory, 0, true, false, null, false)) { turret.UpdateAttachedWeapon(); changed = armed = true; }
                        else if (!cfg.UseResources) weapon.Remove();
                    }
                }

                BaseProjectile attached = turret.GetAttachedWeapon();
                if (attached != null && (armed || !turret.HasClipAmmo() && turret.GetTotalAmmo() <= 0))
                {
                    ItemDefinition configured = cfg.Ammo?.Item.ItemDef;
                    bool useConfigured = AcceptsAmmo(attached, configured);
                    ItemDefinition ammoDef = useConfigured ? configured : attached.primaryMagazine?.ammoType;
                    int ammoCount = cfg.Ammo != null ? cfg.Ammo.Amount.GetRandomInt() : (ammoDef != null ? ammoDef.stackable : 1);
                    Item ammo = useConfigured && !cfg.UseResources ? cfg.Ammo.Item.CreateItem(ammoCount) : MakeAmmo(ammoDef, ammoCount, cfg.UseResources);
                    if (ammo != null)
                    {
                        if (ammo.MoveToContainer(turret.inventory)) { turret.Reload(); changed = true; }
                        else DiscardUnplaced(ammo, cfg.UseResources);
                    }
                }

                if (turret.GetAttachedWeapon() != null && (turret.HasClipAmmo() || turret.GetTotalAmmo() > 0) && turret.IsOffline())
                {
                    turret.SetIsOnline(true);
                    changed = true;
                }

                if (changed) turret.SendNetworkUpdate();
            }

            private void RefillGunTrap(GunTrap trap, SetupTurrets cfg)
            {
                if (trap == null || trap.IsDestroyed || trap.inventory == null || trap.ammoType == null) return;
                if (trap.inventory.GetAmount(trap.ammoType.itemid, false) > 0) return;
                Item ammo = MakeAmmo(trap.ammoType, trap.ammoType.stackable, cfg.UseResources);
                if (ammo != null && !ammo.MoveToContainer(trap.inventory)) DiscardUnplaced(ammo, cfg.UseResources);
            }

            private void RefillSamSite(SamSite sam, SetupTurrets cfg)
            {
                if (sam == null || sam.IsDestroyed || sam.staticRespawn || sam.inventory == null) return;
                bool changed = false;
                if (!sam.HasFlag(BaseEntity.Flags.Reserved8) || sam.HasFlag(sam.Flag_TargetMode) != cfg.SamDefenderMode)
                {
                    using (var scope = sam.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate))
                    {
                        scope.Set(BaseEntity.Flags.Reserved8, true);
                        scope.Set(sam.Flag_TargetMode, cfg.SamDefenderMode);
                    }
                    changed = true;
                }
                if (sam.ammoType != null && sam.inventory.GetAmount(sam.ammoType.itemid, false) <= 0)
                {
                    Item ammo = MakeAmmo(sam.ammoType, cfg.SamAmmoAmount.GetRandomInt(), cfg.UseResources);
                    if (ammo != null)
                    {
                        if (ammo.MoveToContainer(sam.inventory)) changed = true;
                        else DiscardUnplaced(ammo, cfg.UseResources);
                    }
                }
                if (changed) sam.EnsureAmmoLoaded();
            }

            private void RefillFlameTurret(FlameTurret flame, SetupTurrets cfg)
            {
                if (flame == null || flame.IsDestroyed || flame.inventory == null || flame.HasFuel()) return;
                ItemDefinition fuelDef = LowGradeFuel;
                if (fuelDef == null) return;
                Item fuel = MakeAmmo(fuelDef, fuelDef.stackable, cfg.UseResources);
                if (fuel != null && !fuel.MoveToContainer(flame.inventory, 0)) DiscardUnplaced(fuel, cfg.UseResources);
            }

            private Item MakeWeapon(ItemSetup setup, bool useResources)
            {
                if (setup == null) return null;
                if (!useResources) return setup.CreateItem();
                ItemDefinition def = setup.Item.ItemDef;
                if (def == null) return null;
                return Bot?.inventory?.containerMain?.FindItemByItemID(def.itemid);
            }

            private static bool AcceptsAmmo(BaseProjectile weapon, ItemDefinition def)
            {
                if (def == null) return false;
                BaseProjectile.Magazine magazine = weapon.primaryMagazine;
                if (magazine == null) return true;
                ItemModProjectile projectile = def.GetComponent<ItemModProjectile>();
                return projectile != null && projectile.IsAmmo(magazine.definition.ammoTypes)
                    && (magazine.allowAmmoSwitching || def == magazine.ammoType);
            }

            private Item MakeAmmo(ItemDefinition def, int amount, bool useResources)
            {
                if (def == null) return null;
                amount = Mathf.Max(1, amount);
                if (!useResources) return ItemManager.Create(def, amount);
                ItemContainer main = Bot?.inventory?.containerMain;
                if (main == null) return null;
                int have = main.GetAmount(def.itemid, false);
                if (have <= 0) return null;
                int taken = main.Take(null, def.itemid, Mathf.Min(amount, have));
                return taken > 0 ? ItemManager.Create(def, taken) : null;
            }

            private void DiscardUnplaced(Item item, bool fromBot)
            {
                if (fromBot && item.amount > 0)
                    RefundResources(Bot, new List<ItemAmount> { new ItemAmount(item.info, item.amount) });
                item.Remove();
            }

            #endregion

            #region Methods

            public void OnInit(RNPCsBuildersAddon plugin, RoamingNpc bot, string presetName, SetupBuildBot setup, Blueprint blueprint, BuildingSnapshot snapshot)
            {
                Plugin = plugin;
                Bot = bot;
                PresetName = presetName;
                Setup = setup;
                Blueprint = blueprint;
                Snapshot = snapshot;
                _lastDamageTime = snapshot.LastDamageTime;
                _lastAttacker = snapshot.LastAttacker;

                if (bot.navigator != null) bot.navigator.WalkBuildings = true;

                bool ownerChanged = snapshot.OwnerID != bot.userID;
                int liveEntities = 0;
                int lostEntities = 0;
                int staleEntities = 0;
                bool cupboardLost = false;
                if (snapshot.PlacedEntityIDs != null)
                {
                    int kept = 0;
                    for (int i = 0; i < snapshot.PlacedEntityIDs.Count; i++)
                    {
                        ulong id = snapshot.PlacedEntityIDs[i];
                        BaseEntity live = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                        bool found = live != null && !live.IsDestroyed;
                        if (!found || !IsSnapshotEntity(snapshot, blueprint, live, bot.userID, out bool staleStep))
                        {
                            lostEntities++;
                            Plugin?._entityToPreset.Remove(id);
                            if (snapshot.PlacedEntitySteps.TryGetValue(id, out int lostStep))
                            {
                                snapshot.PlacedEntitySteps.Remove(id);
                                if (IsCupboardStep(lostStep)) cupboardLost = true;
                                else snapshot.QueueMissingStep(lostStep);
                            }
                            continue;
                        }
                        if (staleStep)
                        {
                            snapshot.PlacedEntitySteps.Remove(id);
                            staleEntities++;
                        }
                        snapshot.PlacedEntityIDs[kept++] = id;
                        liveEntities++;
                        if (TC == null && live is BuildingPrivlidge tc) TC = tc;

                        if (ownerChanged && live.OwnerID != 0UL && live.OwnerID != bot.userID)
                        {
                            live.OwnerID = bot.userID;
                            if (live is Door door && door.GetSlot(BaseEntity.Slot.Lock) is BaseLock doorLock)
                                doorLock.OwnerID = bot.userID;
                        }
                    }
                    snapshot.PlacedEntityIDs.RemoveRange(kept, snapshot.PlacedEntityIDs.Count - kept);
                    if (lostEntities > 0 || staleEntities > 0) snapshot.SavePending = true;
                    if (ownerChanged) snapshot.OwnerID = bot.userID;
                    RefreshRespawnPos(snapshot);
                }

                if ((cupboardLost && TC == null) || (lostEntities > 0 && liveEntities == 0 && snapshot.IsCompleted))
                {
                    Plugin?.DetachFromBase(presetName, snapshot, chooseNewBlueprint: true);
                    Blueprint = Plugin?.LoadBlueprint(snapshot.FileName) ?? Blueprint;
                    TC = null;
                    PlaceStatus = BuildPlaceStatus.NeedRevalidation;
                    StartPlaceSearch();
                    return;
                }

                if (!snapshot.IsCompleted)
                {
                    if (liveEntities == 0)
                    {
                        ResetEmptyUnfinishedBase();
                    }
                    else
                    {
                        if (staleEntities > 0) RematchUnfinishedSteps();
                        RollBackLostTail();
                    }
                }
                CollectStandingAhead();
                if (snapshot.BuildingID != 0) BuildingManager.server.LoadBuildingID(snapshot.BuildingID);

                if (TC != null && TC.authorizedPlayers != null && !TC.authorizedPlayers.Contains(bot.userID))
                {
                    TC.authorizedPlayers.Add(bot.userID);
                    TC.SendNetworkUpdate();
                }
                SetTurretsAuthorization(bot.userID, true);
                AnnounceBase(bot, TC);

                Vector3 savedStart = snapshot.StartPos.ToVector3();
                if (savedStart != Vector3.zero)
                {
                    PlaceWorldPos = savedStart;
                    PlaceRotation = Quaternion.Euler(snapshot.StartRot.ToVector3());
                    PlaceStatus = BuildPlaceStatus.Found;
                    NotePlaceFound();
                    if (liveEntities > 0)
                    {
                        TryCompleteBase();
                        if (snapshot.IsCompleted && TC != null && !TC.IsDestroyed) BackfillPlacedSteps();
                    }
                    else if (!LeaveFarEmptyPlace() && !ValidatePlaceClearingObstacles())
                    {
                        if (snapshot.Progress > 0)
                        {
                            Plugin?.ResetSnapshotForRelocation(snapshot);
                            TC = null;
                        }
                        PlaceStatus = BuildPlaceStatus.NeedRevalidation;
                        StartPlaceSearch();
                    }
                }
                else
                {
                    StartPlaceSearch();
                }
            }

            private void ResetEmptyUnfinishedBase()
            {
                BuildingSnapshot snap = Snapshot;
                if (snap.Progress == 0 && snap.BuildingID == 0 && snap.PlacedEntitySteps.Count == 0 && snap.MissingSteps.Count == 0) return;
                Plugin?.UnwatchBuilding(snap.BuildingID, snap);
                snap.BuildingID = 0;
                snap.Progress = 0;
                snap.PlacedEntityIDs.Clear();
                snap.PlacedEntitySteps.Clear();
                snap.MissingSteps.Clear();
                snap.RestorePlacedTimes.Clear();
                snap.RestoreFailures.Clear();
                snap.RespawnPos = default;
                snap.SavePending = true;
                TC = null;
            }

            private void RollBackLostTail()
            {
                BuildingSnapshot snap = Snapshot;
                if (snap.Progress <= 0) return;
                List<int> missing = snap.MissingSteps;
                while (missing.Count > 0 && missing[missing.Count - 1] >= snap.Progress) missing.RemoveAt(missing.Count - 1);
                int from = snap.Progress;
                while (snap.Progress > 0 && missing.Count > 0 && missing[missing.Count - 1] == snap.Progress - 1)
                {
                    missing.RemoveAt(missing.Count - 1);
                    snap.Progress--;
                }
                if (snap.Progress == from) return;
                snap.SavePending = true;
            }

            internal void RematchUnfinishedSteps()
            {
                BuildingSnapshot snap = Snapshot;
                Vector3 origin = snap.StartPos.ToVector3();
                if (origin == Vector3.zero) return;
                int count = Blueprint.Entities.Count;
                bool[] matched = new bool[count];
                Dictionary<ulong, int> placedSteps = MatchLiveParts(count, origin, Quaternion.Euler(snap.StartRot.ToVector3()), matched,
                    out int liveCount);
                if (liveCount == 0 || placedSteps.Count * 2 < liveCount)
                {
                    Debug.LogWarning<RNPCsBuildersAddon>("[Init] Build order changed, but most parts of unfinished base match no blueprint step - step numbers kept: bot={0} preset={1} matched={2} live={3} progress={4}/{5}",
                        Bot?.displayName ?? "?", PresetName, placedSteps.Count, liveCount, snap.Progress, count);
                    return;
                }
                int from = snap.Progress;
                int progress = Mathf.Min(from, count);
                for (int step = 0; step < progress; step++)
                {
                    if (matched[step]) continue;
                    progress = step;
                    break;
                }
                snap.PlacedEntitySteps = placedSteps;
                snap.MissingSteps.Clear();
                snap.Progress = progress;
                snap.SavePending = true;
            }

            private Dictionary<ulong, int> MatchLiveParts(int count, Vector3 origin, Quaternion rotation, bool[] matched, out int liveCount)
            {
                var cellsByPrefab = new Dictionary<string, Dictionary<Vector3Int, List<int>>>();
                for (int step = 0; step < count; step++)
                {
                    BlueprintEntity be = Blueprint.Entities[step];
                    if (!cellsByPrefab.TryGetValue(be.PrefabName, out var cells))
                        cellsByPrefab[be.PrefabName] = cells = new Dictionary<Vector3Int, List<int>>();
                    Vector3Int cell = RestoreMatchCell(origin + rotation * be.LocalPos);
                    if (!cells.TryGetValue(cell, out var steps)) cells[cell] = steps = new List<int>();
                    steps.Add(step);
                    if (!be.OnGround) continue;
                    Vector3Int ground = RestoreMatchCell(Blueprint.StepWorldPos(be, origin, rotation));
                    if (ground == cell) continue;
                    if (!cells.TryGetValue(ground, out steps)) cells[ground] = steps = new List<int>();
                    steps.Add(step);
                }

                var oldSteps = Snapshot.PlacedEntitySteps;
                var placedSteps = new Dictionary<ulong, int>();
                var live = new List<BaseEntity>(Snapshot.PlacedEntityIDs.Count);
                int liveIDCount = 0;
                for (int i = 0; i < Snapshot.PlacedEntityIDs.Count; i++)
                {
                    ulong id = Snapshot.PlacedEntityIDs[i];
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(id)) is not BaseEntity entity || entity.IsDestroyed)
                    {
                        Plugin?._entityToPreset.Remove(id);
                        Snapshot.RestorePlacedTimes.Remove(id);
                        continue;
                    }
                    Snapshot.PlacedEntityIDs[liveIDCount++] = id;
                    live.Add(entity);
                    if (oldSteps.TryGetValue(id, out int step) && step >= 0 && step < count && !matched[step]
                        && entity.PrefabName == Blueprint.Entities[step].PrefabName
                        && Blueprint.StepMatchDistanceSqr(Blueprint.Entities[step], origin, rotation, entity.transform.position) <= 0.3f * 0.3f)
                    {
                        placedSteps[id] = step;
                        matched[step] = true;
                    }
                }

                Snapshot.PlacedEntityIDs.RemoveRange(liveIDCount, Snapshot.PlacedEntityIDs.Count - liveIDCount);
                for (int i = 0; i < live.Count; i++)
                {
                    BaseEntity entity = live[i];
                    ulong id = entity.net.ID.Value;
                    if (placedSteps.ContainsKey(id) || !cellsByPrefab.TryGetValue(entity.PrefabName, out var cells)) continue;
                    Vector3 pos = entity.transform.position;
                    Vector3Int cell = RestoreMatchCell(pos);
                    int best = -1;
                    float bestDistance = 0.3f * 0.3f;
                    for (int x = -1; x <= 1; x++)
                        for (int y = -1; y <= 1; y++)
                            for (int z = -1; z <= 1; z++)
                            {
                                if (!cells.TryGetValue(cell + new Vector3Int(x, y, z), out var steps)) continue;
                                for (int j = 0; j < steps.Count; j++)
                                {
                                    int step = steps[j];
                                    if (matched[step]) continue;
                                    float distance = Blueprint.StepMatchDistanceSqr(Blueprint.Entities[step], origin, rotation, pos);
                                    if (distance > bestDistance || (distance == bestDistance && best >= 0 && step > best)) continue;
                                    best = step;
                                    bestDistance = distance;
                                }
                            }
                    if (best < 0) continue;
                    matched[best] = true;
                    placedSteps[id] = best;
                }
                liveCount = live.Count;
                return placedSteps;
            }

            private void CollectStandingAhead()
            {
                _standingAhead.Clear();
                BuildingSnapshot snap = Snapshot;
                if (snap == null || snap.IsCompleted) return;
                foreach (KeyValuePair<ulong, int> pair in snap.PlacedEntitySteps)
                    if (pair.Value >= snap.Progress) _standingAhead[pair.Value] = pair.Key;
            }

            internal bool IsStandingStep(int step) => _standingAhead.ContainsKey(step);

            internal bool TryCountStandingStep(int step)
            {
                if (_standingAhead.Count == 0 || Snapshot == null || !_standingAhead.TryGetValue(step, out ulong id)) return false;
                _standingAhead.Remove(step);
                BaseEntity part = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                if (part == null || part.IsDestroyed || !Snapshot.PlacedEntitySteps.TryGetValue(id, out int mapped) || mapped != step)
                {
                    Snapshot.MissingSteps.Remove(step);
                    return false;
                }
                Snapshot.Progress++;
                Snapshot.SavePending = true;
                return true;
            }

            private void BackfillPlacedSteps()
            {
                if (Blueprint == null || Snapshot == null) return;
                int count = Mathf.Min(Snapshot.Progress, Blueprint.Entities.Count);
                bool[] matched = new bool[count];
                Dictionary<ulong, int> placedSteps = MatchLiveParts(count, PlaceWorldPos, PlaceRotation, matched, out int liveCount);
                Snapshot.PlacedEntitySteps = placedSteps;
                Snapshot.MissingSteps.Clear();
                if (placedSteps.Count == 0 || placedSteps.Count * 2 < liveCount)
                {
                    Debug.LogWarning<RNPCsBuildersAddon>("[Restore] Backfill skipped: bot={0} matched={1} live={2} steps={3}",
                        Bot?.displayName ?? "?", placedSteps.Count, liveCount, count);
                    Plugin?.SaveSnapshot(PresetName, Snapshot);
                    return;
                }
                for (int step = 0; step < count; step++)
                {
                    if (matched[step]) continue;
                    BlueprintEntity be = Blueprint.Entities[step];
                    BaseEntity existing = FindExistingStepPart(be, Blueprint.StepWorldPos(be, PlaceWorldPos, PlaceRotation),
                        PlaceRotation * Quaternion.Euler(be.LocalRotEuler));
                    if (existing != null)
                    {
                        AdoptStepPart(existing, step);
                        matched[step] = true;
                        continue;
                    }
                    if (TryResolveBuildGrade(be, Setup?.Building, out _, out _)) Snapshot.QueueMissingStep(step);
                }
                Plugin?.SaveSnapshot(PresetName, Snapshot);
            }

            internal bool TryCompleteBase()
            {
                if (Blueprint == null || Snapshot == null || Snapshot.IsCompleted || Snapshot.Progress < Blueprint.Entities.Count) return false;
                Snapshot.IsCompleted = true;
                ReleaseStabilityGuard(Snapshot);
                Plugin?.SaveSnapshot(PresetName, Snapshot);
                return true;
            }

            private float _nextCompletionCheck;

            private void TickBaseCompletion()
            {
                if (Snapshot == null || Snapshot.IsCompleted || Blueprint == null || Snapshot.Progress < Blueprint.Entities.Count) return;
                float now = Time.realtimeSinceStartup;
                if (now < _nextCompletionCheck) return;
                _nextCompletionCheck = now + 1f;
                if (IsBuildStateActive()) return;
                TryCompleteBase();
            }

            private bool IsBuildStateActive()
            {
                BaseBrainCustomNpc brain = Bot != null ? Bot.GetComponent<BaseBrainCustomNpc>() : null;
                return brain?.StateMachine is IFSM fsm && fsm.GetCurrentState() is BuilderBuildState;
            }

            private static void ReleaseStabilityGuard(BuildingSnapshot snap)
            {
                if (snap?.PlacedEntityIDs == null) return;
                for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
                {
                    BaseNetworkable net = BaseNetworkable.serverEntities.Find(new NetworkableId(snap.PlacedEntityIDs[i]));
                    if (net is not StabilityEntity se || se.IsDestroyed) continue;
                    se.grounded = BuilderBuildState.IsPrefabGrounded(se);
                    se.InitializeSupports();
                    se.UpdateStability();
                }
            }

            private static Vector3Int RestoreMatchCell(Vector3 pos)
                => new Vector3Int(Mathf.FloorToInt(pos.x / 0.3f), Mathf.FloorToInt(pos.y / 0.3f), Mathf.FloorToInt(pos.z / 0.3f));

            public bool IsCupboardStep(int step)
            {
                if (Blueprint == null || step < 0 || step >= Blueprint.Entities.Count) return false;
                GameObject prefab = GameManager.server.FindPrefab(Blueprint.Entities[step].PrefabName);
                return prefab != null && prefab.GetComponent<BuildingPrivlidge>() != null;
            }

            public BaseEntity FindRestoreObstacle(BlueprintEntity be, Vector3 worldPos, Quaternion worldRot)
            {
                Collider[] hits = Physics.OverlapBox(worldPos + worldRot * be.PrefabBounds.center, be.PrefabBounds.extents,
                    worldRot, LayerMask.GetMask("Construction", "Deployed"), QueryTriggerInteraction.Ignore);
                for (int i = 0; i < hits.Length; i++)
                {
                    BaseEntity entity = hits[i]?.GetComponentInParent<BaseEntity>();
                    if (entity == null || entity.IsDestroyed || IsPlaceCreature(entity)
                        || (entity is not BuildingBlock && entity is not BuildingPrivlidge)) continue;
                    if (!IsPlacedEntity(entity)) return entity;
                }
                return null;
            }

            public BaseEntity FindExistingStepPart(BlueprintEntity be, Vector3 worldPos, Quaternion worldRot)
            {
                if (Snapshot == null || be == null) return null;
                Collider[] hits = Physics.OverlapBox(worldPos + worldRot * be.PrefabBounds.center, be.PrefabBounds.extents, worldRot,
                    LayerMask.GetMask("Construction", "Deployed", "Transparent", "Default"), QueryTriggerInteraction.Ignore);
                ulong botId = Bot != null ? Bot.userID : 0UL;
                for (int i = 0; i < hits.Length; i++)
                {
                    BaseEntity entity = hits[i]?.GetComponentInParent<BaseEntity>();
                    if (entity == null || entity.IsDestroyed || entity.net == null
                        || entity.PrefabName != be.PrefabName
                        || (entity.transform.position - worldPos).sqrMagnitude > 0.3f * 0.3f
                        || Snapshot.PlacedEntitySteps.ContainsKey(entity.net.ID.Value)) continue;
                    if (IsOwnedBySnapshot(Snapshot, entity, botId) || IsInSnapshotBuilding(Snapshot, entity)) return entity;
                }
                return null;
            }

            public void AdoptStepPart(BaseEntity entity, int step)
            {
                ulong id = entity.net.ID.Value;
                if (!Snapshot.PlacedEntityIDs.Contains(id)) Snapshot.PlacedEntityIDs.Add(id);
                Snapshot.PlacedEntitySteps[id] = step;
                if (Plugin != null) Plugin._entityToPreset[id] = PresetName;
            }

            private void OnDestroy()
            {
                CancelPlaceSearch();
                if (_leftBuilding != 0) Plugin?.UnwatchBuilding(_leftBuilding, null);
                if (Snapshot != null) Snapshot.IsAttached = false;
                Plugin = null;
                Bot = null;
                Setup = null;
                Blueprint = null;
                Snapshot = null;
                TC = null;
            }

            #endregion

            #region Build Place Search

            public void StartPlaceSearch()
            {
                if (Blueprint == null || Blueprint.LocalBounds.size == Vector3.zero) return;
                if (PlaceStatus == BuildPlaceStatus.Searching) return;
                if (Time.realtimeSinceStartup < _nextRetryAt) return;

                CancelPlaceSearch();
                CancellationTokenSource cts = new CancellationTokenSource();
                CancellationToken token = cts.Token;
                _searchCts = cts;
                PlaceStatus = BuildPlaceStatus.Searching;
                Blueprint bp = Blueprint;
                PluginTask.Run(async () => await SearchPlaceAsync(cts, token, bp), cts);
            }

            public void CancelPlaceSearch()
            {
                if (_searchCts == null) return;
                PluginTask.CancelTask(_searchCts);
                PluginTask.RemoveToken(_searchCts);
                _searchCts = null;
            }

            private void CancelOwnPlaceSearch(CancellationTokenSource cts)
            {
                if (ReferenceEquals(_searchCts, cts)) CancelPlaceSearch();
            }

            private async Task SearchPlaceAsync(CancellationTokenSource cts, CancellationToken token, Blueprint bp)
            {
                bool IsStale() => token.IsCancellationRequested || !ReferenceEquals(Blueprint, bp);
                Interlocked.Increment(ref _activePlaceSearches);
                try
                {
                    PlaceSearchRun run = new PlaceSearchRun(this, bp);
                    while (true)
                    {
                        if (IsStale()) return;
                        PlaceTick tick = await PluginTask.NextTickAsync(() => IsStale() ? PlaceTick.Stale : run.Step());
                        if (IsStale()) return;
                        if (tick == PlaceTick.Found)
                        {
                            if (PlaceStatus == BuildPlaceStatus.Found) CancelOwnPlaceSearch(cts);
                            return;
                        }
                        if (tick != PlaceTick.Continue) return;
                        await Task.Yield();
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning<RNPCsBuildersAddon>("[FindPlace] Place search error (reset to retry): {0}", ex);
                    await PluginTask.NextTickAsync(() => { if (!IsStale()) FailPlaceSearch(); return 0; });
                }
                finally
                {
                    Interlocked.Decrement(ref _activePlaceSearches);
                }
            }

            private enum PlaceTick
            {
                Continue,
                Found,
                Done,
                Stale,
            }

            private sealed class PlaceSearchRun
            {
                private readonly BuilderController _owner;

                private readonly Blueprint _bp;

                private readonly PlaceRingWalker _walker = new PlaceRingWalker();

                private readonly PlaceMissList _misses = new PlaceMissList();

                private bool _ready;

                private Vector3 _searchCenter;

                private Vector3 _lostPlace;

                private float _mainRadius, _maxRadius, _step, _farStep;

                private float _maxSlope, _footprintRadius;

                private Vector3 _planCenter;

                private int _checkLayers, _preventMask;

                private int _topologyCost, _fitCost;

                private bool _anchorOpen;

                private Vector3 _anchorCenter, _anchorGround, _anchorBase;

                private int _rotStep;

                private bool _anchorFitted;

                private bool _anchorReached;

                private readonly Vector3[] _cutOff = new Vector3[MainlandCutOffCapacity];
                private int _cutOffCount, _cutOffNext;

                private Vector3 _fitPos;
                private Quaternion _fitRot = Quaternion.identity;

                public PlaceSearchRun(BuilderController owner, Blueprint bp)
                {
                    _owner = owner;
                    _bp = bp;
                }

                public PlaceTick Step()
                {
                    BuilderController c = _owner;
                    if (c.Bot == null || !c.Bot.IsAlive())
                    {
                        c.FailPlaceSearch();
                        return PlaceTick.Done;
                    }
                    double started = Time.realtimeSinceStartupAsDouble;
                    float shareMs = Mathf.Max(PlaceMinShareMs, PlaceFrameBudgetMs / Mathf.Max(1, _activePlaceSearches));
                    double deadline = started + shareMs / 1000d;
                    if (!_ready) Init();

                    INavigator navigator = c.Bot.navigator;
                    Vector3 botPos = c.Bot.transform.position;
                    Vector3 botOnMesh = botPos;
                    bool reachChecked = navigator != null && navigator.GetNearestNavmeshPosition(botPos, out botOnMesh, PlaceReachBotSnap);
                    int spent = 0;
                    int units = 0;
                    PlaceTick result = PlaceTick.Continue;
                    while (units == 0 || Time.realtimeSinceStartupAsDouble < deadline)
                    {
                        if (!_anchorOpen)
                        {
                            if (!_walker.TryNext(out Vector3 center))
                            {
                                result = PlaceTick.Done;
                                break;
                            }
                            units++;
                            if (!OpenAnchor(center, navigator, ref spent)) continue;
                        }
                        if (!_anchorFitted)
                        {
                            CheckRotations(deadline, ref spent, ref units);
                            if (!_anchorFitted)
                            {
                                if (_rotStep >= PlaceRotationCount) _anchorOpen = false;
                                continue;
                            }
                        }
                        if (units > 0 && Time.realtimeSinceStartupAsDouble >= deadline) break;
                        units++;
                        if (!_anchorReached)
                        {
                            spent += PlaceCostPath;
                            if (reachChecked && !navigator.HasWorldPath(botOnMesh, _anchorGround))
                            {
                                CloseAnchor();
                                continue;
                            }
                            _anchorReached = true;
                            if (Time.realtimeSinceStartupAsDouble >= deadline) break;
                            units++;
                        }
                        MainlandCheck mainland = CheckMainland(navigator, _anchorGround, ref spent);
                        CloseAnchor();
                        if (mainland == MainlandCheck.CutOff || mainland == MainlandCheck.SameCutOff)
                        {
                            continue;
                        }
                        result = PlaceTick.Found;
                        break;
                    }

                    if (result == PlaceTick.Found) return CommitFound() ? PlaceTick.Found : PlaceTick.Done;
                    if (result == PlaceTick.Done) CommitNotFound();
                    return result;
                }

                private void Init()
                {
                    _ready = true;
                    BuilderController c = _owner;
                    SetupBuildBot setup = c.Setup;
                    _searchCenter = c.Bot.transform.position;
                    _lostPlace = c.LostPlace;
                    _mainRadius = Mathf.Max(0f, setup.MaxBaseRadius);
                    _maxRadius = c.PlaceSearchRange;
                    _step = PlaceGridStep(_bp);
                    _farStep = Mathf.Max(_step, PlaceFarGridStep);
                    _maxSlope = setup.MaxTerrainSlopeDeg;
                    _footprintRadius = FootprintRadius(_bp);
                    _planCenter = new Vector3(_bp.LocalBounds.center.x, 0f, _bp.LocalBounds.center.z);
                    _checkLayers = LayerMask.GetMask("World", "Construction", "Deployed", "Prevent Building", "Tree", "Player (Server)");
                    _preventMask = LayerMask.GetMask("Prevent Building");
                    const float topologySpacing = PlaceTopologyRadius * 1.4142f;
                    int nx = Mathf.Max(1, Mathf.CeilToInt(_bp.LocalBounds.size.x / topologySpacing));
                    int nz = Mathf.Max(1, Mathf.CeilToInt(_bp.LocalBounds.size.z / topologySpacing));
                    _topologyCost = (nx + 1) * (nz + 1) * PlaceCostTopologyPoint;
                    _fitCost = PlaceCostFitQueries + _bp.TerrainPointCount + _bp.Foundations.Count * 4 * PlaceCostWaterQuery;
                    _walker.Reset(_searchCenter, Mathf.Min(PlaceMinCenterDistance, _mainRadius), _step, _farStep, _mainRadius, _maxRadius);
                }

                private bool OpenAnchor(Vector3 center, INavigator navigator, ref int spent)
                {
                    if (_lostPlace != Vector3.zero && Vector3Ex.Distance2D(center, _lostPlace) < LostPlaceClearance) return false;
                    center.y = TerrainMeta.HeightMap.GetHeight(center);
                    PlaceReject cheap = CheckPlaceCenter(center, _maxSlope, _footprintRadius, _preventMask, ref spent);
                    if (cheap != PlaceReject.None) return false;
                    spent += PlaceCostNavmesh;
                    Vector3 ground = center;
                    if (navigator != null && !navigator.GetNearestNavmeshPosition(center, out ground, PlaceNavSampleRange)) return false;
                    _anchorOpen = true;
                    _anchorFitted = false;
                    _anchorReached = false;
                    _anchorCenter = center;
                    _anchorGround = ground;
                    _anchorBase = new Vector3(center.x, center.y - _bp.LocalBounds.min.y, center.z);
                    _rotStep = 0;
                    if (!_bp.HasTerrainChecks) SweepWithoutTerrainChecks(ref spent);
                    return true;
                }

                private Vector3 OriginFor(Quaternion rot) => _anchorBase - rot * _planCenter;

                private void CheckRotations(double deadline, ref int spent, ref int units)
                {
                    while (_rotStep < PlaceRotationCount && (units == 0 || Time.realtimeSinceStartupAsDouble < deadline))
                    {
                        units++;
                        int rotStep = _rotStep++;
                        Quaternion rot = Quaternion.Euler(0f, rotStep * PlaceRotationStepDeg, 0f);
                        Vector3 origin = OriginFor(rot);
                        float stop = _misses.Count > 0 ? _misses.Best + PlaceMissSlack : float.PositiveInfinity;
                        bool range = TryGetFoundationLiftRange(_bp, origin, rot, stop, out float lo, out float hi, out int samples);
                        spent += samples;
                        if (!range)
                        {
                            float excess = lo - hi;
                            if (excess < stop) _misses.Offer(excess, _anchorCenter);
                            continue;
                        }
                        spent += _topologyCost;
                        if (FootprintOnForbiddenTopology(_bp, origin, rot)) continue;
                        float lift = lo + Mathf.Min(FoundationLiftMargin, (hi - lo) * 0.5f);
                        Vector3 lifted = origin + Vector3.up * lift;
                        spent += _fitCost;
                        if (_owner.CheckPlaceAt(_bp, lifted, rot, _checkLayers) != PlaceReject.None) continue;
                        _fitPos = lifted;
                        _fitRot = rot;
                        _anchorFitted = true;
                        return;
                    }
                }

                private void SweepWithoutTerrainChecks(ref int spent)
                {
                    int blocked = 0;
                    for (int r = 0; r < PlaceRotationCount; r++)
                    {
                        Quaternion rot = Quaternion.Euler(0f, r * PlaceRotationStepDeg, 0f);
                        spent += _topologyCost;
                        if (FootprintOnForbiddenTopology(_bp, OriginFor(rot), rot)) blocked |= 1 << r;
                    }
                    _rotStep = PlaceRotationCount;
                    float maxLift = Mathf.Min(_bp.LocalBounds.size.y, NoFoundationMaxLift);
                    for (float yOff = 0f; blocked != PlaceAllRotations && yOff <= maxLift; yOff += NoFoundationLiftStep)
                    {
                        for (int r = 0; r < PlaceRotationCount; r++)
                        {
                            if ((blocked & (1 << r)) != 0) continue;
                            Quaternion rot = Quaternion.Euler(0f, r * PlaceRotationStepDeg, 0f);
                            Vector3 lifted = OriginFor(rot) + Vector3.up * yOff;
                            spent += _fitCost;
                            if (_owner.CheckPlaceAt(_bp, lifted, rot, _checkLayers) != PlaceReject.None) continue;
                            _fitPos = lifted;
                            _fitRot = rot;
                            _anchorFitted = true;
                            return;
                        }
                    }
                }

                private void CloseAnchor()
                {
                    _anchorOpen = false;
                    _anchorFitted = false;
                    _anchorReached = false;
                }

                private MainlandCheck CheckMainland(INavigator navigator, Vector3 ground, ref int spent)
                {
                    if (navigator == null)
                    {
                        return MainlandCheck.Skipped;
                    }
                    if (!MainlandAnchors.EnsureBuilt())
                    {
                        return MainlandCheck.Skipped;
                    }
                    float reachSqr = MainlandCutOffReach * MainlandCutOffReach;
                    for (int i = 0; i < _cutOffCount; i++)
                    {
                        Vector3 cut = _cutOff[i];
                        float dx = cut.x - ground.x, dz = cut.z - ground.z;
                        if (dx * dx + dz * dz > reachSqr) continue;
                        spent += PlaceCostPath;
                        if (!navigator.HasWorldPath(ground, cut)) continue;
                        return MainlandCheck.SameCutOff;
                    }
                    bool tried = false;
                    Vector3 firstRaw = Vector3.zero;
                    for (int k = 0; k < MainlandAnchorPaths; k++)
                    {
                        float avoidRadius = k == 0 ? 0f : MainlandAnchorAltGap;
                        if (!TrySnapAnchor(navigator, ground, firstRaw, avoidRadius, ref spent, out Vector3 anchor, out Vector3 raw)) break;
                        if (k == 0) firstRaw = raw;
                        tried = true;
                        spent += PlaceCostPath;
                        if (navigator.HasWorldPath(ground, anchor)) return MainlandCheck.Connected;
                    }
                    if (!tried)
                    {
                        return MainlandCheck.NoAnchorOnMesh;
                    }
                    _cutOff[_cutOffNext] = ground;
                    _cutOffNext = (_cutOffNext + 1) % MainlandCutOffCapacity;
                    if (_cutOffCount < MainlandCutOffCapacity) _cutOffCount++;
                    return MainlandCheck.CutOff;
                }

                private static bool TrySnapAnchor(INavigator navigator, Vector3 ground, Vector3 avoid, float avoidRadius, ref int spent,
                    out Vector3 anchor, out Vector3 raw)
                {
                    anchor = Vector3.zero;
                    raw = Vector3.zero;
                    for (int t = 0; t < MainlandAnchorSnapTries; t++)
                    {
                        int index = MainlandAnchors.FindNearest(ground, avoid, avoidRadius);
                        if (index < 0) return false;
                        raw = MainlandAnchors.Get(index);
                        spent += PlaceCostNavmesh;
                        if (navigator.GetNearestNavmeshPosition(raw, out anchor, MainlandAnchorSnap)) return true;
                        MainlandAnchors.MarkUnusable(index);
                    }
                    return false;
                }

                private bool CommitFound()
                {
                    BuilderController c = _owner;
                    if (c.Bot == null || !c.Bot.IsAlive() || c.Snapshot == null)
                    {
                        c.FailPlaceSearch();
                        return false;
                    }
                    c.PlaceWorldPos = _fitPos;
                    c.PlaceRotation = _fitRot;
                    c.PlaceStatus = BuildPlaceStatus.Found;
                    c.NotePlaceFound();
                    c.Snapshot.StartPos = SerializableVector3.FromVector3(_fitPos);
                    c.Snapshot.StartRot = SerializableVector3.FromVector3(_fitRot.eulerAngles);
                    c.Plugin?.SaveSnapshot(c.PresetName, c.Snapshot);
                    return true;
                }

                private void CommitNotFound()
                {
                    BuilderController c = _owner;
                    c.FailPlaceSearch();
                    c._lastMisses.CopyFrom(_misses);
                    c._lastMissesBlueprint = _bp;
                    if (c.Bot != null && c.Bot.IsAlive()) c.NotePlaceSearchFailed(c.Bot.transform.position);
                }
            }

            internal const int PlaceRotationCount = 8;

            internal const float PlaceRotationStepDeg = 45f;

            private const int PlaceAllRotations = (1 << PlaceRotationCount) - 1;

            private enum MainlandCheck
            {
                Skipped,
                Connected,
                CutOff,
                SameCutOff,
                NoAnchorOnMesh,
            }

            private const float MainlandAnchorSpacing = 60f;

            private const float MainlandMonumentMargin = 15f;

            private const float MainlandAnchorSnap = 5f;

            private const int MainlandAnchorSnapTries = 4;

            private const int MainlandAnchorPaths = 2;

            private const float MainlandAnchorAltGap = 150f;

            private const float MainlandCutOffReach = 60f;

            private const int MainlandCutOffCapacity = 32;

            private static class MainlandAnchors
            {
                private static readonly List<Vector3> Points = new List<Vector3>();
                private static readonly List<bool> Unusable = new List<bool>();

                private static bool _built;

                internal static bool EnsureBuilt()
                {
                    if (_built) return Points.Count > 0;
                    if (TerrainMeta.Path == null || TerrainMeta.HeightMap == null) return false;
                    _built = true;
                    CollectRoads(TerrainMeta.Path.Roads);
                    if (Points.Count == 0) CollectMonuments(TerrainMeta.Path.Monuments);
                    for (int i = 0; i < Points.Count; i++) Unusable.Add(false);
                    if (Points.Count == 0)
                        Debug.LogWarning<RNPCsBuildersAddon>("[FindPlace] No mainland anchors on this map (no roads, no large land monuments) - places are not checked for a walkable link to the mainland");
                    return Points.Count > 0;
                }

                private static void CollectRoads(List<PathList> roads)
                {
                    if (roads == null) return;
                    for (int r = 0; r < roads.Count; r++)
                    {
                        Vector3[] points = roads[r]?.Path?.Points;
                        if (points == null || points.Length == 0) continue;
                        AddAnchor(points[0]);
                        float walked = 0f;
                        for (int i = 1; i < points.Length; i++)
                        {
                            walked += BuilderBuildState.HorizontalGap(points[i - 1], points[i]);
                            if (walked < MainlandAnchorSpacing) continue;
                            walked = 0f;
                            AddAnchor(points[i]);
                        }
                    }
                }

                private static void CollectMonuments(List<MonumentInfo> monuments)
                {
                    if (monuments == null) return;
                    for (int m = 0; m < monuments.Count; m++)
                    {
                        MonumentInfo info = monuments[m];
                        if (info == null) continue;
                        if (info.Type != MonumentType.Airport && info.Type != MonumentType.Town && info.Type != MonumentType.Radtown) continue;
                        Transform t = info.transform;
                        Vector3 center = t.position + t.rotation * info.Bounds.center;
                        Vector3 e = info.Bounds.extents;
                        for (int side = 0; side < 4; side++)
                        {
                            Vector3 offset = side == 0 ? new Vector3(e.x + MainlandMonumentMargin, 0f, 0f)
                                : side == 1 ? new Vector3(-e.x - MainlandMonumentMargin, 0f, 0f)
                                : side == 2 ? new Vector3(0f, 0f, e.z + MainlandMonumentMargin)
                                : new Vector3(0f, 0f, -e.z - MainlandMonumentMargin);
                            Vector3 p = center + t.rotation * offset;
                            if (TerrainMeta.OutOfBounds(p)) continue;
                            p.y = TerrainMeta.HeightMap.GetHeight(p);
                            if (WaterLevel.GetWaterDepth(p, true, false) > 0f) continue;
                            Points.Add(p);
                        }
                    }
                }

                private static void AddAnchor(Vector3 point)
                {
                    point.y = Mathf.Max(point.y, TerrainMeta.HeightMap.GetHeight(point));
                    Points.Add(point);
                }

                internal static int FindNearest(Vector3 pos, Vector3 avoid, float avoidRadius)
                {
                    int best = -1;
                    float bestSqr = float.MaxValue;
                    float avoidSqr = avoidRadius * avoidRadius;
                    for (int i = 0; i < Points.Count; i++)
                    {
                        if (Unusable[i]) continue;
                        Vector3 p = Points[i];
                        if (avoidRadius > 0f)
                        {
                            float ax = p.x - avoid.x, az = p.z - avoid.z;
                            if (ax * ax + az * az < avoidSqr) continue;
                        }
                        float dx = p.x - pos.x, dz = p.z - pos.z;
                        float sqr = dx * dx + dz * dz;
                        if (sqr >= bestSqr) continue;
                        bestSqr = sqr;
                        best = i;
                    }
                    return best;
                }

                internal static Vector3 Get(int index) => Points[index];

                internal static void MarkUnusable(int index) => Unusable[index] = true;
            }

            private const float PlaceGridStepMin = 2f;

            private const float PlaceGridStepMax = 4f;

            private const float PlaceFarGridStep = 4f;

            private const float PlaceMinCenterDistance = 10f;

            private const float PlaceFrameBudgetMs = 2f;

            private const float PlaceMinShareMs = 0.25f;

            private const int PlaceCostCenter = 20;
            private const int PlaceCostPhysics = 50;
            private const int PlaceCostNavmesh = 100;
            private const int PlaceCostTopologyPoint = 4;
            private const int PlaceCostFitQueries = 500;
            private const int PlaceCostWaterQuery = 2;
            private const int PlaceCostPath = 3000;

            private const float PlaceMissSlack = 0.25f;

            internal const float PlaceMaxWaterDepth = 3f;

            private static int _activePlaceSearches;

            private static readonly Collider[] PlaceOverlapHits = new Collider[64];

            private static readonly int PreventBuildingMask = LayerMask.GetMask("Prevent Building");

            internal static float PlaceGridStep(Blueprint bp)
                => Mathf.Clamp(Mathf.Min(bp.LocalBounds.size.x, bp.LocalBounds.size.z) * 0.25f, PlaceGridStepMin, PlaceGridStepMax);

            internal static float FootprintRadius(Blueprint bp)
            {
                Vector3 e = bp.LocalBounds.extents;
                return Mathf.Sqrt(e.x * e.x + e.z * e.z);
            }

            internal static PlaceReject CheckPlaceCenter(Vector3 center, float maxSlope, float footprintRadius, int preventMask, ref int cost)
            {
                cost += PlaceCostCenter;
                if (TerrainMeta.OutOfBounds(center)) return PlaceReject.OffMap;
                if ((TerrainMeta.TopologyMap.GetTopology(center) & PlaceForbiddenTopology) != 0) return PlaceReject.Topology;
                if (TerrainMeta.HeightMap.GetSlope(center) > maxSlope) return PlaceReject.Slope;
                if (WaterLevel.GetWaterDepth(center, true, false) > PlaceMaxWaterDepth) return PlaceReject.Water;
                cost += PlaceCostPhysics;
                int count = Physics.OverlapSphereNonAlloc(center, footprintRadius, PlaceOverlapHits, preventMask, QueryTriggerInteraction.Collide);
                if (HasNonCreatureHit(PlaceOverlapHits, count)) return PlaceReject.Prevent;
                return PlaceReject.None;
            }

            internal static float BestTerrainExcess(Blueprint bp, Vector3 center, float bound)
            {
                Vector3 basePos = new Vector3(center.x, center.y - bp.LocalBounds.min.y, center.z);
                Vector3 planCenter = new Vector3(bp.LocalBounds.center.x, 0f, bp.LocalBounds.center.z);
                float best = bound;
                for (int r = 0; r < PlaceRotationCount; r++)
                {
                    Quaternion rot = Quaternion.Euler(0f, r * PlaceRotationStepDeg, 0f);
                    TryGetFoundationLiftRange(bp, basePos - rot * planCenter, rot, Mathf.Max(0f, best), out float lo, out float hi, out _);
                    float excess = lo - hi;
                    if (excess < best) best = excess;
                }
                return best;
            }

            private static bool IsPlaceCreature(BaseEntity entity) => entity is BaseNpc || (entity is BasePlayer player && !player.IsSleeping());

            private static bool IsSleepingPlayer(BaseEntity entity) => entity is BasePlayer player && player.IsSleeping();

            private static bool HasNonCreatureHit(Collider[] hits, int count)
            {
                for (int i = 0; i < count; i++)
                    if (!IsPlaceCreature(hits[i]?.GetComponentInParent<BaseEntity>())) return true;
                return false;
            }

            private void FailPlaceSearch()
            {
                PlaceStatus = BuildPlaceStatus.NoPlaceAvailable;
                _nextRetryAt = Time.realtimeSinceStartup + RetryCooldownSeconds;
            }

            private const float FoundationLiftMargin = 0.2f;

            private const float NoFoundationMaxLift = 2f;

            private const float NoFoundationLiftStep = 0.25f;

            private const int PlaceForbiddenTopology = TerrainTopology.ROAD | TerrainTopology.RAIL | TerrainTopology.MONUMENT;

            private const float PlaceTopologyRadius = 3f;

            private static bool FootprintOnForbiddenTopology(Blueprint bp, Vector3 anchorPos, Quaternion anchorRot)
            {
                TerrainTopologyMap map = TerrainMeta.TopologyMap;
                if (map == null) return false;
                Bounds b = bp.LocalBounds;
                const float spacing = PlaceTopologyRadius * 1.4142f;
                int nx = Mathf.Max(1, Mathf.CeilToInt(b.size.x / spacing));
                int nz = Mathf.Max(1, Mathf.CeilToInt(b.size.z / spacing));
                for (int ix = 0; ix <= nx; ix++)
                {
                    for (int iz = 0; iz <= nz; iz++)
                    {
                        Vector3 local = new Vector3(b.min.x + b.size.x * ix / nx, b.center.y, b.min.z + b.size.z * iz / nz);
                        if ((map.GetTopology(anchorPos + anchorRot * local, PlaceTopologyRadius) & PlaceForbiddenTopology) != 0) return true;
                    }
                }
                List<BlueprintEntity> entities = bp.Entities;
                for (int i = 0; i < entities.Count; i++)
                {
                    Vector3 local = entities[i].LocalPos;
                    if (local.x >= b.min.x && local.x <= b.max.x && local.z >= b.min.z && local.z <= b.max.z) continue;
                    if ((map.GetTopology(anchorPos + anchorRot * local, PlaceTopologyRadius) & PlaceForbiddenTopology) != 0) return true;
                }
                return false;
            }

            private static PlaceReject CheckFoundationsOnGround(Blueprint bp, Vector3 anchorPos, Quaternion anchorRot)
            {
                var order = bp.TerrainOrder;
                for (int i = 0; i < order.Count; i++)
                {
                    BlueprintEntity be = order[i];
                    Vector3 entityPos = anchorPos + anchorRot * be.LocalPos;
                    Quaternion entityRot = anchorRot * Quaternion.Euler(be.LocalRotEuler);
                    FoundationTerrainChecks checks = be.TerrainChecks;
                    for (int k = 0; k < checks.InTerrain.Length; k++)
                    {
                        Vector3 world = entityPos + entityRot * checks.InTerrain[k];
                        if (TerrainMeta.HeightMap.GetHeight(world) < world.y) return PlaceReject.GroundRecheck;
                    }
                    for (int k = 0; k < checks.AboveTerrain.Length; k++)
                    {
                        Vector3 world = entityPos + entityRot * checks.AboveTerrain[k];
                        if (TerrainMeta.HeightMap.GetHeight(world) >= world.y) return PlaceReject.GroundRecheck;
                    }
                }
                var founds = bp.Foundations;
                for (int i = 0; i < founds.Count; i++)
                {
                    BlueprintEntity be = founds[i];
                    Vector3 entityPos = anchorPos + anchorRot * be.LocalPos;
                    Quaternion entityRot = anchorRot * Quaternion.Euler(be.LocalRotEuler);
                    Vector3 c = be.PrefabBounds.center;
                    Vector3 e = be.PrefabBounds.extents;
                    for (int k = 0; k < 4; k++)
                    {
                        Vector3 corner = c + new Vector3(k < 2 ? e.x : -e.x, e.y, (k & 1) == 0 ? e.z : -e.z);
                        if (WaterLevel.GetWaterDepth(entityPos + entityRot * corner, true, false) > 0f) return PlaceReject.FoundationWater;
                    }
                }
                return PlaceReject.None;
            }

            private static bool TryGetFoundationLiftRange(Blueprint bp, Vector3 anchorPos, Quaternion anchorRot, float stopExcess,
                out float lo, out float hi, out int samples)
            {
                lo = float.NegativeInfinity;
                hi = float.PositiveInfinity;
                samples = 0;
                if (stopExcess < 0f) stopExcess = 0f;
                TerrainHeightMap heightMap = TerrainMeta.HeightMap;
                List<BlueprintEntity> order = bp.TerrainOrder;
                for (int i = 0; i < order.Count; i++)
                {
                    BlueprintEntity be = order[i];
                    FoundationTerrainChecks checks = be.TerrainChecks;
                    Vector3 entityPos = anchorPos + anchorRot * be.LocalPos;
                    Quaternion entityRot = anchorRot * Quaternion.Euler(be.LocalRotEuler);
                    for (int k = 0; k < checks.InTerrain.Length; k++)
                    {
                        Vector3 world = entityPos + entityRot * checks.InTerrain[k];
                        float gap = heightMap.GetHeight(world) - world.y;
                        if (gap < hi) hi = gap;
                    }
                    for (int k = 0; k < checks.AboveTerrain.Length; k++)
                    {
                        Vector3 world = entityPos + entityRot * checks.AboveTerrain[k];
                        float gap = heightMap.GetHeight(world) - world.y;
                        if (gap > lo) lo = gap;
                    }
                    samples += checks.InTerrain.Length + checks.AboveTerrain.Length;
                    if (lo - hi >= stopExcess) return false;
                }
                return lo < hi;
            }

            private PlaceReject CheckPlaceAt(Blueprint bp, Vector3 anchorPos, Quaternion anchorRot, int checkLayers)
            {
                TestPosition = anchorPos;
                TestRotation = anchorRot;

                PlaceReject ground = CheckFoundationsOnGround(bp, anchorPos, anchorRot);
                if (ground != PlaceReject.None) return ground;

                Vector3 boxCenter = anchorPos + anchorRot * bp.LocalBounds.center;
                Collider[] hits = Physics.OverlapBox(boxCenter, bp.LocalBounds.extents, anchorRot, checkLayers, QueryTriggerInteraction.Ignore);
                if (HasNonCreatureHit(hits, hits.Length)) return PlaceReject.Obstacle;
                if (HasFixedDefaultLayerHit(boxCenter, bp.LocalBounds.extents, anchorRot)) return PlaceReject.Obstacle;
                int prevent = Physics.OverlapBoxNonAlloc(boxCenter, bp.LocalBounds.extents, PlaceOverlapHits, anchorRot, PreventBuildingMask,
                    QueryTriggerInteraction.Collide);
                if (HasNonCreatureHit(PlaceOverlapHits, prevent)) return PlaceReject.Prevent;
                if (FailsBuildingProximity(bp, anchorPos, anchorRot)) return PlaceReject.Proximity;

                return FindForeignPrivilegeInZone(bp, anchorPos, anchorRot, Snapshot?.BuildingID ?? 0) == null ? PlaceReject.None : PlaceReject.Privilege;
            }

            private static readonly int ProximityMask = LayerMask.GetMask("Construction");
            private static readonly Collider[] ProximityHits = new Collider[64];
            private static readonly List<Vector3> ProximityBlocks = new List<Vector3>();

            private const float ProximityCheckRange = 6f;

            internal bool FailsBuildingProximity(Blueprint bp, Vector3 anchorPos, Quaternion anchorRot)
            {
                if (Bot == null || Bot.IsDestroyed) return false;
                Vector3 boxCenter = anchorPos + anchorRot * bp.LocalBounds.center;
                Vector3 extents = bp.LocalBounds.extents + Vector3.one * ProximityCheckRange;
                int count = Physics.OverlapBoxNonAlloc(boxCenter, extents, ProximityHits, anchorRot, ProximityMask, QueryTriggerInteraction.Ignore);
                ProximityBlocks.Clear();
                for (int i = 0; i < count; i++)
                {
                    BuildingBlock block = ProximityHits[i] != null ? ProximityHits[i].ToBaseEntity() as BuildingBlock : null;
                    if (block != null && !block.IsDestroyed) ProximityBlocks.Add(block.transform.position);
                    ProximityHits[i] = null;
                }
                if (ProximityBlocks.Count == 0) return false;

                const float rangeSqr = ProximityCheckRange * ProximityCheckRange;
                List<BlueprintEntity> entities = bp.Entities;
                for (int i = 0; i < entities.Count; i++)
                {
                    BlueprintEntity be = entities[i];
                    if (!be.IsBuildingBlock) continue;
                    Vector3 pos = anchorPos + anchorRot * be.LocalPos;
                    bool near = false;
                    for (int k = 0; k < ProximityBlocks.Count && !near; k++)
                        near = (ProximityBlocks[k] - pos).sqrMagnitude <= rangeSqr;
                    if (!near) continue;
                    Construction construction = PrefabAttribute.server.Find<Construction>(StringPool.Get(be.PrefabName));
                    if (construction == null) continue;
                    if (BuildingProximity.Check(Bot, construction, pos, anchorRot * Quaternion.Euler(be.LocalRotEuler))) return true;
                }
                return false;
            }

            private const float PrivilegeZoneRange = 16f;

            private BuildingPrivlidge FindForeignPrivilegeInZone(Blueprint bp, Vector3 anchorPos, Quaternion anchorRot, uint ownBuildingId)
            {
                if (bp == null || bp.LocalBounds.size == Vector3.zero) return null;
                uint tcBuildingId = TC != null && !TC.IsDestroyed ? TC.buildingID : 0;
                OBB whole = new OBB(anchorPos, anchorRot, bp.LocalBounds);
                List<BuildingBlock> near = Pool.Get<List<BuildingBlock>>();
                List<OBB> blockBounds = null;
                try
                {
                    Vis.Entities(whole.position, PrivilegeZoneRange + whole.extents.magnitude, near, Layers.Mask.Construction, QueryTriggerInteraction.Collide);
                    for (int i = 0; i < near.Count; i++)
                    {
                        BuildingBlock block = near[i];
                        if (block == null || block.IsDestroyed) continue;
                        uint id = block.buildingID;
                        if (id != 0 && (id == ownBuildingId || id == tcBuildingId)) continue;
                        OBB foreign = block.WorldSpaceBounds();
                        if (whole.Distance(foreign) > PrivilegeZoneRange) continue;
                        BuildingPrivlidge priv = block.GetBuilding()?.GetDominatingBuildingPrivilege();
                        if (priv == null || priv.IsDestroyed || priv == TC) continue;

                        if (blockBounds == null)
                        {
                            blockBounds = Pool.Get<List<OBB>>();
                            for (int k = 0; k < bp.Entities.Count; k++)
                            {
                                BlueprintEntity be = bp.Entities[k];
                                if (!be.IsBuildingBlock) continue;
                                blockBounds.Add(new OBB(anchorPos + anchorRot * be.LocalPos, anchorRot * Quaternion.Euler(be.LocalRotEuler), be.PrefabBounds));
                            }
                        }
                        for (int k = 0; k < blockBounds.Count; k++)
                            if (blockBounds[k].Distance(foreign) <= PrivilegeZoneRange) return priv;
                    }
                    return null;
                }
                finally
                {
                    Pool.FreeUnmanaged(ref near);
                    if (blockBounds != null) Pool.FreeUnmanaged(ref blockBounds);
                }
            }

            public bool ValidateCurrentPlace()
            {
                ulong botId = Bot != null ? Bot.userID : 0;
                if (Blueprint == null || Blueprint.LocalBounds.size == Vector3.zero)
                {
                    return false;
                }
                if (FootprintOnForbiddenTopology(Blueprint, PlaceWorldPos, PlaceRotation)) return false;

                int layers = LayerMask.GetMask("World", "Construction", "Deployed", "Prevent Building", "Tree");
                Vector3 boxCenter = PlaceWorldPos + PlaceRotation * Blueprint.LocalBounds.center;
                Collider[] hits = Physics.OverlapBox(boxCenter, Blueprint.LocalBounds.extents, PlaceRotation, layers, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < hits.Length; i++)
                {
                    BaseEntity be = hits[i]?.GetComponentInParent<BaseEntity>();
                    if (be is DebrisEntity || IsPlaceCreature(be)) continue;
                    if (be != null && be.IsDestroyed) continue;
                    if (be == null || be.OwnerID != botId)
                    {
                        return false;
                    }
                }

                if (HasFixedDefaultLayerHit(boxCenter, Blueprint.LocalBounds.extents, PlaceRotation))
                {
                    return false;
                }

                Collider[] preventHits = Physics.OverlapBox(boxCenter, Blueprint.LocalBounds.extents, PlaceRotation, LayerMask.GetMask("Prevent Building"), QueryTriggerInteraction.Collide);
                for (int i = 0; i < preventHits.Length; i++)
                {
                    BaseEntity be = preventHits[i]?.GetComponentInParent<BaseEntity>();
                    if (be is DebrisEntity || IsPlaceCreature(be)) continue;
                    if (be != null && be.IsDestroyed) continue;
                    if (be == null || be.OwnerID != botId)
                    {
                        return false;
                    }
                }

                return ValidatePlacePrivilege();
            }

            public bool ValidatePlacePrivilege()
            {
                if (Blueprint == null || Blueprint.LocalBounds.size == Vector3.zero) return true;
                ulong botId = Bot != null ? Bot.userID : 0;
                BuildingPrivlidge foreignPriv = FindForeignPrivilegeOnPlace(botId);
                if (foreignPriv != null)
                {
                    return false;
                }

                return true;
            }

            private BuildingPrivlidge FindForeignPrivilegeOnPlace(ulong botId)
            {
                uint buildingID = Snapshot?.BuildingID ?? 0;
                if (buildingID != 0)
                {
                    BuildingManager.Building building = BuildingManager.server.GetBuilding(buildingID);
                    if (building?.buildingPrivileges != null)
                    {
                        for (int i = 0; i < building.buildingPrivileges.Count; i++)
                        {
                            BuildingPrivlidge own = building.buildingPrivileges[i];
                            if (own == null || own.IsDestroyed || own.OwnerID == botId || own == TC) continue;
                            return own;
                        }
                    }
                }

                return FindForeignPrivilegeInZone(Blueprint, PlaceWorldPos, PlaceRotation, buildingID);
            }

            public bool ValidatePlaceClearingObstacles()
            {
                if (ValidateCurrentPlace()) return true;
                int removed = ClearRemovableObstacles();
                if (removed == 0) return false;
                bool valid = ValidateCurrentPlace();
                return valid;
            }

            private int ClearRemovableObstacles()
            {
                if (Blueprint == null || Blueprint.LocalBounds.size == Vector3.zero) return 0;
                ulong botId = Bot != null ? Bot.userID : 0;
                int layers = LayerMask.GetMask("World", "Construction", "Deployed", "Prevent Building", "Tree");
                Vector3 boxCenter = PlaceWorldPos + PlaceRotation * Blueprint.LocalBounds.center;
                Collider[] hits = Physics.OverlapBox(boxCenter, Blueprint.LocalBounds.extents, PlaceRotation, layers, QueryTriggerInteraction.Ignore);
                Collider[] preventHits = Physics.OverlapBox(boxCenter, Blueprint.LocalBounds.extents, PlaceRotation, LayerMask.GetMask("Prevent Building"), QueryTriggerInteraction.Collide);

                List<BaseEntity> targets = Pool.Get<List<BaseEntity>>();
                try
                {
                    if (!CollectRemovableHits(hits, botId, targets) || !CollectRemovableHits(preventHits, botId, targets)
                        || FindForeignPrivilegeOnPlace(botId) != null)
                    {
                        return 0;
                    }

                    int removed = 0;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        BaseEntity target = targets[i];
                        if (target == null || target.IsDestroyed) continue;
                        RemoveForeignEntity(target);
                        removed++;
                    }
                    return removed;
                }
                finally
                {
                    Pool.FreeUnmanaged(ref targets);
                }
            }

            private bool CollectRemovableHits(Collider[] hits, ulong botId, List<BaseEntity> targets, bool ignoreDebris = false)
            {
                for (int i = 0; i < hits.Length; i++)
                {
                    BaseEntity be = hits[i]?.GetComponentInParent<BaseEntity>();
                    if (be != null && (be.OwnerID == botId || be.IsDestroyed || IsPlaceCreature(be) || (ignoreDebris && be is DebrisEntity))) continue;
                    BaseEntity target = ResolveRemovableTarget(be, botId);
                    if (target == null) return false;
                    if (!targets.Contains(target)) targets.Add(target);
                }
                return true;
            }

            private bool HasFixedDefaultLayerHit(Vector3 center, Vector3 extents, Quaternion rotation)
            {
                ulong botId = Bot != null ? Bot.userID : 0;
                Collider[] hits = Physics.OverlapBox(center, extents, rotation, LayerMask.GetMask("Default"), QueryTriggerInteraction.Ignore);
                List<BaseEntity> removable = Pool.Get<List<BaseEntity>>();
                try
                {
                    return !CollectRemovableHits(hits, botId, removable, ignoreDebris: true);
                }
                finally
                {
                    Pool.FreeUnmanaged(ref removable);
                }
            }

            public bool ClearBuildStepObstacles(BlueprintEntity be, Vector3 worldPos, Quaternion worldRot, out bool creature)
            {
                creature = false;
                Vector3 center = worldPos + worldRot * be.PrefabBounds.center;
                Collider[] creatures = Physics.OverlapBox(center, be.PrefabBounds.extents, worldRot,
                    LayerMask.GetMask("Player (Server)", "AI"), QueryTriggerInteraction.Ignore);
                for (int i = 0; i < creatures.Length; i++)
                {
                    BaseEntity entity = creatures[i]?.GetComponentInParent<BaseEntity>();
                    if (entity == null || entity.IsDestroyed || entity == Bot) continue;
                    if (IsSleepingPlayer(entity)) return false;
                    if (!IsPlaceCreature(entity)) continue;
                    creature = true;
                    return false;
                }

                ulong botId = Bot != null ? Bot.userID : 0;
                int layers = LayerMask.GetMask("World", "Construction", "Deployed", "Prevent Building", "Tree",
                    "Vehicle Large", "Vehicle Detailed", "Vehicle World", "Default");
                Collider[] hits = Physics.OverlapBox(center, be.PrefabBounds.extents, worldRot, layers, QueryTriggerInteraction.Ignore);
                Collider[] preventHits = Physics.OverlapBox(center, be.PrefabBounds.extents, worldRot,
                    LayerMask.GetMask("Prevent Building"), QueryTriggerInteraction.Collide);
                List<BaseEntity> targets = Pool.Get<List<BaseEntity>>();
                try
                {
                    if (!CollectRemovableHits(hits, botId, targets, ignoreDebris: true) || !CollectRemovableHits(preventHits, botId, targets, ignoreDebris: true))
                        return false;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        BaseEntity target = targets[i];
                        if (target == null || target.IsDestroyed) continue;
                        RemoveForeignEntity(target);
                    }
                    return true;
                }
                finally
                {
                    Pool.FreeUnmanaged(ref targets);
                }
            }

            private BaseEntity ResolveRemovableTarget(BaseEntity entity, ulong botId)
            {
                const int MaxParentDepth = 16;
                if (entity == null || IsPlacedEntity(entity)) return null;
                BaseEntity target = entity;
                BaseEntity parent = entity.GetParentEntity();
                for (int depth = 0; parent != null && depth < MaxParentDepth; depth++)
                {
                    if (parent.OwnerID == botId || IsPlacedEntity(parent)) break;
                    target = parent;
                    parent = parent.GetParentEntity();
                }
                return IsRemovableForeignEntity(target) ? target : null;
            }

            private bool IsPlacedEntity(BaseEntity entity)
            {
                List<ulong> ids = Snapshot?.PlacedEntityIDs;
                return ids != null && entity.net != null && ids.Contains(entity.net.ID.Value);
            }

            private static bool IsRemovableForeignEntity(BaseEntity entity)
            {
                if (entity is BasePlayer || entity is BaseNpc || entity is BaseMountable) return false;
                if (entity is StabilityEntity || entity is IPrivilege || entity is LegacyShelter) return false;
                if (entity is DebrisEntity || entity is BaseLadder || entity is DroppedItemContainer || entity is WorldItem || entity is BaseLock
                    || entity is GrowableEntity || entity is CollectibleEntity) return true;
                return entity is DecayEntity;
            }

            private void RemoveForeignEntity(BaseEntity target)
            {
                if (target is CollectibleEntity collectible && Bot != null)
                {
                    Bot.SignalBroadcast(BaseEntity.Signal.Gesture, "pickup_item", null);
                    collectible.DoPickup(Bot, false);
                    if (collectible.IsDestroyed) return;
                }
                target.Kill();
            }

            #endregion
        }

        public class Blueprint
        {
            public List<BlueprintEntity> Entities = new List<BlueprintEntity>();

            public readonly List<BlueprintEntity> Foundations = new List<BlueprintEntity>();

            public bool HasTerrainChecks;

            public readonly List<BlueprintEntity> TerrainOrder = new List<BlueprintEntity>();

            public int TerrainPointCount;

            private const float TerrainOrderTierWeight = 10f;

            private const float TerrainOrderTierTolerance = 0.05f;

            public Bounds LocalBounds;

            private static readonly Dictionary<string, Bounds> _prefabBoundsCache = new Dictionary<string, Bounds>();

            private static readonly Dictionary<uint, FoundationTerrainChecks> _terrainChecksCache = new Dictionary<uint, FoundationTerrainChecks>();

            private const float DetachedLinkDistance = 12f;

            private const int DetachedLogLimit = 10;

            public static Blueprint FromCopyPaste(CopyPasteFile raw, string fileName, List<string> skippedPrefabs = null)
            {
                Blueprint bp = new Blueprint();
                if (raw?.Entities == null) return bp;

                List<BlueprintEntity> entities = new List<BlueprintEntity>(raw.Entities.Count);
                Dictionary<string, int> notPlaceable = null;
                for (int i = 0; i < raw.Entities.Count; i++)
                {
                    CopyPasteEntityData d = raw.Entities[i];
                    if (d == null || string.IsNullOrEmpty(d.PrefabName)) continue;
                    if (IsSkippedPrefab(skippedPrefabs, d.PrefabName))
                    {
                        continue;
                    }
                    if (!IsPlayerPlaceable(d.PrefabName))
                    {
                        CountPrefab(ref notPlaceable, d.PrefabName);
                        continue;
                    }

                    List<ItemAmount>[] gradeCosts = ComputeGradeCosts(d.PrefabName, d.Grade);
                    BlueprintEntity be = new BlueprintEntity
                    {
                        PrefabName = d.PrefabName,
                        SkinID = d.SkinID,
                        LocalPos = ParseVec3(d.Pos),
                        LocalRotEuler = ParseVec3(d.Rot) * Mathf.Rad2Deg,
                        Flags = d.Flags,
                        Grade = d.Grade,
                        Priority = ComputePriority(d.PrefabName),
                        GradeCosts = gradeCosts,
                        Cost = gradeCosts != null ? gradeCosts[d.Grade.Value] : null,
                        PrefabBounds = ResolvePrefabBounds(d.PrefabName),
                    };
                    entities.Add(be);
                }
                if (notPlaceable != null)
                    Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] Objects a player cannot build or place (monument or world objects in the CopyPaste file) dropped from the blueprint: file={0} prefabs={1}",
                        fileName, DescribePrefabCounts(notPlaceable));
                DropDetachedEntities(entities, fileName);

                entities.Sort(CompareBuildOrder);
                OrderRunsByProximity(entities);
                bp.Entities = entities;

                for (int i = 0; i < entities.Count; i++)
                {
                    BlueprintEntity be = entities[i];
                    if (!be.IsBuildingBlock || string.IsNullOrEmpty(be.PrefabName)) continue;
                    if (!be.PrefabName.Contains("/foundation")) continue;
                    be.TerrainChecks = ResolveTerrainChecks(be.PrefabName);
                    if (be.TerrainChecks != null) bp.HasTerrainChecks = true;
                    bp.Foundations.Add(be);
                }
                if (bp.HasTerrainChecks) AddEntranceChecks(bp);
                OrderTerrainChecks(bp);
                MarkGroundParts(bp);

                List<Vector3> pts = Pool.Get<List<Vector3>>();
                for (int i = 0; i < entities.Count; i++)
                {
                    BlueprintEntity be = entities[i];
                    if (!be.IsBuildingBlock) continue;
                    Quaternion rot = Quaternion.Euler(be.LocalRotEuler);
                    Vector3 c = be.PrefabBounds.center;
                    Vector3 e = be.PrefabBounds.extents;
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                                pts.Add(be.LocalPos + rot * (c + new Vector3(sx * e.x, sy * e.y, sz * e.z)));
                }
                Bounds combined = pts.Count > 0 ? new Bounds(pts[0], Vector3.zero) : new Bounds(Vector3.zero, Vector3.zero);
                for (int i = 1; i < pts.Count; i++) combined.Encapsulate(pts[i]);
                Pool.FreeUnmanaged(ref pts);
                bp.LocalBounds = combined;
                int sealedCeilings = MarkSealedCeilings(bp);
                if (sealedCeilings > 0)
                {
                    entities.Sort(CompareBuildOrder);
                    OrderRunsByProximity(entities);
                }
                return bp;
            }

            private static int MarkSealedCeilings(Blueprint bp)
            {
                SealGrid grid = new SealGrid();
                BuildingSnapshot all = new BuildingSnapshot();
                for (int i = 0; i < bp.Entities.Count; i++) all.PlacedEntitySteps[(ulong)(i + 1)] = i;
                int marked = 0;
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity be = bp.Entities[i];
                    string name = be.PrefabName;
                    bool triangle = name.Contains("/floor.triangle/");
                    if (!triangle && !name.Contains("/floor/")) continue;
                    Vector3 below = PlanCenter(be) + Vector3.down * 3f;
                    if (!grid.Prepare(bp, all, below.y)) return marked;
                    if (!grid.InPlan(below) || grid.Query(below, false) != SealGrid.Side.Closed) continue;
                    be.SealedBelow = true;
                    marked++;
                }
                return marked;
            }

            private static bool IsSkippedPrefab(List<string> skippedPrefabs, string prefabName)
            {
                if (skippedPrefabs == null) return false;
                for (int i = 0; i < skippedPrefabs.Count; i++)
                {
                    string key = skippedPrefabs[i];
                    if (!string.IsNullOrWhiteSpace(key) && PrefabMatches(key.Trim(), prefabName)) return true;
                }
                return false;
            }

            private static bool IsPlayerPlaceable(string prefabName)
            {
                GameObject prefab = GameManager.server.FindPrefab(prefabName);
                if (prefab == null) return false;
                return prefab.GetComponent<BuildingBlock>() != null || DeployItemName(prefabName) != null;
            }

            private static void CountPrefab(ref Dictionary<string, int> counts, string prefabName)
            {
                counts ??= new Dictionary<string, int>();
                counts.TryGetValue(prefabName, out int count);
                counts[prefabName] = count + 1;
            }

            private static string DescribePrefabCounts(Dictionary<string, int> counts)
            {
                StringBuilder sb = new StringBuilder();
                foreach (KeyValuePair<string, int> pair in counts)
                {
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(PrefabShortName(pair.Key)).Append(" x").Append(pair.Value);
                }
                return sb.ToString();
            }

            private static Bounds ResolvePrefabBounds(string prefabName)
            {
                if (string.IsNullOrEmpty(prefabName)) return new Bounds(Vector3.zero, Vector3.one);
                if (_prefabBoundsCache.TryGetValue(prefabName, out Bounds cached)) return cached;

                Bounds result = new Bounds(Vector3.zero, Vector3.one);
                GameObject prefab = GameManager.server.FindPrefab(prefabName);
                BaseEntity entity = prefab != null ? prefab.GetComponent<BaseEntity>() : null;
                if (entity != null && entity.bounds.size.sqrMagnitude > 0.0001f)
                    result = entity.bounds;
                _prefabBoundsCache[prefabName] = result;
                return result;
            }

            private static FoundationTerrainChecks ResolveTerrainChecks(string prefabName)
            {
                uint prefabID = StringPool.Get(prefabName);
                if (_terrainChecksCache.TryGetValue(prefabID, out FoundationTerrainChecks cached)) return cached;

                List<Vector3> inTerrain = new List<Vector3>();
                List<Vector3> aboveTerrain = new List<Vector3>();
                int terrainSockets = 0, grouped = 0;
                Socket_Base[] sockets = prefabID != 0 ? PrefabAttribute.server.FindAll<Socket_Base>(prefabID) : null;
                if (sockets != null)
                {
                    for (int i = 0; i < sockets.Length; i++)
                    {
                        if (sockets[i] is not Socket_Terrain socket || socket.socketMods == null) continue;
                        terrainSockets++;
                        if (inTerrain.Count + aboveTerrain.Count > 0) continue;
                        for (int m = 0; m < socket.socketMods.Length; m++)
                        {
                            if (socket.socketMods[m] is not SocketMod_TerrainCheck check) continue;
                            if (check.SocketGrouping != null) grouped++;
                            (check.wantsInTerrain ? inTerrain : aboveTerrain).Add(check.worldPosition);
                        }
                    }
                }

                FoundationTerrainChecks result = null;
                if (inTerrain.Count > 0 && aboveTerrain.Count > 0)
                {
                    result = new FoundationTerrainChecks { InTerrain = inTerrain.ToArray(), AboveTerrain = aboveTerrain.ToArray() };
                }
                else
                {
                    GameObject prefab = GameManager.server.FindPrefab(prefabName);
                    StabilityEntity stability = prefab != null ? prefab.GetComponent<StabilityEntity>() : null;
                    if (stability != null && stability.grounded)
                        Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] Grounded foundation prefab has no game terrain checks - place search checks it for water only: prefab={0} inTerrain={1} aboveTerrain={2} terrainSockets={3} grouped={4} (all required)",
                            prefabName, inTerrain.Count, aboveTerrain.Count, terrainSockets, grouped);
                }
                _terrainChecksCache[prefabID] = result;
                return result;
            }

            internal const float StepsFootMaxHang = 0.1f;

            internal const float DoorwaySillMaxRise = 1.4f;

            private const float StepsFootInset = 0.15f;

            private const float StepsFootSide = 0.5f;

            private const float BlockSide = 3f;

            private const float TriangleHeight = 2.598f;

            private const float StepsHostReach = 4f;

            private const float WallHostReach = 2f;

            private const float HostLevelSlack = 0.35f;

            private const float DoorwaySillReach = 0.9f;

            private const float WallHostDepth = 0.5f;

            private const float DoorwaySillSide = 0.4f;

            private const float FloorUnderDepth = 3.5f;

            private const float FloorUnderRise = 0.5f;

            private const float GroundPartMaxRise = 0.3f;

            private const float GroundProbeSpan = 0.9f;

            private const float EntranceAidReach = 2f;

            private const float FrameDoorReach = 0.5f;

            private static void AddEntranceChecks(Blueprint bp)
            {
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity be = bp.Entities[i];
                    if (!be.IsBuildingBlock || be.TerrainChecks != null || string.IsNullOrEmpty(be.PrefabName)) continue;
                    if (be.PrefabName.Contains("foundation.steps")) AddStepsFoot(bp, be);
                    else if (IsEntranceWall(bp, be)) AddDoorwaySill(bp, be);
                }
            }

            private static void AddStepsFoot(Blueprint bp, BlueprintEntity steps)
            {
                BlueprintEntity host = FindHostFoundation(bp, PlanCenter(steps), StepsHostReach, float.NaN);
                if (host == null)
                {
                    return;
                }
                Vector3 axis = OutwardAxis(steps, host, out float half, out Vector3 side);
                Bounds b = steps.PrefabBounds;
                Vector3 foot = new Vector3(b.center.x, 0f, b.center.z) + axis * Mathf.Max(0f, half - StepsFootInset);
                Vector3 footPlan = steps.LocalPos + Quaternion.Euler(steps.LocalRotEuler) * foot;
                BlueprintEntity floor = FindFloorUnder(bp, footPlan, steps, host);
                if (floor != null)
                {
                    return;
                }
                Vector3 drop = Vector3.down * StepsFootMaxHang;
                Vector3 offset = side * StepsFootSide;
                steps.TerrainChecks = new FoundationTerrainChecks
                {
                    InTerrain = new[] { foot + drop, foot - offset + drop, foot + offset + drop },
                    AboveTerrain = new Vector3[0],
                    Kind = TerrainCheckKind.StepsFoot
                };
            }

            private static bool IsEntranceWall(Blueprint bp, BlueprintEntity wall)
            {
                string name = wall.PrefabName;
                if (name.Contains("wall.doorway")) return true;
                if (!name.Contains("wall.frame")) return false;
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity e = bp.Entities[i];
                    if (e == wall || e.IsBuildingBlock || string.IsNullOrEmpty(e.PrefabName)) continue;
                    if (PlanDistanceSqr(e.LocalPos, wall.LocalPos) > FrameDoorReach * FrameDoorReach || Mathf.Abs(e.LocalPos.y - wall.LocalPos.y) >= 1f)
                        continue;
                    if (SealGrid.IsDoorPrefab(e.PrefabName)) return true;
                }
                return false;
            }

            private static void AddDoorwaySill(Blueprint bp, BlueprintEntity wall)
            {
                BlueprintEntity host = FindHostFoundation(bp, wall.LocalPos, WallHostReach, wall.LocalPos.y);
                if (host == null) return;
                float depth = Vector3.Dot(wall.LocalPos - PlanCenter(host), Quaternion.Euler(wall.LocalRotEuler) * Vector3.right);
                if (Mathf.Abs(depth) < WallHostDepth) return;
                Vector3 axis = depth > 0f ? Vector3.right : Vector3.left;
                Vector3 side = Vector3.forward;
                Vector3 sill = axis * DoorwaySillReach;
                Vector3 sillPlan = wall.LocalPos + Quaternion.Euler(wall.LocalRotEuler) * sill;
                if (FindFloorUnder(bp, sillPlan, wall, host) != null || HasEntranceAid(bp, sillPlan)) return;
                Vector3 drop = Vector3.down * DoorwaySillMaxRise;
                Vector3 offset = side * DoorwaySillSide;
                wall.TerrainChecks = new FoundationTerrainChecks
                {
                    InTerrain = new[] { sill + drop, sill - offset + drop, sill + offset + drop },
                    AboveTerrain = new Vector3[0],
                    Kind = TerrainCheckKind.DoorwaySill
                };
            }

            private static bool HasEntranceAid(Blueprint bp, Vector3 sillPlan)
            {
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity e = bp.Entities[i];
                    if (string.IsNullOrEmpty(e.PrefabName)) continue;
                    bool steps = e.PrefabName.Contains("foundation.steps");
                    if (!steps && !e.PrefabName.Contains("ladder.wooden.wall")) continue;
                    Vector3 at = steps ? PlanCenter(e) : e.LocalPos;
                    if (PlanDistanceSqr(at, sillPlan) <= EntranceAidReach * EntranceAidReach) return true;
                }
                return false;
            }

            private static BlueprintEntity FindHostFoundation(Blueprint bp, Vector3 pos, float reach, float level)
            {
                BlueprintEntity host = null;
                float best = reach * reach;
                for (int i = 0; i < bp.Foundations.Count; i++)
                {
                    BlueprintEntity f = bp.Foundations[i];
                    if (f.TerrainChecks == null || f.TerrainChecks.Kind != TerrainCheckKind.Game) continue;
                    if (!float.IsNaN(level) && Mathf.Abs(f.LocalPos.y - level) > HostLevelSlack) continue;
                    float d = PlanDistanceSqr(PlanCenter(f), pos);
                    if (d >= best) continue;
                    best = d;
                    host = f;
                }
                return host;
            }

            private static Vector3 OutwardAxis(BlueprintEntity be, BlueprintEntity host, out float half, out Vector3 side)
            {
                Quaternion rot = Quaternion.Euler(be.LocalRotEuler);
                Vector3 away = PlanCenter(be) - PlanCenter(host);
                float alongX = Vector3.Dot(away, rot * Vector3.right), alongZ = Vector3.Dot(away, rot * Vector3.forward);
                Vector3 e = be.PrefabBounds.extents;
                if (Mathf.Abs(alongX) >= Mathf.Abs(alongZ))
                {
                    half = e.x;
                    side = Vector3.forward;
                    return alongX >= 0f ? Vector3.right : Vector3.left;
                }
                half = e.z;
                side = Vector3.right;
                return alongZ >= 0f ? Vector3.forward : Vector3.back;
            }

            private static BlueprintEntity FindFloorUnder(Blueprint bp, Vector3 point, BlueprintEntity skipA, BlueprintEntity skipB)
            {
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity f = bp.Entities[i];
                    if (!f.IsBuildingBlock || ReferenceEquals(f, skipA) || ReferenceEquals(f, skipB) || string.IsNullOrEmpty(f.PrefabName)) continue;
                    string name = f.PrefabName;
                    if (name.Contains("foundation.steps")) continue;
                    if (!name.Contains("foundation") && !name.Contains("floor")) continue;
                    float top = f.LocalPos.y;
                    if (top > point.y + FloorUnderRise || top < point.y - FloorUnderDepth) continue;
                    if (CoversPlan(f, point)) return f;
                }
                return null;
            }

            private static bool CoversPlan(BlueprintEntity block, Vector3 point)
            {
                Vector3 q = Quaternion.Inverse(Quaternion.Euler(block.LocalRotEuler)) * (point - block.LocalPos);
                float half = BlockSide * 0.5f;
                if (block.PrefabName.Contains("triangle"))
                    return q.z >= 0f && q.z <= TriangleHeight && Mathf.Abs(q.x) <= half * (1f - q.z / TriangleHeight);
                return Mathf.Abs(q.x) <= half && Mathf.Abs(q.z) <= half;
            }

            private static void MarkGroundParts(Blueprint bp)
            {
                if (bp.Foundations.Count == 0) return;
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity be = bp.Entities[i];
                    if (be.IsBuildingBlock || string.IsNullOrEmpty(be.PrefabName) || IsMountedPart(be.PrefabName) || HasPlateUnder(bp, be.LocalPos))
                        continue;
                    BlueprintEntity nearest = null;
                    float best = float.MaxValue;
                    for (int k = 0; k < bp.Foundations.Count; k++)
                    {
                        float d = PlanDistanceSqr(PlanCenter(bp.Foundations[k]), be.LocalPos);
                        if (d >= best) continue;
                        best = d;
                        nearest = bp.Foundations[k];
                    }
                    if (nearest == null || be.LocalPos.y > nearest.LocalPos.y + GroundPartMaxRise) continue;
                    be.OnGround = true;
                }
            }

            private static bool IsMountedPart(string prefabName)
            {
                return prefabName.Contains("/wall.frame.")
                    || prefabName.Contains("/wall.window.")
                    || prefabName.Contains("shutter")
                    || prefabName.Contains("ladder")
                    || SealGrid.IsDoorPrefab(prefabName);
            }

            private static bool HasPlateUnder(Blueprint bp, Vector3 point)
            {
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity f = bp.Entities[i];
                    if (!f.IsBuildingBlock || string.IsNullOrEmpty(f.PrefabName) || f.LocalPos.y > point.y + FloorUnderRise) continue;
                    string name = f.PrefabName;
                    if (name.Contains("foundation.steps")) continue;
                    if (!name.Contains("foundation") && !name.Contains("floor")
                        && !name.Contains("/roof")) continue;
                    if (CoversPlan(f, point)) return true;
                }
                return false;
            }

            internal static Vector3 StepWorldPos(BlueprintEntity be, Vector3 origin, Quaternion rotation)
            {
                Vector3 pos = origin + rotation * be.LocalPos;
                TerrainHeightMap map = TerrainMeta.HeightMap;
                if (!be.OnGround || map == null) return pos;
                Quaternion rot = rotation * Quaternion.Euler(be.LocalRotEuler);
                Vector3 c = be.PrefabBounds.center, e = be.PrefabBounds.extents;
                Vector3 mid = pos + rot * new Vector3(c.x, 0f, c.z);
                Vector3 half = rot * (e.x >= e.z ? new Vector3(e.x, 0f, 0f) : new Vector3(0f, 0f, e.z)) * GroundProbeSpan;
                pos.y = Mathf.Min(map.GetHeight(mid), Mathf.Min(map.GetHeight(mid - half), map.GetHeight(mid + half)));
                return pos;
            }

            internal static float StepMatchDistanceSqr(BlueprintEntity be, Vector3 origin, Quaternion rotation, Vector3 pos)
            {
                float d = (origin + rotation * be.LocalPos - pos).sqrMagnitude;
                return be.OnGround ? Mathf.Min(d, (StepWorldPos(be, origin, rotation) - pos).sqrMagnitude) : d;
            }

            private static Vector3 PlanCenter(BlueprintEntity be)
            {
                Quaternion rot = Quaternion.Euler(be.LocalRotEuler);
                string name = be.PrefabName ?? string.Empty;
                if (name.Contains("triangle")) return be.LocalPos + rot * new Vector3(0f, 0f, TriangleHeight / 3f);
                if (!name.Contains("foundation.steps")
                    && (name.Contains("foundation") || name.Contains("floor")))
                    return be.LocalPos;
                return be.LocalPos + rot * be.PrefabBounds.center;
            }

            private static float PlanDistanceSqr(Vector3 a, Vector3 b)
            {
                float dx = a.x - b.x, dz = a.z - b.z;
                return dx * dx + dz * dz;
            }

            private static void OrderTerrainChecks(Blueprint bp)
            {
                List<BlueprintEntity> rest = new List<BlueprintEntity>();
                for (int i = 0; i < bp.Entities.Count; i++)
                {
                    BlueprintEntity be = bp.Entities[i];
                    if (be.TerrainChecks == null) continue;
                    rest.Add(be);
                    bp.TerrainPointCount += be.TerrainChecks.InTerrain.Length + be.TerrainChecks.AboveTerrain.Length;
                }
                if (rest.Count == 0) return;

                float cx = 0f, cz = 0f, yMin = float.MaxValue, yMax = float.MinValue;
                for (int i = 0; i < rest.Count; i++)
                {
                    Vector3 p = rest[i].LocalPos;
                    cx += p.x;
                    cz += p.z;
                    if (p.y < yMin) yMin = p.y;
                    if (p.y > yMax) yMax = p.y;
                }
                cx /= rest.Count;
                cz /= rest.Count;

                int pick = -1;
                float best = -1f;
                for (int i = 0; i < rest.Count; i++)
                {
                    Vector3 p = rest[i].LocalPos;
                    if (p.y < yMax - TerrainOrderTierTolerance) continue;
                    float d = (p.x - cx) * (p.x - cx) + (p.z - cz) * (p.z - cz);
                    if (d <= best) continue;
                    best = d;
                    pick = i;
                }
                Vector3 first = rest[pick].LocalPos;
                TakeTerrainOrder(bp, rest, pick);

                pick = -1;
                best = -1f;
                for (int i = 0; i < rest.Count; i++)
                {
                    Vector3 p = rest[i].LocalPos;
                    if (p.y > yMin + TerrainOrderTierTolerance) continue;
                    float d = (p.x - first.x) * (p.x - first.x) + (p.z - first.z) * (p.z - first.z);
                    if (d <= best) continue;
                    best = d;
                    pick = i;
                }
                if (pick >= 0) TakeTerrainOrder(bp, rest, pick);

                float[] nearest = new float[rest.Count];
                for (int i = 0; i < rest.Count; i++)
                {
                    nearest[i] = float.MaxValue;
                    for (int k = 0; k < bp.TerrainOrder.Count; k++)
                        nearest[i] = Mathf.Min(nearest[i], TerrainOrderDistance(rest[i].LocalPos, bp.TerrainOrder[k].LocalPos));
                }
                int left = rest.Count;
                while (left > 0)
                {
                    pick = 0;
                    for (int i = 1; i < left; i++)
                        if (nearest[i] > nearest[pick]) pick = i;
                    Vector3 taken = rest[pick].LocalPos;
                    bp.TerrainOrder.Add(rest[pick]);
                    left--;
                    rest[pick] = rest[left];
                    nearest[pick] = nearest[left];
                    for (int i = 0; i < left; i++)
                        nearest[i] = Mathf.Min(nearest[i], TerrainOrderDistance(rest[i].LocalPos, taken));
                }
            }

            private static void TakeTerrainOrder(Blueprint bp, List<BlueprintEntity> rest, int index)
            {
                bp.TerrainOrder.Add(rest[index]);
                rest[index] = rest[rest.Count - 1];
                rest.RemoveAt(rest.Count - 1);
            }

            private static float TerrainOrderDistance(Vector3 a, Vector3 b)
            {
                float dx = a.x - b.x, dz = a.z - b.z, dy = (a.y - b.y) * TerrainOrderTierWeight;
                return dx * dx + dz * dz + dy * dy;
            }

            private static void DropDetachedEntities(List<BlueprintEntity> entities, string fileName)
            {
                int n = entities.Count;
                if (n < 2) return;
                float[] keys = new float[n];
                int[] order = new int[n];
                int[] parent = new int[n];
                for (int i = 0; i < n; i++)
                {
                    keys[i] = entities[i].LocalPos.x;
                    order[i] = i;
                    parent[i] = i;
                }
                Array.Sort(keys, order);
                float linkSqr = DetachedLinkDistance * DetachedLinkDistance;
                for (int a = 0; a < n; a++)
                {
                    Vector3 p = entities[order[a]].LocalPos;
                    for (int b = a + 1; b < n && keys[b] - keys[a] <= DetachedLinkDistance; b++)
                    {
                        Vector3 q = entities[order[b]].LocalPos;
                        float dx = q.x - p.x, dy = q.y - p.y, dz = q.z - p.z;
                        if (dx * dx + dy * dy + dz * dz > linkSqr) continue;
                        int ra = FindGroupRoot(parent, order[a]), rb = FindGroupRoot(parent, order[b]);
                        if (ra != rb) parent[ra] = rb;
                    }
                }

                int[] size = new int[n];
                int mainRoot = -1, mainSize = 0;
                for (int i = 0; i < n; i++)
                {
                    int root = FindGroupRoot(parent, i);
                    if (++size[root] <= mainSize) continue;
                    mainSize = size[root];
                    mainRoot = root;
                }
                if (mainSize == n) return;

                List<BlueprintEntity> kept = new List<BlueprintEntity>(mainSize);
                for (int i = 0; i < n; i++)
                    if (FindGroupRoot(parent, i) == mainRoot) kept.Add(entities[i]);
                int dropped = 0;
                for (int i = 0; i < n; i++)
                {
                    if (FindGroupRoot(parent, i) == mainRoot) continue;
                    if (++dropped > DetachedLogLimit) continue;
                    BlueprintEntity be = entities[i];
                    float nearestSqr = float.MaxValue;
                    for (int k = 0; k < kept.Count; k++)
                    {
                        float sqr = (kept[k].LocalPos - be.LocalPos).sqrMagnitude;
                        if (sqr < nearestSqr) nearestSqr = sqr;
                    }
                    Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] Detached object dropped from blueprint (too far from the rest of the base): file={0} prefab={1} pos={2} nearestKept={3:0.0} m linkDistance={4:0} m",
                        fileName, be.PrefabName, be.LocalPos, Mathf.Sqrt(nearestSqr), DetachedLinkDistance);
                }
                Debug.LogWarning<RNPCsBuildersAddon>("[Blueprint] Blueprint has objects detached from the base - dropped: file={0} dropped={1} kept={2} linkDistance={3:0} m",
                    fileName, dropped, kept.Count, DetachedLinkDistance);
                entities.Clear();
                entities.AddRange(kept);
            }

            private static int FindGroupRoot(int[] parent, int i)
            {
                while (parent[i] != i)
                {
                    parent[i] = parent[parent[i]];
                    i = parent[i];
                }
                return i;
            }

            private static List<ItemAmount>[] ComputeGradeCosts(string prefabName, int? grade)
            {
                if (!grade.HasValue || grade.Value < 0 || grade.Value >= (int)BuildingGrade.Enum.Count || string.IsNullOrEmpty(prefabName)) return null;
                uint prefabID = StringPool.Get(prefabName);
                if (prefabID == 0) return null;
                ConstructionGrade[] grades = PrefabAttribute.server.FindAll<ConstructionGrade>(prefabID);
                if (grades == null || grades.Length == 0) return null;
                List<ItemAmount>[] costs = new List<ItemAmount>[grade.Value + 1];
                for (int i = 0; i < grades.Length; i++)
                {
                    BuildingGrade gradeBase = grades[i]?.gradeBase;
                    if (gradeBase == null) continue;
                    int g = (int)gradeBase.type;
                    if (g < 0 || g >= costs.Length || costs[g] != null) continue;
                    costs[g] = grades[i].CostToBuild(BuildingGrade.Enum.None);
                }
                return costs;
            }

            internal static bool IsDefensePrefab(string prefabName)
            {
                if (string.IsNullOrEmpty(prefabName)) return false;
                if (_defensePrefabs.TryGetValue(prefabName, out bool cached)) return cached;
                GameObject prefab = GameManager.server.FindPrefab(prefabName);
                BaseEntity entity = prefab != null ? prefab.GetComponent<BaseEntity>() : null;
                bool defense;
                if (entity != null) defense = entity is AutoTurret || entity is GunTrap || entity is FlameTurret || entity is SamSite;
                else
                {
                    defense = prefabName.Contains("autoturret") || prefabName.Contains("guntrap") || prefabName.Contains("flameturret") || prefabName.Contains("sam_site");
                }
                _defensePrefabs[prefabName] = defense;
                return defense;
            }

            private static readonly Dictionary<string, bool> _defensePrefabs = new Dictionary<string, bool>();

            private static int ComputePriority(string prefabName)
            {
                if (string.IsNullOrEmpty(prefabName)) return 500;

                if (prefabName.Contains("/foundation/")) return 0;
                if (prefabName.Contains("/foundation.triangle")) return 5;
                if (prefabName.Contains("/foundation.steps")) return 10;
                if (prefabName.Contains("/floor.frame")) return 15;
                if (prefabName.Contains("/floor/")) return 16;
                if (prefabName.Contains("ladder.hatch")) return 18;
                if (prefabName.Contains("/floor.triangle")) return 17;
                if (prefabName.Contains("/wall.low/")) return 20;
                if ((prefabName.Contains("/wall.frame.") && !prefabName.Contains("/wall.frame/")) || (prefabName.Contains("/wall.window.") && !prefabName.Contains("/wall.window/"))) return 40;
                if (prefabName.Contains("/wall.frame")) return 25;
                if (prefabName.Contains("/wall.window")) return 28;
                if (prefabName.Contains("/wall.doorway")) return 28;
                if (prefabName.Contains("/wall.half/")) return 30;
                if (prefabName.Contains("/wall/")) return 35;
                if (prefabName.Contains("/ramp/")) return 60;
                if (prefabName.Contains("/stairs.")) return 65;
                if (prefabName.Contains("/roof/")) return 70;
                if (prefabName.Contains("/roof.triangle")) return 75;
                if (prefabName.Contains("/door.")) return 100;
                if (prefabName.Contains("cupboard.tool")) return 1000;
                if (prefabName.Contains("sleepingbag")) return 900;
                if (IsDefensePrefab(prefabName)) return 1050;
                if (prefabName.Contains("/locks/")) return 1100;
                return 500;
            }

            internal static int SortGroup(int priority) => priority <= 10 ? 0 : (priority >= 500 ? 2 : 1);

            internal static int CompareBuildOrder(BlueprintEntity a, BlueprintEntity b)
            {
                int ga = SortGroup(a.Priority), gb = SortGroup(b.Priority);
                if (ga != gb) return ga.CompareTo(gb);
                if (ga == 0) return a.Priority.CompareTo(b.Priority);
                if (ga == 2) return a.Priority.CompareTo(b.Priority);
                int la = Mathf.RoundToInt(a.LocalPos.y / 0.3f), lb = Mathf.RoundToInt(b.LocalPos.y / 0.3f);
                if (la != lb) return la.CompareTo(lb);
                if (a.Priority != b.Priority) return a.Priority.CompareTo(b.Priority);
                return a.SealedBelow.CompareTo(b.SealedBelow);
            }

            private static void OrderRunsByProximity(List<BlueprintEntity> entities)
            {
                int start = 0;
                while (start < entities.Count)
                {
                    int end = start + 1;
                    while (end < entities.Count && CompareBuildOrder(entities[start], entities[end]) == 0) end++;
                    int first = start;
                    if (start == 0)
                    {
                        float best = float.MaxValue;
                        for (int i = start; i < end; i++)
                        {
                            float corner = entities[i].LocalPos.x + entities[i].LocalPos.z;
                            if (corner >= best) continue;
                            best = corner;
                            first = i;
                        }
                    }
                    else
                    {
                        first = NearestInPlan(entities, entities[start - 1].LocalPos, start, end);
                    }
                    SwapEntities(entities, start, first);
                    for (int i = start + 1; i < end; i++)
                        SwapEntities(entities, i, NearestInPlan(entities, entities[i - 1].LocalPos, i, end));
                    start = end;
                }
            }

            private static int NearestInPlan(List<BlueprintEntity> entities, Vector3 point, int from, int to)
            {
                int best = from;
                float bestSqr = float.MaxValue;
                for (int i = from; i < to; i++)
                {
                    Vector3 p = entities[i].LocalPos;
                    float dx = p.x - point.x, dz = p.z - point.z;
                    float sqr = dx * dx + dz * dz;
                    if (sqr >= bestSqr) continue;
                    bestSqr = sqr;
                    best = i;
                }
                return best;
            }

            private static void SwapEntities(List<BlueprintEntity> entities, int a, int b)
            {
                if (a == b) return;
                BlueprintEntity t = entities[a];
                entities[a] = entities[b];
                entities[b] = t;
            }
        }

        public class BlueprintEntity
        {
            public string PrefabName;

            public ulong SkinID;

            public Vector3 LocalPos;

            public Vector3 LocalRotEuler;

            public Dictionary<string, bool> Flags;

            public int? Grade;

            public int Priority;

            public bool SealedBelow;

            public List<ItemAmount> Cost;

            public List<ItemAmount>[] GradeCosts;

            public Bounds PrefabBounds;

            public FoundationTerrainChecks TerrainChecks;

            public bool OnGround;

            public bool IsBuildingBlock => Grade.HasValue;

            public bool IsDeployable => Blueprint.SortGroup(Priority) == 2;
        }

        public sealed class FoundationTerrainChecks
        {
            public Vector3[] InTerrain;

            public Vector3[] AboveTerrain;

            public TerrainCheckKind Kind;
        }

        public enum TerrainCheckKind
        {
            Game,

            StepsFoot,

            DoorwaySill
        }

        #endregion
    }

    public partial class RNPCsBuildersAddon
    {
        internal static bool ReachedByNavigator(INavigator nav, Vector3 botPos, Vector3 target, float radius)
        {
            if (nav == null || !nav.ReachedPosition(target)) return false;
            float dx = botPos.x - target.x, dz = botPos.z - target.z;
            return dx * dx + dz * dz <= radius * radius;
        }

        internal sealed class ApproachWaitWatch
        {
            internal const float WarnAfter = 30f;

            private bool _active;

            private float _since;

            private bool _warned;

            private float _lastNoteAt;

            private const float EpisodeGap = 1f;

            internal void Reset()
            {
                _active = false;
                _warned = false;
            }

            internal void NoteWaiting(string tag, string stateName, BasePlayer bot, INavigator navigator, bool isStuck,
                Vector3 target, Vector3 moveTarget, float radius)
            {
                if (bot == null)
                {
                    Reset();
                    return;
                }
                Vector3 botPos = bot.transform.position;
                float gap = BuilderBuildState.HorizontalGap(botPos, moveTarget);
                bool moving = navigator != null && navigator.Moving;
                if (isStuck || (moving && gap > radius))
                {
                    Reset();
                    return;
                }
                float now = Time.realtimeSinceStartup;
                float sinceLast = now - _lastNoteAt;
                _lastNoteAt = now;
                if (!_active || sinceLast > EpisodeGap)
                {
                    _active = true;
                    _warned = false;
                    _since = now;
                    return;
                }
                if (_warned || now - _since < WarnAfter) return;
                _warned = true;
                Debug.LogWarning<RNPCsBuildersAddon>("{0} State keeps waiting for navigator at target for {1:0} s: state={2} bot={3} pos={4} target={5} moveTarget={6} gapXZ={7:0.00} reachRadius={8:0.0} navMoving={9} stuck={10} | {11}",
                    tag, now - _since, stateName, Debug.Id(bot), botPos, target, moveTarget, gap, radius, moving, isStuck,
                    navigator is NavigatorNpc nav ? nav.DescribeNavState() : "navigator state unavailable");
            }
        }

        internal static void FacePoint(RoamingNpc bot, Vector3 point)
        {
            if (bot == null) return;
            Vector3 dir = point - bot.eyes.position;
            if (dir.sqrMagnitude > 0.0001f) bot.SetLookAngles(dir);
        }

        internal static bool SeesPart(RoamingNpc bot, Vector3 eyes, BaseEntity part)
        {
            Vector3 aim = HelperBaseRepair.AimPoint(part, eyes);
            float distance = Vector3.Distance(eyes, aim);
            if (distance < 0.01f) return true;
            if (!HelperBaseRepair.Trace(bot, eyes, aim, distance, out BaseEntity entity, out _)) return true;
            return entity == part;
        }

        internal sealed class BuilderHands
        {
            internal const string PlannerShortname = "building.planner";

            internal const string HammerShortname = "hammer";

            internal const float DrawSeconds = 0.5f;

            internal const string CreatedMark = "rnpcsbuildersaddon.work-tool";

            private static readonly Dictionary<string, ItemDefinition> _deployItems = new Dictionary<string, ItemDefinition>();

            private bool _borrowed;

            private ItemId _previousActive;

            private Item _held;

            private bool _heldMovedIn;

            private Item _victim;
            private int _victimSlot = -1;

            private readonly List<Item> _created = new List<Item>();

            private ItemContainer _stash;

            private const int StashCapacity = 8;

            private float _readyAt;

            private ItemDefinition _failedDef;

            private float _retryHoldAt;

            private const float HoldRetrySeconds = 5f;

            internal Item Held => _held != null && _held.IsValid() ? _held : null;

            internal HeldEntity HeldEntity => Held?.GetHeldEntity() as HeldEntity;

            internal bool IsReady => Time.realtimeSinceStartup >= _readyAt;

            internal static ItemDefinition FindDeployItem(string prefabName)
            {
                if (string.IsNullOrEmpty(prefabName)) return null;
                if (_deployItems.TryGetValue(prefabName, out ItemDefinition cached)) return cached;
                uint prefabID = StringPool.Get(prefabName);
                GameObject prefab = GameManager.server.FindPrefab(prefabName);
                BaseCombatEntity combat = prefab != null ? prefab.GetComponent<BaseCombatEntity>() : null;
                ItemDefinition found = null;
                if (combat != null)
                {
                    if (DeploysPrefab(combat.pickup.itemTarget, prefabID)) found = combat.pickup.itemTarget;
                    else if (DeploysPrefab(combat.repair.itemTarget, prefabID)) found = combat.repair.itemTarget;
                }
                if (found == null)
                {
                    ItemDefinition byName = ItemManager.FindItemDefinition(Path.GetFileNameWithoutExtension(prefabName));
                    if (DeploysPrefab(byName, prefabID)) found = byName;
                }
                _deployItems[prefabName] = found;
                return found;
            }

            private static bool DeploysPrefab(ItemDefinition def, uint prefabID)
            {
                if (def == null || prefabID == 0) return false;
                ItemModDeployable mod = def.GetComponent<ItemModDeployable>();
                return mod != null && mod.entityPrefab != null && mod.entityPrefab.isValid && mod.entityPrefab.resourceID == prefabID;
            }

            internal bool Hold(RoamingNpc bot, ItemDefinition def)
            {
                ItemContainer belt = bot?.inventory?.containerBelt;
                ItemContainer main = bot?.inventory?.containerMain;
                if (def == null || belt == null || main == null) return false;
                Item held = Held;
                if (held != null && held.parent == belt && held.info == def)
                {
                    if (bot.GetActiveItem() != held) Equip(bot, held);
                    return true;
                }
                if (_failedDef == def && Time.realtimeSinceStartup < _retryHoldAt) return false;
                if (!_borrowed)
                {
                    _borrowed = true;
                    Item active = bot.GetActiveItem();
                    _previousActive = active != null ? active.uid : default;
                }
                PutAway(bot);
                PurgeStrayCreated(bot);

                Item item = belt.FindItemByItemID(def.itemid);
                if (item == null)
                {
                    item = main.FindItemByItemID(def.itemid);
                    if (item == null && _stash != null)
                    {
                        item = _stash.FindItemByItemID(def.itemid);
                    }
                    bool created = false;
                    if (item == null)
                    {
                        item = ItemManager.Create(def, 1, 0UL);
                        if (item == null) return false;
                        item.text = CreatedMark;
                        created = true;
                    }
                    if (!PutInBelt(belt, main, item))
                    {
                        if (created) item.Remove();
                        _retryHoldAt = Time.realtimeSinceStartup + HoldRetrySeconds;
                        if (_failedDef != def)
                        {
                            _failedDef = def;
                        }
                        return false;
                    }
                    if (created) _created.Add(item);
                    _heldMovedIn = true;
                }
                _failedDef = null;
                _held = item;
                Equip(bot, item);
                return true;
            }

            internal void Empty(RoamingNpc bot)
            {
                if (bot?.inventory == null) return;
                Item held = Held;
                if (held != null && bot.GetActiveItem() == held) bot.EquipWeapon(-1);
                PutAway(bot);
            }

            internal void ConsumeHeld(RoamingNpc bot)
            {
                Item held = Held;
                if (held == null) return;
                if (held.amount <= 1)
                {
                    if (bot != null && bot.GetActiveItem() == held) bot.EquipWeapon(-1);
                    _held = null;
                    _heldMovedIn = false;
                    _created.Remove(held);
                    held.RemoveFromContainer();
                }
                held.UseItem(1);
            }

            internal void Release(RoamingNpc bot)
            {
                if (!_borrowed && _held == null && _victim == null && _created.Count == 0 && _stash == null)
                {
                    PurgeStrayCreated(bot);
                    return;
                }
                bool alive = bot != null && bot.IsAlive() && bot.inventory?.containerBelt != null;
                if (alive)
                {
                    Item active = bot.GetActiveItem();
                    bool ours = active == null || active == _held || _created.Contains(active);
                    if (active != null && ours) bot.EquipWeapon(-1);
                    PutAway(bot);
                    DestroyCreated();
                    PurgeStrayCreated(bot);
                    EmptyStash(bot);
                    if (ours && _previousActive.IsValid)
                    {
                        Item previous = bot.inventory.containerBelt.FindItemByUID(_previousActive);
                        if (previous != null)
                        {
                            bot.EquipWeapon(previous.position, false);
                        }
                    }
                }
                else
                {
                    DestroyCreated();
                    PurgeStrayCreated(bot);
                    Item own = Held;
                    ItemContainer deadBelt = bot != null ? bot.inventory?.containerBelt : null;
                    if (own != null && (!_heldMovedIn || deadBelt == null || own.parent != deadBelt)) own = null;
                    if (own != null) own.RemoveFromContainer();
                    EmptyStash(bot);
                    if (own != null) ReturnOwnToMain(bot, own);
                }
                KillStash();
                _held = null;
                _heldMovedIn = false;
                _victim = null;
                _victimSlot = -1;
                _borrowed = false;
                _previousActive = default;
                _readyAt = 0f;
                _failedDef = null;
                _retryHoldAt = 0f;
            }

            private void Equip(RoamingNpc bot, Item item)
            {
                bot.EquipWeapon(item.position, false);
                _readyAt = Time.realtimeSinceStartup + DrawSeconds;
            }

            private bool PutInBelt(ItemContainer belt, ItemContainer main, Item item)
            {
                for (int free = 0; free < belt.capacity; free++)
                {
                    if (belt.GetSlot(free) == null) return item.MoveToContainer(belt, free, false);
                }
                for (int slot = belt.capacity - 1; slot >= 0; slot--)
                {
                    Item victim = belt.GetSlot(slot);
                    if (victim == null || victim.uid == _previousActive || victim.GetHeldEntity() is MedicalTool) continue;
                    if (item.parent == main)
                    {
                        item.MoveToContainer(belt, slot, false);
                        if (item.parent != belt || item.position != slot) return false;
                    }
                    else
                    {
                        if (!victim.MoveToContainer(main, -1, false))
                        {
                            ItemContainer stash = GetStash();
                            victim.MoveToContainer(stash, -1, false);
                            if (victim.parent != stash) return false;
                        }
                        if (!item.MoveToContainer(belt, slot, false))
                        {
                            victim.MoveToContainer(belt, slot, false);
                            return false;
                        }
                    }
                    _victim = victim;
                    _victimSlot = slot;
                    return true;
                }
                return false;
            }

            private void PutAway(RoamingNpc bot)
            {
                Item held = Held;
                bool movedIn = _heldMovedIn;
                _held = null;
                _heldMovedIn = false;
                ItemContainer belt = bot?.inventory?.containerBelt;
                ItemContainer main = bot?.inventory?.containerMain;
                if (belt == null || main == null) return;
                if (held != null && movedIn && held.parent == belt)
                {
                    if (bot.GetActiveItem() == held) bot.EquipWeapon(-1);
                    if (_created.Contains(held)) StowCreated(held);
                    else held.MoveToContainer(main, -1, false);
                }
                Item victim = _victim;
                int slot = _victimSlot;
                _victim = null;
                _victimSlot = -1;
                if (victim == null || !victim.IsValid() || victim.parent == null || victim.parent == belt) return;
                if (_stash != null && victim.parent == _stash)
                {
                    ReturnParked(bot, victim, slot, false);
                    return;
                }
                if (slot < 0 || slot >= belt.capacity) return;
                victim.MoveToContainer(belt, slot, false);
            }

            private ItemContainer GetStash()
            {
                if (_stash == null)
                {
                    _stash = new ItemContainer();
                    _stash.ServerInitialize(null, StashCapacity);
                    _stash.GiveUID();
                }
                return _stash;
            }

            private void StowCreated(Item item)
            {
                ItemContainer stash = GetStash();
                if (stash.itemList.Count < StashCapacity - 1)
                {
                    item.MoveToContainer(stash, -1, false);
                    if (item.parent == stash) return;
                }
                _created.Remove(item);
                DestroyItem(item);
            }

            private void ReturnParked(RoamingNpc bot, Item item, int slot, bool drop)
            {
                ItemContainer belt = bot != null ? bot.inventory?.containerBelt : null;
                ItemContainer main = bot != null ? bot.inventory?.containerMain : null;
                if (bot == null || !bot.IsAlive()) item.RemoveFromContainer();
                if (belt != null && slot >= 0 && slot < belt.capacity && belt.GetSlot(slot) == null) item.MoveToContainer(belt, slot, false);
                if (belt != null && item.parent != belt) item.MoveToContainer(belt, -1, false);
                if (main != null && item.parent != belt && item.parent != main) item.MoveToContainer(main, -1, false);
                bool inBelt = belt != null && item.parent == belt;
                if (inBelt || (main != null && item.parent == main))
                {
                    return;
                }
                if (!drop && _stash != null && item.parent == _stash) return;
                if (bot == null)
                {
                    DestroyItem(item);
                    return;
                }
                if (bot.IsAlive() && main != null && DiscardLootStack(bot, main) && item.MoveToContainer(main, -1, false))
                {
                    return;
                }
                Vector3 dropAt = bot.GetDropPosition();
                item.Drop(dropAt, bot.GetDropVelocity());
            }

            private bool DiscardLootStack(RoamingNpc bot, ItemContainer main)
            {
                for (int i = main.itemList.Count - 1; i >= 0; i--)
                {
                    Item loot = main.itemList[i];
                    if (loot == null || loot.text == CreatedMark || !BuilderStoreState.IsStorableItem(bot, loot)) continue;
                    loot.RemoveFromContainer();
                    loot.Remove();
                    return true;
                }
                return false;
            }

            private void EmptyStash(RoamingNpc bot)
            {
                Item victim = _victim;
                int slot = _victimSlot;
                _victim = null;
                _victimSlot = -1;
                ItemContainer belt = bot != null ? bot.inventory?.containerBelt : null;
                if (victim != null && victim.IsValid() && victim.parent != null
                    && ((_stash != null && victim.parent == _stash) || (belt != null && victim.parent != belt)))
                    ReturnParked(bot, victim, slot, true);
                if (_stash == null) return;
                for (int i = _stash.itemList.Count - 1; i >= 0; i--)
                {
                    if (i >= _stash.itemList.Count) continue;
                    Item item = _stash.itemList[i];
                    if (item == null || !item.IsValid()) continue;
                    ReturnParked(bot, item, -1, true);
                }
            }

            private void ReturnOwnToMain(RoamingNpc bot, Item item)
            {
                if (bot == null)
                {
                    item.Remove();
                    return;
                }
                ItemContainer main = bot.inventory?.containerMain;
                ItemContainer belt = bot.inventory?.containerBelt;
                if (main != null && item.MoveToContainer(main, -1, false)) return;
                if (belt != null && item.MoveToContainer(belt, -1, false)) return;
                Vector3 dropAt = bot.GetDropPosition();
                item.Drop(dropAt, bot.GetDropVelocity());
            }

            private void PurgeStrayCreated(RoamingNpc bot)
            {
                if (bot?.inventory == null) return;
                PurgeStrayCreated(bot, bot.inventory.containerMain);
                PurgeStrayCreated(bot, bot.inventory.containerBelt);
            }

            private void PurgeStrayCreated(RoamingNpc bot, ItemContainer container)
            {
                if (container?.itemList == null) return;
                for (int i = container.itemList.Count - 1; i >= 0; i--)
                {
                    if (i >= container.itemList.Count) continue;
                    Item item = container.itemList[i];
                    if (item == null || item.text != CreatedMark || _created.Contains(item)) continue;
                    if (bot.IsAlive() && bot.GetActiveItem() == item) bot.EquipWeapon(-1);
                    DestroyItem(item);
                }
            }

            private void KillStash()
            {
                if (_stash == null) return;
                _stash.Kill();
                _stash = null;
            }

            private void DestroyCreated()
            {
                for (int i = 0; i < _created.Count; i++)
                {
                    Item item = _created[i];
                    if (item != null && item.IsValid()) DestroyItem(item);
                }
                _created.Clear();
            }

            private static void DestroyItem(Item item)
            {
                item.RemoveFromContainer();
                item.Remove();
            }
        }

        internal sealed class StandPointPicker
        {
            internal const float ViaArrival = 1.5f;

            internal const float ViaFinish = ViaArrival - NavigatorNpc.FinishSnapRadius;

            private const float MaxGapXZ = 2f;

            internal const float LevelTolerance = 0.5f;

            private const int CandidateCount = 4;

            private const float SpotRingFirst = 1f;

            private const float SpotRingStep = 0.5f;

            private const int SpotRingDirections = 16;

            private const float SameCandidateSqr = 0.01f;

            private const float GroundSnapRange = 3f;

            private const float ApproachAboveTerrain = 0.5f;

            internal const float BotSnapRange = 3f;

            private const float BotSnapSightHeight = 0.5f;

            private const int MaxLayeredRouteChecks = 2;

            internal static readonly int ConstructionMask = LayerMask.GetMask("Construction");

            private int _botSnapState;

            private Vector3 _botOnMesh;

            private int _layeredChecks;

            private readonly Vector3[] _points = new Vector3[CandidateCount];
            private readonly float[] _scores = new float[CandidateCount];

            private readonly float _offLevelPenaltySqr;

            private readonly float _maxGapXZ;

            private readonly float _groundMaxGapXZ;

            private Vector3 _approachClear;
            private float _approachClearGap;

            private Vector3 _approachAny;
            private float _approachAnyGap;

            private bool _hasResult;

            private Vector3 _target;

            internal bool IsVia { get; private set; }

            internal Vector3 Point { get; private set; }

            internal bool TargetRejected { get; private set; }

            internal HelperSavedNavMesh.NavPathResult Route { get; private set; }

            internal bool TargetOnSurface { get; private set; }

            internal StandPointPicker(float offLevelPenaltySqr = MaxGapXZ * MaxGapXZ, float maxGapXZ = MaxGapXZ, float groundMaxGapXZ = 0f)
            {
                _offLevelPenaltySqr = offLevelPenaltySqr;
                _maxGapXZ = maxGapXZ;
                _groundMaxGapXZ = Mathf.Max(maxGapXZ, groundMaxGapXZ);
            }

            internal bool TryGetApproach(out Vector3 point)
            {
                if (_approachClearGap < float.MaxValue)
                {
                    point = _approachClear;
                    return true;
                }
                point = _approachAnyGap < float.MaxValue ? _approachAny : Vector3.zero;
                return _approachAnyGap < float.MaxValue;
            }

            private void NoteApproach(Vector3 point, float gap, bool clear)
            {
                if (point.y - TerrainMeta.HeightMap.GetHeight(point) > ApproachAboveTerrain) return;
                if (!BuilderBuildState.BodyClearAt(point)) return;
                if (gap < _approachAnyGap)
                {
                    _approachAnyGap = gap;
                    _approachAny = point;
                }
                if (clear && gap < _approachClearGap)
                {
                    _approachClearGap = gap;
                    _approachClear = point;
                }
            }

            internal void Reset()
            {
                _hasResult = false;
                IsVia = false;
            }

            internal Vector3 Resolve(INavigator navigator, Vector3 botPos, uint buildingID, Vector3 target, out bool fresh)
            {
                fresh = false;
                if (_hasResult && (_target - target).sqrMagnitude <= SameCandidateSqr) return Point;
                fresh = true;
                return Pick(navigator, botPos, buildingID, target);
            }

            internal Vector3 Pick(INavigator navigator, Vector3 botPos, uint buildingID, Vector3 target, Func<Vector3, Vector3, bool> allows = null,
                bool ground = true)
            {
                _hasResult = true;
                _target = target;
                IsVia = TryPick(navigator, botPos, buildingID, target, allows, ground);
                if (!IsVia) Point = target;
                return Point;
            }

            private bool TryPick(INavigator navigator, Vector3 botPos, uint buildingID, Vector3 target, Func<Vector3, Vector3, bool> allows,
                bool ground)
            {
                Route = HelperSavedNavMesh.NavPathResult.None;
                TargetRejected = false;
                TargetOnSurface = false;
                _botSnapState = 0;
                _layeredChecks = 0;
                _approachClearGap = float.MaxValue;
                _approachAnyGap = float.MaxValue;
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                bool hasHouse = store.TryGet(buildingID, out HelperBuildingNavMesh.BuildingNav nav);
                if (hasHouse && store.TrySample(nav, target, out Vector3 onHouse))
                {
                    TargetOnSurface = true;
                    if (allows == null || allows(onHouse, target)) return false;
                    TargetRejected = true;
                }

                int count = 0;
                if (hasHouse)
                {
                    if (store.TryNearestSurface(nav, target, out Vector3 near)) AddCandidate(ref count, near, target, allows);
                    if (BuilderBuildState.TrySampleAtHeight(store, nav, target, out Vector3 level)) AddCandidate(ref count, level, target, allows);
                    if (BuilderBuildState.TrySampleBelow(store, nav, target, out Vector3 under)) AddCandidate(ref count, under, target, allows);
                    if (allows != null && (TargetRejected || !TargetOnSurface)
                        && TrySampleClear(store, nav, botPos, target, allows, out Vector3 clear)) AddCandidate(ref count, clear, target, allows);
                }
                if (count > 0)
                {
                    bool hasFrom = store.TrySample(nav, botPos, out Vector3 from) || store.TryNearestSurface(nav, botPos, out from);
                    for (int i = 0; i < count; i++)
                    {
                        if (hasFrom)
                        {
                            Route = store.TryBuildRoute(nav, from, _points[i], null, out _, out _);
                            if (Route != HelperSavedNavMesh.NavPathResult.Complete) continue;
                        }
                        Point = _points[i];
                        return true;
                    }
                }

                if (ground && TryPickGround(navigator, botPos, target, allows, out Vector3 onGround))
                {
                    Point = onGround;
                    return true;
                }
                return false;
            }

            private void AddCandidate(ref int count, Vector3 point, Vector3 target, Func<Vector3, Vector3, bool> allows)
            {
                if (count >= CandidateCount) return;
                float dx = point.x - target.x, dz = point.z - target.z;
                float score = dx * dx + dz * dz;
                if (score > _maxGapXZ * _maxGapXZ) return;
                if (allows != null && !allows(point, target)) return;
                if (Mathf.Abs(point.y - target.y) > LevelTolerance) score += _offLevelPenaltySqr;
                for (int i = 0; i < count; i++)
                    if ((_points[i] - point).sqrMagnitude < SameCandidateSqr) return;

                int at = count;
                while (at > 0 && _scores[at - 1] > score)
                {
                    _points[at] = _points[at - 1];
                    _scores[at] = _scores[at - 1];
                    at--;
                }
                _points[at] = point;
                _scores[at] = score;
                count++;
            }

            private bool TrySampleClear(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, Vector3 botPos, Vector3 target,
                Func<Vector3, Vector3, bool> allows, out Vector3 best)
            {
                best = target;
                for (int ring = 0; ; ring++)
                {
                    float radius = SpotRingFirst + ring * SpotRingStep;
                    if (radius > _maxGapXZ) return false;
                    float bestSqr = float.MaxValue;
                    for (int k = 0; k < SpotRingDirections; k++)
                    {
                        float angle = k * Mathf.PI * 2f / SpotRingDirections;
                        Vector3 probe = new Vector3(target.x + Mathf.Cos(angle) * radius, target.y, target.z + Mathf.Sin(angle) * radius);
                        if (!store.TrySample(nav, probe, out Vector3 hit)) continue;
                        if (BuilderBuildState.HorizontalGap(hit, target) > _maxGapXZ) continue;
                        float sqr = (hit - botPos).sqrMagnitude;
                        if (sqr >= bestSqr || !allows(hit, target)) continue;
                        bestSqr = sqr;
                        best = hit;
                    }
                    if (bestSqr < float.MaxValue) return true;
                }
            }

            private bool TryPickGround(INavigator navigator, Vector3 botPos, Vector3 target, Func<Vector3, Vector3, bool> allows,
                out Vector3 ground)
            {
                ground = target;
                if (navigator == null) return false;
                if (navigator.GetNearestNavmeshPosition(target, out Vector3 snapped, NavigatorNpc.FinishSnapRadius))
                {
                    TargetOnSurface = true;
                    if (allows == null || allows(snapped, target)) return false;
                }
                else
                {
                    Vector3 probe = target;
                    probe.y = Mathf.Min(target.y, TerrainMeta.HeightMap.GetHeight(target));
                    if (navigator.GetNearestNavmeshPosition(probe, out Vector3 onMesh, GroundSnapRange))
                    {
                        float gap = BuilderBuildState.HorizontalGap(onMesh, target);
                        bool clear = allows == null || allows(onMesh, target);
                        NoteApproach(onMesh, gap, clear);
                        if (clear && gap <= _groundMaxGapXZ && BotReaches(navigator, botPos, onMesh))
                        {
                            ground = onMesh;
                            return true;
                        }
                    }
                    if (allows == null) return false;
                }
                return TryPickGroundRing(navigator, botPos, target, allows, out ground);
            }

            private bool TryPickGroundRing(INavigator navigator, Vector3 botPos, Vector3 target, Func<Vector3, Vector3, bool> allows,
                out Vector3 ground)
            {
                ground = target;
                for (int ring = 0; ; ring++)
                {
                    float radius = SpotRingFirst + ring * SpotRingStep;
                    if (radius > _groundMaxGapXZ) return false;
                    float bestSqr = float.MaxValue;
                    Vector3 best = target;
                    for (int k = 0; k < SpotRingDirections; k++)
                    {
                        float angle = k * Mathf.PI * 2f / SpotRingDirections;
                        Vector3 probe = new Vector3(target.x + Mathf.Cos(angle) * radius, target.y, target.z + Mathf.Sin(angle) * radius);
                        probe.y = Mathf.Min(target.y, TerrainMeta.HeightMap.GetHeight(probe));
                        if (!navigator.GetNearestNavmeshPosition(probe, out Vector3 onMesh, GroundSnapRange)) continue;
                        float gap = BuilderBuildState.HorizontalGap(onMesh, target);
                        NoteApproach(onMesh, gap, false);
                        if (gap > _groundMaxGapXZ) continue;
                        float sqr = (onMesh - botPos).sqrMagnitude;
                        if (sqr >= bestSqr || !allows(onMesh, target)) continue;
                        bestSqr = sqr;
                        best = onMesh;
                    }
                    if (bestSqr == float.MaxValue) continue;
                    if (!BotReaches(navigator, botPos, best))
                    {
                        NoteApproach(best, BuilderBuildState.HorizontalGap(best, target), true);
                        continue;
                    }
                    ground = best;
                    return true;
                }
            }

            private bool BotReaches(INavigator navigator, Vector3 botPos, Vector3 point)
            {
                if (_botSnapState == 0)
                {
                    _botSnapState = 2;
                    Vector3 lift = Vector3.up * BotSnapSightHeight;
                    if (navigator.GetNearestNavmeshPosition(botPos, out Vector3 onMesh, BotSnapRange)
                        && Mathf.Abs(onMesh.y - botPos.y) <= LevelTolerance
                        && !Physics.Linecast(botPos + lift, onMesh + lift, ConstructionMask, QueryTriggerInteraction.Ignore))
                    {
                        _botOnMesh = onMesh;
                        _botSnapState = 1;
                    }
                }
                if (_botSnapState == 1 && navigator.HasWorldPath(_botOnMesh, point)) return true;
                if (_layeredChecks >= MaxLayeredRouteChecks) return false;
                _layeredChecks++;
                return navigator.HasRouteBetween(botPos, point, out _);
            }
        }

        internal sealed class SealGrid
        {
            internal enum Side
            {
                Outside,
                Open,
                Closed,
                Unknown
            }

            internal const float LevelBand = 0.6f;

            internal const int MinClosedCells = 16;

            private const float CellSize = 0.25f;

            private const float Margin = 2f;

            private const float SampleStep = 0.1f;

            private const float JointOverlap = 0.15f;

            private const float MinBarrierHalfLength = 1.5f;

            private const float StoreyHeight = 3f;

            private const float MinConnectorRise = 1f;

            private const float ExitInset = 0.25f;

            private const float LevelQuantum = 0.1f;

            private const float SlotLevelMatch = 0.15f;

            private const int SlotCount = 6;

            private const int MaxExitDepth = 4;

            private const int MaxCells = 250000;

            private const int QueryRings = 2;

            private const byte CellBarrier = 1;
            private const byte CellExit = 2;
            private const byte CellOpen = 4;

            private const byte KindNone = 0;
            private const byte KindBarrier = 1;
            private const byte KindStairs = 2;
            private const byte KindHatch = 3;

            private static readonly Dictionary<string, byte> KindCache = new Dictionary<string, byte>();

            private sealed class Slot
            {
                public float Level;

                public readonly List<int> Steps = new List<int>();

                public bool Valid;

                public byte[] Cells;

                public int OpenCount;

                public int LastUse;

                public int Build;
            }

            private Blueprint _blueprint;

            private byte[] _kinds;

            private float[] _levels;

            private byte[] _exitOpen;

            private bool _tooLarge;

            private float _minX;
            private float _minZ;
            private int _width;
            private int _height;

            private float _planMinX;
            private float _planMaxX;
            private float _planMinZ;
            private float _planMaxZ;

            private readonly Slot[] _slots = new Slot[SlotCount];

            private readonly List<int> _steps = new List<int>();

            private Slot _current;

            private int _useClock;
            private int _buildClock;

            private byte[] _after;

            private Slot _afterSlot;
            private int _afterBuild;
            private int _afterIndex = -1;

            private int _afterLost;

            private int[] _queue;

            internal bool Prepare(Blueprint bp, BuildingSnapshot snap, float level)
            {
                if (bp == null || snap == null || bp.Entities == null || bp.Entities.Count == 0) return false;
                EnsureBlueprint(bp);
                if (_tooLarge) return false;
                _current = PrepareSlot(snap, Quantize(level), 0);
                return _current != null;
            }

            internal bool IsBarrier(int index) => _kinds != null && index >= 0 && index < _kinds.Length && _kinds[index] == KindBarrier;

            internal bool InPlan(Vector3 local) => local.x >= _planMinX && local.x <= _planMaxX && local.z >= _planMinZ && local.z <= _planMaxZ;

            internal Side Query(Vector3 local, bool after)
            {
                if (_current == null) return Side.Unknown;
                bool afterReady = _afterSlot == _current && _afterBuild == _current.Build && _afterIndex >= 0;
                return QueryCells(after && afterReady ? _after : _current.Cells, local);
            }

            internal Side QueryAt(BuildingSnapshot snap, Vector3 local)
            {
                if (_blueprint == null || _tooLarge || snap == null) return Side.Unknown;
                Slot slot = PrepareSlot(snap, Quantize(local.y), 0);
                return slot == null ? Side.Unknown : QueryCells(slot.Cells, local);
            }

            internal int ComputeAfter(int index)
            {
                Slot slot = _current;
                if (slot == null || index < 0 || index >= _kinds.Length) return 0;
                if (_afterSlot == slot && _afterBuild == slot.Build && _afterIndex == index) return _afterLost;
                int cellCount = _width * _height;
                if (_after == null || _after.Length < cellCount) _after = new byte[cellCount];
                byte[] cells = slot.Cells;
                for (int i = 0; i < cellCount; i++) _after[i] = (byte)(cells[i] & (CellBarrier | CellExit));
                RasterizeBarrier(_after, _blueprint.Entities[index]);
                int partOpen = 0;
                for (int i = 0; i < cellCount; i++)
                    if ((cells[i] & CellOpen) != 0 && (_after[i] & CellBarrier) != 0) partOpen++;
                int afterOpen = Flood(_after);
                _afterLost = Mathf.Max(0, slot.OpenCount - partOpen - afterOpen);
                _afterSlot = slot;
                _afterBuild = slot.Build;
                _afterIndex = index;
                return _afterLost;
            }

            private void EnsureBlueprint(Blueprint bp)
            {
                if (ReferenceEquals(bp, _blueprint)) return;
                _blueprint = bp;
                int n = bp.Entities.Count;
                _kinds = new byte[n];
                _levels = new float[n];
                _exitOpen = new byte[n];
                for (int i = 0; i < n; i++)
                {
                    BlueprintEntity be = bp.Entities[i];
                    byte kind = Classify(be.PrefabName);
                    _kinds[i] = kind;
                    _levels[i] = kind == KindStairs ? be.LocalPos.y + ConnectorRise(be) : be.LocalPos.y;
                }
                Bounds plan = bp.LocalBounds;
                _planMinX = plan.min.x;
                _planMaxX = plan.max.x;
                _planMinZ = plan.min.z;
                _planMaxZ = plan.max.z;
                _minX = _planMinX - Margin;
                _minZ = _planMinZ - Margin;
                _width = Mathf.Max(1, Mathf.CeilToInt((_planMaxX - _planMinX + 2f * Margin) / CellSize));
                _height = Mathf.Max(1, Mathf.CeilToInt((_planMaxZ - _planMinZ + 2f * Margin) / CellSize));
                _tooLarge = (long)_width * _height > MaxCells;
                for (int i = 0; i < _slots.Length; i++)
                    if (_slots[i] != null) _slots[i].Valid = false;
                _current = null;
                _afterSlot = null;
                _afterIndex = -1;
            }

            private Slot PrepareSlot(BuildingSnapshot snap, float level, int depth)
            {
                CollectSteps(snap, level, _steps);
                for (int i = 0; i < _slots.Length; i++)
                {
                    Slot slot = _slots[i];
                    if (slot == null || !slot.Valid || Mathf.Abs(slot.Level - level) > SlotLevelMatch + 0.001f
                        || !SameSteps(slot.Steps, _steps)) continue;
                    slot.LastUse = ++_useClock;
                    return slot;
                }
                ResolveExits(snap, level, depth);
                Slot target = TakeSlot();
                BuildSlot(target, snap, level);
                return target;
            }

            private void CollectSteps(BuildingSnapshot snap, float level, List<int> steps)
            {
                steps.Clear();
                foreach (int step in snap.PlacedEntitySteps.Values)
                    if (step >= 0 && step < _kinds.Length && _kinds[step] != KindNone && _levels[step] <= level + LevelBand) steps.Add(step);
                steps.Sort();
            }

            private static bool SameSteps(List<int> a, List<int> b)
            {
                if (a.Count != b.Count) return false;
                for (int i = 0; i < a.Count; i++)
                    if (a[i] != b[i]) return false;
                return true;
            }

            private void ResolveExits(BuildingSnapshot snap, float level, int depth)
            {
                List<BlueprintEntity> entities = _blueprint.Entities;
                foreach (int step in snap.PlacedEntitySteps.Values)
                {
                    if (step < 0 || step >= _kinds.Length) continue;
                    byte kind = _kinds[step];
                    if ((kind != KindStairs && kind != KindHatch) || Mathf.Abs(_levels[step] - level) > LevelBand) continue;
                    if (depth >= MaxExitDepth)
                    {
                        _exitOpen[step] = 1;
                        continue;
                    }
                    BlueprintEntity be = entities[step];
                    float baseLevel = kind == KindStairs ? be.LocalPos.y : _levels[step] - StoreyHeight;
                    Slot lower = PrepareSlot(snap, Quantize(baseLevel), depth + 1);
                    Vector3 center = be.LocalPos + Quaternion.Euler(be.LocalRotEuler) * be.PrefabBounds.center;
                    Side side = QueryCells(lower.Cells, center);
                    _exitOpen[step] = (byte)(side == Side.Open || side == Side.Outside ? 1 : 0);
                }
            }

            private Slot TakeSlot()
            {
                Slot oldest = null;
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i] == null) _slots[i] = new Slot();
                    if (!_slots[i].Valid) return _slots[i];
                    if (_slots[i] != _current && (oldest == null || _slots[i].LastUse < oldest.LastUse)) oldest = _slots[i];
                }
                return oldest;
            }

            private void BuildSlot(Slot slot, BuildingSnapshot snap, float level)
            {
                int cellCount = _width * _height;
                if (slot.Cells == null || slot.Cells.Length < cellCount) slot.Cells = new byte[cellCount];
                else Array.Clear(slot.Cells, 0, cellCount);
                List<BlueprintEntity> entities = _blueprint.Entities;
                foreach (int step in snap.PlacedEntitySteps.Values)
                {
                    if (step < 0 || step >= _kinds.Length) continue;
                    byte kind = _kinds[step];
                    if (kind == KindNone || Mathf.Abs(_levels[step] - level) > LevelBand) continue;
                    if (kind == KindBarrier) RasterizeBarrier(slot.Cells, entities[step]);
                    else if (_exitOpen[step] != 0) RasterizeExit(slot.Cells, entities[step]);
                }
                slot.OpenCount = Flood(slot.Cells);
                slot.Level = level;
                CollectSteps(snap, level, slot.Steps);
                slot.Valid = true;
                slot.LastUse = ++_useClock;
                slot.Build = ++_buildClock;
            }

            private void RasterizeBarrier(byte[] cells, BlueprintEntity be)
            {
                Quaternion rot = Quaternion.Euler(be.LocalRotEuler);
                Vector3 c = be.PrefabBounds.center, e = be.PrefabBounds.extents;
                Vector3 axis = e.x > e.z ? rot * Vector3.right : rot * Vector3.forward;
                float length = Mathf.Sqrt(axis.x * axis.x + axis.z * axis.z);
                if (length < 0.01f) return;
                float ax = axis.x / length, az = axis.z / length;
                float half = Mathf.Max(Mathf.Max(e.x, e.z), MinBarrierHalfLength) + JointOverlap;
                Vector3 center = be.LocalPos + rot * c;
                int samples = Mathf.CeilToInt(2f * half / SampleStep);
                for (int s = 0; s <= samples; s++)
                {
                    float t = -half + 2f * half * s / samples;
                    int index = CellIndex(center.x + ax * t, center.z + az * t);
                    if (index >= 0) cells[index] |= CellBarrier;
                }
            }

            private void RasterizeExit(byte[] cells, BlueprintEntity be)
            {
                Quaternion rot = Quaternion.Euler(be.LocalRotEuler);
                Quaternion inverse = Quaternion.Inverse(rot);
                Vector3 c = be.PrefabBounds.center, e = be.PrefabBounds.extents;
                float hx = Mathf.Max(e.x - ExitInset, CellSize), hz = Mathf.Max(e.z - ExitInset, CellSize);
                Vector3 center = be.LocalPos + rot * c;
                float reach = Mathf.Sqrt(hx * hx + hz * hz);
                int x0 = Mathf.Max(0, Mathf.FloorToInt((center.x - reach - _minX) / CellSize));
                int x1 = Mathf.Min(_width - 1, Mathf.FloorToInt((center.x + reach - _minX) / CellSize));
                int z0 = Mathf.Max(0, Mathf.FloorToInt((center.z - reach - _minZ) / CellSize));
                int z1 = Mathf.Min(_height - 1, Mathf.FloorToInt((center.z + reach - _minZ) / CellSize));
                for (int z = z0; z <= z1; z++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        Vector3 offset = new Vector3(_minX + (x + 0.5f) * CellSize - center.x, 0f, _minZ + (z + 0.5f) * CellSize - center.z);
                        Vector3 local = inverse * offset;
                        if (Mathf.Abs(local.x) <= hx && Mathf.Abs(local.z) <= hz) cells[z * _width + x] |= CellExit;
                    }
                }
            }

            private int Flood(byte[] cells)
            {
                int cellCount = _width * _height;
                if (_queue == null || _queue.Length < cellCount) _queue = new int[cellCount];
                int tail = 0;
                for (int z = 0; z < _height; z++)
                {
                    bool edgeRow = z == 0 || z == _height - 1;
                    for (int x = 0; x < _width; x++)
                    {
                        int i = z * _width + x;
                        byte c = cells[i];
                        if ((c & CellBarrier) != 0) continue;
                        if ((c & CellExit) == 0 && !edgeRow && x != 0 && x != _width - 1) continue;
                        cells[i] = (byte)(c | CellOpen);
                        _queue[tail++] = i;
                    }
                }
                int head = 0;
                while (head < tail)
                {
                    int i = _queue[head++];
                    int x = i % _width;
                    if (x > 0) tail = Visit(cells, i - 1, tail);
                    if (x < _width - 1) tail = Visit(cells, i + 1, tail);
                    if (i >= _width) tail = Visit(cells, i - _width, tail);
                    if (i + _width < cellCount) tail = Visit(cells, i + _width, tail);
                }
                return tail;
            }

            private int Visit(byte[] cells, int i, int tail)
            {
                byte c = cells[i];
                if ((c & (CellBarrier | CellOpen)) != 0) return tail;
                cells[i] = (byte)(c | CellOpen);
                _queue[tail++] = i;
                return tail;
            }

            private Side QueryCells(byte[] cells, Vector3 local)
            {
                int x = Mathf.FloorToInt((local.x - _minX) / CellSize), z = Mathf.FloorToInt((local.z - _minZ) / CellSize);
                if (x < 0 || z < 0 || x >= _width || z >= _height) return Side.Outside;
                byte c = cells[z * _width + x];
                if ((c & CellBarrier) == 0) return (c & CellOpen) != 0 ? Side.Open : Side.Closed;
                bool free = false;
                for (int r = 1; r <= QueryRings; r++)
                {
                    for (int dz = -r; dz <= r; dz++)
                    {
                        for (int dx = -r; dx <= r; dx++)
                        {
                            if (dx != -r && dx != r && dz != -r && dz != r) continue;
                            int nx = x + dx, nz = z + dz;
                            if (nx < 0 || nz < 0 || nx >= _width || nz >= _height) return Side.Open;
                            byte n = cells[nz * _width + nx];
                            if ((n & CellBarrier) != 0) continue;
                            if ((n & CellOpen) != 0) return Side.Open;
                            free = true;
                        }
                    }
                    if (free) return Side.Closed;
                }
                return Side.Unknown;
            }

            private int CellIndex(float x, float z)
            {
                int cx = Mathf.FloorToInt((x - _minX) / CellSize), cz = Mathf.FloorToInt((z - _minZ) / CellSize);
                if (cx < 0 || cz < 0 || cx >= _width || cz >= _height) return -1;
                return cz * _width + cx;
            }

            private static float Quantize(float level) => Mathf.Round(level / LevelQuantum) * LevelQuantum;

            private static float ConnectorRise(BlueprintEntity be)
            {
                float rise = be.PrefabBounds.center.y + be.PrefabBounds.extents.y;
                return rise >= MinConnectorRise ? rise : StoreyHeight;
            }

            private static byte Classify(string prefabName)
            {
                if (string.IsNullOrEmpty(prefabName)) return KindNone;
                if (KindCache.TryGetValue(prefabName, out byte kind)) return kind;
                if (prefabName.Contains("/stairs.") || prefabName.Contains("/ramp/")) kind = KindStairs;
                else if (prefabName.Contains("ladder.hatch")) kind = KindHatch;
                else if (IsDoorPrefab(prefabName)) kind = KindNone;
                else if (prefabName.Contains("wall.external.high") || prefabName.Contains("/wall/") || prefabName.Contains("/wall.half/") || prefabName.Contains("/wall.low/")
                    || prefabName.Contains("/wall.window") || (prefabName.Contains("/wall.frame.") && !prefabName.Contains("/wall.frame/"))) kind = KindBarrier;
                else kind = KindNone;
                KindCache[prefabName] = kind;
                return kind;
            }

            internal static bool IsDoorPrefab(string prefabName)
            {
                GameObject prefab = GameManager.server.FindPrefab(prefabName);
                return prefab != null && prefab.GetComponent<Door>() != null;
            }
        }

        public class BuilderBuildState : RoamingBrain.RoamingFSM.BuilderStateBase<BuilderController>
        {
            #region Fields And Properties

            public override string Name => "BuilderBuild";

            protected override float RadiusSphere => _navTargetIsVia || _upgradeStandMoving ? StandPointPicker.ViaArrival : 2.5f;
            protected override bool RequireTargetLos => false;

            private int _obstacleStep = -1;

            private int _adoptCheckStep = -1;

            private int _blockedAttempts;

            private float _stepRetryAt;

            private float _creatureWaitSince;

            private const float StepObstacleRetrySeconds = 5f;

            private const int MaxBlockedAttempts = 6;

            private const float RestoreCreatureWaitSeconds = 60f;

            private const float StepDeferSeconds = 60f;

            private const float HandsReadyDistance = 15f;

            private float _nextSpawnTime;

            private int _restoredCount;

            private Vector3 _moveTarget;

            private const int MaxStepTargetReissues = 3;

            private const float StepTargetProgress = 0.3f;

            private int _stepTargetIssueStep = -1;

            private Vector3 _stepTargetIssueTarget;

            private Vector3 _stepTargetIssuePosition;

            private int _stepTargetReissues;

            private int _navTargetStep = -1;

            private Vector3 _navTarget;

            private bool _navTargetIsVia;

            private bool _navTargetOutOfReach;

            private int _closedCellWarpStep = -1;

            private const float NoProgressSeconds = 45f;

            private int _progressStep = -1;
            private Vector3 _progressTarget, _progressAnchor;
            private float _progressBest, _progressSince;

            private readonly StandPointPicker _standPoint = new StandPointPicker(ViaMaxGapXZ * ViaMaxGapXZ, ViaMaxGapXZ, GroundMaxGapXZ);

            private readonly StandPointPicker _openSidePoint = new StandPointPicker(ThroughWallMaxGapXZ * ThroughWallMaxGapXZ, ThroughWallMaxGapXZ);

            private readonly SealGrid _sealGrid = new SealGrid();

            private bool _sealFilter;

            private bool _sealFilterAfter;

            private bool _sealTargetClosed;

            private int _sealLostCells;

            private float _sealLevel;

            private Vector3 _sealPlacePos;
            private Quaternion _sealPlaceInverse = Quaternion.identity;

            private int _sealLeadStep = -1;

            private int _sealDefers;

            private float _nextClosedCellCheck;

            private float _nextClosedCellLogTime;

            private readonly Vector3[] _openSpotPoints = new Vector3[ClearRingDirections];
            private readonly float[] _openSpotSqr = new float[ClearRingDirections];

            private float _trapSuspectSince;

            private float _nextTrapCheck;

            private float _nextTrapLogTime;

            private const float ThroughWallMaxGapXZ = 4f;

            private const int MaxSealDefers = 3;

            private const float SealDeferSeconds = 0.5f;

            private const float SealRecheckSeconds = 1f;

            private const float ClosedCellCheckSeconds = 2f;

            private const float ClosedCellLogSeconds = 30f;

            private const float ClosedCellRouteRecheckSeconds = 15f;

            private static readonly float[] OpenSpotRadii = { 1.5f, 2.5f, 3.5f, 5f, 7f, 10f };

            private const float OpenSpotGroundSnapRange = 3f;

            private const int MaxOpenSpotRouteChecks = 4;

            private const int MaxOpenSpotHouseChecks = 24;

            private const float TrapConfirmSeconds = 3f;

            private const float TrapConfirmWindow = 30f;

            private const float TrapClearRecheckSeconds = 10f;

            private const float TrapCheckAboveTerrain = 0.5f;

            private const float TrapLogSeconds = 30f;

            private BlueprintEntity _pickBlock;
            private Quaternion _pickRot;
            private float _pickTopY;

            private DeployVolume[] _pickVolumes;

            private Func<Vector3, Vector3, bool> _keepsClearOfBlock;

            private float _capsuleRadius;
            private float _capsuleBottom;
            private float _capsuleTop;

            private BuildingBlock _standBlock;
            private DeployVolume[] _standVolumes;
            private Bounds _standFootprint;
            private Vector3 _standEyeOffset;

            private Vector3 _standBotPos;

            private Func<Vector3, Vector3, bool> _keepsClearForUpgrade;

            private readonly ApproachWaitWatch _approachWatch = new ApproachWaitWatch();

            private float _nextSpawnFailLogTime;

            private int _spawnFailures;

            private const int MaxSpawnFailures = 5;

            private const float ReachRadius = 2.5f;

            private const float ViaMaxGapXZ = 3f;

            private const float GroundMaxGapXZ = 4.5f;

            private const float ApproachLevelTolerance = 2f;

            private const float DefaultPlaceReach = 5f;

            private static readonly Dictionary<uint, float> PlaceReachCache = new Dictionary<uint, float>();

            private const float AwayRetryDelay = 30f;

            private const float NoToolRetryDelay = 30f;

            private float _retryAt;

            private static readonly float[] ViaBelowDepths = { 1.5f, 3f, 4.5f };

            private const float BotBodyRadius = 0.5f;

            private const float BotBodyHeight = 1.8f;

            private const float BotBodyLift = 0.1f;

            private const float FootprintClearance = 0.3f;

            private const float ViaFootprintClearance = FootprintClearance + StandPointPicker.ViaFinish;

            private static readonly float[] ClearRingOffsets = { 1f, 1.75f };

            private static readonly float[] ClearRingOffsetsWide = { 2.5f, 4f, 6f };

            private const int ClearRingDirections = 16;

            private const float GroundClearSnapRange = 1.5f;

            private const float ClearSpotProbeRadius = 0.1f;

            private const float ClearSpotProbeLift = 0.3f;

            private static readonly int ClearSpotProbeMask = LayerMask.GetMask("Construction", "Deployed");

            private const float MaxWarpSnapShift = 0.5f;

            private const float ClearLineHeight = 1f;

            private const int MaxFootprintDefers = 5;

            private const float FootprintDeferSeconds = 0.5f;

            private const float PostSpawnCheckSeconds = 1f;

            private const float RaisedAboveFloor = 0.5f;

            private int _footprintDeferStep = -1;

            private int _footprintDeferCount;

            private BaseEntity _postSpawnEntity;

            private BlueprintEntity _postSpawnBlueprint;

            private int _postSpawnStep;

            private float _postSpawnCheckUntil;

            private readonly BuilderHands _hands = new BuilderHands();

            private int _handsStep = -1;

            private BuildingBlock _upgradeBlock;

            private BuildingGrade.Enum _upgradeGrade;
            private ulong _upgradeSkin;

            private int _upgradeStep;

            private int _upgradeAttempts;

            private float _upgradeSwingAt;

            private float _upgradeStrikeAt;

            private bool _upgradeStandPicked;

            private bool _upgradeStandMoving;

            private bool _upgradeStandReissued;

            private bool _upgradeStandForced;

            private Vector3 _upgradeStand;

            private const float UpgradeReach = 3f;

            private const int MaxUpgradeAttempts = 3;

            private const float UpgradeRetrySeconds = 1f;

            private const float UpgradeDamageCooldown = 30f;

            private const string FramePlaceFx = "assets/bundled/prefabs/fx/build/frame_place.prefab";

            #endregion

            #region Override Methods

            protected override bool CanEnterState()
            {
                if (!IsReady || Controller.Blueprint == null || Controller.Snapshot == null) return false;
                int step = Controller.NextBuildStep;
                if (step < 0) return false;
                if (Controller.PlaceStatus != BuildPlaceStatus.Found) return false;
                float now = Time.realtimeSinceStartup;
                if (now < _retryAt || now < Controller.BuildResourceWaitUntil) return false;
                if (Controller.IsStandingStep(step)) return true;
                if (Controller.Setup?.Building?.UseResources == true)
                {
                    BlueprintEntity be = Controller.Blueprint.Entities[step];
                    if (!TryResolveBuildGrade(be, Controller.Setup.Building, out _, out List<ItemAmount> cost)) return true;
                    if (cost != null && cost.Count > 0)
                    {
                        if (Controller.LastAffordCheckStep == step && now < Controller.NextAffordCheckTime) return Controller.LastAffordCheckResult;
                        Controller.LastAffordCheckStep = step;
                        Controller.NextAffordCheckTime = now + 1f;
                        Controller.LastAffordCheckResult = CanAffordResources(Bot, cost,
                            Controller.Setup.Building.BlackListItemsForBuilding, Controller.PlaceWorldPos, Controller.Setup.Storage);
                        if (!Controller.LastAffordCheckResult)
                        {
                            Controller.BuildResourceWaitUntil = now + BuilderController.ResourceWaitSeconds;
                            return false;
                        }
                    }
                }
                return true;
            }

            protected override void EnterState()
            {
                base.EnterState();
                _nextSpawnTime = 0f;
                _progressStep = -1;
                _nextSpawnFailLogTime = 0f;
                _creatureWaitSince = 0f;
                ResetMoveTarget();
                ResetFootprintTracking();
                _handsStep = -1;
            }

            protected override void LeaveState()
            {
                FinishUpgradeNow();
                BuildingSnapshot snap = Controller?.Snapshot;
                if (_restoredCount > 0 && snap != null && Controller.Blueprint != null && snap.IsCompleted
                    && snap.Progress >= Controller.Blueprint.Entities.Count && snap.MissingSteps.Count == 0)
                    CompleteRestore(snap);
                _hands.Release(Bot);
                base.LeaveState();
            }

            protected override ResponseFromUpdateState UpdateState(float delta)
            {
                if (!IsReady || Controller.Blueprint == null) return ResponseFromUpdateState.Failure;
                if (Controller.PlaceStatus != BuildPlaceStatus.Found) return ResponseFromUpdateState.Failure;

                if (_postSpawnEntity != null) CheckBotInSpawnedPart();

                if (_upgradeBlock != null) return TickUpgrade();

                if (Time.realtimeSinceStartup < _nextSpawnTime) return ResponseFromUpdateState.NONE;

                BuildingSnapshot snap = Controller.Snapshot;
                if (Controller.TryCompleteBase()) return ResponseFromUpdateState.Completed;

                bool restoring = snap.IsCompleted && snap.Progress >= Controller.Blueprint.Entities.Count;
                if (restoring && snap.MissingSteps.Count == 0) return CompleteRestore(snap);
                int step = Controller.NextBuildStep;
                if (step < 0) return ResponseFromUpdateState.Failure;
                if (_obstacleStep != step)
                {
                    ResetStepObstacles();
                    _obstacleStep = step;
                    _adoptCheckStep = -1;
                }
                if (Time.realtimeSinceStartup < _stepRetryAt) return ResponseFromUpdateState.NONE;
                BlueprintEntity be = Controller.Blueprint.Entities[step];
                if (!restoring && Controller.TryCountStandingStep(step)) return ResponseFromUpdateState.NONE;
                if (LeaveClosedCell(step, be)) return ResponseFromUpdateState.NONE;
                if (!TryResolveBuildGrade(be, Controller.Setup?.Building, out BuildingGrade.Enum grade, out List<ItemAmount> cost))
                    return SkipBlacklistedStep(snap, step, be, restoring);
                Vector3 worldPos = Blueprint.StepWorldPos(be, Controller.PlaceWorldPos, Controller.PlaceRotation);
                Quaternion worldRot = Controller.PlaceRotation * Quaternion.Euler(be.LocalRotEuler);

                if (restoring && _adoptCheckStep != step)
                {
                    _adoptCheckStep = step;
                    BaseEntity existing = Controller.FindExistingStepPart(be, worldPos, worldRot);
                    if (existing != null)
                    {
                        Controller.AdoptStepPart(existing, step);
                        snap.MissingSteps.Remove(step);
                        Plugin?.SaveSnapshot(Controller.PresetName, snap);
                        return snap.MissingSteps.Count == 0 ? CompleteRestore(snap) : ResponseFromUpdateState.NONE;
                    }
                }

                if (Controller.IsOnPlace(Bot.transform.position) || HorizontalGap(Bot.transform.position, worldPos) <= HandsReadyDistance)
                {
                    if (!PrepareHands(be, step)) return LeaveWithoutTool();
                    if (!_hands.IsReady) return ResponseFromUpdateState.NONE;
                }

                bool reached = ReachedByNavigator(Navigator, Bot.transform.position, worldPos, StepReachRadius(step, worldPos));
                if (reached && _navTargetStep != step && !IsStuck
                    && BotOverlapsFootprint(Bot.transform.position, be.PrefabBounds, worldPos, worldRot, out _))
                {
                    reached = false;
                }
                if (reached && _sealLeadStep == step && _navTargetStep != step) reached = false;
                bool viaArrived = false;
                bool stepTargetReissueLimit = false;
                bool outOfReach = false;
                if (!reached && !IsStuck)
                {
                    ResolveNavTarget(step, be, grade, worldPos, worldRot);
                    outOfReach = _navTargetOutOfReach;
                    if (outOfReach && Navigator != null && Navigator.Moving) Stop();
                }
                if (!reached && !IsStuck && !outOfReach)
                {
                    Vector3 navTarget = _navTarget;
                    bool directArrived = false;
                    if (_stepTargetIssueStep != step || _stepTargetIssueTarget != navTarget
                        || (_moveTarget - navTarget).sqrMagnitude > 0.01f)
                    {
                        _moveTarget = navTarget;
                        RecordStepTargetIssue(step, navTarget);
                        SetTarget(navTarget);
                        bool idle = !IsStuck && Navigator != null && !Navigator.Moving;
                        viaArrived = _navTargetIsVia && idle;
                        directArrived = !_navTargetIsVia && idle
                            && HorizontalGap(Bot.transform.position, worldPos) <= StepReachRadius(step, worldPos);
                    }
                    else
                    {
                        bool finishedElsewhere = Navigator != null && Navigator.ReachedPosition(navTarget)
                            && (Bot.transform.position - navTarget).sqrMagnitude > RouterArrival * RouterArrival;
                        viaArrived = _navTargetIsVia && !finishedElsewhere && Navigator != null && Navigator.ReachedPosition(navTarget);
                        if (!viaArrived && Navigator != null && (!Navigator.Moving || finishedElsewhere))
                        {
                            if (!_navTargetIsVia && HorizontalGap(Bot.transform.position, worldPos) <= StepReachRadius(step, worldPos))
                            {
                                directArrived = true;
                            }
                            else
                            {
                                if ((Bot.transform.position - _stepTargetIssuePosition).sqrMagnitude >= StepTargetProgress * StepTargetProgress)
                                {
                                    _stepTargetReissues = 0;
                                    _stepTargetIssuePosition = Bot.transform.position;
                                }
                                _stepTargetReissues++;
                                stepTargetReissueLimit = _stepTargetReissues >= MaxStepTargetReissues;
                                if (stepTargetReissueLimit)
                                {
                                    float reach = PlaceReach(be);
                                    viaArrived = (Bot.eyes.position - worldPos).sqrMagnitude <= reach * reach
                                        && (!_sealFilter || IsOpenSideForStep(Bot.transform.position));
                                }
                                else _moveTarget = Vector3.zero;
                            }
                        }
                    }
                    if (!viaArrived && !directArrived && !stepTargetReissueLimit)
                    {
                        _approachWatch.NoteWaiting("[Build]", Name, Bot, Navigator, IsStuck, worldPos, navTarget, RadiusSphere);
                        WatchProgress(step, navTarget);
                        return ResponseFromUpdateState.NONE;
                    }
                    if (!stepTargetReissueLimit)
                    {
                        reached = HorizontalGap(Bot.transform.position, worldPos) <= StepReachRadius(step, worldPos);
                        if (reached) viaArrived = false;
                    }
                }
                if (!viaArrived && !reached && !outOfReach)
                {
                    ResetStuck();
                    Vector3 botPos = Bot.transform.position;
                    if (!Controller.IsOnPlace(botPos))
                    {
                        if (Controller.NoteFailedReturn("[Build]"))
                        {
                            ResetMoveTarget();
                            return ResponseFromUpdateState.NONE;
                        }
                        _retryAt = Time.realtimeSinceStartup + AwayRetryDelay;
                        return ResponseFromUpdateState.Failure;
                    }
                    if (LeaveIsolatedSpot(step, be, botPos)) return ResponseFromUpdateState.NONE;
                    if (TrapSuspected)
                    {
                        ResetMoveTarget();
                        return ResponseFromUpdateState.NONE;
                    }
                }
                ResetMoveTarget();

                if (!ClearFootprintBeforeSpawn(be, worldPos, worldRot, step, out bool leavePlace))
                    return leavePlace ? ResponseFromUpdateState.Failure : ResponseFromUpdateState.NONE;

                if (!LetBotOutBeforeSeal(step, be)) return ResponseFromUpdateState.NONE;

                if (restoring)
                {
                    BaseEntity obstacle = Controller.FindRestoreObstacle(be, worldPos, worldRot);
                    if (obstacle != null)
                    {
                        snap.MissingSteps.Remove(step);
                        Plugin?.SaveSnapshot(Controller.PresetName, snap);
                        return snap.MissingSteps.Count == 0 ? CompleteRestore(snap) : ResponseFromUpdateState.NONE;
                    }
                }
                else if (snap.Progress == 0 && snap.PlacedEntityIDs.Count == 0 ? !Controller.ValidatePlaceClearingObstacles() : !Controller.ValidatePlacePrivilege())
                {
                    bool abandoned = snap.Progress > 0 || snap.PlacedEntityIDs.Count > 0;
                    if (abandoned)
                    {
                        Plugin?.DetachFromBase(Controller.PresetName, snap);
                        snap.SavePending = true;
                        Controller.TC = null;
                    }
                    ResetStepObstacles();
                    Controller.PlaceStatus = BuildPlaceStatus.NeedRevalidation;
                    Controller.StartPlaceSearch();
                    return ResponseFromUpdateState.Failure;
                }

                if (!Controller.ClearBuildStepObstacles(be, worldPos, worldRot, out bool creature))
                    return OnStepBlocked(snap, step, restoring, creature);
                _blockedAttempts = 0;
                _stepRetryAt = 0f;
                _creatureWaitSince = 0f;

                bool useResources = Controller.Setup?.Building?.UseResources == true && cost != null && cost.Count > 0;
                if (useResources)
                {
                    if (!TryConsumeResources(Bot, cost, Controller.Setup.Building.BlackListItemsForBuilding, Controller.PlaceWorldPos, Controller.Setup.Storage))
                    {
                        Controller.BuildResourceWaitUntil = Time.realtimeSinceStartup + BuilderController.ResourceWaitSeconds;
                        return ResponseFromUpdateState.Failure;
                    }
                }

                Item tool = _hands.Held;
                FacePoint(Bot, worldPos + worldRot * be.PrefabBounds.center);
                if (tool != null) Bot.SignalBroadcast(BaseEntity.Signal.Attack, string.Empty);
                BaseEntity entity = SpawnEntity(be, grade, worldPos, worldRot, !restoring, out bool destroyedDuringSpawn);
                if (entity == null)
                {
                    if (useResources) RefundResources(Bot, cost);
                    return OnSpawnFailed(snap, step, be, restoring, destroyedDuringSpawn);
                }

                PlayPlaceEffect(entity);
                if (tool != null && !be.IsBuildingBlock && tool.info == BuilderHands.FindDeployItem(be.PrefabName)) _hands.ConsumeHeld(Bot);
                if (entity is BuildingBlock placedBlock && be.Grade.HasValue && placedBlock.grade != grade)
                    StartUpgrade(placedBlock, grade, GradeSkin(be, grade), step);

                ulong netIDVal = entity.net.ID.Value;
                snap.PlacedEntityIDs.Add(netIDVal);
                snap.PlacedEntitySteps[netIDVal] = step;
                if (Plugin != null) Plugin._entityToPreset[netIDVal] = Controller.PresetName;
                if (restoring)
                {
                    snap.RestorePlacedTimes[netIDVal] = Time.realtimeSinceStartup;
                    snap.MissingSteps.Remove(step);
                    _restoredCount++;
                }

                _postSpawnEntity = entity;
                _postSpawnBlueprint = be;
                _postSpawnStep = step;
                _postSpawnCheckUntil = Time.realtimeSinceStartup + PostSpawnCheckSeconds;
                CheckBotInSpawnedPart();

                if (!restoring) snap.Progress++;

                Plugin?.WatchBase(snap);

                if (Time.realtimeSinceStartup >= Controller.NextSnapshotSaveTime
                    || (restoring ? snap.MissingSteps.Count == 0 : snap.Progress >= Controller.Blueprint.Entities.Count))
                {
                    Controller.NextSnapshotSaveTime = Time.realtimeSinceStartup + 5f;
                    Plugin?.SaveSnapshot(Controller.PresetName, snap);
                }

                if (restoring && snap.MissingSteps.Count == 0 && _upgradeBlock == null) return CompleteRestore(snap);
                _nextSpawnTime = Time.realtimeSinceStartup + Mathf.Max(0.1f, Controller.Setup?.SecondsPerBlock ?? 1f);
                return ResponseFromUpdateState.NONE;
            }

            protected override void OnDestroy()
            {
                FinishUpgradeNow();
                _hands.Release(Bot);
                _handsStep = -1;
                _nextSpawnTime = 0f;
                ResetMoveTarget();
                ResetFootprintTracking();
                _retryAt = 0f;
                _restoredCount = 0;
                ResetStepObstacles();
                _nextClosedCellCheck = 0f;
                _nextClosedCellLogTime = 0f;
                _trapSuspectSince = 0f;
                _nextTrapCheck = 0f;
                _nextTrapLogTime = 0f;
                _closedCellWarpStep = -1;
                _progressStep = -1;
                base.OnDestroy();
            }

            #endregion

            #region Methods

            private void ResetStepObstacles()
            {
                _obstacleStep = -1;
                _blockedAttempts = 0;
                _stepRetryAt = 0f;
                _creatureWaitSince = 0f;
                _spawnFailures = 0;
                _sealLeadStep = -1;
                _sealDefers = 0;
            }

            private ResponseFromUpdateState OnSpawnFailed(BuildingSnapshot snap, int step, BlueprintEntity be, bool restoring, bool destroyedDuringSpawn)
            {
                float now = Time.realtimeSinceStartup;
                int total = Controller.Blueprint.Entities.Count;
                _nextSpawnTime = now + Mathf.Max(0.1f, Controller.Setup?.SecondsPerBlock ?? 1f);
                if (now >= _nextSpawnFailLogTime)
                {
                    _nextSpawnFailLogTime = now + 10f;
                    Debug.LogWarning<RNPCsBuildersAddon>("{0} Failed to create entity: bot={1} prefab={2} step={3}/{4} destroyedDuringSpawn={5}",
                        restoring ? "[Restore]" : "[Build]", Bot?.displayName ?? "?", be.PrefabName, step, total, destroyedDuringSpawn);
                }
                if (restoring)
                {
                    snap.RegisterEarlyRestoreFailure(step);
                    Plugin?.SaveSnapshot(Controller.PresetName, snap);
                    return snap.MissingSteps.Count == 0 ? CompleteRestore(snap) : ResponseFromUpdateState.NONE;
                }
                if (++_spawnFailures < MaxSpawnFailures) return ResponseFromUpdateState.NONE;
                if (Controller.IsCupboardStep(step))
                {
                    _spawnFailures = 0;
                    _retryAt = now + StepDeferSeconds;
                    Debug.LogWarning<RNPCsBuildersAddon>("[Build] Cupboard could not be created {0} times - not skipped, retry in {1:0} s: bot={2} step={3}/{4} prefab={5}",
                        MaxSpawnFailures, StepDeferSeconds, Bot?.displayName ?? "?", step, total, be.PrefabName);
                    return ResponseFromUpdateState.Failure;
                }
                Debug.LogWarning<RNPCsBuildersAddon>("[Build] Step skipped (entity could not be created {0} times), queued for restore: bot={1} step={2}/{3} prefab={4}",
                    MaxSpawnFailures, Bot?.displayName ?? "?", step, total, be.PrefabName);
                SkipStepToRestoreQueue(snap, step);
                return ResponseFromUpdateState.NONE;
            }

            private ResponseFromUpdateState OnStepBlocked(BuildingSnapshot snap, int step, bool restoring, bool creature)
            {
                float now = Time.realtimeSinceStartup;
                _stepRetryAt = now + StepObstacleRetrySeconds;
                if (creature)
                {
                    _blockedAttempts = 0;
                    if (_creatureWaitSince <= 0f) _creatureWaitSince = now;
                    if (restoring && now - _creatureWaitSince >= RestoreCreatureWaitSeconds)
                    {
                        _creatureWaitSince = 0f;
                        _retryAt = now + StepDeferSeconds;
                        return ResponseFromUpdateState.Failure;
                    }
                    return ResponseFromUpdateState.NONE;
                }

                _creatureWaitSince = 0f;
                if (++_blockedAttempts < MaxBlockedAttempts)
                {
                    return ResponseFromUpdateState.NONE;
                }

                if (restoring)
                {
                    snap.MissingSteps.Remove(step);
                    Plugin?.SaveSnapshot(Controller.PresetName, snap);
                    ResetStepObstacles();
                    return snap.MissingSteps.Count == 0 ? CompleteRestore(snap) : ResponseFromUpdateState.NONE;
                }
                if (Controller.IsCupboardStep(step))
                {
                    _blockedAttempts = 0;
                    _retryAt = now + StepDeferSeconds;
                    return ResponseFromUpdateState.Failure;
                }
                SkipStepToRestoreQueue(snap, step);
                return ResponseFromUpdateState.NONE;
            }

            private void SkipStepToRestoreQueue(BuildingSnapshot snap, int step)
            {
                snap.Progress++;
                snap.QueueMissingStep(step);
                Plugin?.SaveSnapshot(Controller.PresetName, snap);
                ResetStepObstacles();
                _nextSpawnTime = Time.realtimeSinceStartup + Mathf.Max(0.1f, Controller.Setup?.SecondsPerBlock ?? 1f);
            }

            private ResponseFromUpdateState SkipBlacklistedStep(BuildingSnapshot snap, int step, BlueprintEntity be, bool restoring)
            {
                ItemDefinition forbidden = FindBlackListed(be.Cost, Controller.Setup?.Building?.BlackListItemsForBuilding);
                Debug.LogWarning<RNPCsBuildersAddon>("[Build] Step skipped (blacklisted resources): bot={0} preset={1} step={2}/{3} prefab={4} grade={5} blacklisted={6} restore={7} - every grade from twigs up to the blueprint grade costs a blacklisted resource",
                    Bot?.displayName ?? "?", Controller.PresetName, step, Controller.Blueprint.Entities.Count, be.PrefabName,
                    (BuildingGrade.Enum)be.Grade.Value, forbidden != null ? forbidden.shortname : "?", restoring);
                if (restoring) snap.MissingSteps.Remove(step);
                else snap.Progress++;
                ResetStepObstacles();
                snap.SavePending = true;
                return restoring && snap.MissingSteps.Count == 0 ? CompleteRestore(snap) : ResponseFromUpdateState.NONE;
            }

            private ResponseFromUpdateState CompleteRestore(BuildingSnapshot snap)
            {
                Plugin?.SaveSnapshot(Controller.PresetName, snap);
                _restoredCount = 0;
                return ResponseFromUpdateState.Completed;
            }

            private bool PrepareHands(BlueprintEntity be, int step)
            {
                ItemDefinition def = be.IsBuildingBlock
                    ? ItemManager.FindItemDefinition(BuilderHands.PlannerShortname)
                    : BuilderHands.FindDeployItem(be.PrefabName);
                if (def == null)
                {
                    if (_handsStep != step)
                    {
                        _handsStep = step;
                    }
                    _hands.Empty(Bot);
                    return true;
                }
                _handsStep = step;
                return _hands.Hold(Bot, def);
            }

            private ResponseFromUpdateState LeaveWithoutTool()
            {
                _retryAt = Time.realtimeSinceStartup + NoToolRetryDelay;
                return ResponseFromUpdateState.Failure;
            }

            internal static void PlayPlaceEffect(BaseEntity entity)
            {
                if (entity is BuildingBlock bb)
                {
                    Construction construction = bb.blockDefinition;
                    string fx = construction != null && construction.placeEffect.isValid ? construction.placeEffect.resourcePath : FramePlaceFx;
                    Effect.server.Run(fx, entity, 0u, Vector3.zero, Vector3.zero);
                    return;
                }
                Deployable deployable = PrefabAttribute.server.Find<Deployable>(entity.prefabID);
                if (deployable != null && deployable.placeEffect.isValid)
                    Effect.server.Run(deployable.placeEffect.resourcePath, entity.transform.position, entity.transform.up);
            }

            private void StartUpgrade(BuildingBlock block, BuildingGrade.Enum grade, ulong skin, int step)
            {
                _upgradeBlock = block;
                _upgradeGrade = grade;
                _upgradeSkin = skin;
                _upgradeStep = step;
                _upgradeAttempts = 0;
                _upgradeSwingAt = 0f;
                _upgradeStrikeAt = 0f;
                ResetUpgradeStand();
            }

            private void ClearUpgrade()
            {
                bool standPicked = _upgradeStandPicked;
                _upgradeBlock = null;
                _upgradeAttempts = 0;
                _upgradeSwingAt = 0f;
                _upgradeStrikeAt = 0f;
                ResetUpgradeStand();
                if (standPicked) ResetMoveTarget();
            }

            private void ResetUpgradeStand()
            {
                _upgradeStandPicked = false;
                _upgradeStandMoving = false;
                _upgradeStandForced = false;
                _upgradeStandReissued = false;
            }

            private ResponseFromUpdateState TickUpgrade()
            {
                BuildingBlock block = _upgradeBlock;
                if (block == null || block.IsDestroyed)
                {
                    ClearUpgrade();
                    return ResponseFromUpdateState.NONE;
                }
                float now = Time.realtimeSinceStartup;
                if (_upgradeStrikeAt > 0f)
                {
                    if (now < _upgradeStrikeAt) return ResponseFromUpdateState.NONE;
                    _upgradeStrikeAt = 0f;
                    StrikeUpgrade(block, now);
                    return ResponseFromUpdateState.NONE;
                }

                ItemDefinition hammerDef = ItemManager.FindItemDefinition(BuilderHands.HammerShortname);
                if (!_hands.Hold(Bot, hammerDef) || _hands.HeldEntity is not BaseMelee hammer)
                {
                    FinishUpgradeNow();
                    return ResponseFromUpdateState.NONE;
                }
                if (!HoldUpgradeStand(block)) return ResponseFromUpdateState.NONE;
                if (!_hands.IsReady || now < _upgradeSwingAt || hammer.HasAttackCooldown()) return ResponseFromUpdateState.NONE;

                HelperBaseRepair.Swing(Bot, hammer, HelperBaseRepair.AimPoint(block, Bot.eyes.position));
                _upgradeStrikeAt = now + Mathf.Max(0.05f, hammer.aiStrikeDelay);
                return ResponseFromUpdateState.NONE;
            }

            private void StrikeUpgrade(BuildingBlock block, float now)
            {
                string refusal = UpgradeRefusal(block, out bool final, out bool byBot, out bool byRules);
                if (refusal != null && byBot && !_upgradeStandPicked)
                {
                    _upgradeStandForced = true;
                    _upgradeSwingAt = now;
                    return;
                }
                if (refusal == null)
                {
                    block.ClientRPC(RpcTarget.NetworkGroup("DoUpgradeEffect"), (int)_upgradeGrade, _upgradeSkin);
                    block.ChangeGradeAndSkin(_upgradeGrade, _upgradeSkin, true, true);
                    Interface.CallHook("OnStructureUpgraded", block, Bot, _upgradeGrade, _upgradeSkin);
                    ClearUpgrade();
                    return;
                }
                float damageWait = UpgradeDamageCooldown - block.SecondsSinceAttacked;
                if (!final && damageWait > 0f)
                {
                    _upgradeSwingAt = now + damageWait + UpgradeRetrySeconds;
                    return;
                }
                _upgradeAttempts++;
                if (final || _upgradeAttempts >= MaxUpgradeAttempts)
                {
                    if (byRules) KeepGradeRefusedByRules();
                    else FinishUpgradeNow();
                    return;
                }
                _upgradeSwingAt = now + UpgradeRetrySeconds;
            }

            private string UpgradeRefusal(BuildingBlock block, out bool final, out bool byBot, out bool byRules)
            {
                final = false;
                byBot = false;
                byRules = false;
                if (!ConVar.Decay.CanUpgradeToGrade(_upgradeGrade))
                {
                    final = true;
                    byRules = true;
                    return "grade disabled by server (decay.upgrade_*_enabled)";
                }
                if (block.SecondsSinceAttacked < UpgradeDamageCooldown) return "recently damaged";
                if (block.CanChangeToGrade(_upgradeGrade, _upgradeSkin, Bot))
                {
                    if (Interface.CallHook("OnStructureUpgrade", block, Bot, _upgradeGrade, _upgradeSkin) == null) return null;
                    byRules = true;
                    return "blocked by plugin hook OnStructureUpgrade";
                }
                if (!block.IsUpgradeBlocked())
                {
                    byRules = true;
                    return "no building privilege";
                }
                Collider blocker = DeployVolume.LastDeployHit;
                BaseEntity blockerEntity = blocker != null ? blocker.ToBaseEntity() : null;
                byBot = IsBotEntity(blockerEntity);
                return "volume blocked by " + (byBot ? "builder itself" : blockerEntity != null ? blockerEntity.ShortPrefabName : blocker != null ? blocker.name : "?");
            }

            private bool IsBotEntity(BaseEntity entity) => entity != null && Bot != null && (entity == Bot || entity.EqualNetID(Bot));

            private bool HoldUpgradeStand(BuildingBlock block)
            {
                if (_upgradeStandMoving)
                {
                    if (IsStuck)
                    {
                        ResetStuck();
                        FinishUpgradeNow();
                        return false;
                    }
                    if (Navigator == null || !Navigator.ReachedPosition(_upgradeStand))
                    {
                        if (Navigator != null && !Navigator.Moving)
                        {
                            if (_upgradeStandReissued) return ArriveAtUpgradeStand(block);
                            _upgradeStandReissued = true;
                            _moveTarget = _upgradeStand;
                            SetTarget(_upgradeStand);
                            if (!IsStuck && !Navigator.Moving) return ArriveAtUpgradeStand(block);
                            return false;
                        }
                        _approachWatch.NoteWaiting("[Build]", Name, Bot, Navigator, IsStuck, block.transform.position, _upgradeStand, RadiusSphere);
                        return false;
                    }
                    return ArriveAtUpgradeStand(block);
                }

                string problem = _upgradeStandForced ? "builder itself blocked upgrade volume at strike" : UpgradeStandProblem(block);
                if (problem == null) return true;
                if (_upgradeStandPicked)
                {
                    FinishUpgradeNow();
                    return false;
                }
                _upgradeStandPicked = true;
                _upgradeStandForced = false;
                if (!TryPickUpgradeStand(block, out Vector3 stand))
                {
                    FinishUpgradeNow();
                    return false;
                }
                _upgradeStand = stand;
                _upgradeStandMoving = true;
                _moveTarget = stand;
                SetTarget(stand);
                if (!IsStuck && Navigator != null && !Navigator.Moving) return ArriveAtUpgradeStand(block);
                return false;
            }

            private bool ArriveAtUpgradeStand(BuildingBlock block)
            {
                _upgradeStandMoving = false;
                _approachWatch.Reset();
                string problem = UpgradeStandProblem(block);
                if (problem != null)
                {
                    FinishUpgradeNow();
                    return false;
                }
                return true;
            }

            private string UpgradeStandProblem(BuildingBlock block)
            {
                if (block.IsUpgradeBlocked() && IsBotEntity(DeployVolume.LastDeployHit != null ? DeployVolume.LastDeployHit.ToBaseEntity() : null))
                    return "builder itself in upgrade volume";
                Vector3 eyes = Bot.eyes.position;
                float distance = block.Distance(eyes);
                if (distance > UpgradeReach) return "block out of reach (" + distance.ToString("0.00") + " m)";
                if (!SeesPart(Bot, eyes, block)) return "no line of sight to block";
                return null;
            }

            private bool TryPickUpgradeStand(BuildingBlock block, out Vector3 stand)
            {
                Vector3 target = block.transform.position;
                _standBlock = block;
                _standVolumes = UpgradeVolumes(block);
                List<BlueprintEntity> entities = Controller.Blueprint?.Entities;
                _standFootprint = entities != null && _upgradeStep >= 0 && _upgradeStep < entities.Count
                    ? entities[_upgradeStep].PrefabBounds : block.bounds;
                _standEyeOffset = Bot.eyes.position - Bot.transform.position;
                Vector3 botPos = Bot.transform.position;
                _standBotPos = botPos;
                CaptureBotCapsule();
                _keepsClearForUpgrade ??= KeepsClearForUpgrade;
                uint buildingID = Controller.Snapshot.BuildingID;
                stand = _standPoint.Pick(Navigator, botPos, buildingID, target, _keepsClearForUpgrade);
                bool found = _standPoint.IsVia;
                if (!found)
                {
                    HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                    if (store.TryGet(buildingID, out HelperBuildingNavMesh.BuildingNav nav) && store.TrySample(nav, target, out Vector3 onHouse)
                        && KeepsClearForUpgrade(onHouse, target))
                    {
                        bool hasFrom = store.TrySample(nav, botPos, out Vector3 from) || store.TryNearestSurface(nav, botPos, out from);
                        HelperSavedNavMesh.NavPathResult route = hasFrom
                            ? store.TryBuildRoute(nav, from, onHouse, null, out _, out _)
                            : HelperSavedNavMesh.NavPathResult.Complete;
                        if (route == HelperSavedNavMesh.NavPathResult.Complete)
                        {
                            stand = onHouse;
                            found = true;
                        }
                    }
                    if (!found && Navigator != null && Navigator.GetNearestNavmeshPosition(target, out Vector3 onGame, NavigatorNpc.FinishSnapRadius)
                        && KeepsClearForUpgrade(onGame, target))
                    {
                        if (!Navigator.GetNearestNavmeshPosition(botPos, out Vector3 botOnMesh, StandPointPicker.BotSnapRange)
                            || Navigator.HasWorldPath(botOnMesh, onGame))
                        {
                            stand = onGame;
                            found = true;
                        }
                    }
                }
                _standBlock = null;
                _standVolumes = null;
                return found;
            }

            private bool KeepsClearForUpgrade(Vector3 candidate, Vector3 target)
            {
                BuildingBlock block = _standBlock;
                if (block == null || block.IsDestroyed) return false;
                if ((candidate - _standBotPos).sqrMagnitude < StandPointPicker.ViaArrival * StandPointPicker.ViaArrival) return false;
                Transform t = block.transform;
                Vector3 feet = StandFeet(candidate);
                if (!BodyClearAt(feet)) return false;
                if (BotOverlapsFootprint(feet, _standFootprint, t.position, t.rotation, out _, ViaFootprintClearance)) return false;
                if (_standVolumes != null && BodyInVolumes(feet, _standVolumes, t.position, t.rotation, StandPointPicker.ViaFinish)) return false;
                if (Mathf.Abs(feet.y - FootprintTopY(block.bounds, t.position, t.rotation)) < StandPointPicker.LevelTolerance
                    && Mathf.Abs(SignedPlanDistance(feet, block.bounds, t.position, t.rotation)) < _capsuleRadius + StandPointPicker.ViaFinish)
                    return false;
                Vector3 eyes = feet + _standEyeOffset;
                return block.Distance(eyes) <= UpgradeReach - StandPointPicker.ViaFinish && SeesPart(Bot, eyes, block);
            }

            private static DeployVolume[] UpgradeVolumes(BuildingBlock block)
            {
                if (block.blockDefinition == null || !block.blockDefinition.checkVolumeOnUpgrade) return null;
                DeployVolume[] volumes = PrefabAttribute.server.FindAll<DeployVolume>(block.prefabID);
                return volumes != null && volumes.Length > 0 ? volumes : null;
            }

            private static DeployVolume[] PendingUpgradeVolumes(BlueprintEntity be, BuildingGrade.Enum grade)
            {
                if (!be.IsBuildingBlock) return null;
                uint prefabID = StringPool.Get(be.PrefabName);
                if (prefabID == 0) return null;
                Construction construction = PrefabAttribute.server.Find<Construction>(prefabID);
                if (construction == null || !construction.checkVolumeOnUpgrade) return null;
                BuildingGrade gradeBase = construction.defaultGrade?.gradeBase;
                if (gradeBase == null || gradeBase.type >= grade) return null;
                DeployVolume[] volumes = PrefabAttribute.server.FindAll<DeployVolume>(prefabID);
                return volumes != null && volumes.Length > 0 ? volumes : null;
            }

            private void CaptureBotCapsule()
            {
                CapsuleCollider capsule = Bot.GetComponent<CapsuleCollider>();
                if (capsule != null)
                {
                    _capsuleRadius = capsule.radius;
                    _capsuleBottom = capsule.center.y - capsule.height * 0.5f;
                    _capsuleTop = capsule.center.y + capsule.height * 0.5f;
                    return;
                }
                _capsuleRadius = BasePlayer.GetRadius();
                _capsuleBottom = 0f;
                _capsuleTop = BasePlayer.GetHeight(false);
            }

            private void FinishUpgradeNow()
            {
                BuildingBlock block = _upgradeBlock;
                if (block == null) return;
                ClearUpgrade();
                if (block.IsDestroyed) return;
                block.ChangeGradeAndSkin(_upgradeGrade, _upgradeSkin, false, true);
                Interface.CallHook("OnStructureUpgraded", block, Bot, _upgradeGrade, _upgradeSkin);
            }

            private void KeepGradeRefusedByRules()
            {
                ClearUpgrade();
            }

            private RNPCsBuildersAddon Plugin => Controller?.Plugin;

            private void RecordStepTargetIssue(int step, Vector3 target)
            {
                Vector3 position = Bot.transform.position;
                if (_stepTargetIssueStep != step || _stepTargetIssueTarget != target
                    || (position - _stepTargetIssuePosition).sqrMagnitude >= StepTargetProgress * StepTargetProgress)
                    _stepTargetReissues = 0;
                _stepTargetIssueStep = step;
                _stepTargetIssueTarget = target;
                _stepTargetIssuePosition = position;
            }

            private void WatchProgress(int step, Vector3 target)
            {
                if (Bot == null || Navigator == null || !Navigator.Moving)
                {
                    _progressStep = -1;
                    return;
                }
                float now = Time.realtimeSinceStartup;
                Vector3 pos = Bot.transform.position;
                float distance = Vector3.Distance(pos, target);
                if (_progressStep != step || (_progressTarget - target).sqrMagnitude > 0.01f || distance < _progressBest - 1f
                    || (pos - _progressAnchor).sqrMagnitude > 4f)
                {
                    _progressStep = step;
                    _progressTarget = target;
                    _progressAnchor = pos;
                    _progressBest = distance;
                    _progressSince = now;
                    return;
                }
                if (now - _progressSince < NoProgressSeconds) return;
                Debug.LogWarning<RNPCsBuildersAddon>("[Build] Navigator is moving but the bot has not moved or come closer to the step target for {0:0} s - stopping it: bot={1} step={2}/{3} pos={4} target={5}",
                    now - _progressSince, Bot.displayName, step, Controller.Blueprint.Entities.Count, pos, target);
                _progressStep = -1;
                Stop();
            }

            private void ResetMoveTarget()
            {
                _moveTarget = Vector3.zero;
                _navTargetStep = -1;
                _navTargetIsVia = false;
                _navTargetOutOfReach = false;
                _stepTargetIssueStep = -1;
                _stepTargetReissues = 0;
                _approachWatch.Reset();
            }

            private float StepReachRadius(int step, Vector3 worldPos)
            {
                if (_navTargetStep != step || !_navTargetIsVia) return ReachRadius;
                return Mathf.Max(ReachRadius, HorizontalGap(_navTarget, worldPos) + StandPointPicker.ViaFinish);
            }

            private void ResolveNavTarget(int step, BlueprintEntity be, BuildingGrade.Enum grade, Vector3 worldPos, Quaternion worldRot)
            {
                if (_navTargetStep == step) return;
                _navTargetStep = step;
                if (_closedCellWarpStep != step) _closedCellWarpStep = -1;
                _navTargetIsVia = TryPickViaPoint(step, be, grade, worldPos, worldRot, out Vector3 via, out bool outOfReach);
                if (_closedCellWarpStep == step && !outOfReach)
                {
                    outOfReach = true;
                    _navTargetIsVia = false;
                }
                _navTargetOutOfReach = outOfReach;
                _navTarget = _navTargetIsVia ? via : worldPos;
            }

            private static float PlaceReach(BlueprintEntity be)
            {
                uint prefabID = StringPool.Get(be.PrefabName);
                if (prefabID == 0) return DefaultPlaceReach;
                if (PlaceReachCache.TryGetValue(prefabID, out float reach)) return reach;
                Construction construction = PrefabAttribute.server.Find<Construction>(prefabID);
                reach = construction != null ? construction.maxplaceDistance + 1f : DefaultPlaceReach;
                PlaceReachCache[prefabID] = reach;
                return reach;
            }

            private bool TryPickViaPoint(int step, BlueprintEntity be, BuildingGrade.Enum grade, Vector3 worldPos, Quaternion worldRot, out Vector3 via,
                out bool outOfReach)
            {
                outOfReach = false;
                ResolveStepSeal(step, be);
                StandPointPicker picker = _sealFilter ? _openSidePoint : _standPoint;
                Vector3 botPos = Bot.transform.position;
                bool onPlace = Controller.IsOnPlace(botPos);
                float reach = PlaceReach(be);
                float eyesDy = worldPos.y - Bot.eyes.position.y;
                bool beyondReach = onPlace && Mathf.Abs(eyesDy) > reach;
                _pickBlock = be;
                _pickRot = worldRot;
                _pickTopY = FootprintTopY(be.PrefabBounds, worldPos, worldRot);
                _pickVolumes = PendingUpgradeVolumes(be, grade);
                CaptureBotCapsule();
                _keepsClearOfBlock ??= KeepsClearOfBlock;
                via = picker.Pick(Navigator, botPos, Controller.Snapshot.BuildingID, worldPos, _keepsClearOfBlock, !beyondReach);
                _pickBlock = null;
                _pickVolumes = null;

                if (picker.IsVia)
                {
                    return true;
                }

                if (beyondReach)
                {
                    outOfReach = true;
                    return false;
                }

                Vector3 approach = Vector3.zero;
                bool hasApproach = !picker.TargetOnSurface && picker.TryGetApproach(out approach);
                if (hasApproach && (!onPlace || Mathf.Abs(approach.y - botPos.y) <= ApproachLevelTolerance))
                {
                    via = approach;
                    return true;
                }

                return false;
            }

            private void ResolveStepSeal(int step, BlueprintEntity be)
            {
                _sealFilter = false;
                _sealFilterAfter = false;
                _sealTargetClosed = false;
                _sealLostCells = 0;
                _sealLevel = be.LocalPos.y;
                _sealPlacePos = Controller.PlaceWorldPos;
                _sealPlaceInverse = Quaternion.Inverse(Controller.PlaceRotation);
                if (!_sealGrid.Prepare(Controller.Blueprint, Controller.Snapshot, _sealLevel)) return;
                bool barrier = _sealGrid.IsBarrier(step);
                _sealTargetClosed = _sealGrid.Query(be.LocalPos, false) == SealGrid.Side.Closed
                    && !HasHouseRouteToTarget(Blueprint.StepWorldPos(be, _sealPlacePos, Controller.PlaceRotation));
                if (barrier) _sealLostCells = _sealGrid.ComputeAfter(step);
                _sealFilterAfter = barrier;
                _sealFilter = _sealTargetClosed || (barrier && (_sealLostCells >= SealGrid.MinClosedCells || _sealLeadStep == step));
            }

            private bool IsOpenSideForStep(Vector3 world)
            {
                Vector3 local = _sealPlaceInverse * (world - _sealPlacePos);
                if (Mathf.Abs(local.y - _sealLevel) > SealGrid.LevelBand) return true;
                SealGrid.Side side = _sealGrid.Query(local, _sealFilterAfter);
                return side == SealGrid.Side.Open || side == SealGrid.Side.Outside;
            }

            private bool HasHouseRouteToTarget(Vector3 target)
            {
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                if (!store.TryGet(Controller.Snapshot.BuildingID, out HelperBuildingNavMesh.BuildingNav nav)) return false;
                if (!store.TrySample(nav, target, out Vector3 onHouse)) return false;
                Vector3 botPos = Bot.transform.position;
                if (!store.TrySample(nav, botPos, out Vector3 from) && !store.TryNearestSurface(nav, botPos, out from)) return false;
                return store.TryBuildRoute(nav, from, onHouse, null, out _, out _) == HelperSavedNavMesh.NavPathResult.Complete;
            }

            private Vector3 ToPlaceLocal(Vector3 world) => Quaternion.Inverse(Controller.PlaceRotation) * (world - Controller.PlaceWorldPos);

            private bool IsOpenSideAt(Vector3 world, float level, bool after, bool otherLevelAnywhere)
            {
                Vector3 local = ToPlaceLocal(world);
                if (Mathf.Abs(local.y - level) > SealGrid.LevelBand) return otherLevelAnywhere || !_sealGrid.InPlan(local);
                SealGrid.Side side = _sealGrid.Query(local, after);
                return side == SealGrid.Side.Open || side == SealGrid.Side.Outside;
            }

            private bool LetBotOutBeforeSeal(int step, BlueprintEntity be)
            {
                float level = be.LocalPos.y;
                if (!_sealGrid.Prepare(Controller.Blueprint, Controller.Snapshot, level) || !_sealGrid.IsBarrier(step)) return true;
                Vector3 feet = Bot.transform.position;
                Vector3 local = ToPlaceLocal(feet);
                if (Mathf.Abs(local.y - level) > SealGrid.LevelBand || _sealGrid.Query(local, false) != SealGrid.Side.Open) return true;
                _sealGrid.ComputeAfter(step);
                if (_sealGrid.Query(local, true) != SealGrid.Side.Closed) return true;

                if (_sealLeadStep != step)
                {
                    _sealLeadStep = step;
                    _sealDefers = 0;
                }
                int total = Controller.Blueprint.Entities.Count;
                if (++_sealDefers <= MaxSealDefers)
                {
                    ResetMoveTarget();
                    _nextSpawnTime = Time.realtimeSinceStartup + SealDeferSeconds;
                    return false;
                }
                _sealLeadStep = -1;
                _sealDefers = 0;
                _nextClosedCellCheck = Time.realtimeSinceStartup + SealRecheckSeconds;
                Debug.LogWarning<RNPCsBuildersAddon>("[Build] Part closes bot's cell: bot did not walk out after {0} deferrals - placing, closed cell check follows: step={1}/{2} prefab={3} bot={4} pos={5}",
                    MaxSealDefers, step, total, be.PrefabName, Bot.displayName, feet);
                return true;
            }

            private bool LeaveClosedCell(int step, BlueprintEntity be)
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextClosedCellCheck) return false;
                _nextClosedCellCheck = now + ClosedCellCheckSeconds;
                INavigator navigator = Navigator;
                if (navigator == null || navigator.IsOnLadder) return false;
                Vector3 feet = Bot.transform.position;
                if (!Controller.IsOnPlace(feet)) return false;
                Vector3 local = ToPlaceLocal(feet);
                if (!_sealGrid.Prepare(Controller.Blueprint, Controller.Snapshot, local.y)) return false;
                if (_sealGrid.Query(local, false) != SealGrid.Side.Closed) return false;
                bool logNow = now >= _nextClosedCellLogTime;
                int total = Controller.Blueprint.Entities.Count;
                if (!Controller.TryGetGroundExit(navigator, feet, out Vector3 ground))
                {
                    if (logNow)
                    {
                        _nextClosedCellLogTime = now + ClosedCellLogSeconds;
                        Debug.LogWarning<RNPCsBuildersAddon>("[Build] Bot is in a closed cell on the level plan, but there is no ground exit near the base to check whether it is trapped: bot={0} pos={1} step={2}/{3} prefab={4}",
                            Bot.displayName, feet, step, total, be.PrefabName);
                    }
                    return false;
                }
                if (navigator.HasRouteBetween(feet, ground, out _))
                {
                    _nextClosedCellCheck = now + ClosedCellRouteRecheckSeconds;
                    if (logNow)
                    {
                        _nextClosedCellLogTime = now + ClosedCellLogSeconds;
                    }
                    return false;
                }
                if (!Controller.GroundExitStillConnected(navigator)) return false;
                if (!TryFindOpenSpot(local.y, ground, out Vector3 spot, out int rejected))
                {
                    _nextClosedCellCheck = now + ClosedCellRouteRecheckSeconds;
                    if (logNow)
                    {
                        _nextClosedCellLogTime = now + ClosedCellLogSeconds;
                        Debug.LogWarning<RNPCsBuildersAddon>("[Build] Bot is in a closed cell with no route to ground outside, no spot with a route out to move it to: bot={0} pos={1} ground={2} rejectedSpots={3} step={4}/{5} prefab={6}",
                            Bot.displayName, feet, ground, rejected, step, total, be.PrefabName);
                    }
                    return false;
                }
                MoveBotToOpenSpot(spot);
                _closedCellWarpStep = step;
                return true;
            }

            private bool LeaveIsolatedSpot(int step, BlueprintEntity be, Vector3 feet)
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextTrapCheck) return false;
                INavigator navigator = Navigator;
                if (navigator == null || navigator.IsOnLadder) return false;
                if (!Controller.InBlueprintPlan(feet) || feet.y - TerrainMeta.HeightMap.GetHeight(feet) < TrapCheckAboveTerrain)
                {
                    _trapSuspectSince = 0f;
                    return false;
                }
                if (!Controller.TryGetGroundExit(navigator, feet, out Vector3 ground)) return false;
                _nextTrapCheck = now + TrapConfirmSeconds;
                if (navigator.HasRouteBetween(feet, ground, out _))
                {
                    _trapSuspectSince = 0f;
                    _nextTrapCheck = now + TrapClearRecheckSeconds;
                    return false;
                }
                if (!Controller.GroundExitStillConnected(navigator)) return false;
                int total = Controller.Blueprint.Entities.Count;
                if (_trapSuspectSince <= 0f || now - _trapSuspectSince > TrapConfirmWindow)
                {
                    _trapSuspectSince = now;
                    return false;
                }
                _trapSuspectSince = 0f;
                Vector3 local = ToPlaceLocal(feet);
                Vector3 spot;
                int rejected = 0;
                bool found = _sealGrid.Prepare(Controller.Blueprint, Controller.Snapshot, local.y)
                    ? TryFindOpenSpot(local.y, ground, out spot, out rejected)
                    : TryGroundExitSpot(ground, out spot);
                if (!found)
                {
                    _nextTrapCheck = now + TrapClearRecheckSeconds;
                    if (now >= _nextTrapLogTime)
                    {
                        _nextTrapLogTime = now + TrapLogSeconds;
                        Debug.LogWarning<RNPCsBuildersAddon>("[Build] Bot is trapped on the building (no route to ground outside, confirmed twice), no spot with a route out to move it to: bot={0} pos={1} ground={2} rejectedSpots={3} step={4}/{5} prefab={6}",
                            Bot.displayName, feet, ground, rejected, step, total, be.PrefabName);
                    }
                    return false;
                }
                MoveBotToOpenSpot(spot);
                return true;
            }

            private bool TrapSuspected => _trapSuspectSince > 0f && Time.realtimeSinceStartup - _trapSuspectSince <= TrapConfirmWindow;

            private void MoveBotToOpenSpot(Vector3 spot)
            {
                Navigator.Warp(spot);
                ResetStuck();
                ResetMoveTarget();
                if (_upgradeBlock != null) ResetUpgradeStand();
            }

            private bool TryFindOpenSpot(float level, Vector3 ground, out Vector3 spot, out int rejected)
            {
                spot = Vector3.zero;
                rejected = 0;
                INavigator navigator = Navigator;
                if (navigator == null) return false;
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                bool hasHouse = store.TryGet(Controller.Snapshot.BuildingID, out HelperBuildingNavMesh.BuildingNav nav);
                Vector3 feet = Bot.transform.position;
                float floorY = feet.y;
                Vector3 under = feet;
                bool botOnHouse = hasHouse && (store.TrySample(nav, feet, out under) || store.TryNearestSurface(nav, feet, out under));
                if (botOnHouse) floorY = under.y;
                float maxSnapSqr = MaxWarpSnapShift * MaxWarpSnapShift;
                int routeChecks = 0, houseChecks = 0;
                for (int ring = 0; ring < OpenSpotRadii.Length && routeChecks < MaxOpenSpotRouteChecks; ring++)
                {
                    float radius = OpenSpotRadii[ring];
                    int count = 0;
                    for (int k = 0; k < ClearRingDirections; k++)
                    {
                        float angle = k * Mathf.PI * 2f / ClearRingDirections;
                        float x = feet.x + Mathf.Cos(angle) * radius, z = feet.z + Mathf.Sin(angle) * radius;
                        bool onHouse = true;
                        Vector3 probe;
                        if (!hasHouse || !store.TrySample(nav, new Vector3(x, floorY, z), out probe))
                        {
                            onHouse = false;
                            if (!navigator.GetNearestNavmeshPosition(new Vector3(x, feet.y, z), out probe, GroundClearSnapRange))
                            {
                                Vector3 onGround = new Vector3(x, feet.y, z);
                                onGround.y = Mathf.Min(feet.y, TerrainMeta.HeightMap.GetHeight(onGround));
                                if (!navigator.GetNearestNavmeshPosition(onGround, out probe, OpenSpotGroundSnapRange)) continue;
                            }
                        }
                        if (navigator.GetNearestNavmeshPosition(probe, out Vector3 snapped, 1f))
                        {
                            if ((snapped - probe).sqrMagnitude > maxSnapSqr) continue;
                            probe = snapped;
                        }
                        if (!IsOpenSideAt(probe, level, false, false)) continue;
                        if (!BodyClearAt(probe)) continue;
                        if (botOnHouse && onHouse && houseChecks < MaxOpenSpotHouseChecks)
                        {
                            houseChecks++;
                            if (store.TryBuildRoute(nav, under, probe, null, out _, out _) == HelperSavedNavMesh.NavPathResult.Complete) continue;
                        }
                        _openSpotPoints[count] = probe;
                        _openSpotSqr[count] = (probe - feet).sqrMagnitude;
                        count++;
                    }
                    while (count > 0 && routeChecks < MaxOpenSpotRouteChecks)
                    {
                        int nearest = 0;
                        for (int i = 1; i < count; i++)
                            if (_openSpotSqr[i] < _openSpotSqr[nearest]) nearest = i;
                        Vector3 candidate = _openSpotPoints[nearest];
                        count--;
                        _openSpotPoints[nearest] = _openSpotPoints[count];
                        _openSpotSqr[nearest] = _openSpotSqr[count];
                        routeChecks++;
                        if (!navigator.HasRouteBetween(candidate, ground, out _))
                        {
                            rejected++;
                            continue;
                        }
                        spot = candidate;
                        return true;
                    }
                }
                return TryGroundExitSpot(ground, out spot);
            }

            private bool TryGroundExitSpot(Vector3 ground, out Vector3 spot)
            {
                spot = ground;
                if (BodyClearAt(ground)) return true;
                Controller.ForgetGroundExit();
                return false;
            }

            internal static bool BodyClearAt(Vector3 feet)
            {
                return !Physics.CheckCapsule(feet + Vector3.up * (ClearSpotProbeLift + ClearSpotProbeRadius),
                    feet + Vector3.up * (BotBodyHeight - ClearSpotProbeRadius), ClearSpotProbeRadius, ClearSpotProbeMask,
                    QueryTriggerInteraction.Ignore);
            }

            internal static bool TrySampleBelow(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, Vector3 target, out Vector3 hit)
            {
                for (int i = 0; i < ViaBelowDepths.Length; i++)
                {
                    Vector3 probe = new Vector3(target.x, target.y - ViaBelowDepths[i], target.z);
                    if (store.TrySample(nav, probe, out hit)) return true;
                }
                hit = target;
                return false;
            }

            private bool KeepsClearOfBlock(Vector3 candidate, Vector3 target)
            {
                Vector3 feet = StandFeet(candidate);
                if (!BodyClearAt(feet)) return false;
                if (BotOverlapsFootprint(feet, _pickBlock.PrefabBounds, target, _pickRot, out bool overPlan, ViaFootprintClearance)) return false;
                if (overPlan && Mathf.Abs(feet.y - _pickTopY) < StandPointPicker.LevelTolerance) return false;
                if (_pickVolumes != null && BodyInVolumes(feet, _pickVolumes, target, _pickRot, StandPointPicker.ViaFinish)) return false;
                if (InClosedCellAway(feet)) return false;
                return !_sealFilter || IsOpenSideForStep(feet);
            }

            private bool InClosedCellAway(Vector3 feet)
            {
                if (!Controller.IsOnPlace(feet)) return false;
                Vector3 local = ToPlaceLocal(feet);
                if (!_sealGrid.InPlan(local) || _sealGrid.QueryAt(Controller.Snapshot, local) != SealGrid.Side.Closed) return false;
                Vector3 botPos = Bot.transform.position;
                if (Controller.IsOnPlace(botPos))
                {
                    Vector3 botLocal = ToPlaceLocal(botPos);
                    if (Mathf.Abs(botLocal.y - local.y) < SealGrid.LevelBand && _sealGrid.QueryAt(Controller.Snapshot, botLocal) == SealGrid.Side.Closed)
                        return false;
                }
                return true;
            }

            private Vector3 StandFeet(Vector3 point)
            {
                INavigator navigator = Navigator;
                return navigator != null && navigator.GetNearestNavmeshPosition(point, out Vector3 feet, NavigatorNpc.FinishSnapRadius) ? feet : point;
            }

            private static float SignedPlanDistance(Vector3 point, Bounds bounds, Vector3 pos, Quaternion rot)
            {
                Vector3 c = bounds.center, e = bounds.extents;
                float ax, az, ex, ez;
                if (Mathf.Abs((rot * Vector3.up).y) > 0.99f)
                {
                    Vector3 local = Quaternion.Inverse(rot) * (point - pos);
                    ax = Mathf.Abs(local.x - c.x);
                    az = Mathf.Abs(local.z - c.z);
                    ex = e.x;
                    ez = e.z;
                }
                else
                {
                    float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                Vector3 corner = pos + rot * (c + new Vector3(sx * e.x, sy * e.y, sz * e.z));
                                minX = Mathf.Min(minX, corner.x);
                                maxX = Mathf.Max(maxX, corner.x);
                                minZ = Mathf.Min(minZ, corner.z);
                                maxZ = Mathf.Max(maxZ, corner.z);
                            }
                    ax = Mathf.Abs(point.x - (minX + maxX) * 0.5f);
                    az = Mathf.Abs(point.z - (minZ + maxZ) * 0.5f);
                    ex = (maxX - minX) * 0.5f;
                    ez = (maxZ - minZ) * 0.5f;
                }
                float dx = ax - ex, dz = az - ez;
                if (dx <= 0f && dz <= 0f) return Mathf.Max(dx, dz);
                float ox = Mathf.Max(dx, 0f), oz = Mathf.Max(dz, 0f);
                return Mathf.Sqrt(ox * ox + oz * oz);
            }

            private bool BodyInVolumes(Vector3 feet, DeployVolume[] volumes, Vector3 pos, Quaternion rot, float margin)
            {
                int bodyMask = 1 << Bot.gameObject.layer;
                for (int i = 0; i < volumes.Length; i++)
                {
                    DeployVolume volume = volumes[i];
                    if (volume == null || (volume.layers.value & bodyMask) == 0) continue;
                    Vector3 center;
                    Quaternion boxRot;
                    Vector3 extents;
                    if (volume is DeployVolumeOBB obb)
                    {
                        center = pos + rot * (obb.worldRotation * obb.bounds.center + obb.worldPosition);
                        boxRot = rot * obb.worldRotation;
                        extents = obb.bounds.extents;
                    }
                    else if (volume is DeployVolumeEntityBounds entityBounds)
                    {
                        center = pos + rot * entityBounds.bounds.center;
                        boxRot = rot;
                        extents = entityBounds.bounds.extents;
                    }
                    else if (volume is DeployVolumeCapsule capsule)
                    {
                        center = pos + rot * (capsule.worldRotation * capsule.center + capsule.worldPosition);
                        boxRot = rot * capsule.worldRotation;
                        extents = new Vector3(capsule.radius, capsule.height * 0.5f + capsule.radius, capsule.radius);
                    }
                    else if (volume is DeployVolumeSphere sphere)
                    {
                        center = pos + rot * (sphere.worldRotation * sphere.center + sphere.worldPosition);
                        boxRot = rot;
                        extents = new Vector3(sphere.radius, sphere.radius, sphere.radius);
                    }
                    else
                    {
                        continue;
                    }
                    if (BodyHitsBox(feet, _capsuleRadius, _capsuleBottom, _capsuleTop, margin, center, boxRot, extents)) return true;
                }
                return false;
            }

            private static bool BodyHitsBox(Vector3 feet, float radius, float bottom, float top, float margin, Vector3 center,
                Quaternion rot, Vector3 extents)
            {
                float axisLow = feet.y + bottom + radius, axisHigh = feet.y + top - radius;
                if (axisHigh < axisLow)
                {
                    float mid = (axisLow + axisHigh) * 0.5f;
                    axisLow = mid;
                    axisHigh = mid;
                }
                float planDistance, boxLow, boxHigh;
                if (Mathf.Abs((rot * Vector3.up).y) > 0.99f)
                {
                    Vector3 local = Quaternion.Inverse(rot) * new Vector3(feet.x - center.x, 0f, feet.z - center.z);
                    float dx = Mathf.Max(Mathf.Abs(local.x) - extents.x, 0f);
                    float dz = Mathf.Max(Mathf.Abs(local.z) - extents.z, 0f);
                    planDistance = Mathf.Sqrt(dx * dx + dz * dz);
                    boxLow = center.y - extents.y;
                    boxHigh = center.y + extents.y;
                }
                else
                {
                    float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                    boxLow = float.MaxValue;
                    boxHigh = float.MinValue;
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                Vector3 corner = center + rot * new Vector3(sx * extents.x, sy * extents.y, sz * extents.z);
                                minX = Mathf.Min(minX, corner.x);
                                maxX = Mathf.Max(maxX, corner.x);
                                boxLow = Mathf.Min(boxLow, corner.y);
                                boxHigh = Mathf.Max(boxHigh, corner.y);
                                minZ = Mathf.Min(minZ, corner.z);
                                maxZ = Mathf.Max(maxZ, corner.z);
                            }
                    float dx = feet.x - Mathf.Clamp(feet.x, minX, maxX);
                    float dz = feet.z - Mathf.Clamp(feet.z, minZ, maxZ);
                    planDistance = Mathf.Sqrt(dx * dx + dz * dz);
                }
                float dy = axisLow > boxHigh ? axisLow - boxHigh : axisHigh < boxLow ? boxLow - axisHigh : 0f;
                float gap = Mathf.Max(planDistance - margin, 0f);
                return gap * gap + dy * dy < radius * radius;
            }

            internal static bool TrySampleAtHeight(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, Vector3 target, out Vector3 best)
            {
                best = target;
                for (float radius = 1f; radius <= 5.5f; radius += 1.5f)
                {
                    float bestSqr = float.MaxValue;
                    for (int k = 0; k < 8; k++)
                    {
                        float angle = k * Mathf.PI * 0.25f;
                        Vector3 probe = new Vector3(target.x + Mathf.Cos(angle) * radius, target.y, target.z + Mathf.Sin(angle) * radius);
                        if (!store.TrySample(nav, probe, out Vector3 hit)) continue;
                        float hx = hit.x - target.x, hz = hit.z - target.z;
                        float sqr = hx * hx + hz * hz;
                        if (sqr >= bestSqr) continue;
                        bestSqr = sqr;
                        best = hit;
                    }
                    if (bestSqr < float.MaxValue) return true;
                }
                return false;
            }

            internal static float HorizontalGap(Vector3 a, Vector3 b) => Vector3Ex.Distance2D(a, b);

            internal static bool IsPrefabGrounded(StabilityEntity se)
            {
                if (PrefabGroundedCache.TryGetValue(se.prefabID, out bool grounded)) return grounded;
                GameObject prefab = GameManager.server.FindPrefab(se.PrefabName);
                StabilityEntity prefabEntity = prefab != null ? prefab.GetComponent<StabilityEntity>() : null;
                grounded = prefabEntity != null && prefabEntity.grounded;
                PrefabGroundedCache[se.prefabID] = grounded;
                return grounded;
            }

            private static readonly Dictionary<uint, bool> PrefabGroundedCache = new Dictionary<uint, bool>();

            private static BuildingGrade.Enum PlacementGrade(BuildingBlock block, BuildingGrade.Enum target)
            {
                BuildingGrade gradeBase = block.blockDefinition?.defaultGrade?.gradeBase;
                if (gradeBase == null) return target;
                return gradeBase.type < target ? gradeBase.type : target;
            }

            private static ulong GradeSkin(BlueprintEntity be, BuildingGrade.Enum grade)
                => be.Grade.HasValue && (int)grade == be.Grade.Value ? be.SkinID : 0UL;

            private BaseEntity SpawnEntity(BlueprintEntity be, BuildingGrade.Enum grade, Vector3 worldPos, Quaternion worldRot, bool forceGrounded, out bool destroyedDuringSpawn)
            {
                destroyedDuringSpawn = false;
                BaseEntity entity = GameManager.server.CreateEntity(be.PrefabName, worldPos, worldRot);
                if (entity == null) return null;

                entity.OwnerID = Bot.userID;
                entity.skinID = be.SkinID;

                if (forceGrounded && entity is StabilityEntity se) se.grounded = true;

                entity.Spawn();
                destroyedDuringSpawn = entity.IsDestroyed || entity.net == null;
                if (destroyedDuringSpawn) return null;

                AttachSoloLock(entity, Bot.userID);

                if (entity is BuildingBlock bb && be.Grade.HasValue)
                {
                    BuildingGrade.Enum placed = PlacementGrade(bb, grade);
                    bb.skinID = placed == grade ? GradeSkin(be, grade) : 0UL;
                    bb.SetGrade(placed);
                    bb.SetHealthToMax();
                    bb.SendNetworkUpdate();
                }

                if (entity is DecayEntity de)
                {
                    if (Controller.Snapshot.BuildingID == 0)
                        Controller.Snapshot.BuildingID = BuildingManager.server.NewBuildingID();
                    de.AttachToBuilding(Controller.Snapshot.BuildingID);
                    BuildingManager.server.CheckMerge(de);
                }

                ApplyFlagsToEntity(entity, be.Flags);

                if (entity is AutoTurret || entity is GunTrap || entity is FlameTurret || entity is SamSite)
                {
                    Controller.RefillDefenseEntity(entity);
                }
                else if (BuilderController.IsBaseLight(entity))
                {
                    BuilderController.PowerLight((IOEntity)entity);
                }
                else if (entity is BaseFuelLightSource lamp)
                {
                    Controller.LightLamp(lamp, Controller.Setup?.Turrets);
                }

                destroyedDuringSpawn = entity.IsDestroyed || entity.net == null;
                if (destroyedDuringSpawn) return null;

                if (entity is BuildingPrivlidge tc)
                {
                    Controller.TC = tc;
                    if (tc.authorizedPlayers != null && !tc.authorizedPlayers.Contains(Bot.userID))
                    {
                        tc.authorizedPlayers.Add(Bot.userID);
                        tc.SendNetworkUpdate();
                    }
                    AnnounceBase(Bot, tc);
                }
                if (entity is SleepingBag bag)
                {
                    Controller.Snapshot.RespawnPos = SerializableVector3.FromVector3(bag.transform.position);
                }
                return entity;
            }

            private const string SoloLockPrefab = "assets/prefabs/locks/keylock/lock.key.prefab";

            internal static void AttachSoloLock(BaseEntity entity, ulong ownerID)
            {
                if (!entity.HasSlot(BaseEntity.Slot.Lock)) return;
                if (entity.GetSlot(BaseEntity.Slot.Lock) != null) return;

                KeyLock keyLock = GameManager.server.CreateEntity(SoloLockPrefab) as KeyLock;
                if (keyLock == null) return;

                keyLock.SetParent(entity, entity.GetSlotAnchorName(BaseEntity.Slot.Lock));
                keyLock.OwnerID = ownerID;
                keyLock.keyCode = UnityEngine.Random.Range(1, 100000);
                keyLock.Spawn();
                entity.SetSlot(BaseEntity.Slot.Lock, keyLock);
                keyLock.SetFlagLocal(BaseEntity.Flags.Locked, true);
                keyLock.SendNetworkUpdate();
            }

            private void ResetFootprintTracking()
            {
                _footprintDeferStep = -1;
                _footprintDeferCount = 0;
                _postSpawnEntity = null;
                _postSpawnBlueprint = null;
            }

            private static string PartKind(BlueprintEntity be) => be.IsDeployable ? "deployable" : "block";

            private bool ClearFootprintBeforeSpawn(BlueprintEntity be, Vector3 worldPos, Quaternion worldRot, int step, out bool leave)
            {
                leave = false;
                if (!BotOverlapsFootprint(Bot.transform.position, be.PrefabBounds, worldPos, worldRot, out _)) return true;
                if (TryClearBotFromFootprint(be, worldPos, worldRot, step, false, false))
                {
                    _footprintDeferStep = -1;
                    _footprintDeferCount = 0;
                    return true;
                }

                if (_footprintDeferStep != step)
                {
                    _footprintDeferStep = step;
                    _footprintDeferCount = 0;
                }
                _footprintDeferCount++;
                string kind = be.IsDeployable ? "Deployable" : "Block";
                if (_footprintDeferCount <= MaxFootprintDefers)
                {
                    _nextSpawnTime = Time.realtimeSinceStartup + FootprintDeferSeconds;
                    return false;
                }

                _footprintDeferStep = -1;
                _footprintDeferCount = 0;
                if (TryClearBotFromFootprint(be, worldPos, worldRot, step, true, false)) return true;

                _retryAt = Time.realtimeSinceStartup + AwayRetryDelay;
                leave = true;
                Debug.LogWarning<RNPCsBuildersAddon>("[Build] {0} footprint still covers bot after {1} deferrals, no free spot in wide search - not placing, leaving, retry in {2:0} s: bot={3} prefab={4} step={5} pos={6} target={7}",
                    kind, MaxFootprintDefers, AwayRetryDelay, Bot.displayName, be.PrefabName, step, Bot.transform.position, worldPos);
                return false;
            }

            private void CheckBotInSpawnedPart()
            {
                BaseEntity entity = _postSpawnEntity;
                BlueprintEntity be = _postSpawnBlueprint;
                if (entity == null || entity.IsDestroyed || be == null || Bot == null || Time.realtimeSinceStartup > _postSpawnCheckUntil)
                {
                    _postSpawnEntity = null;
                    _postSpawnBlueprint = null;
                    return;
                }
                INavigator navigator = Navigator;
                if (navigator != null && navigator.IsOnLadder) return;
                if (_upgradeStandPicked && ReferenceEquals(entity, _upgradeBlock)) return;

                Vector3 feet = Bot.transform.position;
                Transform t = entity.transform;
                bool overlaps = BotOverlapsFootprint(feet, be.PrefabBounds, t.position, t.rotation, out bool overPlan);
                if (!overlaps && !(be.IsDeployable && overPlan && IsRaisedAboveHouseNavmesh(feet))) return;

                if (!TryClearBotFromFootprint(be, t.position, t.rotation, _postSpawnStep, false, true)
                    && (be.IsDeployable || !TryClearBotFromFootprint(be, t.position, t.rotation, _postSpawnStep, true, true)))
                    Debug.LogWarning<RNPCsBuildersAddon>("[Build] Bot is in or on placed {0}, no free spot to clear it: bot={1} prefab={2} step={3} pos={4}",
                        PartKind(be), Bot.displayName, be.PrefabName, _postSpawnStep, feet);
                _postSpawnEntity = null;
                _postSpawnBlueprint = null;
            }

            private bool IsRaisedAboveHouseNavmesh(Vector3 feet)
            {
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                if (!store.TryGet(Controller.Snapshot.BuildingID, out HelperBuildingNavMesh.BuildingNav nav)) return false;
                if (!store.TrySample(nav, feet, out Vector3 surface) && !store.TryNearestSurface(nav, feet, out surface)) return false;
                return feet.y - surface.y > RaisedAboveFloor;
            }

            private bool TryClearBotFromFootprint(BlueprintEntity be, Vector3 pos, Quaternion rot, int step, bool wide, bool partPlaced)
            {
                INavigator navigator = Navigator;
                if (navigator == null) return false;
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                bool hasHouse = store.TryGet(Controller.Snapshot.BuildingID, out HelperBuildingNavMesh.BuildingNav nav);

                Vector3 feet = Bot.transform.position;
                float floorY = feet.y;
                if (hasHouse && (store.TrySample(nav, feet, out Vector3 under) || store.TryNearestSurface(nav, feet, out under))) floorY = under.y;

                Bounds bounds = be.PrefabBounds;
                MeasureFootprint(bounds, pos, rot, out Vector3 center, out float radiusXZ);
                float[] offsets = wide ? ClearRingOffsetsWide : ClearRingOffsets;
                Vector3 lineLift = Vector3.up * ClearLineHeight;
                float maxSnapSqr = MaxWarpSnapShift * MaxWarpSnapShift;
                float sideLevel = ToPlaceLocal(new Vector3(feet.x, floorY, feet.z)).y;
                bool sideCheck = _sealGrid.Prepare(Controller.Blueprint, Controller.Snapshot, sideLevel);
                bool sideAfter = false;
                if (sideCheck && !partPlaced && _sealGrid.IsBarrier(step) && Mathf.Abs(be.LocalPos.y - sideLevel) <= SealGrid.LevelBand)
                {
                    sideLevel = be.LocalPos.y;
                    sideCheck = _sealGrid.Prepare(Controller.Blueprint, Controller.Snapshot, sideLevel);
                    sideAfter = sideCheck;
                    if (sideAfter) _sealGrid.ComputeAfter(step);
                }
                bool foundOpen = false;
                int anyRing = -1;
                Vector3 bestOpen = feet, bestAny = feet;
                float bestOpenSqr = float.MaxValue, bestAnySqr = float.MaxValue;
                for (int ring = 0; ring < offsets.Length && !foundOpen; ring++)
                {
                    float radius = radiusXZ + offsets[ring];
                    for (int k = 0; k < ClearRingDirections; k++)
                    {
                        float angle = k * Mathf.PI * 2f / ClearRingDirections;
                        float x = center.x + Mathf.Cos(angle) * radius, z = center.z + Mathf.Sin(angle) * radius;
                        Vector3 houseProbe = new Vector3(x, floorY, z);
                        Vector3 spot = houseProbe;
                        bool onHouse = hasHouse && store.TrySample(nav, houseProbe, out spot);
                        if (!onHouse && !navigator.GetNearestNavmeshPosition(new Vector3(x, feet.y, z), out spot, GroundClearSnapRange)) continue;
                        if (navigator.GetNearestNavmeshPosition(spot, out Vector3 snapped, 1f))
                        {
                            if ((snapped - spot).sqrMagnitude > maxSnapSqr) continue;
                            spot = snapped;
                        }
                        BotOverlapsFootprint(spot, bounds, pos, rot, out bool overPlan);
                        if (overPlan) continue;
                        float sqr = (spot - feet).sqrMagnitude;
                        bool betterAny = (anyRing < 0 || anyRing == ring) && sqr < bestAnySqr;
                        bool betterOpen = sqr < bestOpenSqr && (!sideCheck || IsOpenSideAt(spot, sideLevel, sideAfter, true));
                        if (!betterAny && !betterOpen) continue;
                        if (!BodyClearAt(spot)) continue;
                        if (!wide && Physics.Linecast(feet + lineLift, spot + lineLift, StandPointPicker.ConstructionMask,
                            QueryTriggerInteraction.Ignore)) continue;
                        if (betterOpen)
                        {
                            bestOpenSqr = sqr;
                            bestOpen = spot;
                            foundOpen = true;
                        }
                        if (betterAny)
                        {
                            bestAnySqr = sqr;
                            bestAny = spot;
                            anyRing = ring;
                        }
                    }
                }
                if (!foundOpen && anyRing < 0) return false;
                Vector3 best = foundOpen ? bestOpen : bestAny;

                navigator.Warp(best);
                ResetStuck();
                ResetMoveTarget();
                if (_upgradeBlock != null) ResetUpgradeStand();
                return true;
            }

            private static void MeasureFootprint(Bounds bounds, Vector3 pos, Quaternion rot, out Vector3 center, out float radiusXZ)
            {
                center = pos + rot * bounds.center;
                Vector3 e = bounds.extents;
                float maxSqr = 0f;
                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 offset = rot * new Vector3(sx * e.x, sy * e.y, sz * e.z);
                            float sqr = offset.x * offset.x + offset.z * offset.z;
                            if (sqr > maxSqr) maxSqr = sqr;
                        }
                radiusXZ = Mathf.Sqrt(maxSqr);
            }

            private static float FootprintTopY(Bounds bounds, Vector3 pos, Quaternion rot)
            {
                Vector3 c = bounds.center, e = bounds.extents;
                float maxY = float.MinValue;
                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 corner = pos + rot * (c + new Vector3(sx * e.x, sy * e.y, sz * e.z));
                            if (corner.y > maxY) maxY = corner.y;
                        }
                return maxY;
            }

            private static bool BotOverlapsFootprint(Vector3 feet, Bounds bounds, Vector3 pos, Quaternion rot, out bool overPlan,
                float clearance = FootprintClearance)
            {
                Vector3 c = bounds.center, e = bounds.extents;
                float minX = float.MaxValue, maxX = float.MinValue;
                float minY = float.MaxValue, maxY = float.MinValue;
                float minZ = float.MaxValue, maxZ = float.MinValue;
                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 corner = pos + rot * (c + new Vector3(sx * e.x, sy * e.y, sz * e.z));
                            minX = Mathf.Min(minX, corner.x);
                            maxX = Mathf.Max(maxX, corner.x);
                            minY = Mathf.Min(minY, corner.y);
                            maxY = Mathf.Max(maxY, corner.y);
                            minZ = Mathf.Min(minZ, corner.z);
                            maxZ = Mathf.Max(maxZ, corner.z);
                        }

                float dx, dz;
                if (Mathf.Abs((rot * Vector3.up).y) > 0.99f)
                {
                    Vector3 local = Quaternion.Inverse(rot) * (feet - pos);
                    dx = local.x - Mathf.Clamp(local.x, c.x - e.x, c.x + e.x);
                    dz = local.z - Mathf.Clamp(local.z, c.z - e.z, c.z + e.z);
                }
                else
                {
                    dx = feet.x - Mathf.Clamp(feet.x, minX, maxX);
                    dz = feet.z - Mathf.Clamp(feet.z, minZ, maxZ);
                }
                float reach = BotBodyRadius + clearance;
                overPlan = dx * dx + dz * dz < reach * reach;
                return overPlan && minY < feet.y + BotBodyHeight && maxY > feet.y + BotBodyLift;
            }

            #endregion
        }

        public class BuilderRepairState : RoamingBrain.RoamingFSM.BuilderStateBase<BuilderController>
        {
            #region Fields And Properties

            public override string Name => "BuilderRepair";

            protected override float RadiusSphere => _standPoint.IsVia ? StandPointPicker.ViaArrival : ApproachArrival;

            protected override bool RequireTargetLos => false;

            private readonly StandPointPicker _standPoint = new StandPointPicker();

            private readonly ApproachWaitWatch _approachWatch = new ApproachWaitWatch();

            private readonly BuilderHands _hands = new BuilderHands();

            internal const float SearchRadius = 30f;

            private const float ApproachArrival = 1f;

            private const float RepairHealthPerHit = 50f;

            private const float WholeHealthMargin = 1f;

            private const float SkipSeconds = 120f;

            private const float AwayRetryDelay = 30f;

            private BaseCombatEntity _currentTarget;

            private Vector3 _approachPoint;

            private Vector3 _moveTarget;

            private bool _inReach;

            private bool _remote;

            private float _strikeAt;

            private bool _resumePending;

            private float _retryAt;

            private const float TaskCheckInterval = 0.5f;
            private float _nextTaskCheck;
            private bool _cachedHasTask;

            private readonly Dictionary<ulong, float> _skipUntil = new Dictionary<ulong, float>();

            private readonly List<RepairStock> _stock = new List<RepairStock>();

            private float EntryThreshold => _resumePending ? 1f : (Controller.Setup?.Repair?.RepairTriggerPercent ?? 0.75f);

            private enum ResourceCheck { Ready, SkipBlock, Lacking }

            private struct RepairStock
            {
                public ItemDefinition Def;
                public int Before;
            }

            #endregion

            #region Override Methods

            protected override bool CanEnterState()
            {
                if (!IsReady) return false;
                if (Controller.PlaceStatus != BuildPlaceStatus.Found) return false;
                if (!Controller.IsBaseBuilt) return false;
                if (Time.realtimeSinceStartup < _retryAt) return false;
                if (Controller.IsHouseNavmeshPending()) return false;
                if (Time.realtimeSinceStartup < _nextTaskCheck) return _cachedHasTask;
                _nextTaskCheck = Time.realtimeSinceStartup + TaskCheckInterval;
                _cachedHasTask = TryFindWeakestBlock(EntryThreshold, !(Controller.IsUnderRaid || _resumePending), out _, out _, out int lacking);
                if (!_cachedHasTask && lacking > 0) _retryAt = Time.realtimeSinceStartup + BuilderController.ResourceWaitSeconds;
                return _cachedHasTask;
            }

            protected override void EnterState()
            {
                base.EnterState();
                _resumePending = true;
                _currentTarget = null;
                ResetApproach();
                _strikeAt = 0f;
            }

            protected override void LeaveState()
            {
                _strikeAt = 0f;
                _hands.Release(Bot);
                base.LeaveState();
            }

            protected override ResponseFromUpdateState UpdateState(float delta)
            {
                if (!IsReady) return ResponseFromUpdateState.Failure;
                if (Controller.PlaceStatus != BuildPlaceStatus.Found || !Controller.IsBaseBuilt)
                {
                    _resumePending = false;
                    return ResponseFromUpdateState.Failure;
                }
                float now = Time.realtimeSinceStartup;

                if (_strikeAt > 0f)
                {
                    if (now < _strikeAt) return ResponseFromUpdateState.NONE;
                    _strikeAt = 0f;
                    Strike();
                }

                if (!IsRepairable(_currentTarget, now))
                {
                    if (!TryFindWeakestBlock(1f, false, out BaseCombatEntity weakest, out int waiting, out int lacking))
                    {
                        _currentTarget = null;
                        _cachedHasTask = false;
                        if (waiting > 0)
                        {
                            return ResponseFromUpdateState.Completed;
                        }
                        if (lacking > 0) return LeaveOutOfResources();
                        _resumePending = false;
                        return ResponseFromUpdateState.Completed;
                    }
                    SelectTarget(weakest);
                }

                ItemDefinition hammerDef = ItemManager.FindItemDefinition(BuilderHands.HammerShortname);
                if (!_hands.Hold(Bot, hammerDef) || _hands.HeldEntity is not Hammer hammer)
                {
                    _retryAt = now + AwayRetryDelay;
                    _resumePending = false;
                    return ResponseFromUpdateState.Failure;
                }

                if (!_inReach && !TryReachBlock(hammer, out ResponseFromUpdateState approach)) return approach;

                if (!_hands.IsReady || hammer.HasAttackCooldown()) return ResponseFromUpdateState.NONE;

                ResourceCheck check = PrepareRepairResources(_currentTarget, false);
                if (check != ResourceCheck.Ready)
                {
                    SkipTarget();
                    return ResponseFromUpdateState.NONE;
                }

                FindStrikeAim(_currentTarget, hammer, out Vector3 swingAim, out _, out _);
                HelperBaseRepair.Swing(Bot, hammer, swingAim);
                _strikeAt = now + Mathf.Max(0.05f, hammer.aiStrikeDelay);
                return ResponseFromUpdateState.NONE;
            }

            protected override void OnDestroy()
            {
                _currentTarget = null;
                ResetApproach();
                _strikeAt = 0f;
                _hands.Release(Bot);
                _resumePending = false;
                _retryAt = 0f;
                _nextTaskCheck = 0f;
                _cachedHasTask = false;
                _skipUntil.Clear();
                _stock.Clear();
                base.OnDestroy();
            }

            #endregion

            #region Methods

            private void ResetApproach()
            {
                _inReach = false;
                _remote = false;
                _moveTarget = Vector3.zero;
                _standPoint.Reset();
                _approachWatch.Reset();
            }

            private void SelectTarget(BaseCombatEntity block)
            {
                _currentTarget = block;
                ResetApproach();
                BuildingPrivlidge tc = Controller.TC;
                Vector3 reference = tc != null && !tc.IsDestroyed ? tc.transform.position : Bot.transform.position;
                _approachPoint = block.ClosestPoint(reference);
            }

            private bool IsRepairable(BaseCombatEntity block, float now)
                => block != null && !block.IsDestroyed && !IsWhole(block.Health(), block.MaxHealth())
                   && block.repair.enabled && !IsSkipped(block, now) && !IsOnRepairCooldown(block);

            private static bool IsWhole(float health, float max) => max <= 0f || max - health < WholeHealthMargin;

            private static bool IsOnRepairCooldown(BaseCombatEntity block) => block.SecondsSinceAttacked <= block.GetDamageRepairCooldown();

            private bool IsSkipped(BaseCombatEntity block, float now)
                => block.net != null && _skipUntil.TryGetValue(block.net.ID.Value, out float until) && now < until;

            private void SkipTarget()
            {
                BaseCombatEntity block = _currentTarget;
                _currentTarget = null;
                ResetApproach();
                DeferBlock(block);
            }

            private void DeferBlock(BaseCombatEntity block)
            {
                if (block == null) return;
                if (block.net != null) _skipUntil[block.net.ID.Value] = Time.realtimeSinceStartup + SkipSeconds;
            }

            private bool TryReachBlock(BaseMelee hammer, out ResponseFromUpdateState response)
            {
                response = ResponseFromUpdateState.NONE;
                Vector3 botPos = Bot.transform.position;
                if (StrikeReaches(_currentTarget, hammer))
                {
                    if (Navigator != null && Navigator.Moving) Stop();
                    _inReach = true;
                    _moveTarget = Vector3.zero;
                    _approachWatch.Reset();
                    return true;
                }

                if (IsStuck)
                {
                    ResetStuck();
                    if (!Controller.IsOnPlace(botPos))
                    {
                        if (Controller.NoteFailedReturn("[Repair]"))
                        {
                            ResetApproach();
                            return false;
                        }
                        response = LeaveAway();
                        return false;
                    }
                    return StrikeFromHere();
                }

                Vector3 navTarget = _standPoint.Resolve(Navigator, Bot.transform.position, Controller.Snapshot.BuildingID, _approachPoint, out _);
                bool arrived;
                if ((_moveTarget - navTarget).sqrMagnitude > 0.01f)
                {
                    _moveTarget = navTarget;
                    SetTarget(navTarget);
                    arrived = !IsStuck && (ReachedPosition(navTarget) || (_standPoint.IsVia && Navigator != null && !Navigator.Moving));
                }
                else
                {
                    arrived = Navigator != null && Navigator.ReachedPosition(navTarget);
                }
                if (!arrived)
                {
                    _approachWatch.NoteWaiting("[Repair]", Name, Bot, Navigator, IsStuck, _approachPoint, navTarget, RadiusSphere);
                    return false;
                }
                return StrikeFromHere();
            }

            private bool StrikeFromHere()
            {
                if (Navigator != null && Navigator.Moving) Stop();
                _inReach = true;
                _remote = true;
                _moveTarget = Vector3.zero;
                _approachWatch.Reset();
                return true;
            }

            private bool StrikeReaches(BaseCombatEntity block, BaseMelee hammer) => FindStrikeAim(block, hammer, out _, out _, out _);

            private static readonly float[] AimGrid = { 0f, -0.85f, 0.85f };

            private static readonly Vector3[] AimCandidates = new Vector3[10];
            private static readonly float[] AimCandidateSqr = new float[10];

            private bool FindStrikeAim(BaseCombatEntity block, BaseMelee hammer, out Vector3 aim, out BaseEntity entity, out RaycastHit hit)
            {
                Vector3 eyes = Bot.eyes.position;
                float reach = HelperBaseRepair.StrikeReach(hammer);
                aim = HelperBaseRepair.AimPoint(block, eyes);
                entity = null;
                hit = default;
                OBB obb = block.WorldSpaceBounds();
                if ((obb.ClosestPoint(eyes) - eyes).sqrMagnitude > reach * reach) return false;

                int count = 0;
                AimCandidates[count++] = aim;
                Vector3 e = obb.extents;
                int thin = e.x <= e.y && e.x <= e.z ? 0 : e.y <= e.z ? 1 : 2;
                int u = thin == 0 ? 1 : 0;
                int v = thin == 2 ? 1 : 2;
                for (int i = 0; i < AimGrid.Length; i++)
                {
                    for (int j = 0; j < AimGrid.Length; j++)
                    {
                        Vector3 local = Vector3.zero;
                        local[u] = AimGrid[i] * e[u];
                        local[v] = AimGrid[j] * e[v];
                        AimCandidates[count++] = obb.position + obb.rotation * local;
                    }
                }
                for (int i = 0; i < count; i++) AimCandidateSqr[i] = (AimCandidates[i] - eyes).sqrMagnitude;
                for (int i = 1; i < count; i++)
                {
                    Vector3 point = AimCandidates[i];
                    float sqr = AimCandidateSqr[i];
                    int k = i - 1;
                    while (k >= 0 && AimCandidateSqr[k] > sqr)
                    {
                        AimCandidates[k + 1] = AimCandidates[k];
                        AimCandidateSqr[k + 1] = AimCandidateSqr[k];
                        k--;
                    }
                    AimCandidates[k + 1] = point;
                    AimCandidateSqr[k + 1] = sqr;
                }
                float limit = reach + e[thin];
                for (int i = 0; i < count; i++)
                {
                    if (AimCandidateSqr[i] > limit * limit) break;
                    if (!HelperBaseRepair.Trace(Bot, eyes, AimCandidates[i], reach, out BaseEntity first, out RaycastHit firstHit)
                        || !IsStrikeOn(block, first)) continue;
                    aim = AimCandidates[i];
                    entity = first;
                    hit = firstHit;
                    return true;
                }
                return false;
            }

            private static bool IsStrikeOn(BaseCombatEntity block, BaseEntity entity)
            {
                if (entity == null) return false;
                if (entity == block) return true;
                return entity is BaseCombatEntity part && part.ShouldRepairViaParent() && part.GetRepairableParent() == block;
            }

            private void Strike()
            {
                BaseCombatEntity block = _currentTarget;
                Hammer hammer = _hands.HeldEntity as Hammer;
                if (hammer == null || block == null || block.IsDestroyed) return;
                Vector3 eyes = Bot.eyes.position;
                bool onBlock = FindStrikeAim(block, hammer, out Vector3 aim, out BaseEntity entity, out RaycastHit hit);
                FacePoint(Bot, aim);
                if (!onBlock && !_remote)
                {
                    Vector3 botPos = Bot.transform.position;
                    if (Controller.IsOnPlace(botPos)) StrikeFromHere();
                    else SkipTarget();
                    return;
                }
                ResourceCheck check = PrepareRepairResources(block, true);
                if (check != ResourceCheck.Ready)
                {
                    SettleRepairResources();
                    SkipTarget();
                    return;
                }

                Vector3 point = onBlock ? hit.point : aim;
                Vector3 normal = onBlock ? hit.normal : (eyes - aim).sqrMagnitude > 0.0001f ? (eyes - aim).normalized : Vector3.up;
                Collider collider = onBlock ? hit.GetCollider() : block.GetComponentInChildren<Collider>();

                float max = block.MaxHealth();
                float before = block.Health();
                HitInfo info = Pool.Get<HitInfo>();
                info.Initiator = Bot;
                info.Weapon = hammer;
                info.WeaponPrefab = hammer;
                info.HitEntity = onBlock ? entity : block;
                info.PointStart = eyes;
                info.PointEnd = point;
                info.HitPositionWorld = point;
                info.HitNormalWorld = normal;
                info.HitMaterial = StringPool.Get(collider != null && collider.sharedMaterial != null ? collider.sharedMaterial.GetName() : "generic");
                HelperBaseRepair.Hit(Bot, info);
                Pool.Free(ref info);
                float after = block.IsDestroyed ? 0f : block.Health();
                SettleRepairResources();

                if (after > before + 0.01f || (!block.IsDestroyed && after >= max - 0.01f))
                {
                    return;
                }
                bool cooldown = IsOnRepairCooldown(block);
                if (cooldown)
                {
                    _currentTarget = null;
                    ResetApproach();
                    return;
                }
                SkipTarget();
            }

            private ResourceCheck PrepareRepairResources(BaseCombatEntity block, bool apply)
            {
                bool free = Controller.Setup?.Repair?.UseResources != true;
                List<StorageContainer> boxes = free ? null : FindResourceContainers(Bot, Controller.PlaceWorldPos, Controller.Setup.Storage);
                ResourceCheck result = PrepareRepairResources(block, apply, boxes);
                if (boxes != null) Pool.FreeUnmanaged(ref boxes);
                return result;
            }

            private ResourceCheck PrepareRepairResources(BaseCombatEntity block, bool apply, List<StorageContainer> boxes)
            {
                _stock.Clear();
                float max = block.MaxHealth();
                float missing = max - block.Health();
                if (IsWhole(block.Health(), max))
                {
                    return ResourceCheck.SkipBlock;
                }
                List<ItemAmount> cost = block.RepairCost(missing / max);
                if (cost == null)
                {
                    return ResourceCheck.SkipBlock;
                }
                SetupRepair setup = Controller.Setup?.Repair;
                bool free = setup?.UseResources != true;
                float perHit = Mathf.Min(1f, RepairHealthPerHit / missing);
                ResourceCheck result = ResourceCheck.Ready;
                for (int i = 0; i < cost.Count && result == ResourceCheck.Ready; i++)
                {
                    ItemAmount ia = cost[i];
                    if (ia?.itemDef == null) continue;
                    int itemid = ia.itemDef.itemid;
                    int need = Mathf.Max(1, Mathf.CeilToInt(perHit * ia.amount));
                    int have = Bot.inventory.GetAmount(itemid);
                    if (free)
                    {
                        if (have <= 0 && !HasRoomFor(ia.itemDef))
                        {
                            result = ResourceCheck.SkipBlock;
                        }
                        else if (apply)
                        {
                            GrantItem(ia.itemDef, need);
                        }
                    }
                    else if (IsBlackListed(setup.BlackListItemsForRepair, ia.itemDef))
                    {
                        result = ResourceCheck.SkipBlock;
                    }
                    else if (have < need)
                    {
                        if (have + CountInBoxes(boxes, itemid) <= 0)
                        {
                            result = ResourceCheck.Lacking;
                        }
                        else if (have <= 0 && !HasRoomFor(ia.itemDef))
                        {
                            result = ResourceCheck.SkipBlock;
                        }
                        else if (apply)
                        {
                            TakeFromBoxes(boxes, itemid, need - have);
                        }
                    }
                    _stock.Add(new RepairStock { Def = ia.itemDef, Before = have });
                }
                return result;
            }

            private void SettleRepairResources()
            {
                bool free = Controller.Setup?.Repair?.UseResources != true;
                for (int i = 0; i < _stock.Count; i++)
                {
                    RepairStock s = _stock[i];
                    int itemid = s.Def.itemid;
                    int after = Bot.inventory.GetAmount(itemid);
                    if (!free) continue;
                    if (after > s.Before) Bot.inventory.Take(null, itemid, after - s.Before);
                    else if (after < s.Before) RefundResources(Bot, new List<ItemAmount> { new ItemAmount(s.Def, s.Before - after) });
                }
            }

            private bool HasRoomFor(ItemDefinition def)
                => HasRoomFor(Bot.inventory.containerMain, def) || HasRoomFor(Bot.inventory.containerBelt, def);

            private static bool HasRoomFor(ItemContainer container, ItemDefinition def)
            {
                if (container?.itemList == null) return false;
                if (!container.IsFull()) return true;
                for (int i = 0; i < container.itemList.Count; i++)
                {
                    Item item = container.itemList[i];
                    if (item?.info == def && item.amount < item.MaxStackable()) return true;
                }
                return false;
            }

            private void GrantItem(ItemDefinition def, int amount)
            {
                int granted = 0;
                while (granted < amount)
                {
                    int part = Mathf.Min(amount - granted, Mathf.Max(1, def.stackable));
                    Item item = ItemManager.Create(def, part, 0UL);
                    if (item == null) break;
                    int given = HelperBotItems.GiveToBot(Bot, item);
                    granted += given;
                    if (given == part) continue;
                    item.Remove();
                    break;
                }
            }

            private static int CountInBoxes(List<StorageContainer> boxes, int itemid)
            {
                if (boxes == null) return 0;
                int total = 0;
                for (int n = 0; n < boxes.Count; n++)
                {
                    ItemContainer inv = boxes[n]?.inventory;
                    if (inv != null) total += inv.GetAmount(itemid, false);
                }
                return total;
            }

            private void TakeFromBoxes(List<StorageContainer> boxes, int itemid, int amount)
            {
                if (boxes == null) return;
                int moved = 0;
                for (int n = 0; n < boxes.Count && moved < amount; n++)
                {
                    ItemContainer inv = boxes[n]?.inventory;
                    if (inv?.itemList == null) continue;
                    for (int i = inv.itemList.Count - 1; i >= 0 && moved < amount; i--)
                    {
                        Item item = inv.itemList[i];
                        if (item?.info == null || item.info.itemid != itemid) continue;
                        int take = Mathf.Min(item.amount, amount - moved);
                        int given = HelperBotItems.GiveToBot(Bot, item, take);
                        moved += given;
                        if (given < take) return;
                    }
                }
            }

            private ResponseFromUpdateState LeaveOutOfResources()
            {
                float now = Time.realtimeSinceStartup;
                _retryAt = now + BuilderController.ResourceWaitSeconds;
                _resumePending = false;
                return ResponseFromUpdateState.Failure;
            }

            private ResponseFromUpdateState LeaveAway()
            {
                _retryAt = Time.realtimeSinceStartup + AwayRetryDelay;
                _resumePending = false;
                return ResponseFromUpdateState.Failure;
            }

            private bool TryFindWeakestBlock(float threshold, bool nearBotOnly, out BaseCombatEntity weakest, out int waiting, out int lacking)
            {
                weakest = null;
                waiting = 0;
                lacking = 0;
                BuilderController controller = Controller;
                List<ulong> ids = controller?.Snapshot?.PlacedEntityIDs;
                if (ids == null || Bot?.inventory == null) return false;
                float lowestRatio = threshold;
                Vector3 botPos = Bot.transform.position;
                float maxDistSqr = SearchRadius * SearchRadius;
                float now = Time.realtimeSinceStartup;
                bool free = controller.Setup?.Repair?.UseResources != true;
                bool boxesFound = false;
                List<StorageContainer> boxes = null;

                for (int i = 0; i < ids.Count; i++)
                {
                    BaseNetworkable net = BaseNetworkable.serverEntities.Find(new NetworkableId(ids[i]));
                    if (net is not BaseCombatEntity bce || bce.IsDestroyed) continue;
                    if (nearBotOnly && (bce.transform.position - botPos).sqrMagnitude > maxDistSqr) continue;

                    float max = bce.MaxHealth();
                    float health = bce.Health();
                    if (IsWhole(health, max)) continue;
                    float ratio = health / max;
                    if (ratio >= threshold || !bce.repair.enabled) continue;
                    if (IsSkipped(bce, now))
                    {
                        continue;
                    }
                    if (IsOnRepairCooldown(bce))
                    {
                        waiting++;
                        continue;
                    }
                    if (ratio >= lowestRatio) continue;
                    if (!boxesFound)
                    {
                        boxesFound = true;
                        if (!free) boxes = FindResourceContainers(Bot, controller.PlaceWorldPos, controller.Setup.Storage);
                    }
                    ResourceCheck check = PrepareRepairResources(bce, false, boxes);
                    if (check == ResourceCheck.Lacking)
                    {
                        lacking++;
                        continue;
                    }
                    if (check == ResourceCheck.SkipBlock)
                    {
                        DeferBlock(bce);
                        continue;
                    }
                    lowestRatio = ratio;
                    weakest = bce;
                }
                if (boxes != null) Pool.FreeUnmanaged(ref boxes);
                return weakest != null;
            }

            #endregion
        }

        public class BuilderDefendState : RoamingBrain.RoamingFSM.BuilderStateBase<BuilderController>
        {
            public override string Name => "BuilderDefend";
            protected override float RadiusSphere => ArriveRadius;
            protected override bool RequireTargetLos => false;

            private const float AlarmRange = 150f;
            private const float ArriveRadius = 12f;
            private const float RetargetSeconds = 2f;
            private const float RunTimeout = 90f;
            private const float RetryDelay = 15f;

            private float _startedAt, _retargetAt, _retryAt;

            protected override bool CanEnterState()
            {
                if (!IsReady || Controller.Setup?.EnableAggressiveMode != true || Time.realtimeSinceStartup < _retryAt) return false;
                BasePlayer attacker = AttackerAtBase();
                Vector3 botPos = Bot.transform.position;
                return attacker != null && Vector3Ex.Distance2D(botPos, Controller.PlaceWorldPos) <= AlarmRange
                    && Vector3.Distance(botPos, attacker.transform.position) > ArriveRadius;
            }

            private BasePlayer AttackerAtBase()
            {
                BasePlayer attacker = Controller.RaidAttacker;
                return attacker != null && Vector3Ex.Distance2D(attacker.transform.position, Controller.PlaceWorldPos) <= AlarmRange ? attacker : null;
            }

            protected override void EnterState()
            {
                base.EnterState();
                ResetStuck();
                _startedAt = Time.realtimeSinceStartup;
                _retargetAt = 0f;
            }

            protected override ResponseFromUpdateState UpdateState(float delta)
            {
                if (!IsReady) return ResponseFromUpdateState.Failure;
                BasePlayer attacker = AttackerAtBase();
                if (attacker == null) return ResponseFromUpdateState.Completed;
                Vector3 target = attacker.transform.position;
                if (Vector3.Distance(Bot.transform.position, target) <= ArriveRadius) return ResponseFromUpdateState.Completed;
                float now = Time.realtimeSinceStartup;
                if (IsStuck || now - _startedAt > RunTimeout)
                {
                    ResetStuck();
                    _retryAt = now + RetryDelay;
                    return ResponseFromUpdateState.Failure;
                }
                if (now >= _retargetAt)
                {
                    _retargetAt = now + RetargetSeconds;
                    SetTarget(target, NavigationSpeed.Fast);
                }
                return ResponseFromUpdateState.NONE;
            }
        }

        public class BuilderRelocateState : RoamingBrain.RoamingFSM.BuilderStateBase<BuilderController>
        {
            public override string Name => "BuilderRelocate";
            protected override float RadiusSphere => ReachRadius;
            protected override bool RequireTargetLos => false;

            private const float ReachRadius = 6f;
            private const float TravelTimeout = 240f;
            private const int CandidateAttempts = 32;
            private const int PathCheckLimit = 4;
            private readonly List<KeyValuePair<float, Vector3>> _candidates = new List<KeyValuePair<float, Vector3>>(CandidateAttempts);
            private Vector3 _destination;
            private float _startedAt;
            private bool _hasDestination;
            private bool _targetAssigned;

            protected override bool CanEnterState()
            {
                return IsReady && Controller.Blueprint != null && !Controller.IsBaseBuilt
                    && Controller.NeedsRelocation && Time.realtimeSinceStartup >= Controller.RelocateResumeAt;
            }

            protected override void EnterState()
            {
                base.EnterState();
                ResetStuck();
                _targetAssigned = false;
                _startedAt = Time.realtimeSinceStartup;
                Vector3 from = Bot.transform.position;
                _hasDestination = TryPickDestination(out _destination);
                if (!_hasDestination)
                {
                    Controller.FinishRelocation(false, from);
                    return;
                }
            }

            protected override ResponseFromUpdateState UpdateState(float delta)
            {
                if (!IsReady || !_hasDestination) return ResponseFromUpdateState.Failure;
                if (Controller.PlaceStatus == BuildPlaceStatus.Found)
                {
                    return ResponseFromUpdateState.Completed;
                }
                float elapsed = Time.realtimeSinceStartup - _startedAt;
                if (ReachedByNavigator(Navigator, Bot.transform.position, _destination, ReachRadius))
                {
                    Controller.FinishRelocation(true, _destination);
                    return ResponseFromUpdateState.Completed;
                }
                if (IsStuck || elapsed >= TravelTimeout)
                {
                    Controller.FinishRelocation(false, _destination);
                    ResetStuck();
                    return ResponseFromUpdateState.Failure;
                }
                if (!_targetAssigned)
                {
                    _targetAssigned = true;
                    SetTarget(_destination);
                }
                return ResponseFromUpdateState.NONE;
            }

            private bool TryPickDestination(out Vector3 destination)
            {
                destination = Vector3.zero;
                _candidates.Clear();
                if (Navigator == null) return false;
                Vector3 botPos = Bot.transform.position;
                bool reachChecked = Navigator.GetNearestNavmeshPosition(botPos, out Vector3 botOnMesh, BuilderController.PlaceReachBotSnap);
                Blueprint bp = Controller.Blueprint;

                PlaceMissList misses = Controller.RelocationMisses;
                if (misses != null)
                {
                    for (int i = 0; i < misses.Count; i++)
                    {
                        Vector3 center = misses.GetCenter(i);
                        if (BuilderBuildState.HorizontalGap(botPos, center) < BuilderController.StillFailureRadius || Controller.IsRecentRelocation(center))
                            continue;
                        if (!Navigator.GetNearestNavmeshPosition(center, out Vector3 snapped, BuilderController.PlaceNavSampleRange) || IsPointTooDeep(snapped))
                            continue;
                        if (reachChecked && !Navigator.HasWorldPath(botOnMesh, snapped)) continue;
                        destination = snapped;
                        return true;
                    }
                }

                SetupBuildBot setup = Controller.Setup;
                float minDistance = Mathf.Max(30f, setup.RelocateMinDistance);
                float maxDistance = Mathf.Max(minDistance + 20f, setup.RelocateMaxDistance);
                float maxSlope = setup.MaxTerrainSlopeDeg;
                float footprintRadius = BuilderController.FootprintRadius(bp);
                Vector3 extents = bp.LocalBounds.extents;
                float sampleRadius = Mathf.Min(extents.x, extents.z);
                int preventMask = LayerMask.GetMask("Prevent Building");
                float bestExcess = float.PositiveInfinity;
                int cost = 0;
                for (int i = 0; i < CandidateAttempts; i++)
                {
                    float angle = UnityEngine.Random.Range(0f, 360f);
                    float distance = UnityEngine.Random.Range(minDistance, maxDistance);
                    Vector3 candidate = botPos + Quaternion.Euler(0f, angle, 0f) * Vector3.forward * distance;
                    candidate.y = TerrainMeta.HeightMap.GetHeight(candidate);
                    if (BuilderController.CheckPlaceCenter(candidate, maxSlope, footprintRadius, preventMask, ref cost) != PlaceReject.None)
                        continue;
                    if (IsPointTooDeep(candidate) || Controller.IsRecentRelocation(candidate)) continue;

                    float score;
                    if (bp.HasTerrainChecks)
                    {
                        score = BuilderController.BestTerrainExcess(bp, candidate, bestExcess);
                        if (score < bestExcess) bestExcess = score;
                    }
                    else
                    {
                        float minHeight = candidate.y;
                        float maxHeight = candidate.y;
                        for (int sample = 0; sample < 8; sample++)
                        {
                            Vector3 point = candidate + Quaternion.Euler(0f, sample * 45f, 0f) * Vector3.forward * sampleRadius;
                            float height = TerrainMeta.HeightMap.GetHeight(point);
                            minHeight = Mathf.Min(minHeight, height);
                            maxHeight = Mathf.Max(maxHeight, height);
                        }
                        score = maxHeight - minHeight;
                    }
                    _candidates.Add(new KeyValuePair<float, Vector3>(score, candidate));
                }
                _candidates.Sort((a, b) => a.Key.CompareTo(b.Key));
                int checks = Mathf.Min(PathCheckLimit, _candidates.Count);
                for (int i = 0; i < checks; i++)
                {
                    if (!Navigator.GetNearestNavmeshPosition(_candidates[i].Value, out Vector3 snapped, BuilderController.PlaceNavSampleRange)) continue;
                    if (IsPointTooDeep(snapped)) continue;
                    if (Controller.IsRecentRelocation(snapped)) continue;
                    if (reachChecked && !Navigator.HasWorldPath(botOnMesh, snapped)) continue;
                    destination = snapped;
                    return true;
                }
                return false;
            }

            protected override void OnDestroy()
            {
                _destination = Vector3.zero;
                _startedAt = 0f;
                _hasDestination = false;
                _targetAssigned = false;
                _candidates.Clear();
                ResetStuck();
                base.OnDestroy();
            }
        }

        public class BuilderCollectState : RoamingBrain.RoamingFSM.BuilderStateBase<BuilderController>
        {
            public override string Name => "BuilderCollect";
            protected override float RadiusSphere => _standPoint.IsVia ? StandPointPicker.ViaArrival : ReachRadius;
            protected override bool RequireTargetLos => false;

            private const float ScanInterval = 3f;

            private const float ReachRadius = 2.5f;

            private const float BlacklistBase = 60f;

            private const float BlacklistMax = 1800f;

            private const float SourceMovedSqr = 1f;

            private const float PurgeInterval = 60f;

            private const float ReachHeight = 2f;

            private struct UnreachableSource
            {
                public BaseEntity Source;
                public Vector3 Position;
                public int Failures;
                public float Until;
            }

            private readonly List<BaseEntity> _sources = new List<BaseEntity>();

            private readonly Dictionary<ulong, UnreachableSource> _unreachable = new Dictionary<ulong, UnreachableSource>();

            private readonly List<ulong> _purgeKeys = new List<ulong>();

            private float _nextPurge;
            private readonly StandPointPicker _standPoint = new StandPointPicker();
            private readonly ApproachWaitWatch _approachWatch = new ApproachWaitWatch();
            private BaseEntity _target;
            private Vector3 _moveTarget;
            private bool _hasMoveTarget;
            private float _nextScan;
            private int _took;

            private bool CanCollect()
            {
                return IsReady && Controller.Setup?.Storage?.CollectDropsInBase == true
                    && Controller.PlaceStatus == BuildPlaceStatus.Found && Controller.IsBaseBuilt
                    && Controller.TC != null && !Controller.TC.IsDestroyed && !Controller.IsUnderRaid
                    && Controller.NextBuildStep < 0 && !Controller.IsHouseNavmeshPending();
            }

            protected override bool CanEnterState()
            {
                if (!CanCollect() || Time.realtimeSinceStartup < Controller.CollectResumeAt) return false;
                ItemContainer inventory = Bot.inventory?.containerMain;
                if (inventory == null || inventory.IsFull()) return false;
                ScanSources();
                return FindNearestSource() != null;
            }

            protected override void EnterState()
            {
                base.EnterState();
                _took = 0;
                _target = null;
                ResetApproach();
                ScanSources();
            }

            protected override ResponseFromUpdateState UpdateState(float delta)
            {
                if (!CanCollect()) return ResponseFromUpdateState.Failure;
                ItemContainer inventory = Bot.inventory?.containerMain;
                if (inventory == null) return ResponseFromUpdateState.Failure;
                if (inventory.IsFull()) return Complete();

                if (!IsEligible(_target))
                {
                    if (_target != null) _sources.Remove(_target);
                    ScanSources();
                    _target = FindNearestSource();
                    ResetApproach();
                    if (_target == null) return Complete();
                }

                Vector3 target = _target.CenterPoint();
                Vector3 botPos = Bot.transform.position;
                bool reached = ReachedSource(botPos, target);
                if (!reached)
                {
                    if (IsStuck) return SkipUnreachable(target);
                    Vector3 navTarget = _standPoint.Resolve(Navigator, botPos, Controller.Snapshot.BuildingID, target, out bool fresh);
                    if (fresh && _standPoint.IsVia && Mathf.Abs(navTarget.y - target.y) > ReachHeight + StandPointPicker.LevelTolerance
                        && Controller.IsOnPlace(botPos))
                    {
                        SkipOutOfReach(target);
                        return ResponseFromUpdateState.NONE;
                    }
                    bool settled;
                    if (!_hasMoveTarget || (_moveTarget - navTarget).sqrMagnitude > 0.01f)
                    {
                        _hasMoveTarget = true;
                        _moveTarget = navTarget;
                        SetTarget(navTarget);
                        settled = !IsStuck && Navigator != null && !Navigator.Moving;
                    }
                    else settled = Navigator != null && Navigator.ReachedPosition(navTarget);

                    if (IsStuck) return SkipUnreachable(target);
                    botPos = Bot.transform.position;
                    float gap = BuilderBuildState.HorizontalGap(botPos, target);
                    reached = ReachedSource(botPos, target)
                        || (_standPoint.IsVia && settled && gap <= 3f && Mathf.Abs(botPos.y - target.y) <= ReachHeight);
                    if (!reached)
                    {
                        if (settled) return SkipUnreachable(target);
                        _approachWatch.NoteWaiting("[Collect]", Name, Bot, Navigator, IsStuck, target, navTarget, RadiusSphere);
                        return ResponseFromUpdateState.NONE;
                    }
                }

                if (_target.net != null) _unreachable.Remove(_target.net.ID.Value);
                int took = TakeDroppedLoot(_target, inventory, int.MaxValue);
                _took += took;
                if (took > 0) Controller.NoteCollectSuccess();
                _sources.Remove(_target);
                _target = null;
                ResetApproach();
                if (inventory.IsFull() || FindNearestSource() == null) return Complete();
                return ResponseFromUpdateState.NONE;
            }

            protected override void LeaveState()
            {
                if (_took > 0 && Controller != null) Controller.Ledger.Requested = true;
                _target = null;
                ResetApproach();
                base.LeaveState();
            }

            protected override void OnDestroy()
            {
                _sources.Clear();
                _unreachable.Clear();
                _purgeKeys.Clear();
                _nextPurge = 0f;
                _target = null;
                _nextScan = 0f;
                _took = 0;
                ResetApproach();
                base.OnDestroy();
            }

            private void ScanSources()
            {
                if (Time.realtimeSinceStartup < _nextScan) return;
                _nextScan = Time.realtimeSinceStartup + ScanInterval;
                PurgeUnreachable();
                _sources.Clear();
                BuilderController controller = Controller;
                Bounds bounds = controller.Blueprint.LocalBounds;
                Vector3 center = controller.PlaceWorldPos + controller.PlaceRotation * bounds.center;
                float radius = SearchRadius(controller, bounds);
                List<BaseEntity> entities = Pool.Get<List<BaseEntity>>();
                try
                {
                    Vis.Entities(center, radius, entities, DropSourceMask, QueryTriggerInteraction.Ignore);
                    for (int i = 0; i < entities.Count; i++)
                        if (IsEligible(entities[i])) _sources.Add(entities[i]);
                }
                finally { Pool.FreeUnmanaged(ref entities); }
            }

            private const int DropSourceMask = Layers.Mask.Default | Layers.Mask.Deployed | Layers.Mask.Ragdoll
                | Layers.Mask.Harvestable | Layers.Mask.Physics_Debris;

            private static float SearchRadius(BuilderController controller, Bounds bounds)
            {
                Vector3 e = bounds.extents;
                return Mathf.Sqrt(e.x * e.x + e.z * e.z) + Mathf.Max(0f, controller.Setup.Storage.CollectDropsMargin);
            }

            private bool IsEligible(BaseEntity source)
            {
                if (source == null || source.IsDestroyed) return false;
                if (source is DroppedItemContainer bag)
                {
                    if (!Bot.HasWantedLoot(bag.inventory)) return false;
                }
                else if (source is DroppedItem drop)
                {
                    if (drop.DroppedBy == Bot.userID || !Bot.WantsLoot(drop.item)) return false;
                }
                else return false;
                Vector3 point = source.CenterPoint();
                if (source.net != null && _unreachable.TryGetValue(source.net.ID.Value, out UnreachableSource record)
                    && Time.realtimeSinceStartup < record.Until && (point - record.Position).sqrMagnitude <= SourceMovedSqr) return false;
                BuilderController controller = Controller;
                Bounds bounds = controller.Blueprint.LocalBounds;
                Vector3 center = controller.PlaceWorldPos + controller.PlaceRotation * bounds.center;
                Vector3 offset = point - center;
                float radius = SearchRadius(controller, bounds);
                return offset.x * offset.x + offset.z * offset.z <= radius * radius
                    && Mathf.Abs(offset.y) <= bounds.extents.y + 3f;
            }

            private BaseEntity FindNearestSource()
            {
                BaseEntity best = null;
                float bestDistance = float.MaxValue;
                Vector3 botPos = Bot.transform.position;
                for (int i = 0; i < _sources.Count; i++)
                {
                    BaseEntity source = _sources[i];
                    if (!IsEligible(source)) continue;
                    float distance = (source.CenterPoint() - botPos).sqrMagnitude;
                    if (distance < bestDistance) { best = source; bestDistance = distance; }
                }
                return best;
            }

            private bool ReachedSource(Vector3 botPos, Vector3 target)
            {
                if (Mathf.Abs(botPos.y - target.y) > ReachHeight) return false;
                if (ReachedByNavigator(Navigator, botPos, target, ReachRadius)) return true;
                return Navigator != null && !Navigator.Moving && BuilderBuildState.HorizontalGap(botPos, target) <= ReachRadius;
            }

            private ResponseFromUpdateState SkipUnreachable(Vector3 target)
            {
                if (!Controller.IsOnPlace(Bot.transform.position) && Controller.NoteFailedReturn("[Collect]"))
                {
                    ResetStuck();
                    ResetApproach();
                    return ResponseFromUpdateState.NONE;
                }
                NoteUnreachable(target);
                Controller.NoteCollectFailure(ScanInterval);
                _sources.Remove(_target);
                _target = null;
                ResetStuck();
                return ResponseFromUpdateState.Failure;
            }

            private void SkipOutOfReach(Vector3 target)
            {
                NoteUnreachable(target);
                _sources.Remove(_target);
                _target = null;
                ResetApproach();
            }

            private void NoteUnreachable(Vector3 point)
            {
                if (_target.net == null) return;
                ulong id = _target.net.ID.Value;
                int failures = 1;
                if (_unreachable.TryGetValue(id, out UnreachableSource prior) && (point - prior.Position).sqrMagnitude <= SourceMovedSqr)
                    failures = prior.Failures + 1;
                float duration = Mathf.Min(BlacklistMax, BlacklistBase * Mathf.Pow(2f, failures - 1));
                _unreachable[id] = new UnreachableSource
                {
                    Source = _target,
                    Position = point,
                    Failures = failures,
                    Until = Time.realtimeSinceStartup + duration
                };
            }

            private void PurgeUnreachable()
            {
                if (_unreachable.Count == 0 || Time.realtimeSinceStartup < _nextPurge) return;
                _nextPurge = Time.realtimeSinceStartup + PurgeInterval;
                foreach (KeyValuePair<ulong, UnreachableSource> pair in _unreachable)
                {
                    BaseEntity source = pair.Value.Source;
                    if (source == null || source.IsDestroyed) _purgeKeys.Add(pair.Key);
                }
                for (int i = 0; i < _purgeKeys.Count; i++) _unreachable.Remove(_purgeKeys[i]);
                _purgeKeys.Clear();
            }

            private ResponseFromUpdateState Complete()
            {
                if (_took > 0) Controller.Ledger.Requested = true;
                return ResponseFromUpdateState.Completed;
            }

            private void ResetApproach()
            {
                _moveTarget = Vector3.zero;
                _hasMoveTarget = false;
                _standPoint.Reset();
                _approachWatch.Reset();
            }
        }

        public class BuilderStoreState : RoamingBrain.RoamingFSM.BuilderStateBase<BuilderController>
        {
            #region Fields And Properties

            public override string Name => "BuilderStore";

            private BuilderController _resident;
            private float _residentCheckAt;
            private const float ResidentCheckInterval = 5f;

            private readonly BuilderController.StoreLedger _residentLedger = new BuilderController.StoreLedger();

            private BuilderController Home
            {
                get
                {
                    BuilderController own = Controller;
                    return own != null ? own : _resident;
                }
            }

            private BuilderController.StoreLedger Ledger
            {
                get
                {
                    BuilderController own = Controller;
                    return own != null ? own.Ledger : _residentLedger;
                }
            }

            private bool HomeReady => Bot != null && Bot.IsAlive() && (Controller != null || ResidentHome() != null);

            protected override float RadiusSphere => ViaTarget || _placing ? StandPointPicker.ViaArrival : 2.5f;

            private bool ViaTarget => _hasContainerStand || _standPoint.IsVia;
            protected override bool RequireTargetLos => false;

            private readonly StandPointPicker _standPoint = new StandPointPicker();

            private bool _atStandPoint;

            private Vector3 _containerStand;
            private bool _hasContainerStand;
            private bool _containerStandChosen;

            private readonly ApproachWaitWatch _approachWatch = new ApproachWaitWatch();

            private const float TransferInterval = 0.5f;

            internal const float InventoryFullThreshold = 0.8f;

            private BaseEntity _targetContainer;

            private bool _targetFurnace;

            private readonly HashSet<ulong> _servedFurnaces = new HashSet<ulong>();

            private readonly Dictionary<ulong, float> _refusedUntil = new Dictionary<ulong, float>();
            private const float RefusedSkipDuration = 60f;

            private readonly List<StorageContainer> _baseBoxes = new List<StorageContainer>();

            private Vector3 _moveTarget;

            private float _nextTransferTime;

            private const float ReachRadius = 2.5f;

            private const float UnreachableBlacklistDuration = 60f;

            private readonly Dictionary<ulong, float> _unreachableUntil = new Dictionary<ulong, float>();

            private const int ReachExitTries = 3;

            private const float ReachSurfaceGapXZ = 2f;

            private const float ReachSurfaceDy = 1f;

            private static readonly float[] StandProbeGaps = { 0.6f, 1.1f };

            private const float StandSnapXZ = 0.5f;

            private const float StandLevelDy = 0.5f;

            private const float StandFloorDepth = 4f;

            private const float StandMaxRise = 2.5f;

            private struct ReachRecord
            {
                public uint BuildingID;
                public int Version;
                public bool Reachable;
            }

            private readonly Dictionary<ulong, ReachRecord> _reach = new Dictionary<ulong, ReachRecord>();

            private readonly List<Vector3> _reachSeeds = new List<Vector3>();
            private uint _seedBuilding;
            private int _seedVersion = -1;

            private const int ReachSeedMax = 24;

            private const int ReachSeedTries = 2;

            private const float ReachSeedRadius = 30f;

            private const float ReachSeedSpacing = 1.5f;

            private int _planRouteChecks, _planAnchorChecks, _planSpotChecks;

            private bool _planBudgetHit;

            private bool _planIncomplete;

            private const float ExtraBoxResumeDelay = 0.2f;

            private sealed class ExtraBoxSearch
            {
                public bool Open;
                public uint BuildingID;
                public int Version, Parts;

                public int Anchor, Side;

                public int Anchors;

                public bool FloorsReady;
                public int Floors, FloorNext, FloorChecks;

                public string AnchorReject, FloorReject;

                public readonly List<Vector3> AnchorPoints = new List<Vector3>();

                public readonly List<FloorSpot> FloorSpots = new List<FloorSpot>();

                public bool Matches(uint building, int version, int parts)
                    => Open && BuildingID == building && Version == version && Parts == parts;

                public void Start(uint building, int version, int parts)
                {
                    Open = true;
                    BuildingID = building;
                    Version = version;
                    Parts = parts;
                    Anchor = 0;
                    Side = -1;
                    Anchors = 0;
                    FloorsReady = false;
                    Floors = FloorNext = FloorChecks = 0;
                    AnchorReject = FloorReject = "-";
                    AnchorPoints.Clear();
                    FloorSpots.Clear();
                }

                public void Close()
                {
                    Open = false;
                    Anchors = 0;
                    AnchorPoints.Clear();
                    FloorSpots.Clear();
                }
            }

            private readonly ExtraBoxSearch _search = new ExtraBoxSearch();

            private struct FrontRoute
            {
                public Vector3 Point;
                public int Tried;
                public HelperBuildingNavMesh.ReachQuery Query;
            }

            private readonly List<FrontRoute> _frontRoutes = new List<FrontRoute>();

            private readonly int[] _exitIndex = new int[ReachExitTries];
            private readonly float[] _exitDistSqr = new float[ReachExitTries];

            private const string ExtraBoxPrefab = "assets/prefabs/deployable/large wood storage/box.wooden.large.prefab";

            private const float ExtraBoxGap = 0.05f;

            private const float ExtraBoxFrontGap = 1.1f;

            private const float ExtraBoxFrontSnapXZ = 0.5f;

            private const float ExtraBoxPassageRadius = 1.6f;

            private const float ExtraBoxPassageBelow = 0.05f;

            private const float ExtraBoxFloorInset = 0.1f;

            private const float ExtraBoxFloorDy = 0.1f;

            private const float ExtraBoxRetryDelay = 60f;

            private const float ExtraBoxPlanFresh = 5f;

            private const int ExtraBoxMaxAttempts = 3;

            private const float ExtraBoxTileHalf = 1.5f;

            private const float ExtraBoxWallProbeHeight = 0.5f;

            private const float ExtraBoxSideClearance = 0.2f;

            private const float ExtraBoxCoverRise = 4f;

            private const int ExtraBoxMaxFloorSpots = 160;

            private const string ExtraBoxNoReachableFront = "no reachable standing place in front of the box";

            private const string ExtraBoxPlanTimeOut = "time for this part of the search used up";

            private const double ExtraBoxPlanBudgetMs = 3d;

            private double _planStartedAt;

            private double PlanElapsedMs => (Time.realtimeSinceStartupAsDouble - _planStartedAt) * 1000d;

            private const double ContainerPickBudgetMs = 3d;

            private double _pickStartedAt;

            private double PickElapsedMs => (Time.realtimeSinceStartupAsDouble - _pickStartedAt) * 1000d;

            private bool _pickPending;

            private int _pickChecks;

            private struct ExtraBoxSpot
            {
                public Vector3 Pos;
                public Quaternion Rot;
                public Vector3 Front;
            }

            private bool _placing;

            private ExtraBoxSpot _spot;

            private ExtraBoxSpot _plan;
            private bool _planReady;
            private float _planFreshUntil;

            private float _planFailUntil;

            private const string PlanNoHouseNavmesh = "no house navmesh";

            private bool _planNoNav;

            private int _placeAttempts;

            private readonly List<Vector3> _rejectedSpots = new List<Vector3>();

            private struct FloorSpot
            {
                public Vector3 Pos;
                public Quaternion Rot;
                public int Tier;
                public float DistanceSqr;
                public ulong FloorID;
            }

            private readonly HashSet<ulong> _deadFloors = new HashSet<ulong>();

            private static readonly Comparison<FloorSpot> FloorSpotOrder = (a, b) =>
                a.Tier != b.Tier ? a.Tier.CompareTo(b.Tier) : a.DistanceSqr.CompareTo(b.DistanceSqr);

            private readonly BuilderHands _hands = new BuilderHands();

            private static Bounds _boxBounds;
            private static bool _boxBoundsReady;

            private static readonly int ExtraBoxVolumeMask = LayerMask.GetMask("Construction", "Deployed", "Default", "World", "Tree",
                "Player (Server)", "AI", "Vehicle Large", "Vehicle Detailed", "Vehicle World");

            private static readonly int ExtraBoxFloorMask = LayerMask.GetMask("Construction");

            private static readonly int ExtraBoxPassageMask = LayerMask.GetMask("Construction", "Deployed");

            private static readonly Collider[] ExtraBoxHits = new Collider[64];

            private const float TaskCheckInterval = 0.5f;
            private float _nextTaskCheck;
            private bool _cachedHasTask;

            #endregion

            #region Override Methods

            protected override bool CanEnterState()
            {
                if (Bot == null || !IsInventoryFull() && !Ledger.Requested) return false;
                if (!HomeReady) return false;
                if (Home.PlaceStatus != BuildPlaceStatus.Found) return false;
                if (!Home.IsBaseBuilt) return false;
                if (Time.realtimeSinceStartup < Ledger.ResumeAt) return false;
                if (Home.IsHouseNavmeshPending()) return false;
                if (Time.realtimeSinceStartup < _nextTaskCheck) return _cachedHasTask;
                _nextTaskCheck = Time.realtimeSinceStartup + TaskCheckInterval;
                if (IsInventoryEmpty())
                {
                    Ledger.Requested = false;
                    _cachedHasTask = false;
                    return false;
                }
                bool hasFree = FindBestContainer() != null;
                if (!hasFree && (_pickPending || _pickChecks > 0))
                {
                    _cachedHasTask = false;
                    return false;
                }
                _cachedHasTask = hasFree
                                 || (!HasSkippedFreeContainer() && (TryPlanExtraBox(out _) || _planIncomplete || NoRoomDiscardDue()));
                if (!_cachedHasTask) Ledger.Requested = false;
                return _cachedHasTask;
            }

            protected override void EnterState()
            {
                base.EnterState();
                _targetContainer = null;
                _targetFurnace = false;
                _servedFurnaces.Clear();
                ResetApproach();
                _nextTransferTime = 0f;
                _placing = false;
                _placeAttempts = 0;
            }

            protected override ResponseFromUpdateState UpdateState(float delta)
            {
                if (!HomeReady) return ResponseFromUpdateState.Failure;
                if (Home.PlaceStatus != BuildPlaceStatus.Found || !Home.IsBaseBuilt)
                {
                    Ledger.Requested = false;
                    _targetContainer = null;
                    return ResponseFromUpdateState.Failure;
                }
                if (IsInventoryEmpty())
                {
                    Ledger.Requested = false;
                    Ledger.NoteSuccess();
                    return ResponseFromUpdateState.Completed;
                }

                if (_placing) return UpdatePlacing();

                if (_targetContainer == null || _targetContainer.IsDestroyed
                    || Inventory(_targetContainer) == null || !_targetFurnace && Inventory(_targetContainer).IsFull())
                {
                    bool smelt = Home.Setup.Storage.SmeltInFurnaces;
                    _targetContainer = smelt ? FindBestContainer(true) : null;
                    _targetFurnace = _targetContainer != null;
                    if (!_targetFurnace)
                    {
                        if (smelt && (_pickPending || _pickChecks > 0)) return ResponseFromUpdateState.NONE;
                        _targetContainer = FindBestContainer();
                    }
                    if (_targetContainer == null)
                    {
                        if (_pickPending || _pickChecks > 0) return ResponseFromUpdateState.NONE;
                        if (HasSkippedFreeContainer())
                        {
                            Ledger.Requested = false;
                            return ResponseFromUpdateState.Failure;
                        }
                        if (_placeAttempts < ExtraBoxMaxAttempts && TryPlanExtraBox(out ExtraBoxSpot spot))
                        {
                            _spot = spot;
                            _placing = true;
                            _moveTarget = Vector3.zero;
                            _approachWatch.Reset();
                            return ResponseFromUpdateState.NONE;
                        }
                        if (_placeAttempts < ExtraBoxMaxAttempts && _planIncomplete) return ResponseFromUpdateState.NONE;
                        Ledger.Requested = false;
                        if (NoRoomDiscardDue()) DiscardStorable();
                        return ResponseFromUpdateState.Completed;
                    }
                    ResetApproach();
                }

                Vector3 target = _targetContainer.transform.position;
                if (!_atStandPoint && !ReachedByNavigator(Navigator, Bot.transform.position, target, ReachRadius))
                {
                    if (IsStuck)
                    {
                        if (!Home.IsOnPlace(Bot.transform.position) && NoteFailedReturn())
                        {
                            ResetStuck();
                            ResetApproach();
                            return ResponseFromUpdateState.NONE;
                        }
                        if (_targetContainer.net != null)
                            _unreachableUntil[_targetContainer.net.ID.Value] = Time.realtimeSinceStartup + UnreachableBlacklistDuration;
                        _targetContainer = null;
                        ResetStuck();
                        NoteStoreFailure();
                        return ResponseFromUpdateState.Failure;
                    }

                    Vector3 navTarget = ResolveMoveTarget(target);
                    bool viaArrived;
                    if ((_moveTarget - navTarget).sqrMagnitude > 0.01f)
                    {
                        _moveTarget = navTarget;
                        SetTarget(navTarget);
                        viaArrived = ViaTarget && !IsStuck && Navigator != null && !Navigator.Moving;
                    }
                    else
                    {
                        viaArrived = ViaTarget && Navigator != null && Navigator.ReachedPosition(navTarget);
                    }
                    if (!viaArrived)
                    {
                        _approachWatch.NoteWaiting("[Store]", Name, Bot, Navigator, IsStuck, target, navTarget, RadiusSphere);
                        return ResponseFromUpdateState.NONE;
                    }
                    _atStandPoint = true;
                }
                _moveTarget = Vector3.zero;
                _approachWatch.Reset();

                if (Time.realtimeSinceStartup < _nextTransferTime) return ResponseFromUpdateState.NONE;

                if (_targetFurnace)
                {
                    ServeFurnace((BaseOven)_targetContainer);
                    _targetContainer = null;
                    Ledger.NoteSuccess();
                    _nextTransferTime = Time.realtimeSinceStartup + TransferInterval;
                    return ResponseFromUpdateState.NONE;
                }

                if (!TransferItems(_targetContainer))
                {
                    if (IsInventoryEmpty())
                    {
                        Ledger.Requested = false;
                        Ledger.NoteSuccess();
                        return ResponseFromUpdateState.Completed;
                    }
                    if (TakesSomeLoot(Inventory(_targetContainer)) && _targetContainer.net != null)
                    {
                        _refusedUntil[_targetContainer.net.ID.Value] = Time.realtimeSinceStartup + RefusedSkipDuration;
                    }
                    _targetContainer = null;
                    return ResponseFromUpdateState.NONE;
                }
                Ledger.NoteSuccess();
                _nextTransferTime = Time.realtimeSinceStartup + TransferInterval;
                return ResponseFromUpdateState.NONE;
            }

            protected override void LeaveState()
            {
                _placing = false;
                _hands.Release(Bot);
                base.LeaveState();
            }

            protected override void OnDestroy()
            {
                _targetContainer = null;
                _targetFurnace = false;
                _servedFurnaces.Clear();
                _baseBoxes.Clear();
                ResetApproach();
                _nextTransferTime = 0f;
                _unreachableUntil.Clear();
                _refusedUntil.Clear();
                _reach.Clear();
                _reachSeeds.Clear();
                _deadFloors.Clear();
                ClearFrontRoutes();
                _seedBuilding = 0;
                _seedVersion = -1;
                _placing = false;
                _planReady = false;
                _planFailUntil = 0f;
                _planNoNav = false;
                _planIncomplete = false;
                _search.Close();
                _rejectedSpots.Clear();
                _nextTaskCheck = 0f;
                _cachedHasTask = false;
                _hands.Release(Bot);
                _resident = null;
                _residentCheckAt = 0f;
                _residentLedger.Requested = false;
                _residentLedger.NoteSuccess();
                base.OnDestroy();
            }

            #endregion

            #region Methods

            private BuilderController ResidentHome()
            {
                float now = Time.realtimeSinceStartup;
                if (now >= _residentCheckAt)
                {
                    _residentCheckAt = now + ResidentCheckInterval;
                    _resident = Interface.CallHook("GetRNPCHome", Bot) is RoamingNpc host && host != Bot ? host.GetComponent<BuilderController>() : null;
                }
                return _resident;
            }

            private void NoteStoreFailure()
            {
                Ledger.NoteFailure();
            }

            private bool NoteFailedReturn() => Home.Bot == Bot && Home.NoteFailedReturn("[Store]");

            internal void RequestStore()
            {
                Ledger.Requested = true;
            }

            private void ResetApproach()
            {
                _moveTarget = Vector3.zero;
                _atStandPoint = false;
                _containerStandChosen = false;
                _hasContainerStand = false;
                _standPoint.Reset();
                _approachWatch.Reset();
            }

            private Vector3 ResolveMoveTarget(Vector3 target)
            {
                if (!_containerStandChosen)
                {
                    _containerStandChosen = true;
                    HelperBuildingNavMesh house = HelperBuildingNavMesh.Instance;
                    _hasContainerStand = _targetContainer != null && house != null && house.TryGet(Home.Snapshot.BuildingID, out HelperBuildingNavMesh.BuildingNav houseNav)
                                         && TryContainerStandPoint(house, houseNav, _targetContainer, out _containerStand);
                }
                if (_hasContainerStand) return _containerStand;

                Vector3 navTarget = _standPoint.Resolve(Navigator, Bot.transform.position, Home.Snapshot.BuildingID, target, out _);
                return navTarget;
            }

            private bool IsInventoryFull()
            {
                ItemContainer inv = Bot?.inventory?.containerMain;
                if (inv?.itemList == null) return false;
                return inv.itemList.Count >= Mathf.CeilToInt(inv.capacity * InventoryFullThreshold);
            }

            private bool IsInventoryEmpty()
            {
                ItemContainer inv = Bot?.inventory?.containerMain;
                if (inv?.itemList == null) return true;
                for (int i = 0; i < inv.itemList.Count; i++)
                    if (IsStorable(inv.itemList[i])) return false;
                return true;
            }

            private bool IsStorable(Item item) => IsStorableItem(Bot, item);

            internal static bool IsStorableItem(RoamingNpc bot, Item item)
            {
                if (bot == null || item?.info == null || item.amount <= 0) return false;
                string sn = item.info.shortname ?? string.Empty;
                if (sn.StartsWith("ammo.") || sn.StartsWith("arrow.")) return false;
                BotSetup cfg = bot.ConfigNPC as BotSetup;
                if (cfg != null)
                {
                    BotSetup equip = bot.EquipConfig ?? cfg;
                    if (equip.IsKeptEquipment(item, bot.inventory) || cfg.InDeathBlackList(item) || bot.IsKeptNightLight(item)) return false;
                }
                return !(Interface.CallHook("CanBotDepositItem", bot, item) is bool allowed) || allowed;
            }

            internal bool CanStoreAtHome()
            {
                if (!HomeReady || Home.PlaceStatus != BuildPlaceStatus.Found || !Home.IsBaseBuilt || IsInventoryEmpty()) return false;
                if (Time.realtimeSinceStartup < Ledger.ResumeAt) return false;
                return FindBestContainer() != null || _pickPending || HasSkippedFreeContainer() || TryPlanExtraBox(out _) || _planIncomplete;
            }

            private BaseEntity FindBestContainer(bool furnace = false)
            {
                _pickPending = false;
                _pickChecks = 0;
                if (Bot == null || Home?.Setup?.Storage?.prefabContainers == null) return null;
                List<ulong> ids = Home.Snapshot?.PlacedEntityIDs;
                if (ids == null) return null;
                ulong owner = Home.Bot.userID;
                if (furnace) FillBaseBoxes();
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                HelperBuildingNavMesh.BuildingNav nav = null;
                bool hasHouse = store != null && store.TryGet(Home.Snapshot.BuildingID, out nav);
                Vector3 botPos = Bot.transform.position;
                _pickStartedAt = Time.realtimeSinceStartupAsDouble;
                for (int pass = 0; pass <= ids.Count; pass++)
                {
                    BaseEntity best = null;
                    bool bestFridge = false;
                    float bestDistSqr = float.MaxValue;
                    for (int i = 0; i < ids.Count; i++)
                    {
                        if (BaseNetworkable.serverEntities.Find(new NetworkableId(ids[i])) is not BaseEntity c || c.IsDestroyed) continue;
                        if (c.OwnerID != owner) continue;
                        ItemContainer inv = Inventory(c);
                        if (inv == null) continue;
                        if (furnace)
                        {
                            if (c is not StorageContainer box || !HasFurnaceWork(box)) continue;
                        }
                        else if (inv.IsFull() || !Home.Setup.Storage.CanUseContainer(c) || !TakesSomeLoot(inv)
                                 || c.net != null && _refusedUntil.TryGetValue(c.net.ID.Value, out float refusedUntil) && Time.realtimeSinceStartup < refusedUntil) continue;
                        if (c.net?.ID != null && _unreachableUntil.TryGetValue(c.net.ID.Value, out float until) && Time.realtimeSinceStartup < until)
                            continue;
                        if (hasHouse && c.net != null && _reach.TryGetValue(c.net.ID.Value, out ReachRecord record)
                            && record.BuildingID == nav.BuildingID && record.Version == nav.Version && !record.Reachable) continue;
                        bool fridge = !furnace && c is Fridge;
                        float d = (c.transform.position - botPos).sqrMagnitude;
                        if (fridge != bestFridge ? fridge : d < bestDistSqr) { best = c; bestFridge = fridge; bestDistSqr = d; }
                    }
                    if (best == null || !hasHouse || best.net == null) return best;
                    if (!IsReachKnown(nav, best))
                    {
                        if (_pickChecks > 0 && PickElapsedMs >= ContainerPickBudgetMs)
                        {
                            _pickPending = true;
                            return null;
                        }
                        _pickChecks++;
                    }
                    int reached = ReachFromExits(store, nav, best, false);
                    if (reached < 0) { _pickPending = true; return null; }
                    if (reached > 0) return best;
                }
                return null;
            }

            private bool HasSkippedFreeContainer()
            {
                if (Bot == null || _unreachableUntil.Count == 0 || Home?.Setup?.Storage == null) return false;
                ulong owner = Home.Bot.userID;
                float now = Time.realtimeSinceStartup;
                foreach (KeyValuePair<ulong, float> pair in _unreachableUntil)
                {
                    if (now >= pair.Value) continue;
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(pair.Key)) is not BaseEntity c || c.IsDestroyed) continue;
                    ItemContainer inv = Inventory(c);
                    if (c.OwnerID != owner || inv == null || inv.IsFull()) continue;
                    if (Home.Setup.Storage.CanUseContainer(c) && TakesSomeLoot(inv)) return true;
                }
                return false;
            }

            private void ClearFrontRoutes()
            {
                for (int i = 0; i < _frontRoutes.Count; i++) _frontRoutes[i].Query?.Dispose();
                _frontRoutes.Clear();
            }

            private int ReachFromExits(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, BaseEntity container, bool planning)
            {
                ulong id = container.net.ID.Value;
                if (_reach.TryGetValue(id, out ReachRecord cached) && cached.BuildingID == nav.BuildingID && cached.Version == nav.Version)
                    return cached.Reachable ? 1 : 0;
                Vector3 pos = container.transform.position;
                IReadOnlyList<Vector3> exits = store.GroundExits(nav);
                bool standing = TryContainerStandPoint(store, nav, container, out Vector3 goal);
                bool hasGoal = standing || TryHouseSurfaceAt(store, nav, pos, out goal);
                bool viaSeed = exits.Count > 0 && hasGoal && ReachableFromSeeds(store, nav, goal);
                bool reachable = exits.Count == 0 || viaSeed;
                if (!reachable && hasGoal)
                {
                    int step = StepRouteFromExits(store, nav, exits, goal, planning);
                    if (step < 0) return -1;
                    reachable = step > 0;
                }
                if (reachable && hasGoal) AddReachSeed(nav, goal);
                _reach[id] = new ReachRecord { BuildingID = nav.BuildingID, Version = nav.Version, Reachable = reachable };
                return reachable ? 1 : 0;
            }

            private static bool TryContainerStandPoint(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, BaseEntity container,
                out Vector3 stand)
            {
                stand = Vector3.zero;
                Transform t = container.transform;
                Bounds box = container.bounds;
                Vector3 pos = t.position;
                Vector3 center = t.TransformPoint(box.center);
                float floorY = pos.y;
                if (Physics.Raycast(center, Vector3.down, out RaycastHit floor, StandFloorDepth, ExtraBoxFloorMask, QueryTriggerInteraction.Ignore))
                    floorY = floor.point.y;
                if (pos.y - floorY > StandMaxRise) return false;

                float bestSqr = float.MaxValue;
                for (int g = 0; g < StandProbeGaps.Length; g++)
                {
                    float ox = box.extents.x + StandProbeGaps[g], oz = box.extents.z + StandProbeGaps[g];
                    for (int k = 0; k < 8; k++)
                    {
                        float lx = k < 4 ? (k == 0 ? ox : k == 1 ? -ox : 0f) : ((k & 1) == 0 ? ox : -ox);
                        float lz = k < 4 ? (k == 2 ? oz : k == 3 ? -oz : 0f) : (k < 6 ? oz : -oz);
                        Vector3 probe = t.TransformPoint(new Vector3(box.center.x + lx, 0f, box.center.z + lz));
                        probe.y = floorY;
                        if (!store.TrySample(nav, probe, out Vector3 hit)) continue;
                        if (BuilderBuildState.HorizontalGap(hit, probe) > StandSnapXZ || Mathf.Abs(hit.y - floorY) > StandLevelDy) continue;
                        float dx = hit.x - pos.x, dz = hit.z - pos.z;
                        float sqr = dx * dx + dz * dz;
                        if (sqr >= bestSqr || sqr > ReachSurfaceGapXZ * ReachSurfaceGapXZ) continue;
                        if (Physics.Linecast(hit + Vector3.up * 0.5f, center, ExtraBoxFloorMask, QueryTriggerInteraction.Ignore)) continue;
                        bestSqr = sqr;
                        stand = hit;
                    }
                    if (bestSqr < float.MaxValue) return true;
                }
                return false;
            }

            private void SyncReachSeeds(HelperBuildingNavMesh.BuildingNav nav)
            {
                if (_seedBuilding == nav.BuildingID && _seedVersion == nav.Version) return;
                _reachSeeds.Clear();
                _deadFloors.Clear();
                ClearFrontRoutes();
                _seedBuilding = nav.BuildingID;
                _seedVersion = nav.Version;
            }

            private bool ReachableFromSeeds(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, Vector3 point)
            {
                SyncReachSeeds(nav);
                float radiusSqr = ReachSeedRadius * ReachSeedRadius, lastSqr = -1f;
                for (int attempt = 0; attempt < ReachSeedTries; attempt++)
                {
                    int pick = -1;
                    float pickSqr = float.MaxValue;
                    for (int i = 0; i < _reachSeeds.Count; i++)
                    {
                        float d = (_reachSeeds[i] - point).sqrMagnitude;
                        if (d <= lastSqr || d >= pickSqr || d > radiusSqr) continue;
                        pickSqr = d;
                        pick = i;
                    }
                    if (pick < 0) return false;
                    lastSqr = pickSqr;
                    if (store.FindPathRaw(nav, _reachSeeds[pick], point, null, out _) == HelperSavedNavMesh.NavPathResult.Complete) return true;
                }
                return false;
            }

            private void AddReachSeed(HelperBuildingNavMesh.BuildingNav nav, Vector3 point)
            {
                SyncReachSeeds(nav);
                if (_reachSeeds.Count >= ReachSeedMax) return;
                for (int i = 0; i < _reachSeeds.Count; i++)
                    if ((_reachSeeds[i] - point).sqrMagnitude < ReachSeedSpacing * ReachSeedSpacing) return;
                _reachSeeds.Add(point);
            }

            private int StepRouteFromExits(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, IReadOnlyList<Vector3> exits, Vector3 goal, bool planning)
            {
                if (exits.Count == 0) return 1;
                SyncReachSeeds(nav);
                int at = -1;
                for (int i = 0; i < _frontRoutes.Count && at < 0; i++)
                    if ((_frontRoutes[i].Point - goal).sqrMagnitude < 0.01f) at = i;
                int tried = at >= 0 ? _frontRoutes[at].Tried : 0;
                int count = PickNearestExits(exits, goal);
                int result = 0;
                HelperBuildingNavMesh.ReachQuery query = at >= 0 ? _frontRoutes[at].Query : null;
                for (; tried < count; tried++)
                {
                    if (planning && PlanOutOfTime())
                    {
                        result = -1;
                        break;
                    }
                    _planRouteChecks++;
                    int reachable = store.StepReachability(nav, exits[_exitIndex[tried]], goal, ref query);
                    if (reachable < 0) { result = -1; break; }
                    if (reachable > 0)
                    {
                        result = 1;
                        break;
                    }
                    query?.Dispose(); query = null;
                }
                var record = new FrontRoute { Point = goal, Tried = tried, Query = query };
                if (at >= 0) _frontRoutes[at] = record;
                else if (result != 1) _frontRoutes.Add(record);
                return result;
            }

            private static bool TryHouseSurfaceAt(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, Vector3 point, out Vector3 surface)
            {
                if (store.TrySample(nav, point, out surface)) return true;
                if (!store.TryNearestSurface(nav, point, out surface)) return false;
                return BuilderBuildState.HorizontalGap(surface, point) <= ReachSurfaceGapXZ && Mathf.Abs(surface.y - point.y) <= ReachSurfaceDy;
            }

            private int PickNearestExits(IReadOnlyList<Vector3> exits, Vector3 point)
            {
                int count = 0;
                for (int i = 0; i < exits.Count; i++)
                {
                    float dx = exits[i].x - point.x, dz = exits[i].z - point.z;
                    float d = dx * dx + dz * dz;
                    if (count == ReachExitTries && d >= _exitDistSqr[count - 1]) continue;
                    int at = count < ReachExitTries ? count++ : count - 1;
                    while (at > 0 && _exitDistSqr[at - 1] > d)
                    {
                        _exitDistSqr[at] = _exitDistSqr[at - 1];
                        _exitIndex[at] = _exitIndex[at - 1];
                        at--;
                    }
                    _exitDistSqr[at] = d;
                    _exitIndex[at] = i;
                }
                return count;
            }

            private bool TryPlanExtraBox(out ExtraBoxSpot spot)
            {
                spot = default;
                float now = Time.realtimeSinceStartup;
                if (_planReady && now < _planFreshUntil)
                {
                    spot = _plan;
                    return true;
                }
                _planReady = false;
                if (now < _planFailUntil) return false;
                if (Home.IsHouseNavmeshPending()) return false;
                _planStartedAt = Time.realtimeSinceStartupAsDouble;
                _planRouteChecks = 0;
                _planAnchorChecks = 0;
                _planSpotChecks = 0;
                _planBudgetHit = false;
                string why = PlanExtraBox(out spot);
                if (!_planBudgetHit) _search.Close();
                _planNoNav = why == PlanNoHouseNavmesh;
                _planIncomplete = why != null && _planBudgetHit;
                if (why == null)
                {
                    _plan = spot;
                    _planReady = true;
                    _planFreshUntil = now + ExtraBoxPlanFresh;
                    return true;
                }
                _planFailUntil = now + (_planIncomplete ? ExtraBoxResumeDelay : ExtraBoxRetryDelay);
                return false;
            }

            private bool IsReachKnown(HelperBuildingNavMesh.BuildingNav nav, BaseEntity container)
                => container.net != null && _reach.TryGetValue(container.net.ID.Value, out ReachRecord record)
                   && record.BuildingID == nav.BuildingID && record.Version == nav.Version;

            private bool PlanOutOfTime()
                => _planRouteChecks + _planAnchorChecks + _planSpotChecks > 0 && PlanElapsedMs >= ExtraBoxPlanBudgetMs;

            private string PlanTimeOut()
            {
                _planBudgetHit = true;
                return ExtraBoxPlanTimeOut;
            }

            private string PlanExtraBox(out ExtraBoxSpot spot)
            {
                spot = default;
                SetupStorage storage = Home.Setup?.Storage;
                if (storage == null || storage.MaxExtraBoxes <= 0) return "extra boxes off";
                if (!StorageTakesExtraBox(storage)) return "box.wooden.large is not among storage container prefabs";
                BuildingSnapshot snap = Home.Snapshot;
                if (snap?.PlacedEntityIDs == null || snap.BuildingID == 0) return "no base building";
                int extra = CountExtraBoxes(snap);
                if (extra >= storage.MaxExtraBoxes) return "extra box limit reached (" + extra + "/" + storage.MaxExtraBoxes + ")";
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                if (store == null || !store.TryGet(snap.BuildingID, out HelperBuildingNavMesh.BuildingNav nav)) return PlanNoHouseNavmesh;
                if (!TryGetBoxBounds(out Bounds box)) return "box prefab not found";
                List<ulong> ids = snap.PlacedEntityIDs;
                if (!_search.Matches(snap.BuildingID, nav.Version, ids.Count)) _search.Start(snap.BuildingID, nav.Version, ids.Count);
                for (; _search.Anchor < ids.Count; _search.Anchor++, _search.Side = -1)
                {
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(ids[_search.Anchor])) is not StorageContainer anchor || anchor.IsDestroyed
                        || anchor.net == null) continue;
                    if (anchor is not BuildingPrivlidge && anchor.PrefabName != ExtraBoxPrefab) continue;
                    if (_search.Side < 0)
                    {
                        bool known = IsReachKnown(nav, anchor);
                        if (!known && PlanOutOfTime()) return PlanTimeOut();
                        int reach = ReachFromExits(store, nav, anchor, true);
                        if (!known) _planAnchorChecks++;
                        if (reach < 0) return PlanTimeOut();
                        if (reach == 0) continue;
                        _search.Anchors++;
                        _search.AnchorPoints.Add(anchor.transform.position);
                        _search.Side = 0;
                    }
                    Quaternion rot = anchor.transform.rotation;
                    Bounds bounds = anchor.bounds;
                    float offset = bounds.extents.x + box.extents.x + ExtraBoxGap;
                    for (; _search.Side < 2; _search.Side++)
                    {
                        float sign = _search.Side == 0 ? -1f : 1f;
                        Vector3 pos = anchor.transform.position + rot * new Vector3(bounds.center.x + sign * offset - box.center.x, 0f, 0f);
                        if (IsRejectedSpot(pos)) continue;
                        if (PlanOutOfTime()) return PlanTimeOut();
                        string why = CheckExtraBoxSpot(store, nav, snap, box, pos, rot, false, out Vector3 front);
                        _planSpotChecks++;
                        if (ReferenceEquals(why, ExtraBoxPlanTimeOut)) return why;
                        if (why != null)
                        {
                            _search.AnchorReject = why;
                            continue;
                        }
                        spot = new ExtraBoxSpot { Pos = pos, Rot = rot, Front = front };
                        return null;
                    }
                }
                string floorReject = PlanExtraBoxOnFloors(store, nav, snap, box, out spot);
                if (floorReject == null || ReferenceEquals(floorReject, ExtraBoxPlanTimeOut)) return floorReject;
                return (_search.Anchors == 0 ? "no box or cupboard reachable from the house exits to put it next to"
                    : "no free spot next to reachable boxes and cupboard (last: " + _search.AnchorReject + ")") + "; " + floorReject;
            }

            private string PlanExtraBoxOnFloors(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, BuildingSnapshot snap, Bounds box,
                out ExtraBoxSpot spot)
            {
                spot = default;
                SyncReachSeeds(nav);
                if (!_search.FloorsReady)
                {
                    if (PlanOutOfTime()) return PlanTimeOut();
                    CollectFloorSpots(snap, box);
                    _search.FloorsReady = true;
                }
                List<FloorSpot> floorSpots = _search.FloorSpots;
                if (floorSpots.Count == 0)
                    return _search.Floors == 0 ? "floor search: no square floor of the base" : "floor search: no free edge on " + _search.Floors + " floors";

                for (; _search.FloorNext < floorSpots.Count; _search.FloorNext++)
                {
                    FloorSpot s = floorSpots[_search.FloorNext];
                    if (_deadFloors.Contains(s.FloorID) || IsRejectedSpot(s.Pos)) continue;
                    if (_search.FloorChecks >= ExtraBoxMaxFloorSpots)
                        return "floor search: check limit reached (" + _search.FloorChecks + " on " + _search.Floors + " floors, last: " + _search.FloorReject + ")";
                    if (PlanOutOfTime()) return PlanTimeOut();
                    string why = CheckExtraBoxSpot(store, nav, snap, box, s.Pos, s.Rot, false, out Vector3 front);
                    _planSpotChecks++;
                    if (ReferenceEquals(why, ExtraBoxPlanTimeOut)) return why;
                    _search.FloorChecks++;
                    if (why == null)
                    {
                        spot = new ExtraBoxSpot { Pos = s.Pos, Rot = s.Rot, Front = front };
                        return null;
                    }
                    _search.FloorReject = why;
                    if (ReferenceEquals(why, ExtraBoxNoReachableFront)) _deadFloors.Add(s.FloorID);
                }
                return "floor search: no free spot (" + _search.FloorChecks + " checked on " + _search.Floors + " floors, last: " + _search.FloorReject + ")";
            }

            private void CollectFloorSpots(BuildingSnapshot snap, Bounds box)
            {
                List<FloorSpot> floorSpots = _search.FloorSpots;
                floorSpots.Clear();
                Vector3 botPos = Bot.transform.position;
                float along = ExtraBoxTileHalf - ExtraBoxSideClearance - box.extents.x;
                int floors = 0;
                List<ulong> ids = snap.PlacedEntityIDs;
                for (int i = 0; i < ids.Count; i++)
                {
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(ids[i])) is not BuildingBlock block || block.IsDestroyed
                        || block.net == null || block.buildingID != snap.BuildingID || !IsSquareFloor(block)) continue;
                    Transform t = block.transform;
                    Vector3 c = t.position;
                    if (!Physics.Raycast(c + Vector3.up * 0.5f, Vector3.down, out RaycastHit floorHit, 1f, ExtraBoxFloorMask, QueryTriggerInteraction.Ignore)
                        || (floorHit.collider.ToBaseEntity() ?? floorHit.collider.GetComponentInParent<BaseEntity>()) != block) continue;
                    floors++;
                    Vector3 floor = new Vector3(c.x, floorHit.point.y, c.z);
                    bool covered = Physics.Raycast(floor + Vector3.up * 0.3f, Vector3.up, ExtraBoxCoverRise, ExtraBoxFloorMask, QueryTriggerInteraction.Ignore);
                    for (int edge = 0; edge < 4; edge++)
                    {
                        Vector3 n = edge == 0 ? t.forward : edge == 1 ? -t.forward : edge == 2 ? t.right : -t.right;
                        n.y = 0f;
                        if (n.sqrMagnitude < 0.01f) continue;
                        n.Normalize();
                        float back = ExtraBoxTileHalf;
                        bool wall = Physics.Raycast(floor + Vector3.up * ExtraBoxWallProbeHeight, n, out RaycastHit wallHit, ExtraBoxTileHalf + 0.3f,
                            ExtraBoxFloorMask, QueryTriggerInteraction.Ignore);
                        if (wall)
                        {
                            if (wallHit.distance < ExtraBoxTileHalf - 0.5f) continue;
                            back = Mathf.Min(wallHit.distance, ExtraBoxTileHalf);
                        }
                        Vector3 side = new Vector3(-n.z, 0f, n.x);
                        Quaternion rot = Quaternion.LookRotation(-n, Vector3.up);
                        Vector3 middle = floor + n * (back - ExtraBoxGap - box.extents.z);
                        int tier = (wall ? 0 : 2) + (covered ? 0 : 1);
                        for (int k = 0; k < 3; k++)
                        {
                            if (k > 0 && along < 0.05f) break;
                            Vector3 center = middle + side * (k == 0 ? 0f : k == 1 ? -along : along);
                            Vector3 pos = center - rot * new Vector3(box.center.x, 0f, box.center.z);
                            pos.y = floor.y;
                            floorSpots.Add(new FloorSpot
                            {
                                Pos = pos, Rot = rot, Tier = tier, DistanceSqr = NearestAnchorDistanceSqr(center, botPos),
                                FloorID = block.net.ID.Value,
                            });
                        }
                    }
                }
                floorSpots.Sort(FloorSpotOrder);
                _search.Floors = floors;
            }

            private float NearestAnchorDistanceSqr(Vector3 point, Vector3 botPos)
            {
                List<Vector3> anchorPoints = _search.AnchorPoints;
                if (anchorPoints.Count == 0) return (point - botPos).sqrMagnitude;
                float best = float.MaxValue;
                for (int i = 0; i < anchorPoints.Count; i++)
                {
                    float d = (anchorPoints[i] - point).sqrMagnitude;
                    if (d < best) best = d;
                }
                return best;
            }

            private static bool IsSquareFloor(BuildingBlock block)
            {
                string name = block.ShortPrefabName;
                return name == "foundation" || name == "floor";
            }

            private string CheckExtraBoxSpot(HelperBuildingNavMesh store, HelperBuildingNavMesh.BuildingNav nav, BuildingSnapshot snap, Bounds box,
                Vector3 pos, Quaternion rot, bool placing, out Vector3 front)
            {
                front = Vector3.zero;
                float hx = box.extents.x - ExtraBoxFloorInset, hz = box.extents.z - ExtraBoxFloorInset;
                float floorY = pos.y;
                for (int i = 0; i < 5; i++)
                {
                    float lx = i == 0 ? 0f : i == 1 || i == 3 ? hx : -hx;
                    float lz = i == 0 ? 0f : i <= 2 ? hz : -hz;
                    Vector3 probe = pos + rot * new Vector3(box.center.x + lx, 0f, box.center.z + lz);
                    if (!Physics.Raycast(probe + Vector3.up * 0.4f, Vector3.down, out RaycastHit hit, 0.8f, ExtraBoxFloorMask, QueryTriggerInteraction.Ignore))
                        return "no floor under the box";
                    if (hit.normal.y < 0.9f || Mathf.Abs(hit.point.y - pos.y) > ExtraBoxFloorDy) return "floor under the box is not level";
                    BaseEntity floor = hit.collider.ToBaseEntity() ?? hit.collider.GetComponentInParent<BaseEntity>();
                    if (floor is not BuildingBlock block || block.buildingID != snap.BuildingID) return "not on a floor of the base";
                    if (i == 0) floorY = hit.point.y;
                }

                float bottom = Mathf.Max(box.min.y, 0f) + 0.1f, top = box.max.y - 0.02f;
                Vector3 center = pos + rot * new Vector3(box.center.x, (bottom + top) * 0.5f, box.center.z);
                Vector3 half = new Vector3(box.extents.x - 0.03f, Mathf.Max(0.05f, (top - bottom) * 0.5f), box.extents.z - 0.03f);
                int count = Physics.OverlapBoxNonAlloc(center, half, ExtraBoxHits, rot, ExtraBoxVolumeMask, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < count; i++)
                {
                    Collider col = ExtraBoxHits[i];
                    if (col == null) continue;
                    BaseEntity entity = col.ToBaseEntity() ?? col.GetComponentInParent<BaseEntity>();
                    if (!placing && entity != null && entity == Bot) continue;
                    return "box volume hits " + (entity != null ? entity.ShortPrefabName : col.name);
                }

                count = Physics.OverlapSphereNonAlloc(center, ExtraBoxPassageRadius, ExtraBoxHits, ExtraBoxPassageMask, QueryTriggerInteraction.Ignore);
                if (count >= ExtraBoxHits.Length) return "too many objects around to check passages";
                for (int i = 0; i < count; i++)
                {
                    Collider col = ExtraBoxHits[i];
                    if (col == null) continue;
                    BaseEntity entity = col.ToBaseEntity() ?? col.GetComponentInParent<BaseEntity>();
                    if (!IsPassage(entity)) continue;
                    if ((entity is Door || entity.ShortPrefabName.StartsWith("wall")) && col.bounds.max.y < floorY - ExtraBoxPassageBelow) continue;
                    return "passage nearby: " + entity.ShortPrefabName;
                }

                Blueprint bp = Home.Blueprint;
                if (bp?.Entities != null && snap.MissingSteps != null)
                {
                    float boxRadius = box.extents.magnitude;
                    for (int i = 0; i < snap.MissingSteps.Count; i++)
                    {
                        int step = snap.MissingSteps[i];
                        if (step < 0 || step >= bp.Entities.Count) continue;
                        BlueprintEntity be = bp.Entities[step];
                        Quaternion stepRot = Home.PlaceRotation * Quaternion.Euler(be.LocalRotEuler);
                        Vector3 stepCenter = Blueprint.StepWorldPos(be, Home.PlaceWorldPos, Home.PlaceRotation) + stepRot * be.PrefabBounds.center;
                        float reach = be.PrefabBounds.extents.magnitude + boxRadius;
                        if ((stepCenter - center).sqrMagnitude < reach * reach) return "place of missing part " + step;
                    }
                }

                IReadOnlyList<Vector3> exits = store.GroundExits(nav);
                bool standing = false, outOfTime = false;
                for (int side = 1; side >= -1; side -= 2)
                {
                    Vector3 point = pos + rot * new Vector3(box.center.x, 0f, box.center.z + side * (box.extents.z + ExtraBoxFrontGap));
                    if (!store.TrySample(nav, point, out Vector3 surface) || BuilderBuildState.HorizontalGap(surface, point) > ExtraBoxFrontSnapXZ) continue;
                    if (Physics.Linecast(surface + Vector3.up * 0.5f, center, ExtraBoxFloorMask, QueryTriggerInteraction.Ignore)) continue;
                    standing = true;
                    if (!ReachableFromSeeds(store, nav, surface))
                    {
                        int route = StepRouteFromExits(store, nav, exits, surface, !placing);
                        if (route < 0) outOfTime = true;
                        if (route <= 0) continue;
                    }
                    AddReachSeed(nav, surface);
                    front = surface;
                    return null;
                }
                if (outOfTime) return PlanTimeOut();
                return standing ? ExtraBoxNoReachableFront : "no standing place in front of the box";
            }

            private static bool IsPassage(BaseEntity entity)
            {
                if (entity == null) return false;
                if (entity is Door || entity is BaseLadder) return true;
                if (entity is not BuildingBlock) return false;
                string name = entity.ShortPrefabName;
                return name.Contains("doorway") || name.Contains("stair") || name.Contains("ramp") || name.Contains("hatch") || name.Contains("frame");
            }

            private ResponseFromUpdateState UpdatePlacing()
            {
                Vector3 front = _spot.Front;
                Vector3 botPos = Bot.transform.position;
                if (!ReachedByNavigator(Navigator, botPos, front, StandPointPicker.ViaArrival))
                {
                    if (IsStuck)
                    {
                        if (!Home.IsOnPlace(botPos))
                        {
                            ResetStuck();
                            _moveTarget = Vector3.zero;
                            if (NoteFailedReturn()) return ResponseFromUpdateState.NONE;
                            _placing = false;
                            _approachWatch.Reset();
                            _hands.Empty(Bot);
                            NoteStoreFailure();
                            return ResponseFromUpdateState.Failure;
                        }
                        ResetStuck();
                        return AbandonSpot();
                    }
                    if ((_moveTarget - front).sqrMagnitude > 0.01f)
                    {
                        _moveTarget = front;
                        SetTarget(front);
                    }
                    _approachWatch.NoteWaiting("[Store]", Name, Bot, Navigator, IsStuck, front, front, RadiusSphere);
                    return ResponseFromUpdateState.NONE;
                }
                _moveTarget = Vector3.zero;
                _approachWatch.Reset();

                ItemDefinition def = BuilderHands.FindDeployItem(ExtraBoxPrefab);
                bool held = def != null && _hands.Hold(Bot, def);
                if (held && !_hands.IsReady) return ResponseFromUpdateState.NONE;
                BuildingSnapshot snap = Home.Snapshot;
                HelperBuildingNavMesh store = HelperBuildingNavMesh.Instance;
                if (store == null || !store.TryGet(snap.BuildingID, out HelperBuildingNavMesh.BuildingNav nav))
                {
                    _planNoNav = true;
                    return AbandonSpot();
                }
                if (!TryGetBoxBounds(out Bounds box)) return AbandonSpot();
                if (CountExtraBoxes(snap) >= (Home.Setup?.Storage?.MaxExtraBoxes ?? 0))
                {
                    _placing = false;
                    _planReady = false;
                    _hands.Empty(Bot);
                    return ResponseFromUpdateState.NONE;
                }
                string why = CheckExtraBoxSpot(store, nav, snap, box, _spot.Pos, _spot.Rot, true, out _);
                if (ReferenceEquals(why, ExtraBoxPlanTimeOut)) return ResponseFromUpdateState.NONE;
                if (why != null) return AbandonSpot();
                StorageContainer placed = PlaceExtraBox(box, held);
                if (placed == null) return AbandonSpot();
                _placing = false;
                _planReady = false;
                _hands.Empty(Bot);
                _targetContainer = placed;
                ResetApproach();
                return ResponseFromUpdateState.NONE;
            }

            private StorageContainer PlaceExtraBox(Bounds box, bool held)
            {
                BuildingSnapshot snap = Home.Snapshot;
                FacePoint(Bot, _spot.Pos + _spot.Rot * box.center);
                if (held) Bot.SignalBroadcast(BaseEntity.Signal.Attack, string.Empty);
                BaseEntity entity = GameManager.server.CreateEntity(ExtraBoxPrefab, _spot.Pos, _spot.Rot);
                if (entity == null) return null;
                if (entity is not StorageContainer placed)
                {
                    UnityEngine.Object.Destroy(entity.gameObject);
                    return null;
                }
                entity.OwnerID = Home.Bot.userID;
                entity.Spawn();
                if (entity.IsDestroyed || entity.net == null) return null;
                BuilderBuildState.AttachSoloLock(entity, entity.OwnerID);
                placed.AttachToBuilding(snap.BuildingID);
                BuildingManager.server.CheckMerge(placed);
                if (entity.IsDestroyed || entity.net == null) return null;
                BuilderBuildState.PlayPlaceEffect(entity);
                if (held) _hands.ConsumeHeld(Bot);
                ulong id = entity.net.ID.Value;
                snap.PlacedEntityIDs.Add(id);
                if (Home.Plugin != null) Home.Plugin._entityToPreset[id] = Home.PresetName;
                snap.SavePending = true;
                return placed;
            }

            private ResponseFromUpdateState AbandonSpot()
            {
                _rejectedSpots.Add(_spot.Pos);
                _placeAttempts++;
                _placing = false;
                _planReady = false;
                _moveTarget = Vector3.zero;
                _approachWatch.Reset();
                _hands.Empty(Bot);
                return ResponseFromUpdateState.NONE;
            }

            private bool IsRejectedSpot(Vector3 pos)
            {
                for (int i = 0; i < _rejectedSpots.Count; i++)
                    if ((_rejectedSpots[i] - pos).sqrMagnitude < 0.3f * 0.3f) return true;
                return false;
            }

            private static int CountExtraBoxes(BuildingSnapshot snap)
            {
                int count = 0;
                for (int i = 0; i < snap.PlacedEntityIDs.Count; i++)
                {
                    ulong id = snap.PlacedEntityIDs[i];
                    if (snap.PlacedEntitySteps.ContainsKey(id)) continue;
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(id)) is StorageContainer c && !c.IsDestroyed
                        && c.PrefabName == ExtraBoxPrefab) count++;
                }
                return count;
            }

            private static bool StorageTakesExtraBox(SetupStorage storage)
            {
                if (storage.prefabContainers == null) return false;
                for (int i = 0; i < storage.prefabContainers.Count; i++)
                {
                    string p = storage.prefabContainers[i];
                    if (p == "box.wooden.large" || p == ExtraBoxPrefab) return true;
                }
                return false;
            }

            private static bool TryGetBoxBounds(out Bounds bounds)
            {
                if (!_boxBoundsReady)
                {
                    GameObject prefab = GameManager.server.FindPrefab(ExtraBoxPrefab);
                    BaseEntity entity = prefab != null ? prefab.GetComponent<BaseEntity>() : null;
                    if (entity == null)
                    {
                        bounds = default;
                        return false;
                    }
                    _boxBounds = entity.bounds;
                    _boxBoundsReady = true;
                }
                bounds = _boxBounds;
                return true;
            }

            private bool NoRoomDiscardDue() => Home.Setup?.Storage?.DiscardWhenNoRoom == true && !_planNoNav
                && !(_planIncomplete && _placeAttempts < ExtraBoxMaxAttempts) && IsInventoryFull() && !HasSkippedFreeContainer();

            private void DiscardStorable()
            {
                ItemContainer inv = Bot?.inventory?.containerMain;
                if (inv?.itemList == null) return;
                for (int i = inv.itemList.Count - 1; i >= 0; i--)
                {
                    if (i >= inv.itemList.Count) continue;
                    Item item = inv.itemList[i];
                    if (!IsStorable(item)) continue;
                    item.RemoveFromContainer();
                    item.Remove();
                }
            }

            private bool TransferItems(BaseEntity target)
            {
                ItemContainer source = Bot?.inventory?.containerMain;
                ItemContainer inv = Inventory(target);
                if (source?.itemList == null || inv == null) return false;
                bool any = false;
                for (int i = source.itemList.Count - 1; i >= 0; i--)
                {
                    Item item = source.itemList[i];
                    if (!IsStorable(item)) continue;
                    if (item.MoveToContainer(inv))
                    {
                        any = true;
                        if (inv.IsFull()) break;
                    }
                }
                return any;
            }

            private static ItemContainer Inventory(BaseEntity container) => (container as IItemContainerEntity)?.inventory;

            private bool TakesSomeLoot(ItemContainer inv)
            {
                List<Item> items = Bot?.inventory?.containerMain?.itemList;
                if (inv == null || items == null) return false;
                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (!IsStorable(item)) continue;
                    for (int slot = 0; slot < inv.capacity; slot++)
                    {
                        Item there = inv.GetSlot(slot);
                        if (there == null ? item.CanMoveTo(null, inv, slot) : there.CanStack(item) && there.amount < there.MaxStackable()) return true;
                    }
                }
                return false;
            }

            private static bool IsFuelFurnace(BaseOven oven) => oven.temperature == BaseOven.TemperatureType.Smelting && oven.fuelSlots > 0;

            private static bool IsOre(BaseOven oven, Item item) =>
                oven.IsMaterialInput(item) && item.info.ItemModCookable?.becomeOnCooked?.category == ItemCategory.Resources;

            private void FillBaseBoxes()
            {
                _baseBoxes.Clear();
                List<ulong> ids = Home.Snapshot?.PlacedEntityIDs;
                if (ids == null) return;
                for (int i = 0; i < ids.Count; i++)
                {
                    if (BaseNetworkable.serverEntities.Find(new NetworkableId(ids[i])) is not StorageContainer c || c.IsDestroyed) continue;
                    if (c.OwnerID == Home.Bot.userID && c.inventory != null && Home.Setup.Storage.CanUseContainer(c)) _baseBoxes.Add(c);
                }
            }

            private bool HasFurnaceWork(StorageContainer c)
            {
                if (c is not BaseOven oven || !IsFuelFurnace(oven) || oven.inventory == null) return false;
                if (oven.net != null && _servedFurnaces.Contains(oven.net.ID.Value)) return false;
                ItemContainer own = Bot.inventory?.containerMain;
                if (own == null) return false;
                if (HasInputRoom(oven) && HasFeed(oven, own, true)) return true;
                if (FuelNeeded(oven) > FuelIn(oven) && HasFeed(oven, own, false)) return true;
                if (!oven.IsOn() && oven.HasInputItems() && oven.FindBurnable() != null) return true;
                return !own.IsFull() && HasOutput(oven);
            }

            private bool HasFeed(BaseOven oven, ItemContainer own, bool ore)
            {
                for (int i = 0; i < own.itemList.Count; i++)
                    if (IsFeed(oven, own.itemList[i], ore) && IsStorable(own.itemList[i])) return true;
                for (int b = 0; b < _baseBoxes.Count; b++)
                {
                    List<Item> items = _baseBoxes[b].inventory.itemList;
                    for (int i = 0; i < items.Count; i++)
                        if (IsFeed(oven, items[i], ore)) return true;
                }
                return false;
            }

            private static bool IsFeed(BaseOven oven, Item item, bool ore) => ore ? IsOre(oven, item) : oven.IsBurnableItem(item);

            private static bool HasInputRoom(BaseOven oven)
            {
                for (int s = oven._inputSlotIndex; s < oven._inputSlotIndex + oven.inputSlots; s++)
                {
                    Item item = oven.inventory.GetSlot(s);
                    if (item == null || item.amount < item.MaxStackable()) return true;
                }
                return false;
            }

            private static bool HasOutput(BaseOven oven)
            {
                List<Item> items = oven.inventory.itemList;
                for (int i = 0; i < items.Count; i++)
                    if (oven.IsOutputItem(items[i])) return true;
                return false;
            }

            private static float FuelNeeded(BaseOven oven)
            {
                float cookSeconds = 0f;
                List<Item> items = oven.inventory.itemList;
                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (item.position < oven._inputSlotIndex || item.position >= oven._inputSlotIndex + oven.inputSlots) continue;
                    CookableItemInfo cook = item.info.ItemModCookable;
                    if (cook != null) cookSeconds += Mathf.Max(0f, item.cookTimeLeft) + (item.amount - 1) * cook.cookTime;
                }
                return cookSeconds / Mathf.Max(1, oven.smeltSpeed) * oven.cookingTemperature / 200f;
            }

            private static float FuelIn(BaseOven oven)
            {
                float units = 0f;
                List<Item> items = oven.inventory.itemList;
                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (oven.IsBurnableItem(item)) units += (item.amount - 1) * item.info.ItemModBurnable.fuelAmount + Mathf.Max(0f, item.fuel);
                }
                return units;
            }

            private void ServeFurnace(BaseOven oven)
            {
                if (oven.net != null) _servedFurnaces.Add(oven.net.ID.Value);
                ItemContainer own = Bot.inventory?.containerMain;
                if (own == null) return;
                FillBaseBoxes();
                FeedOre(oven, own, true);
                for (int b = 0; b < _baseBoxes.Count; b++) FeedOre(oven, _baseBoxes[b].inventory, false);
                float needed = FuelNeeded(oven), shortfall = needed - FuelIn(oven);
                if (shortfall > 0f) shortfall = FeedFuel(oven, own, true, shortfall);
                for (int b = 0; b < _baseBoxes.Count && shortfall > 0f; b++) shortfall = FeedFuel(oven, _baseBoxes[b].inventory, false, shortfall);
                List<Item> items = oven.inventory.itemList;
                for (int i = items.Count - 1; i >= 0; i--)
                    if (oven.IsOutputItem(items[i])) MoveAmount(items[i], items[i].amount, own);
                if (!oven.IsOn() && oven.HasInputItems() && oven.FindBurnable() != null) oven.StartCooking();
            }

            private void FeedOre(BaseOven oven, ItemContainer from, bool own)
            {
                for (int i = from.itemList.Count - 1; i >= 0; i--)
                {
                    Item item = from.itemList[i];
                    if (!IsOre(oven, item) || own && !IsStorable(item)) continue;
                    MoveAmount(item, item.amount, oven.inventory);
                }
            }

            private float FeedFuel(BaseOven oven, ItemContainer from, bool own, float units)
            {
                for (int i = from.itemList.Count - 1; i >= 0 && units > 0f; i--)
                {
                    Item item = from.itemList[i];
                    if (!oven.IsBurnableItem(item) || own && !IsStorable(item)) continue;
                    float perItem = Mathf.Max(1f, item.info.ItemModBurnable.fuelAmount);
                    units -= MoveAmount(item, Mathf.Min(item.amount, Mathf.CeilToInt(units / perItem)), oven.inventory) * perItem;
                }
                return units;
            }

            private static int MoveAmount(Item item, int count, ItemContainer to)
            {
                int before = item.amount;
                if (count >= before) return item.MoveToContainer(to) ? before : before - item.amount;
                Item part = item.SplitItem(count);
                if (part == null) return 0;
                if (part.MoveToContainer(to)) return count;
                int moved = count - part.amount;
                item.amount += part.amount;
                item.MarkDirty();
                part.Remove();
                return moved;
            }

            #endregion
        }
    }
}
