// Requires: NPCsController

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Facepunch;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Oxide.Core;
using Oxide.Core.Libraries.Covalence;
using Oxide.Core.Plugins;
using Oxide.Plugins.NPCsControllerEx;
using Rust;
using Rust.Ai.Gen2;
using UnityEngine;
#if FERRITE
using Ferrite;
using Ferrite.AI;
using Color = Ferrite.Color;
using Random = Ferrite.Random;
#else
using UnityEngine.AI;
using Color = UnityEngine.Color;
using Random = UnityEngine.Random;
#endif
using Oxide.Plugins.RoamingNPCex;
using static Oxide.Plugins.NPCsController;
using Debug = Oxide.Plugins.NPCsControllerEx.Debug;
using PersonalityBot = Oxide.Plugins.NPCsController.FSM.IAttackState.PersonalityBot;
using DeadCorpse = Oxide.Plugins.NPCsController.BaseCustomNpc.DeadCorpse;

namespace Oxide.Plugins
{
    [Info("Roaming NPCs", "walkinrey & Max39ru", "1.1.2")]
    public class RoamingNPCs : CovalencePlugin
    {
        #region Fields And Properties

        public static RoamingNPCs instance;

        public Configuration config;
        public List<string> visibleAdmins = new();
        public List<string> visibleAdminsStash = new();

        private const string DataFilePath = "RoamingNPCs/bots";
        private const string NicknamesPath = "RoamingNPCs/RandomNicknames";
        private readonly Dictionary<ulong, RoamingNpc> _spawnedBots = new();
        private bool _unloading;
        public IReadOnlyDictionary<ulong, RoamingNpc> SpawnedBots => _spawnedBots;
        private readonly Dictionary<string, Queue<RoamingBotData>> _savedBotData = new();
        private readonly List<ScheduledRespawn> _scheduledRespawns = new();
        private readonly Dictionary<string, string> _presetAliases = new();
        private readonly Dictionary<ulong, List<BaseEntity>> _botStashes = new();
        private readonly Dictionary<BaseEntity, ulong> _stashOwner = new();
        private readonly HashSet<Recycler> _recyclers = new();
        private List<string> _nicknames = new();

        [PluginReference]
        private Plugin DeployableNature, Spawns, WarMode;
        #endregion

        #region Configuration
        public class Configuration
        {
            [JsonProperty(RU ? "Настройка ботов" : "Bots settings", Order = 10)]
            public Dictionary<string, BotSetup> bots = new();

            public BotSetup GetSetup(string nameSetup)
            {
                if (string.IsNullOrEmpty(nameSetup)) return null;
                if (bots.TryGetValue(nameSetup, out BotSetup setup)) return setup;
                return null;
            }

            public static Configuration GetDefault()
            {
                return new()
                {
                    bots = new()
                    {
                        ["bob_resources_farmer"] = new(100000000, 3f, 50f)
                        {
                            Enable = true,
                            Amount = 1,
                            Name = "Bob",
                            UseRandomNamesData = false,
                            allowWounded = true,
                            EnablePeriodicRespawn = false,
                            spawnMode = BotSetup.SpawnMode.RandomPoint,
                            roadSpawnMode = BotSetup.RoadSpawnMode.DefaultRoads,
                            spawnsDatabaseFileName = "",
                            Corpse = DeadCorpse.PlayerCorpse,
                            KeepClothesNPCCorpse = true,
                            Personality = PersonalityBot.Friendly,
                            EnableRandomPersonality = false,
                            CanDropBeltInventory = false,
                            MaxHealth = 100f,
                            deathItemsBlacklist = new List<DeathItemSetup>()
                            {
                                new DeathItemSetup("knife.skinning", 0)
                            },
                            Controller = new()
                            {
                                RadiusFindEntity = 30f,
                                RateDamageWater = 1f,
                                ScaleDamageToNPC = 2f,
                                ScaleDamageToAnimal = 2f,
                                ScaleDamageToPlayers = 0.8f,
                                ScaleDamageFromNPC = 0.2f,
                                ScaleDamageFromAnimal = 0.2f,
                                ScaleDamageFromPlayers = 0.8f
                            },
                            ResearcherState = new SetupResearcher()
                            {
                                MaxPointPathFromMonuments = 5,
                                TimerSuicide = 120f,
                                BlockListPrefabsMonuments = new List<string>()
                                {
                                    "assets/bundled/prefabs/autospawn/monument/lighthouse/lighthouse.prefab"
                                }
                            },
                            Wear = new()
                            {
                                CanLock = true,
                                items = new()
                                {
                                    new("hazmatsuit.lumberjack", 0),
                                }
                            },
                            MinerState = new()
                            {
                                CanMiningWood = true,
                                CanFuelUseFromChainsaw = false,
                                CanMiningOre = true,
                                CanMiningBarrel = false,
                                CanMiningRoadSign = false,
                                CanPickupCollectibleItems = true,
                                CanLootedContainer = false,
                                CanPickupDroppedItems = false,
                                CanLootedCorpse = false,
                                CanButcherCorpse = false,
                                PrefabsCorpseToButcher = new()
                                {
                                    "assets/rust.ai/agents/boar/boar.corpse.prefab",
                                    "polarbear.corpse",
                                    "bear.corpse",
                                    "stag.corpse",
                                    "wolf.corpse",
                                    "crocodile.corpse",
                                    "panther.corpse",
                                    "tiger.corpse",
                                    "chicken.corpse"
                                },
                                BlockListPrefabMining = new()
                                {
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree03.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtreeprefab.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree02.prefab"
                                },
                                LootAmountLimitations = new()
                                {
                                    ["wood"] = 10000,
                                    ["stones"] = 5000,
                                    ["metal.ore"] = 5000,
                                    ["sulfur.ore"] = 5000,
                                }
                            },
                            HunterState = new()
                            {
                                BlockListPrefabHunting = SetupHunting.CreateDefaultBlockList(),
                                CanHunt = false,
                                PriorityMelee = true,
                            },
                            BattleState = new()
                            {
                                _forgetTimer = 60f,
                                _abandonBanDuration = 35f,
                                _duckChance = 50f,
                                _ignoreBotsInVehicles = true,
                                _ignoreRealPlayers = false,
                                _ignorePVEPlayer = false,
                                _ignoreSleepingPlayers = false,
                                _ignoreRNPC = false,
                                _ignoreNPCs = false,
                                _ignoreCouriers = false,
                                _ignoreNpcSpawn = false,
                                _radiusWeaponAttacked = 30f,
                                _radiusMeleeAttacked = 1f,
                            },
                            FullState = new()
                            {
                                Stash = new(true, true, 10, 3600f),
                                Box = new(true, true, 0, 5, 3600f),
                            },

                            ItemsOnSpawn = new List<LootItemSetup>()
                            {
                                new LootItemSetup()
                                {
                                    Item = new ItemSetup("wood", 0),
                                    Amount = 1000
                                }
                            },

                            ItemsMiningOre = new()
                            {
                                Items = new()
                                {
                                    new(false, new("jackhammer", 0)),
                                    new(false, new("lumberjack.pickaxe", 0)),
                                    new(false, new("diverpickaxe", 0)),
                                    new(true, new("pickaxe", 0)),
                                    new(false, new("stone.pickaxe", 0)),
                                    new(false, new("rock", 0)),
                                },
                            },
                            ItemsMiningTree = new()
                            {
                                Items = new()
                                {
                                    new(false, new("chainsaw", 0)),
                                    new(false, new("lumberjack.hatchet", 0)),
                                    new(false, new("frontier_hatchet", 0)),
                                    new(true, new("hatchet", 0)),
                                    new(false, new("stonehatchet", 0)),
                                    new(false, new("rock", 0)),
                                }

                            },
                            ItemsWeapon = new()
                            {
                                CanUseAmmo = false,
                                AmountAmmo = 128,
                                Items = new()
                                {
                                    new(true, new("bow.hunting", 0)),
                                    new(false, new("1965232394", 0)),
                                    new(false, new("salvaged.cleaver", 0)),
                                }

                            },
                            ItemsMedical = new()
                            {
                                Items = new()
                                {
                                    new(true, 5, new("syringe.medical", 0)),
                                    new(false, 1, new("bandage", 0)),
                                }

                            },
                            ItemsButcher = new()
                            {
                                Items = new()
                                {
                                    new(false, new("knife.skinning", 0)),
                                }

                            },

                            Phrases = new()
                            {
                                Enabled = true,
                                MinerPhrases = new()
                                {
                                    PhrasesPickupCollectable = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesPickupItem = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesLooting = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesBreaking = new(30f,
                                        "uinston2/miner/breaking/1"
                                    ),
                                    PhrasesMiningOre = new(30f,
                                        "uinston2/miner/mining_ore/1"
                                    ),
                                    PhrasesMiningTree = new(30f,
                                        "uinston2/miner/mining_tree/1"
                                    ),
                                    PhrasesLootingCorpse = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesButcherCorpse = new(30f,
                                        "uinston2/miner/butcher_corpse/1"
                                    ),
                                },
                                HunterPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/hunter/start_attack/1",
                                        "uinston2/hunter/start_attack/2"
                                    ),
                                },
                                AttackerPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/attacker/start_attack/1"
                                    ),
                                    PhrasesRunAway = new(30f,
                                        "uinston2/attacker/run_away/1",
                                        "uinston2/attacker/run_away/2",
                                        "uinston2/attacker/run_away/3"
                                    ),
                                    PhrasesNotVisibleTarget = new(30f,
                                        "uinston2/attacker/not_visible/1",
                                        "uinston2/attacker/not_visible/2",
                                        "uinston2/attacker/not_visible/3"
                                    ),
                                },
                                ResearcherPhrases = new()
                                {
                                    PhrasesBeforeMove = new(30f,
                                        "uinston2/researcher/before_move/1"
                                    ),
                                    PhrasesAfterMove = new(30f,
                                        "uinston2/researcher/after_move/1"
                                    ),
                                },
                                FullState = new(30f,
                                    "uinston2/full_state/1",
                                    "uinston2/full_state/2"
                                ),
                                MedicalState = new(30f,
                                    "uinston2/medical_state/1",
                                    "uinston2/medical_state/2",
                                    "uinston2/medical_state/3"
                                ),
                            }
                        },
                        ["john_looter"] = new(0, 3f, 50f)
                        {
                            Enable = true,
                            Amount = 1,
                            Name = "John",
                            UseRandomNamesData = false,
                            allowWounded = true,
                            EnablePeriodicRespawn = false,
                            spawnMode = BotSetup.SpawnMode.RandomPoint,
                            roadSpawnMode = BotSetup.RoadSpawnMode.DefaultRoads,
                            spawnsDatabaseFileName = "",
                            Corpse = DeadCorpse.PlayerCorpse,
                            KeepClothesNPCCorpse = true,
                            Personality = PersonalityBot.Defensive,
                            EnableRandomPersonality = false,
                            CanDropBeltInventory = false,
                            deathItemsBlacklist = new List<DeathItemSetup>()
                            {
                                new DeathItemSetup("rifle.ak.diver", 0),
                                new DeathItemSetup("knife.skinning", 0)
                            },
                            MaxHealth = 120f,
                            Controller = new()
                            {
                                RadiusFindEntity = 30f,
                                RateDamageWater = 1f,
                                ScaleDamageToNPC = 2f,
                                ScaleDamageToAnimal = 2f,
                                ScaleDamageToPlayers = 0.8f,
                                ScaleDamageFromNPC = 0.2f,
                                ScaleDamageFromAnimal = 0.2f,
                                ScaleDamageFromPlayers = 0.8f
                            },
                            ResearcherState = new SetupResearcher()
                            {
                                MaxPointPathFromMonuments = 5,
                                TimerSuicide = 120f,
                                BlockListPrefabsMonuments = new List<string>()
                                {
                                    "assets/bundled/prefabs/autospawn/monument/lighthouse/lighthouse.prefab"
                                }
                            },
                            Wear = new()
                            {
                                CanLock = true,
                                items = new()
                                {
                                    new("hazmatsuit.nomadsuit", 0),
                                }
                            },
                            MinerState = new()
                            {
                                CanMiningWood = false,
                                CanFuelUseFromChainsaw = false,
                                CanMiningOre = false,
                                CanMiningBarrel = true,
                                CanMiningRoadSign = true,
                                CanPickupCollectibleItems = true,
                                CanLootedContainer = true,
                                CanPickupDroppedItems = true,
                                CanLootedCorpse = true,
                                CanButcherCorpse = false,
                                PrefabsCorpseToButcher = new()
                                {
                                    "assets/rust.ai/agents/boar/boar.corpse.prefab",
                                    "polarbear.corpse",
                                    "bear.corpse",
                                    "stag.corpse",
                                    "wolf.corpse",
                                    "crocodile.corpse",
                                    "panther.corpse",
                                    "tiger.corpse",
                                    "chicken.corpse"
                                },
                                BlockListPrefabMining = new()
                                {
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree03.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtreeprefab.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree02.prefab"
                                },
                                LootAmountLimitations = new()
                                {
                                    ["wood"] = 10000,
                                    ["stones"] = 5000,
                                    ["metal.ore"] = 5000,
                                    ["sulfur.ore"] = 5000,
                                }
                            },
                            HunterState = new()
                            {
                                BlockListPrefabHunting = SetupHunting.CreateDefaultBlockList(),
                                CanHunt = false,
                                PriorityMelee = true,
                            },
                            BattleState = new()
                            {
                                _forgetTimer = 60f,
                                _abandonBanDuration = 35f,
                                _duckChance = 50f,
                                _ignoreBotsInVehicles = true,
                                _ignoreRealPlayers = false,
                                _ignorePVEPlayer = false,
                                _ignoreSleepingPlayers = false,
                                _ignoreRNPC = false,
                                _ignoreNPCs = false,
                                _ignoreCouriers = false,
                                _ignoreNpcSpawn = false,
                                _radiusWeaponAttacked = 30f,
                                _radiusMeleeAttacked = 1f,
                            },
                            FullState = new()
                            {
                                Stash = new(true, true, 10, 3600f),
                                Box = new(true, true, 0, 5, 3600f),
                                DiscardAtLimit = false,
                            },

                            ItemsOnSpawn = new List<LootItemSetup>()
                            {
                                new LootItemSetup()
                                {
                                    Item = new ItemSetup("wood", 0),
                                    Amount = 1000
                                }
                            },

                            ItemsMiningOre = new()
                            {
                                Items = new()
                                {
                                    new(false, new("jackhammer", 0)),
                                    new(false, new("lumberjack.pickaxe", 0)),
                                    new(false, new("diverpickaxe", 0)),
                                    new(true, new("pickaxe", 0)),
                                    new(false, new("stone.pickaxe", 0)),
                                    new(false, new("rock", 0)),
                                },
                            },
                            ItemsMiningTree = new()
                            {
                                Items = new()
                                {
                                    new(false, new("chainsaw", 0)),
                                    new(false, new("lumberjack.hatchet", 0)),
                                    new(false, new("frontier_hatchet", 0)),
                                    new(true, new("hatchet", 0)),
                                    new(false, new("stonehatchet", 0)),
                                    new(false, new("rock", 0)),
                                }

                            },
                            ItemsWeapon = new()
                            {
                                CanUseAmmo = true,
                                AmountAmmo = 300,
                                Items = new()
                                {
                                    new(true, new("rifle.ak.diver", 0)),
                                    new(true, new("bow.hunting", 0)),
                                    new(false, new("1965232394", 0)),
                                    new(false, new("salvaged.cleaver", 0)),
                                }

                            },
                            ItemsMedical = new()
                            {
                                Items = new()
                                {
                                    new(true, 5, new("syringe.medical", 0)),
                                    new(false, 1, new("bandage", 0)),
                                }

                            },
                            ItemsButcher = new()
                            {
                                Items = new()
                                {
                                    new(false, new("knife.skinning", 0)),
                                }

                            },

                            Phrases = new()
                            {
                                Enabled = true,
                                MinerPhrases = new()
                                {
                                    PhrasesPickupCollectable = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesPickupItem = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesLooting = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesBreaking = new(30f,
                                        "uinston2/miner/breaking/1"
                                    ),
                                    PhrasesMiningOre = new(30f,
                                        "uinston2/miner/mining_ore/1"
                                    ),
                                    PhrasesMiningTree = new(30f,
                                        "uinston2/miner/mining_tree/1"
                                    ),
                                    PhrasesLootingCorpse = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesButcherCorpse = new(30f,
                                        "uinston2/miner/butcher_corpse/1"
                                    ),
                                },
                                HunterPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/hunter/start_attack/1",
                                        "uinston2/hunter/start_attack/2"
                                    ),
                                },
                                AttackerPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/attacker/start_attack/1"
                                    ),
                                    PhrasesRunAway = new(30f,
                                        "uinston2/attacker/run_away/1",
                                        "uinston2/attacker/run_away/2",
                                        "uinston2/attacker/run_away/3"
                                    ),
                                    PhrasesNotVisibleTarget = new(30f,
                                        "uinston2/attacker/not_visible/1",
                                        "uinston2/attacker/not_visible/2",
                                        "uinston2/attacker/not_visible/3"
                                    ),
                                },
                                ResearcherPhrases = new()
                                {
                                    PhrasesBeforeMove = new(30f,
                                        "uinston2/researcher/before_move/1"
                                    ),
                                    PhrasesAfterMove = new(30f,
                                        "uinston2/researcher/after_move/1"
                                    ),
                                },
                                FullState = new(30f,
                                    "uinston2/full_state/1",
                                    "uinston2/full_state/2"
                                ),
                                MedicalState = new(30f,
                                    "uinston2/medical_state/1",
                                    "uinston2/medical_state/2",
                                    "uinston2/medical_state/3"
                                ),
                            }
                        },
                        ["alfred_hunter"] = new(0, 3f, 50f)
                        {
                            Enable = true,
                            Amount = 1,
                            Name = "Alfred",
                            UseRandomNamesData = false,
                            allowWounded = true,
                            EnablePeriodicRespawn = false,
                            spawnMode = BotSetup.SpawnMode.RandomPoint,
                            roadSpawnMode = BotSetup.RoadSpawnMode.DefaultRoads,
                            spawnsDatabaseFileName = "",
                            Corpse = DeadCorpse.PlayerCorpse,
                            KeepClothesNPCCorpse = true,
                            Personality = PersonalityBot.Defensive,
                            EnableRandomPersonality = false,
                            CanDropBeltInventory = false,
                            deathItemsBlacklist = new List<DeathItemSetup>()
                            {
                                new DeathItemSetup("rifle.semiauto", 0),
                                new DeathItemSetup("knife.skinning", 0)
                            },
                            MaxHealth = 100f,
                            Controller = new()
                            {
                                RadiusFindEntity = 30f,
                                RateDamageWater = 1f,
                                ScaleDamageToNPC = 2f,
                                ScaleDamageToAnimal = 2f,
                                ScaleDamageToPlayers = 0.8f,
                                ScaleDamageFromNPC = 0.2f,
                                ScaleDamageFromAnimal = 0.2f,
                                ScaleDamageFromPlayers = 0.8f
                            },
                            ResearcherState = new SetupResearcher()
                            {
                                MaxPointPathFromMonuments = 5,
                                TimerSuicide = 120f,
                                BlockListPrefabsMonuments = new List<string>()
                                {
                                    "assets/bundled/prefabs/autospawn/monument/lighthouse/lighthouse.prefab"
                                }
                            },
                            Wear = new()
                            {
                                CanLock = true,
                                items = new()
                                {
                                    new("hazmatsuit.frontier", 0),
                                }
                            },
                            MinerState = new()
                            {
                                CanMiningWood = false,
                                CanFuelUseFromChainsaw = false,
                                CanMiningOre = false,
                                CanMiningBarrel = false,
                                CanMiningRoadSign = false,
                                CanPickupCollectibleItems = false,
                                CanLootedContainer = false,
                                CanPickupDroppedItems = true,
                                CanLootedCorpse = false,
                                CanButcherCorpse = true,
                                PrefabsCorpseToButcher = new()
                                {
                                    "assets/rust.ai/agents/boar/boar.corpse.prefab",
                                    "polarbear.corpse",
                                    "bear.corpse",
                                    "stag.corpse",
                                    "wolf.corpse",
                                    "crocodile.corpse",
                                    "panther.corpse",
                                    "tiger.corpse",
                                    "chicken.corpse"
                                },
                                BlockListPrefabMining = new()
                                {
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree03.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtreeprefab.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree02.prefab"
                                },
                                LootAmountLimitations = new()
                                {
                                    ["wood"] = 10000,
                                    ["stones"] = 5000,
                                    ["metal.ore"] = 5000,
                                    ["sulfur.ore"] = 5000,
                                }
                            },
                            HunterState = new()
                            {
                                BlockListPrefabHunting = SetupHunting.CreateDefaultBlockList(),
                                CanHunt = true,
                                PriorityMelee = false,
                            },
                            BattleState = new()
                            {
                                _forgetTimer = 60f,
                                _abandonBanDuration = 35f,
                                _duckChance = 50f,
                                _ignoreBotsInVehicles = true,
                                _ignoreRealPlayers = false,
                                _ignorePVEPlayer = false,
                                _ignoreSleepingPlayers = false,
                                _ignoreRNPC = false,
                                _ignoreNPCs = false,
                                _ignoreCouriers = false,
                                _ignoreNpcSpawn = false,
                                _radiusWeaponAttacked = 30f,
                                _radiusMeleeAttacked = 1f,
                            },
                            FullState = new()
                            {
                                Stash = new(true, true, 10, 3600f),
                                Box = new(true, true, 0, 5, 3600f),
                                DiscardAtLimit = false,
                            },

                            ItemsOnSpawn = new List<LootItemSetup>()
                            {
                                new LootItemSetup()
                                {
                                    Item = new ItemSetup("wood", 0),
                                    Amount = 1000
                                }
                            },

                            ItemsMiningOre = new()
                            {
                                Items = new()
                                {
                                    new(false, new("jackhammer", 0)),
                                    new(false, new("lumberjack.pickaxe", 0)),
                                    new(false, new("diverpickaxe", 0)),
                                    new(true, new("pickaxe", 0)),
                                    new(false, new("stone.pickaxe", 0)),
                                    new(false, new("rock", 0)),
                                },
                            },
                            ItemsMiningTree = new()
                            {
                                Items = new()
                                {
                                    new(false, new("chainsaw", 0)),
                                    new(false, new("lumberjack.hatchet", 0)),
                                    new(false, new("frontier_hatchet", 0)),
                                    new(true, new("hatchet", 0)),
                                    new(false, new("stonehatchet", 0)),
                                    new(false, new("rock", 0)),
                                }

                            },
                            ItemsWeapon = new()
                            {
                                CanUseAmmo = false,
                                AmountAmmo = 300,
                                Items = new()
                                {
                                    new(true, new("rifle.semiauto", 0)),
                                    new(false, new("bow.hunting", 0)),
                                    new(false, new("1965232394", 0)),
                                    new(false, new("salvaged.cleaver", 0)),
                                }

                            },
                            ItemsMedical = new()
                            {
                                Items = new()
                                {
                                    new(true, 5, new("syringe.medical", 0)),
                                    new(false, 1, new("bandage", 0)),
                                }

                            },
                            ItemsButcher = new()
                            {
                                Items = new()
                                {
                                    new(false, new("knife.skinning", 0)),
                                }

                            },

                            Phrases = new()
                            {
                                Enabled = true,
                                MinerPhrases = new()
                                {
                                    PhrasesPickupCollectable = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesPickupItem = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesLooting = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesBreaking = new(30f,
                                        "uinston2/miner/breaking/1"
                                    ),
                                    PhrasesMiningOre = new(30f,
                                        "uinston2/miner/mining_ore/1"
                                    ),
                                    PhrasesMiningTree = new(30f,
                                        "uinston2/miner/mining_tree/1"
                                    ),
                                    PhrasesLootingCorpse = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesButcherCorpse = new(30f,
                                        "uinston2/miner/butcher_corpse/1"
                                    ),
                                },
                                HunterPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/hunter/start_attack/1",
                                        "uinston2/hunter/start_attack/2"
                                    ),
                                },
                                AttackerPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/attacker/start_attack/1"
                                    ),
                                    PhrasesRunAway = new(30f,
                                        "uinston2/attacker/run_away/1",
                                        "uinston2/attacker/run_away/2",
                                        "uinston2/attacker/run_away/3"
                                    ),
                                    PhrasesNotVisibleTarget = new(30f,
                                        "uinston2/attacker/not_visible/1",
                                        "uinston2/attacker/not_visible/2",
                                        "uinston2/attacker/not_visible/3"
                                    ),
                                },
                                ResearcherPhrases = new()
                                {
                                    PhrasesBeforeMove = new(30f,
                                        "uinston2/researcher/before_move/1"
                                    ),
                                    PhrasesAfterMove = new(30f,
                                        "uinston2/researcher/after_move/1"
                                    ),
                                },
                                FullState = new(30f,
                                    "uinston2/full_state/1",
                                    "uinston2/full_state/2"
                                ),
                                MedicalState = new(30f,
                                    "uinston2/medical_state/1",
                                    "uinston2/medical_state/2",
                                    "uinston2/medical_state/3"
                                ),
                            }
                        },
                        ["austin_fighter"] = new(0, 3f, 50f)
                        {
                            Enable = true,
                            Amount = 1,
                            Name = "Austin",
                            UseRandomNamesData = false,
                            allowWounded = true,
                            EnablePeriodicRespawn = false,
                            spawnMode = BotSetup.SpawnMode.RandomPoint,
                            roadSpawnMode = BotSetup.RoadSpawnMode.DefaultRoads,
                            spawnsDatabaseFileName = "",
                            Corpse = DeadCorpse.PlayerCorpse,
                            KeepClothesNPCCorpse = true,
                            Personality = PersonalityBot.Aggressive,
                            EnableRandomPersonality = false,
                            CanDropBeltInventory = false,
                            deathItemsBlacklist = new List<DeathItemSetup>()
                            {
                                new DeathItemSetup("rifle.lr300", 0),
                                new DeathItemSetup("krieg.chainsword", 0),
                                new DeathItemSetup("knife.skinning", 0)
                            },
                            MaxHealth = 120f,
                            Controller = new()
                            {
                                RadiusFindEntity = 30f,
                                RateDamageWater = 0f,
                                ScaleDamageToNPC = 2f,
                                ScaleDamageToAnimal = 2f,
                                ScaleDamageToPlayers = 0.8f,
                                ScaleDamageFromNPC = 0.2f,
                                ScaleDamageFromAnimal = 0.2f,
                                ScaleDamageFromPlayers = 0.8f
                            },
                            ResearcherState = new SetupResearcher()
                            {
                                MaxPointPathFromMonuments = 5,
                                TimerSuicide = 120f,
                                BlockListPrefabsMonuments = new List<string>()
                                {
                                    "assets/bundled/prefabs/autospawn/monument/lighthouse/lighthouse.prefab"
                                }
                            },
                            Wear = new()
                            {
                                CanLock = true,
                                items = new()
                                {
                                    new("hazmat.krieg", 0),
                                }
                            },
                            MinerState = new()
                            {
                                CanMiningWood = false,
                                CanFuelUseFromChainsaw = false,
                                CanMiningOre = false,
                                CanMiningBarrel = true,
                                CanMiningRoadSign = false,
                                CanPickupCollectibleItems = false,
                                CanLootedContainer = true,
                                CanPickupDroppedItems = true,
                                CanLootedCorpse = true,
                                CanButcherCorpse = false,
                                PrefabsCorpseToButcher = new()
                                {
                                    "assets/rust.ai/agents/boar/boar.corpse.prefab",
                                    "polarbear.corpse",
                                    "bear.corpse",
                                    "stag.corpse",
                                    "wolf.corpse",
                                    "crocodile.corpse",
                                    "panther.corpse",
                                    "tiger.corpse",
                                    "chicken.corpse"
                                },
                                BlockListPrefabMining = new()
                                {
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree03.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtreeprefab.prefab",
                                    "assets/bundled/prefabs/autospawn/resource/vine_swinging/vineswingingtree02.prefab"
                                },
                                LootAmountLimitations = new()
                                {
                                    ["wood"] = 10000,
                                    ["stones"] = 5000,
                                    ["metal.ore"] = 5000,
                                    ["sulfur.ore"] = 5000,
                                }
                            },
                            HunterState = new()
                            {
                                BlockListPrefabHunting = SetupHunting.CreateDefaultBlockList(),
                                CanHunt = false,
                                PriorityMelee = false,
                            },
                            BattleState = new()
                            {
                                _forgetTimer = 60f,
                                _abandonBanDuration = 35f,
                                _duckChance = 50f,
                                _ignoreBotsInVehicles = true,
                                _ignoreRealPlayers = false,
                                _ignorePVEPlayer = false,
                                _ignoreSleepingPlayers = false,
                                _ignoreRNPC = false,
                                _ignoreNPCs = false,
                                _ignoreCouriers = false,
                                _ignoreNpcSpawn = false,
                                _radiusWeaponAttacked = 30f,
                                _radiusMeleeAttacked = 1f,
                            },
                            FullState = new()
                            {
                                Stash = new(true, true, 10, 3600f),
                                Box = new(true, true, 0, 5, 3600f),
                            },

                            ItemsOnSpawn = new List<LootItemSetup>()
                            {
                                new LootItemSetup()
                                {
                                    Item = new ItemSetup("wood", 0),
                                    Amount = 1000
                                }
                            },

                            ItemsMiningOre = new()
                            {
                                Items = new()
                                {
                                    new(false, new("jackhammer", 0)),
                                    new(false, new("lumberjack.pickaxe", 0)),
                                    new(false, new("diverpickaxe", 0)),
                                    new(true, new("pickaxe", 0)),
                                    new(false, new("stone.pickaxe", 0)),
                                    new(false, new("rock", 0)),
                                },
                            },
                            ItemsMiningTree = new()
                            {
                                Items = new()
                                {
                                    new(false, new("chainsaw", 0)),
                                    new(false, new("lumberjack.hatchet", 0)),
                                    new(false, new("frontier_hatchet", 0)),
                                    new(true, new("hatchet", 0)),
                                    new(false, new("stonehatchet", 0)),
                                    new(false, new("rock", 0)),
                                }

                            },
                            ItemsWeapon = new()
                            {
                                CanUseAmmo = false,
                                AmountAmmo = 300,
                                Items = new()
                                {
                                    new(true, new("rifle.lr300", 0)),
                                    new(false, new("krieg.chainsword", 0)),
                                }

                            },
                            ItemsMedical = new()
                            {
                                Items = new()
                                {
                                    new(true, 5, new("syringe.medical", 0)),
                                }
                            },
                            ItemsButcher = new()
                            {
                                Items = new()
                                {
                                    new(false, new("knife.skinning", 0)),
                                }

                            },

                            Phrases = new()
                            {
                                Enabled = true,
                                MinerPhrases = new()
                                {
                                    PhrasesPickupCollectable = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesPickupItem = new(30f,
                                        "uinston2/miner/pickup_collectable/1"
                                    ),
                                    PhrasesLooting = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesBreaking = new(30f,
                                        "uinston2/miner/breaking/1"
                                    ),
                                    PhrasesMiningOre = new(30f,
                                        "uinston2/miner/mining_ore/1"
                                    ),
                                    PhrasesMiningTree = new(30f,
                                        "uinston2/miner/mining_tree/1"
                                    ),
                                    PhrasesLootingCorpse = new(30f,
                                        "uinston2/miner/looting/1"
                                    ),
                                    PhrasesButcherCorpse = new(30f,
                                        "uinston2/miner/butcher_corpse/1"
                                    ),
                                },
                                HunterPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/hunter/start_attack/1",
                                        "uinston2/hunter/start_attack/2"
                                    ),
                                },
                                AttackerPhrases = new()
                                {
                                    PhrasesStartAttack = new(30f,
                                        "uinston2/attacker/start_attack/1"
                                    ),
                                    PhrasesRunAway = new(30f,
                                        "uinston2/attacker/run_away/1",
                                        "uinston2/attacker/run_away/2",
                                        "uinston2/attacker/run_away/3"
                                    ),
                                    PhrasesNotVisibleTarget = new(30f,
                                        "uinston2/attacker/not_visible/1",
                                        "uinston2/attacker/not_visible/2",
                                        "uinston2/attacker/not_visible/3"
                                    ),
                                },
                                ResearcherPhrases = new()
                                {
                                    PhrasesBeforeMove = new(30f,
                                        "uinston2/researcher/before_move/1"
                                    ),
                                    PhrasesAfterMove = new(30f,
                                        "uinston2/researcher/after_move/1"
                                    ),
                                },
                                FullState = new(30f,
                                    "uinston2/full_state/1",
                                    "uinston2/full_state/2"
                                ),
                                MedicalState = new(30f,
                                    "uinston2/medical_state/1",
                                    "uinston2/medical_state/2",
                                    "uinston2/medical_state/3"
                                ),
                            }
                        },
                    }
                };
            }
        }
        public class BotSetup : IConfigNPC
        {
            [JsonProperty(RU ? "Активировать бота?" : "Enable bot?")]
            public bool Enable = true;

            [JsonProperty(RU ? "Какое количество этих ботов может быть заспавнено?" : "How many of these bots can be spawned?")]
            public int Amount = 1;

            [JsonProperty(RU ? "Внешность бота (работает если кол-во ботов 1, используйте id в диапазоне указанного количества знаков для генератора ID или оставьте 0, для случайной внешности)" : "Bot appearance (used if bot's amount - 1, use the id in the range of the specified number of digits for the bot ID generator or leave 0 for random appearance)")]
            public ulong id = 0;

            [JsonProperty(RU ? "Имя бота (оставьте пустым для случайного выбора)" : "Bot name (leave empty for random)")]
            public string Name = "Dennis";

            [JsonProperty(RU ? "Использовать свои рандомные имена из дата файла? (/data/RoamingNPCs/RandomNicknames, или рандомные имена из Rust будут использованы)" : "Use random names from data file? (/data/RoamingNPCs/RandomNicknames, or Rust's random names will be used)")]
            public bool UseRandomNamesData = false;

            [JsonProperty(RU ? "Разрешить нахождение в состоянии ранения?" : "Allow wounded state?")]
            public bool allowWounded = true;

            [JsonProperty(RU ? "Таймер возрождения (мин. 3 сек)" : "Respawn timer (min 3 seconds)")]
            public float timerRespawn = 3f;

            [JsonProperty(RU ? "Включить периодическую реинициализацию бота? (может улучшить производительность)" : "Enable periodic bot reinitialization? (can improve performance)")]
            public bool EnablePeriodicRespawn = false;

            [JsonProperty(RU ? "Какой режим возрождения использовать - Случайная точка/Точка у дороги/Игровая точка спавна/База точек SpawnsDatabase (RandomPoint/RoadPoint/SpawnPoint/SpawnsDatabase)" : "What respawn mode to use (RandomPoint/RoadPoint/SpawnPoint/SpawnsDatabase)")]
            public SpawnMode spawnMode = SpawnMode.RandomPoint;

            [JsonProperty(RU ? "Какие дороги использовать для спавна - Любые/Главные/Боковые/Тропы/Рельсы (DefaultRoads/MainRoads/SideRoads/TrailRoads/Rails)" : "What roads use to spawn (DefaultRoads/MainRoads/SideRoads/TrailRoads/Rails)")]
            public RoadSpawnMode roadSpawnMode = RoadSpawnMode.DefaultRoads;

            [JsonProperty(RU ? "Название файла с точками спавна (для респавна через SpawnsDatabase)" : "Spawn points filename (for SpawnsDatabase respawn mode)")]
            public string spawnsDatabaseFileName = "";

            [JsonProperty(RU ? "Максимальное здоровье" : "Maximum health")]
            public float MaxHealth = 150f;

            [JsonProperty(RU ? "Что появляется на месте смерти - Труп игрока/Труп NPC/Рюкзак (PlayerCorpse/NpcCorpse/Backpack)" : "What spawns on death (PlayerCorpse/NpcCorpse/Backpack)")]
            public DeadCorpse Corpse = new();

            [JsonProperty(RU ? "Оставлять одежду при смерти на NpcCorpse?" : "Keep clothes on NpcCorpse?")]
            public bool KeepClothesNPCCorpse = true;

            [JsonProperty(RU ? "Процент уничтожения предметов при смерти, если выбран Backpack. (0 - 100%)" : "How many items will be destroyed when Backpack is selected (0 - 100%)")]
            public float destroyPercent = 0f;

            [JsonProperty(RU ? "Список предметов которые не будут выпадать при смерти" : "List of items that won't drop on death")]
            public List<DeathItemSetup> deathItemsBlacklist = new List<DeathItemSetup>();

            [JsonProperty(RU ? "Характер бота - Агрессивный/Мирный/Оборонительный (Aggressive/Friendly/Defensive)" : "Bot behaviour (Aggressive/Friendly/Defensive)")]
            public PersonalityBot Personality = PersonalityBot.Friendly;

            [JsonProperty(RU ? "Включить рандомный характер бота?" : "Enable random bot behaviour?")]
            public bool EnableRandomPersonality = false;

            [JsonProperty(RU ? "Настройка контроллера" : "Controller setup")]
            public ControllerSetup Controller = new();

            [JsonProperty(RU ? "Предметы одежды (при возрождении)" : "Wear items (on respawn)")]
            public WearSetup Wear = new();

            [JsonProperty(RU ? "Разрешить скидывать предметы на поясе при смерти?" : "Allow dropping items on belt when dead?")]
            public bool CanDropBeltInventory = false;

            [JsonProperty(RU ? "Ночью вне боя держать в руках зажжённый факел или фонарь из инвентаря?" : "Hold a lit torch or flashlight from the inventory at night out of combat?")]
            public bool NightTorch = false;

            [JsonProperty(RU ? "Ночью вне боя ходить с оружием из инвентаря, на котором стоит фонарик (свет включён)?" : "Carry a weapon with a flashlight attachment from the inventory at night out of combat (light on)?")]
            public bool NightFlashlightWeapon = false;

            [JsonProperty(RU ? "Настройка сбора ресурсов" : "Resource collection")]
            public SetupMining MinerState = new();

            [JsonProperty(RU ? "Настройка боя с НПС и игроками" : "Fights with NPCs and players")]
            public SetupBattle BattleState = new();

            [JsonProperty(RU ? "Настройка охоты на животных" : "Animal hunting")]
            public SetupHunting HunterState = new();

            [JsonProperty(RU ? "Настройка переполнение инвентаря" : "Inventory overflow")]
            public SetupFullInventory FullState = new();

            [JsonProperty(RU ? "Настройка переработки добычи на переработчиках карты" : "Recycling loot at map recyclers")]
            public SetupRecycling RecyclerState = new();

            [JsonProperty(RU ? "Настройка посещения рт" : "Monuments visit setup")]
            public SetupResearcher ResearcherState = new();

            [JsonProperty(RU ? "Лут при спавне" : "Loot on spawn")]
            public List<LootItemSetup> ItemsOnSpawn = new();

            [JsonProperty(RU ? "Предметы для добычи руды" : "Items for ore mining")]
            public ItemsList<ItemBot> ItemsMiningOre = new();

            [JsonProperty(RU ? "Предметы для добычи дерева" : "Items for tree gathering")]
            public ItemsList<ItemBot> ItemsMiningTree = new();

            [JsonProperty(RU ? "Предметы для боя" : "Items for fights")]
            public ListWeapons ItemsWeapon = new();

            [JsonProperty(RU ? "Предметы для разделки животных" : "Items for harvesting animals")]
            public ItemsList<ItemBot> ItemsButcher = new();

            [JsonProperty(RU ? "Предметы для лечения" : "Items for healing")]
            public ItemsList<AmountItemBot> ItemsMedical = new();

            [JsonProperty(RU ? "Настройка голосовых фраз при различных действиях (вы можете скачать дефолтные фразы со страницы плагина)" : "Voice phrases for different actions (you can download default voice phraes from plugin page)")]
            public SetupPhrase Phrases = new();

            [JsonIgnore] public List<ItemBot> itemsGiveBot = new();
            [JsonIgnore] public bool IsInitialized { get; private set; }

            public BotSetup()
            {
            }

            public BotSetup(ulong id, float timerRespawn, float destroyPercent = 0)
            {
                this.id = id;
                this.timerRespawn = timerRespawn;
                this.destroyPercent = destroyPercent;
            }

            public void Init(string presetName = null)
            {
                string label = string.IsNullOrEmpty(presetName) ? "(equipment source)" : presetName;
                Wear ??= new();
                Wear.items ??= new();
                ItemsOnSpawn ??= new();
                deathItemsBlacklist ??= new();
                ItemsMiningOre ??= new();
                ItemsMiningTree ??= new();
                ItemsWeapon ??= new();
                ItemsButcher ??= new();
                ItemsMedical ??= new();
                ItemsMiningOre.Items ??= new();
                ItemsMiningTree.Items ??= new();
                ItemsWeapon.Items ??= new();
                ItemsButcher.Items ??= new();
                ItemsMedical.Items ??= new();
                FullState ??= new();
                RecyclerState ??= new();
                RecyclerState.Exclude ??= new();
                ResearcherState ??= new();

                itemsGiveBot.Clear();
                ResetItemCaches();
                WarnUnknownItems(label);
                FullState.Init();
                ResearcherState.ResetCache();
                ItemsWeapon.Init(label);
                FillGiveItems(itemsGiveBot);
                IsInitialized = true;
            }
            public void FillGiveItems(List<ItemBot> list, bool ordered = false)
            {
                ItemsMiningOre?.SetGiveItemsToList(list, ordered);
                ItemsMiningTree?.SetGiveItemsToList(list, ordered);
                ItemsWeapon?.SetGiveItemsToList(list, ordered);
                ItemsButcher?.SetGiveItemsToList(list, ordered);
                ItemsMedical?.SetGiveItemsToList(list, ordered);
            }
            private List<ItemBot> GiveItemsForBot()
            {
                if (!ItemsMiningOre.EnableRandomOrder && !ItemsMiningTree.EnableRandomOrder && !ItemsWeapon.EnableRandomOrder
                    && !ItemsButcher.EnableRandomOrder && !ItemsMedical.EnableRandomOrder) return itemsGiveBot;
                var list = new List<ItemBot>();
                FillGiveItems(list);
                return list;
            }
            private void ResetItemCaches()
            {
                ResetCaches(ItemsMiningOre.Items);
                ResetCaches(ItemsMiningTree.Items);
                ResetCaches(ItemsWeapon.Items);
                ResetCaches(ItemsButcher.Items);
                ResetCaches(ItemsMedical.Items);
                for (int i = 0; i < Wear.items.Count; i++)
                {
                    ItemSetup x = Wear.items[i];
                    x.ResetCache();
                    Wear.items[i] = x;
                }
                for (int i = 0; i < ItemsOnSpawn.Count; i++)
                {
                    LootItemSetup loot = ItemsOnSpawn[i];
                    loot.Item.ResetCache();
                    ItemsOnSpawn[i] = loot;
                }
                for (int i = 0; i < deathItemsBlacklist.Count; i++)
                {
                    DeathItemSetup x = deathItemsBlacklist[i];
                    x.ResetCache();
                    deathItemsBlacklist[i] = x;
                }
            }
            private static void ResetCaches<T>(List<T> items) where T : ItemBot
            {
                for (int i = 0; i < items.Count; i++) items[i]?.ResetCache();
            }
            private void WarnUnknownItems(string label)
            {
                for (int i = 0; i < Wear.items.Count; i++)
                {
                    ItemSetup x = Wear.items[i];
                    WarnUnknown(label, "wear", i, x.shortNameOrId, x.GetItemDefinition());
                    WarnUnknownAttachments(label, "wear", x);
                    Wear.items[i] = x;
                }
                for (int i = 0; i < ItemsOnSpawn.Count; i++)
                {
                    LootItemSetup loot = ItemsOnSpawn[i];
                    WarnUnknown(label, "loot on spawn", i, loot.Item.shortNameOrId, loot.Item.GetItemDefinition());
                    WarnUnknownAttachments(label, "loot on spawn", loot.Item);
                    ItemsOnSpawn[i] = loot;
                }
                for (int i = 0; i < deathItemsBlacklist.Count; i++)
                {
                    DeathItemSetup x = deathItemsBlacklist[i];
                    WarnUnknown(label, "death blacklist", i, x.shortNameOrId, x.GetItemDefinition());
                    deathItemsBlacklist[i] = x;
                }
                WarnUnknownItems(label, "ore mining", ItemsMiningOre.Items);
                WarnUnknownItems(label, "tree gathering", ItemsMiningTree.Items);
                WarnUnknownItems(label, "fights", ItemsWeapon.Items);
                WarnUnknownItems(label, "harvesting", ItemsButcher.Items);
                WarnUnknownItems(label, "healing", ItemsMedical.Items);
            }
            private static void WarnUnknownItems<T>(string label, string list, List<T> items) where T : ItemBot
            {
                for (int i = 0; i < items.Count; i++)
                {
                    T item = items[i];
                    if (item == null)
                    {
                        Debug.LogWarning<RoamingNPCs>("Preset {0}: empty entry #{1} in '{2}' - skipped", label, i + 1, list);
                        continue;
                    }
                    WarnUnknown(label, list, i, item.ItemConfig.shortNameOrId, item.ItemConfig.GetItemDefinition());
                    WarnUnknownAttachments(label, list, item.ItemConfig);
                }
            }
            private static void WarnUnknown(string label, string list, int index, string shortNameOrId, ItemDefinition def)
            {
                if (def != null) return;
                if (string.IsNullOrEmpty(shortNameOrId))
                    Debug.LogWarning<RoamingNPCs>("Preset {0}: empty item shortname in '{1}' (entry #{2}) - skipped", label, list, index + 1);
                else
                    Debug.LogWarning<RoamingNPCs>("Preset {0}: unknown item '{1}' in '{2}' - skipped", label, shortNameOrId, list);
            }
            private static void WarnUnknownAttachments(string label, string list, ItemSetup item)
            {
                if (item.attachments == null) return;
                for (int i = 0; i < item.attachments.Count; i++)
                {
                    ItemSetup.AttachmentItemSetup a = item.attachments[i];
                    if (a.GetExactItemDefinition() == null)
                        Debug.LogWarning<RoamingNPCs>("Preset {0}: unknown attachment '{1}' of item '{2}' in '{3}' - skipped", label, a.shortNameOrId ?? "", item.shortNameOrId ?? "", list);
                }
            }

            public void EquipContainers(PlayerInventory inventory, BotSetup flags = null)
            {
                if (inventory == null) return;
                flags ??= this;
                BaseConfigurationNPC.InitContainer(new WearContainerAdapter(Wear?.items, flags.Wear?.CanLock == true), inventory.containerWear);
                if (itemsGiveBot.Count > 0)
                    BaseConfigurationNPC.InitContainer(new BeltContainerAdapter(GiveItemsForBot(), flags.ItemsWeapon, !flags.CanDropBeltInventory), inventory.containerBelt);
                BaseConfigurationNPC.InitContainer(new MainContainerAdapter(ItemsOnSpawn), inventory.containerMain);
            }

            public bool InDeathBlackList(Item item) => item != null && InDeathBlackList(item.info, item.skin);
            public bool InDeathBlackList(ItemDefinition def, ulong skin)
            {
                if (def == null || deathItemsBlacklist == null) return false;
                for (int i = 0; i < deathItemsBlacklist.Count; i++)
                {
                    DeathItemSetup x = deathItemsBlacklist[i];
                    bool match = x.GetItemDefinition() == def && x.SkinID == skin;
                    deathItemsBlacklist[i] = x;
                    if (match) return true;
                }
                return false;
            }
            public ItemSetup? FindDropChanceEntry(Item item) => item?.info == null ? null : FindDropChanceEntry(item.info, item.skin);
            public ItemSetup? FindDropChanceEntry(ItemDefinition def, ulong skin, List<ItemBot> give = null)
            {
                if (def == null) return null;
                give ??= itemsGiveBot;
                for (int i = 0; i < give.Count; i++)
                {
                    ItemBot ib = give[i];
                    if (ib == null) continue;
                    if (ib.ItemConfig.GetItemDefinition() == def && ib.ItemConfig.SkinID == skin) return ib.ItemConfig;
                }
                List<ItemSetup> wear = Wear?.items;
                if (wear != null)
                {
                    for (int i = 0; i < wear.Count; i++)
                    {
                        ItemSetup x = wear[i];
                        bool match = x.GetItemDefinition() == def && x.SkinID == skin;
                        wear[i] = x;
                        if (match) return x;
                    }
                }
                if (ItemsOnSpawn != null)
                {
                    for (int i = 0; i < ItemsOnSpawn.Count; i++)
                    {
                        LootItemSetup loot = ItemsOnSpawn[i];
                        bool match = loot.Item.GetItemDefinition() == def && loot.Item.SkinID == skin;
                        ItemsOnSpawn[i] = loot;
                        if (match) return loot.Item;
                    }
                }
                return null;
            }
            public int GetAmount() => Mathf.Max(1, Amount);
            public float GetTimerRespawn() => Mathf.Max(3f, timerRespawn);
            public float GetPeriodicRespawnInterval() => 900f;
            public float GetPeriodicRespawnPlayerCheckRadius() => 100f;
            public float DestroyPercent() => Mathf.Clamp(destroyPercent, 0f, 100f) / 100f;

            public bool ContainsItem(Item item)
            {
                return ContainsItem(item, ItemsMiningOre.Items) || ContainsItem(item, ItemsMiningTree.Items) || ContainsItem(item, ItemsWeapon.Items) || ContainsItem(item, ItemsButcher.Items) || ContainsItem(item, ItemsMedical.Items);
            }
            public bool IsKeptEquipment(Item item, PlayerInventory inventory)
            {
                if (!ContainsItem(item)) return false;
                ItemContainer main = inventory?.containerMain;
                if (main == null || item.parent != main || item.info.stackable > 1) return true;
                return !HasEarlierCopy(inventory.containerBelt, item, int.MaxValue) && !HasEarlierCopy(main, item, item.position);
            }
            private static bool HasEarlierCopy(ItemContainer container, Item item, int beforePosition)
            {
                if (container?.itemList == null) return false;
                for (int i = 0; i < container.itemList.Count; i++)
                {
                    Item other = container.itemList[i];
                    if (other == null || other == item || other.info != item.info || other.skin != item.skin) continue;
                    if (other.position < beforePosition) return true;
                }
                return false;
            }
            private bool ContainsItem<T>(Item item, List<T> items) where T : ItemBot
            {
                if (items == null || item == null) return false;
                foreach (var _item in items)
                {
                    if (_item == null || _item.ItemConfig.GetItemDefinition() == null) continue;
                    if (Compare(item, _item)) return true;
                }
                return false;
            }
            private bool Compare(Item item, ItemBot itemSetup) => item != null && item.info.shortname == itemSetup.ItemConfig.GetItemDefinition()?.shortname && item.skin == itemSetup.ItemConfig.SkinID;

            public float DeltaTickAi()
            {
                return Instance?.GeneralConfiguration?._controller?.DeltaTickAi ?? 0.1f;
            }
            public float DeltaTickBrain()
            {
                return Instance?.GeneralConfiguration?._controller?.DeltaTickBrain ?? 0.1f;
            }
            public float DeltaTickMove()
            {
                return Instance?.GeneralConfiguration?._controller?.DeltaTickMove ?? 0.1f;
            }
            public float DeltaTickState()
            {
                return Instance?.GeneralConfiguration?._controller?.DeltaTickState ?? 0.1f;
            }
            public bool CanUseAmmoInventory() => ItemsWeapon.CanUseAmmo;
            public float RateDamageToPlayer() => Controller.ScaleDamageToPlayers;
            public float RateDamageToNPC() => Controller.ScaleDamageToNPC;
            public float RateDamageToAnimals() => Controller.ScaleDamageToAnimal;
            public float RateDamageToTanks() => 0f;
            public float RateDamageToTurrets() => 0f;
            public float RateDamageToBuilds() => 0f;
            public float RateDamageToVehicles() => 0f;
            public float RateSelfDamageFromWater() => Controller.RateDamageWater;
            public float RateSelfDamageFromPlayer() => Controller.ScaleDamageFromPlayers;
            public float RateSelfDamageFromNPC() => Controller.ScaleDamageFromNPC;
            public float RateSelfDamageFromAnimals() => Controller.ScaleDamageFromAnimal;
            public float RateSelfDamageFromTanks() => 0.5f;
            public float RateSelfDamageFromTurrets() => 0.5f;
            public float RateSelfDamageFromVehicles() => 0.5f;
            public int GetIndexModel() => id != 0 ? UserIdPool.GetModelIndex(id) + 1 : 0;
            public bool IsPreferFemale() => id != 0 ? UserIdPool.IsFemale(id) : Random.value > 0.5f;
            public string GetName() => Name;
            public float GetMaxHealth() => MaxHealth;
            public BaseCustomNpc.DeadCorpse GetDeadCorpse() => Corpse;
            public NPCsController.NavigationSpeed GetNormalNavigationSpeed() => (NPCsController.NavigationSpeed)Controller.GetSpeed();
            public bool MetabolismEnabled() => false;
            public BaseConfigurationNPCInventory.IContainerSetup GetBackpackConfig() => null;
            public BaseConfigurationNPCInventory.IContainerSetup GetMainConfig() => new MainContainerAdapter(ItemsOnSpawn);
            public BaseConfigurationNPCInventory.IContainerSetup GetWearConfig() => new WearContainerAdapter(Wear?.items, Wear?.CanLock == true);
            public BaseConfigurationNPCInventory.IContainerSetup GetBeltConfig() => itemsGiveBot.Count > 0 ? new BeltContainerAdapter(GiveItemsForBot(), ItemsWeapon, !CanDropBeltInventory) : null;
            public float RadiusFindNearestEntities() => Controller.RadiusFindEntity;
            public float MaxDistanceForFoundEntitiesMemorization() => Controller.RadiusFindEntity * 2f;
            public float Speed() => 5f;
            public bool EnableMonumentZone() => false;
            public bool EnableRoadZone() => false;
            public bool EnableBuildingZone() => false;
            public bool EnableCustomZone() => false;

            private sealed class WearContainerAdapter : BaseConfigurationNPCInventory.IContainerSetup
            {
                private readonly List<ItemSetup> _items;
                private readonly bool _canLock;
                public WearContainerAdapter(List<ItemSetup> items, bool canLock) { _items = items; _canLock = canLock; }
                public void InitContainer(ItemContainer container)
                {
                    if (container == null || _items == null) return;
                    for (int i = 0; i < _items.Count; i++)
                    {
                        if (container.IsFull()) break;
                        Item item = _items[i].CreateItem(1);
                        if (item == null) continue;
                        if (!item.MoveToContainer(container)) item.Remove();
                    }
                    if (_canLock) container.SetLocked(true);
                }
            }
            private sealed class MainContainerAdapter : BaseConfigurationNPCInventory.IContainerSetup
            {
                private readonly List<LootItemSetup> _items;
                public MainContainerAdapter(List<LootItemSetup> items) { _items = items; }
                public void InitContainer(ItemContainer container)
                {
                    if (container == null || _items == null) return;
                    for (int i = 0; i < _items.Count; i++)
                    {
                        if (container.IsFull()) break;
                        Item item = _items[i].Item.CreateItem(_items[i].Amount);
                        if (item == null) continue;
                        if (!item.MoveToContainer(container)) item.Remove();
                    }
                }
            }
            private sealed class BeltContainerAdapter : BaseConfigurationNPCInventory.IContainerSetup
            {
                private readonly List<ItemBot> _items;
                private readonly ListWeapons _weapons;
                private readonly bool _lockBelt;
                public BeltContainerAdapter(List<ItemBot> items, ListWeapons weapons, bool lockBelt)
                {
                    _items = items;
                    _weapons = weapons;
                    _lockBelt = lockBelt;
                }
                public void InitContainer(ItemContainer container)
                {
                    if (container == null || _items == null) return;
                    bool useAmmo = _weapons != null && _weapons.CanUseAmmo && _weapons.GetAmountAmmo() > 0;
                    for (int i = 0; i < _items.Count; i++)
                    {
                        if (container.IsFull()) break;
                        Item item = _items[i]?.CreateItem();
                        if (item == null) continue;
                        if (!item.MoveToContainer(container)) { item.Remove(); continue; }
                        if (item.GetHeldEntity() is BaseProjectile weapon)
                        {
                            if (_items[i] is WeaponItemBot wb && wb.AmmoDefinition != null) weapon.primaryMagazine.ammoType = wb.AmmoDefinition;
                            weapon.primaryMagazine.contents = weapon.primaryMagazine.capacity;
                            if (useAmmo && weapon.primaryMagazine.ammoType != null)
                            {
                                Item ammo = ItemManager.Create(weapon.primaryMagazine.ammoType, _weapons.GetAmountAmmo(), 0);
                                if (ammo != null && !ammo.MoveToContainer(container)) ammo.Remove();
                            }
                        }
                    }
                    if (_lockBelt) container.SetLocked(true);
                }
            }

            [JsonConverter(typeof(StringEnumConverter))]
            public enum SpawnMode
            {
                RandomPoint, RoadPoint, SpawnPoint, SpawnsDatabase
            }

            [JsonConverter(typeof(StringEnumConverter))]
            public enum RoadSpawnMode
            {
                DefaultRoads, MainRoads, SideRoads, TrailRoads, Rails
            }
        }
        public class ControllerSetup
        {
            [JsonProperty(RU ? "Радиус поиска объектов интересующих бота" : "Find entities radius", Order = 25)]
            public float RadiusFindEntity = 30f;

            [JsonProperty(RU ? "Скорость передвижения (1 - 4)" : "Movement speed (1 - 4)", Order = 30)]
            public int speed = 4;

            [JsonProperty(RU ? "Множитель урона от воды" : "Damage rate from water", Order = 40)]
            public float RateDamageWater = 0f;

            [JsonProperty(RU ? "Множитель урона по целям НПС" : "Damage rate to NPC targets", Order = 55)]
            public float ScaleDamageToNPC = 1f;

            [JsonProperty(RU ? "Множитель урона по животным" : "Damage rate to animals", Order = 60)]
            public float ScaleDamageToAnimal = 1f;

            [JsonProperty(RU ? "Множитель урона по игрокам" : "Damage rate to players", Order = 65)]
            public float ScaleDamageToPlayers = 1f;

            [JsonProperty(RU ? "Множитель урона от НПС" : "Damage rate from NPCs", Order = 70)]
            public float ScaleDamageFromNPC = 0.5f;

            [JsonProperty(RU ? "Множитель урона от животных" : "Damage rate from animals", Order = 75)]
            public float ScaleDamageFromAnimal = 0.5f;

            [JsonProperty(RU ? "Множитель урона от игроков" : "Damage rate from players", Order = 80)]
            public float ScaleDamageFromPlayers = 0.5f;

            [JsonProperty(RU ? "Разрешить ванильным НПС и животным атаковать бота?" : "Allow vanilla NPCs and animals to attack the bot?", Order = 85)]
            public bool CanAttackedNpcs = true;

            [JsonProperty(RU ? "Всегда обходить безопасные зоны?" : "Always avoid safe zones?", Order = 90)]
            public bool AlwaysAvoidSafeZones = false;

            public int GetSpeed() => Mathf.Clamp(speed - 1, 0, 3);
        }
        public class WearSetup : ContainerSetup
        {
            [JsonProperty(RU ? "Разрешить надевать найденную одежду?" : "Allow bot to wear found clothes?", Order = order + 15)]
            public bool CanUseFoundWear = false;
        }
        public class ContainerSetup
        {
            [JsonIgnore] protected const int order = 0;

            [JsonProperty(RU ? "Блокировать контейнер?(true - после смерти лут не выпадает)" : "Lock container? (true - after death loot won't drop)", Order = order + 10)]
            public bool CanLock = false;

            [JsonProperty(RU ? "Список предметов" : "List of items", Order = order + 20)]
            public List<ItemSetup> items = new();
        }
        public class SetupFullInventory
        {
            [JsonProperty(RU ? "Настройка использования тайника (бот будет складывать предметы в тайник)" : "Stash setup (bot will put items in the stash)", Order = 0)]
            public StashSetup Stash = new(true, false, 10, 3600f);

            [JsonProperty(RU ? "Настройка использования ящика (бот будет складывать предметы в ящик)" : "Box setup (bot will put items in the box)", Order = 1)]
            public BoxSetup Box = new(true, true, 0, 10, 3600f);

            [JsonProperty(RU ? "Удалять из инвентаря добычу, когда тайники и ящики выбраны по лимиту (иначе бот ходит с полным инвентарём)?" : "Delete loot from the inventory when stashes and boxes are at their limit (otherwise the bot walks around with a full inventory)?", Order = 2)]
            public bool DiscardAtLimit = true;

            public void Init()
            {
                Box.CanUsePrefab = Box.Enable && !string.IsNullOrEmpty(Box.UsePrefab)
                    && GameManager.server.FindPrefab(Box.UsePrefab)?.GetComponent<BaseEntity>() is IItemContainerEntity and not StashContainer;
            }
            public IItemContainerEntity CreateStash(Vector3 position)
            {
                BaseEntity containerEntity = GameManager.server.CreateEntity("assets/prefabs/deployable/small stash/small_stash_deployed.prefab", position, Quaternion.identity);
                if (containerEntity == null) return null;
                containerEntity.enableSaving = false;
                containerEntity.Spawn();
                ScheduleAutoKill(containerEntity, Stash.TimerKill);
                if (containerEntity is IItemContainerEntity itemContainer) return itemContainer;
                containerEntity.Kill();
                return null;
            }
            public IItemContainerEntity CreateBox(Vector3 position)
            {
                string prefab = Box.CanUsePrefab ? Box.UsePrefab : Box.UseSmallBox ? "assets/prefabs/deployable/woodenbox/woodbox_deployed.prefab" : "assets/prefabs/deployable/large wood storage/box.wooden.large.prefab";
                BaseEntity containerEntity = GameManager.server.CreateEntity(prefab, position, Quaternion.identity);
                if (containerEntity == null) return null;
                containerEntity.skinID = Box.Skin;
                containerEntity.enableSaving = false;
                containerEntity.Spawn();

                if(Box.UseLock)
                {
                    var code = GameManager.server.CreateEntity("assets/prefabs/locks/keylock/lock.key.prefab") as KeyLock;
                    if (code != null)
                    {
                        code.gameObject.Identity();
                        code.SetParent(containerEntity, containerEntity.GetSlotAnchorName(BaseEntity.Slot.Lock));
                        code.Spawn();
                        containerEntity.SetSlot(BaseEntity.Slot.Lock, code);
                        code.keyCode = Random.Range(1, 100000);
                        code.SetFlagLocal(BaseEntity.Flags.Locked, true);
                        code.SendNetworkUpdate();
                    }
                }

                ScheduleAutoKill(containerEntity, Box.TimerKill);
                if (containerEntity is IItemContainerEntity itemContainer) return itemContainer;
                containerEntity.Kill();
                return null;
            }
            private static void ScheduleAutoKill(BaseEntity entity, float seconds)
            {
                if (entity == null || seconds <= 0f) return;
                var lifetime = entity.gameObject.AddComponent<BotContainerLifetime>();
                lifetime.StartTimer(seconds);
            }

            public struct BoxSetup
            {
                [JsonProperty(RU ? "Включить эту настройку?" : "Enable?", Order = 0)]
                public bool Enable;

                [JsonProperty(RU ? "Использовать маленький ящик?" : "Use small box?", Order = 1)]
                public bool UseSmallBox;

                [JsonProperty(RU ? "Повесить замок на ящик?" : "Put lock on box?")]
                public bool UseLock;

                [JsonProperty(RU ? "Скин ящика" : "Box skin", Order = 2)]
                public ulong Skin;

                [JsonProperty(RU ? "Время жизни (0 - будет существовать до рестарта или пока не сгниет)" : "Life time (0 - will exist until restart or until it dies)", Order = 3)]
                public float TimerKill;

                [JsonProperty(RU ? "Максимальное количество для использования (0 - без лимитно)" : "Maximum amount to use (0 - without limit)", Order = 4)]
                public int MaxBox;

                [JsonProperty(RU ? "Использовать другой префаб контейнера, если не нужно оставьте пустым" : "Another container prefab (you can leave it empty)", Order = 5)]
                public string UsePrefab;

                [JsonIgnore] public bool CanUsePrefab;

                public BoxSetup(bool enable, bool useSmallBox, ulong skin, int maxBox, float timerKill, string usePrefab = "") : this()
                {
                    Enable = enable;
                    MaxBox = maxBox;
                    UseSmallBox = useSmallBox;
                    Skin = skin;
                    UsePrefab = usePrefab;
                    TimerKill = timerKill;
                }
            }
            public struct StashSetup
            {
                [JsonProperty(RU ? "Включить эту настройку?" : "Enable?", Order = 0)]
                public bool Enable;

                [JsonProperty(RU ? "Закапывать тайник?" : "Hide stash?", Order = 1)]
                public bool CanHideStash;

                [JsonProperty(RU ? "Время жизни (0 - будет существовать до рестарта)" : "Life time (0 - will exist until restart)", Order = 2)]
                public float TimerKill;

                [JsonProperty(RU ? "Максимальное количество для использования (0 - без лимитно)" : "Maximum amount to use (0 - without limit)", Order = 3)]
                public int MaxStash;

                public StashSetup(bool enable, bool canHideStash, int maxStash, float timerKill)
                {
                    Enable = enable;
                    CanHideStash = canHideStash;
                    MaxStash = maxStash;
                    TimerKill = timerKill;

                }

            }
        }
        public class SetupRecycling
        {
            [JsonProperty(RU ? "Включить переработку?" : "Enable recycling?", Order = 0)]
            public bool Enable = true;

            [JsonProperty(RU ? "Радиус поиска переработчика (м)" : "Recycler search radius (m)", Order = 1)]
            public float Radius = 300f;

            [JsonProperty(RU ? "Сколько стопок добычи для переработки нужно, чтобы идти к переработчику" : "Stacks of loot to recycle needed to go to a recycler", Order = 2)]
            public int MinStacks = 3;

            [JsonProperty(RU ? "Перерабатывать только компоненты (шестерни, трубы, пружины и т.п.; иначе всю добычу, которую берёт переработчик)?" : "Recycle components only (gears, pipes, springs and so on; otherwise all loot the recycler accepts)?", Order = 3)]
            public bool ComponentsOnly = true;

            [JsonProperty(RU ? "Не перерабатывать (shortname)" : "Do not recycle (shortname)", Order = 4, ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<string> Exclude = new();
        }
        public class SetupHunting
        {
            private static readonly string[] DefaultBlockListPrefabHunting =
            {
                "chicken", "rabbit", "cow", "bull", "calf", "calfmale", "sheep", "lamb",
                "squirrel", "frog", "crabs", "seaturtle", "jellyfish"
            };

            [JsonProperty(RU ? "Разрешить охотиться? (true - будет атаковать животных, даже если они не нападают)" : "Allow to hunt? (true - will attack animals even if they are not attacking)", Order = 5)]
            public bool CanHunt = false;

            [JsonProperty(RU ? "Для охоты использование ручного оружие в приоритете?" : "Make melee weapons preferred for hunting?", Order = 10)]
            public bool PriorityMelee = true;

            [JsonProperty(RU ? "Охотиться на скот игроков (купленный, разведённый, приручённый)?" : "Hunt players' livestock (bought, bred, tamed)?", Order = 15)]
            public bool CanHuntPlayerLivestock = false;

            [JsonProperty(RU ? "Список префабов животных для запрета охоты на них" : "List of prefabs of animals to block hunting them", Order = 50)]
            public List<string> BlockListPrefabHunting = new();

            [JsonIgnore] private HashSet<string> _blockSet;
            [JsonIgnore] private string[] _blockSetSource;

            public static List<string> CreateDefaultBlockList() => new List<string>(DefaultBlockListPrefabHunting);

            public bool CanHunting(BaseCombatEntity animal)
            {
                if (!animal) return false;
                HashSet<string> blocked = GetBlockSet();
                if (blocked.Count == 0) return true;
                string shortName = animal.ShortPrefabName;
                if (!string.IsNullOrEmpty(shortName) && blocked.Contains(shortName)) return false;
                string fullName = animal.PrefabName;
                if (!string.IsNullOrEmpty(fullName) && blocked.Contains(fullName)) return false;
                return true;
            }
            private HashSet<string> GetBlockSet()
            {
                List<string> source = BlockListPrefabHunting;
                int count = source?.Count ?? 0;
                if (_blockSet != null && _blockSetSource.Length == count)
                {
                    bool same = true;
                    for (int i = 0; i < count; i++)
                    {
                        if (!ReferenceEquals(source[i], _blockSetSource[i]))
                        {
                            same = false;
                            break;
                        }
                    }
                    if (same) return _blockSet;
                }
                _blockSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _blockSet.Clear();
                _blockSetSource = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string raw = source[i];
                    _blockSetSource[i] = raw;
                    string entry = NormalizeBlockEntry(raw);
                    if (entry != null) _blockSet.Add(entry);
                }
                return _blockSet;
            }
            private static string NormalizeBlockEntry(string raw)
            {
                if (raw == null) return null;
                string entry = raw.Trim();
                if (entry.IndexOf('/') < 0 && entry.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    entry = entry.Substring(0, entry.Length - ".prefab".Length).TrimEnd();
                return entry.Length == 0 ? null : entry;
            }
        }
        public class SetupBattle
        {
            [JsonProperty(RU ? "Максимальная дистанция для атаки в дальнем бою (не меньше 5)" : "Maximum distance for attack from weapon (not less than 5)", Order = 20)]
            public float _radiusWeaponAttacked = 30f;

            [JsonProperty(RU ? "Максимальная дистанция для атаки в ближнем бою (не меньше 2)" : "Maximum distance for attack from melee (not less than 2)", Order = 30)]
            public float _radiusMeleeAttacked = 1f;

            [JsonProperty(RU ? "Через сколько секунд забыть цель если не удается ее достигнуть?" : "After how many seconds forget the target if bot couldn't reach it?")]
            public float _forgetTimer = 60f;

            [JsonProperty(RU ? "Сколько секунд не агриться на цель, брошенную по таймауту (не меньше 1)" : "How many seconds to ignore a target abandoned by timeout (not less than 1)")]
            public float _abandonBanDuration = 35f;

            [JsonProperty(RU ? "Шанс приседа во время боя для уворота" : "Chance of crouching during fight to dodge")]
            public float _duckChance = 50f;

            [JsonProperty(RU ? "Разброс стрельбы (1 - обычный, 0.5 - вдвое точнее, 0 - без разброса)" : "Shooting spread (1 - default, 0.5 - twice as accurate, 0 - no spread)")]
            public float _aimConeScale = 1f;

            [JsonProperty(RU ? "Игнорировать ботов в транспорте? (TrafficDrivers, BikeDrivers, HeliPilots и другие)" : "Ignore bots in vehicles? (TrafficDrivers, BikeDrivers, HeliPilots and etc.)")]
            public bool _ignoreBotsInVehicles = true;

            [JsonProperty(RU ? "Игнорировать реальных игроков?" : "Ignore real players?")]
            public bool _ignoreRealPlayers = false;

            [JsonProperty(RU ? "(WarMode плагин) Игнорировать игрока если он в режиме PVE?" : "(WarMode plugin) Ignore player if they are in PVE mode?")]
            public bool _ignorePVEPlayer = false;

            [JsonProperty(RU ? "Игнорировать спящих игроков?" : "Ignore sleeping players?")]
            public bool _ignoreSleepingPlayers = false;

            [JsonProperty(RU ? "Игнорировать других ботов RNPC?" : "Ignore other RNPC bots?")]
            public bool _ignoreRNPC = false;

            [JsonProperty(RU ? "Игнорировать других NPC?" : "Ignore other NPCs?")]
            public bool _ignoreNPCs = false;

            [JsonProperty(RU ? "Игнорировать курьеров (CourierNPCs)?" : "Ignore couriers (CourierNPCs)?")]
            public bool _ignoreCouriers = false;

            [JsonProperty(RU ? "Игнорировать ботов NpcSpawn?" : "Ignore NpcSpawn bots?")]
            public bool _ignoreNpcSpawn = false;

            [JsonIgnore] public float RadiusWeaponAttacked => Mathf.Max(5, _radiusWeaponAttacked);
            [JsonIgnore] public float RadiusMeleeAttacked => Mathf.Max(2, _radiusMeleeAttacked);
            [JsonIgnore] public float ForgetTimer => Mathf.Max(1f, _forgetTimer);
            [JsonIgnore] public float AbandonBanDuration => Mathf.Max(1f, _abandonBanDuration);
            [JsonIgnore] public float DuckChance => Mathf.Clamp(_duckChance, 0f, 100f);
            [JsonIgnore] public float AimConeScale => Mathf.Max(0f, _aimConeScale);
        }
        public class SetupMining
        {
            [JsonProperty(RU ? "Разрешить добывать дерево?" : "Allow to gather wood?", Order = 10)]
            public bool CanMiningWood = true;

            [JsonProperty(RU ? "Разрешить использовать топливо для бензопилы?" : "Allow to use fuel for chainsaw?", Order = 15)]
            public bool CanFuelUseFromChainsaw = true;

            [JsonProperty(RU ? "Разрешить добывать руду?" : "Allow to mine ore?", Order = 20)]
            public bool CanMiningOre = true;

            [JsonProperty(RU ? "Разрешить разбивать бочки?" : "Allow to loot barrels?", Order = 30)]
            public bool CanMiningBarrel = true;

            [JsonProperty(RU ? "Разрешить разбивать дорожные знаки?" : "Allow to loot road signs?", Order = 40)]
            public bool CanMiningRoadSign = true;

            [JsonProperty(RU ? "Разрешить собирать ресурсы?" : "Allow to pickup resources?", Order = 50)]
            public bool CanPickupCollectibleItems = true;

            [JsonProperty(RU ? "Разрешить подбирать предметы?" : "Allow to pickup dropped items?", Order = 60)]
            public bool CanPickupDroppedItems = true;

            [JsonProperty(RU ? "Разрешить обыскивать ящики?" : "Allow to loot containers?", Order = 70)]
            public bool CanLootedContainer = true;

            [JsonProperty(RU ? "Разрешить обыскивать трупы" : "Allow to loot corpses?", Order = 80)]
            public bool CanLootedCorpse = true;

            [JsonProperty(RU ? "Разрешить освежевать туши животных" : "Allow to harvest corpses?", Order = 90)]
            public bool CanButcherCorpse = true;

            [JsonProperty(RU ? "Список префабов трупов животных для освежевания" : "List of prefabs of corpses to harvest", Order = 95)]
            public List<string> PrefabsCorpseToButcher = new();

            [JsonProperty(RU ? "Список префабов запрещенных для добычи" : "List of prefabs blocked for mining", Order = 100)]
            public List<string> BlockListPrefabMining = new();

            [JsonProperty(RU ? "Лимиты на кол-во добываемых предметов" : "Limits on the amount of gathered items", Order = 105)]
            public Dictionary<string, int> LootAmountLimitations = new();

            [JsonProperty(RU ? "Ценность добычи" : "Loot value", Order = 110)]
            public SetupLootValue LootValue = new();

            public bool CanMining(BaseEntity entity)
            {
                if (entity == null || BlockListPrefabMining.Contains(entity.PrefabName) || BlockListPrefabMining.Contains(entity.ShortPrefabName)) return false;
                return entity switch
                {
                    TreeEntity => CanMiningWood,
                    CollectibleEntity => CanPickupCollectibleItems,
                    DroppedItem => CanPickupDroppedItems,
                    ResourceEntity resourceEntity => resourceEntity.ShortPrefabName == "wood-pile" ? CanMiningWood : CanMiningOre,
                    LootContainer lootContainer => lootContainer.ShortPrefabName.Contains("loot_barrel") || lootContainer.ShortPrefabName.Contains("loot-barrel") || lootContainer.ShortPrefabName.Contains("oil_barrel") || lootContainer is NaturalBeehive ? CanMiningBarrel : lootContainer.ShortPrefabName.Contains("roadsign") ? CanMiningRoadSign : CanLootedContainer,
                    BaseCorpse corpse => CanButcher(corpse) || CanLooted(corpse),
                    _ => false
                };
            }
            public bool CanLooted(BaseCorpse corpse)
            {
                return CanLootedCorpse && corpse is PlayerCorpse;
            }
            public bool CanButcher(BaseCorpse animal)
            {
                if (!animal || !CanButcherCorpse) return false;
                return PrefabsCorpseToButcher.Contains(animal.PrefabName) || PrefabsCorpseToButcher.Contains(animal.ShortPrefabName);
            }
            public bool IsAtItemLimit(BasePlayer player, int itemid, string shortname)
            {
                if (LootAmountLimitations == null) return false;
                if (!LootAmountLimitations.TryGetValue(shortname, out int limit)) return false;
                return player.inventory.containerMain.GetAmount(itemid, true) + player.inventory.containerBelt.GetAmount(itemid, true) >= limit;
            }
        }
        public class SetupLootValue
        {
            [JsonProperty(RU ? "Учитывать ценность добычи (сначала ценное, дешевле порога не брать, при полном инвентаре менять дешёвое на ценное)?" : "Consider loot value (valuable first, skip loot below the threshold, swap cheap for valuable when full)?", Order = 10)]
            public bool Enable = true;

            [JsonProperty(RU ? "Не брать предметы дешевле этой редкости (None, Common, Uncommon, Rare, VeryRare)" : "Do not take items below this rarity (None, Common, Uncommon, Rare, VeryRare)", Order = 20)]
            [JsonConverter(typeof(StringEnumConverter))]
            public Rarity MinRarity = Rarity.Uncommon;

            [JsonProperty(RU ? "Своя редкость предметов (shortname: None, Common, Uncommon, Rare, VeryRare)" : "Own item rarity (shortname: None, Common, Uncommon, Rare, VeryRare)", Order = 30, ItemConverterType = typeof(StringEnumConverter), ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public Dictionary<string, Rarity> ItemRarity = DefaultItemRarity();

            private static Dictionary<string, Rarity> DefaultItemRarity() => new()
            {
                ["shotgun.m4"] = Rarity.VeryRare,
                ["shotgun.spas12"] = Rarity.VeryRare,
                ["multiplegrenadelauncher"] = Rarity.VeryRare,
                ["aiming.module.mlrs"] = Rarity.VeryRare,
                ["ammo.grenadelauncher.he"] = Rarity.Rare,
                ["blueprintfragment"] = Rarity.Rare,
                ["blueprintpage"] = Rarity.Rare,
                ["blueprintbook"] = Rarity.Rare,
                ["diesel_barrel"] = Rarity.Rare,
                ["scrap"] = Rarity.Rare,
                ["wood"] = Rarity.Uncommon,
                ["stones"] = Rarity.Uncommon,
                ["charcoal"] = Rarity.Uncommon,
                ["lowgradefuel"] = Rarity.Uncommon,
                ["crude.oil"] = Rarity.Uncommon,
                ["horsedung"] = Rarity.None,
                ["paintballgun"] = Rarity.Common,
                ["tool.camera"] = Rarity.Common,
                ["tool.instant_camera"] = Rarity.Common,
                ["hat.cap"] = Rarity.Common,
                ["telephone"] = Rarity.Common,
                ["draculacape"] = Rarity.Common,
                ["ghostsheet"] = Rarity.Common,
                ["halloween.mummysuit"] = Rarity.Common,
                ["halloween.surgeonsuit"] = Rarity.Common,
                ["scarecrow.suit"] = Rarity.Common,
                ["attire.bunny.onesie"] = Rarity.Common,
                ["attire.egg.suit"] = Rarity.Common,
                ["gingerbreadsuit"] = Rarity.Common,
                ["corn"] = Rarity.Common,
                ["potato"] = Rarity.Common,
                ["pumpkin"] = Rarity.Common,
                ["black.raspberries"] = Rarity.Common,
                ["blueberries"] = Rarity.Common,
                ["black.berry"] = Rarity.Common,
                ["blue.berry"] = Rarity.Common,
                ["green.berry"] = Rarity.Common,
                ["red.berry"] = Rarity.Common,
                ["white.berry"] = Rarity.Common,
                ["yellow.berry"] = Rarity.Common,
                ["wheat"] = Rarity.Common,
                ["orchid"] = Rarity.Common,
                ["rose"] = Rarity.Common,
                ["sunflower"] = Rarity.Common,
            };

            public int ValueOf(ItemDefinition def) => (int)(ItemRarity != null && ItemRarity.TryGetValue(def.shortname, out Rarity own) ? own : def.rarity);
        }
        public class SetupResearcher
        {
            [JsonProperty(RU ? "Количество случайных позиций для посещения на рт" : "Amount of random positions to visit on monument", Order = 10)]
            public int MaxPointPathFromMonuments = 5;

            [JsonProperty(RU ? "Доля позиций на навмеше монумента, в том числе внутри зданий (0-1; работает, если у монумента собран навмеш)" : "Share of positions on the monument navmesh, including inside buildings (0-1; works when the monument navmesh is built)", Order = 11)]
            public float MonumentNavMeshShare = 0.5f;

            [JsonIgnore] public int MaxPoints => Mathf.Clamp(MaxPointPathFromMonuments, 1, 10);
            [JsonIgnore] public float NavMeshShare => Mathf.Clamp01(MonumentNavMeshShare);

            [JsonProperty(RU ? "Таймер для самоубийства, если бот застрял в этом состоянии (0 - отключает таймер)" : "Suicide timer if the bot gets stuck in this state (0 - disables the timer)", Order = 15)]
            public float TimerSuicide = 120f;

            [JsonProperty(RU ? "Список префабов монументов запрещенных для визита" : "List of monument prefabs blocked for visiting", Order = 20)]
            public List<string> BlockListPrefabsMonuments = new();

            [JsonIgnore]
            public static readonly string[] BlockedMonuments =
            {
                "assets/bundled/prefabs/autospawn/monument/cave/",
                "assets/bundled/prefabs/autospawn/monument/fishing_village/",
                "assets/bundled/prefabs/autospawn/monument/lighthouse/",
                "assets/bundled/prefabs/autospawn/monument/medium/apartments_complex_1.prefab",
                "assets/bundled/prefabs/autospawn/monument/medium/bandit_town.prefab",
                "assets/bundled/prefabs/autospawn/monument/medium/compound.prefab",
                "assets/bundled/prefabs/autospawn/monument/offshore/oilrig_1.prefab",
                "assets/bundled/prefabs/autospawn/monument/offshore/oilrig_2.prefab",
                "assets/bundled/prefabs/autospawn/monument/small/stables_a.prefab",
                "assets/bundled/prefabs/autospawn/monument/small/stables_b.prefab",
                "assets/bundled/prefabs/autospawn/monument/underwater_lab/underwater_lab_a.prefab",
                "assets/bundled/prefabs/autospawn/monument/underwater_lab/underwater_lab_b.prefab",
                "assets/bundled/prefabs/autospawn/monument/underwater_lab/underwater_lab_c.prefab",
                "assets/bundled/prefabs/autospawn/monument/underwater_lab/underwater_lab_d.prefab"
            };

            [JsonIgnore] private List<MonumentInfo> _allowedMonuments;

            [JsonIgnore]
            public List<MonumentInfo> AllowedMonuments
            {
                get
                {
                    if (_allowedMonuments != null) return _allowedMonuments;
                    List<MonumentInfo> all = HelperMonuments.Instance?.allMonuments;
                    if (all == null || all.Count == 0) return EmptyMonuments;
                    List<MonumentInfo> allowed = new();
                    for (int i = 0; i < all.Count; i++)
                        if (CanVisit(all[i])) allowed.Add(all[i]);
                    return _allowedMonuments = allowed;
                }
            }
            [JsonIgnore] private static readonly List<MonumentInfo> EmptyMonuments = new();
            public void ResetCache() => _allowedMonuments = null;

            public bool CanVisit(MonumentInfo monument)
            {
                if (monument == null) return false;

                if (!string.IsNullOrEmpty(monument.name))
                {
                    foreach (var blocked in BlockedMonuments)
                    {
                        if (monument.name.Contains(blocked)) return false;
                    }
                }

                return !BlockListPrefabsMonuments.Contains(monument.name)
                    && (string.IsNullOrEmpty(monument.displayPhrase?.english) || !BlockListPrefabsMonuments.Contains(monument.displayPhrase.english));
            }

            public float GetTimerSuicide()
            {
                return Mathf.Max(0, TimerSuicide);
            }
        }
        public class ListWeapons : ItemsList<WeaponItemBot>
        {
            [JsonIgnore] public List<ItemBot> ItemsProjectile = new();
            [JsonIgnore] public List<ItemBot> ItemsMelee = new();

            [JsonProperty(RU ? "Использовать патроны?" : "Use ammo?", Order = 10)]
            public bool CanUseAmmo = false;

            [JsonProperty(RU ? "Сколько выдавать боеприпасов оружию, если настроена выдача при возрождении" : "Amount of ammo to give for weapon if respawning is allowed", Order = 15)]
            public int AmountAmmo = 128;

            public int GetAmountAmmo() => Mathf.Max(0, AmountAmmo);

            public void Init(string presetLabel = null)
            {
                ItemsProjectile.Clear();
                ItemsMelee.Clear();
                foreach (var item in GetItemsList())
                {
                    if (item == null) continue;
                    item.AmmoDefinition = null;
                    ItemDefinition def = item.ItemConfig.GetItemDefinition();
                    if (def == null) continue;
                    if (def.GetComponent<ItemModEntity>() is ItemModEntity modEntity)
                    {
                        BaseEntity prefabEntity = modEntity.entityPrefab?.GetEntity();
                        if (prefabEntity is BaseProjectile)
                        {
                            if (!string.IsNullOrEmpty(item.ammoShortname))
                            {
                                item.AmmoDefinition = ItemManager.FindItemDefinition(item.ammoShortname);
                                if (item.AmmoDefinition == null)
                                    Debug.LogWarning<RoamingNPCs>("Preset {0}: ammo '{1}' for weapon '{2}' not found - default ammo is used",
                                        presetLabel ?? "(equipment source)", item.ammoShortname, def.shortname);
                            }
                            if (!ItemsProjectile.Contains(item)) ItemsProjectile.Add(item);
                        }
                        else if (prefabEntity is BaseMelee && !ItemsMelee.Contains(item)) ItemsMelee.Add(item);
                    }
                }
            }
        }
        public class ItemsList<T> where T : ItemBot
        {
            [JsonProperty(RU ? "Список предметов (в порядке приоритета)" : "List of items (in priority order)", Order = 10)]
            public List<T> Items = new();

            [JsonProperty(RU ? "Включить рандомный порядок вместо приоритета?" : "Enable random order instead of priority?")]
            public bool EnableRandomOrder = false;

            public List<T> GetItemsList()
            {
                if (Items == null) return new List<T>();
                if(EnableRandomOrder)
                {
                    var randomizedItems = new List<T>(Items);
                    var count = randomizedItems.Count;

                    for (var i = 0; i < count; ++i) {
                        var r = Random.Range(i, count);
                        var tmp = randomizedItems[i];
                        randomizedItems[i] = randomizedItems[r];
                        randomizedItems[r] = tmp;
                    }

                    return randomizedItems;
                }

                return Items;
            }

            public void SetGiveItemsToList(List<ItemBot> itemsGiveBot, bool ordered = false)
            {
                if (ordered && Items == null) return;
                foreach (var item in ordered ? Items : GetItemsList())
                {
                    if (item == null || !item.CanGiveRespawn || item.ItemConfig.GetItemDefinition() == null) continue;
                    if (!itemsGiveBot.Contains(item)) itemsGiveBot.Add(item);
                }
            }
        }
        public class AmountItemBot : ItemBot
        {
            [JsonProperty(RU ? "Количество предметов для выдачи при возрождении" : "Amount of items to give when respawning", Order = 40)]
            private int amount = 1;

            [JsonIgnore] public override int Amount => amount > 0 ? amount : 1;

            public AmountItemBot(bool canGiveRespawn, int amount, ItemSetup itemConfig) : base(canGiveRespawn, itemConfig)
            {
                this.amount = amount;
            }
        }
        public class WeaponItemBot : ItemBot
        {
            [JsonProperty(RU ? "Шортнейм патронов для оружия (оставьте пустым для дефолтных)" : "Ammo shortname for weapon (leave empty to keep default)", Order = 40)]
            public string ammoShortname = "";

            [JsonIgnore] public ItemDefinition AmmoDefinition;

            public WeaponItemBot()
            {
            }
            public WeaponItemBot(bool canGiveRespawn, ItemSetup itemConfig, string ammoShortname = "") : base(canGiveRespawn, itemConfig)
            {
                this.ammoShortname = ammoShortname ?? "";
            }
        }
        public class ItemBot
        {
            [JsonProperty(RU ? "Разрешить выдавать предмет при возрождении?" : "Allow to give item when respawning?", Order = 20)]
            public bool CanGiveRespawn = false;

            [JsonProperty(RU ? "Предмет" : "Item", Order = 30)]
            public ItemSetup ItemConfig;

            [JsonIgnore] public virtual int Amount => 1;

            public ItemBot()
            {
            }

            public ItemBot(bool canGiveRespawn, ItemSetup itemConfig)
            {
                CanGiveRespawn = canGiveRespawn;
                ItemConfig = itemConfig;
            }
            public void ResetCache()
            {
                ItemConfig.ResetCache();
            }
            public override int GetHashCode()
            {
                return base.GetHashCode();
            }
            public override bool Equals(object obj)
            {
                if (obj is ItemBot other)
                {
                    return this == other;
                }
                return base.Equals(obj);
            }
            public Item CreateItem()
            {
                return ItemConfig.CreateItem(Amount);
            }

            public static bool operator ==(ItemBot left, ItemBot right)
            {
                if (left is null) return right is null;
                if (right is null) return false;
                if (left.CanGiveRespawn && right.CanGiveRespawn)
                    return left.ItemConfig.GetItemDefinition() == right.ItemConfig.GetItemDefinition() && left.ItemConfig.SkinID == right.ItemConfig.SkinID;

                return ReferenceEquals(left, right);
            }
            public static bool operator !=(ItemBot left, ItemBot right)
            {
                return !(left == right);
            }

        }
        public struct ItemSetup
        {
            [JsonProperty(RU ? "ShortName или ID предмета" : "Item shortname or ID")]
            public string shortNameOrId;

            [JsonProperty(RU ? "Название предмета (оставьте пустым для стандартного)" : "Item name (leave empty for default)")]
            public string name;

            [JsonProperty(RU ? "Скин предмета" : "Item skin")]
            public ulong SkinID;

            [JsonProperty(RU ? "Включить шанс выпадения при смерти?" : "Enable chance of drop on death?")]
            public bool enableDropChance;

            [JsonProperty(RU ? "Шанс выпадения при смерти (0-100)" : "Chance of drop on death (0-100)")]
            public int dropChance;

            [JsonProperty(RU ? "Дополнения" : "Attachments")]
            public List<AttachmentItemSetup> attachments;

            public struct AttachmentItemSetup
            {
                [JsonProperty(RU ? "ShortName или ID предмета" : "Item shortname or ID")]
                public string shortNameOrId;

                [JsonProperty(RU ? "Скин предмета" : "Item skin")]
                public ulong SkinID;

                public AttachmentItemSetup(string shortNameOrId, ulong skin)
                {
                    this.shortNameOrId = shortNameOrId;
                    this.SkinID = skin;
                }

                public Item CreateItem(int amount)
                {
                    if (string.IsNullOrEmpty(shortNameOrId)) return null;
                    if (amount < 1) amount = 1;
                    ItemDefinition def = FindExactItem(shortNameOrId);
                    Item result = def != null ? ItemManager.Create(def, amount, SkinID) : null;
                    if (result == null) Debug.LogWarning("Item [{0}] not created", shortNameOrId);
                    return result;
                }
                public ItemDefinition GetExactItemDefinition() => FindExactItem(shortNameOrId);
            }

            [JsonIgnore] private ItemDefinition _def;

            public ItemSetup(string shortNameOrId, ulong skin)
            {
                this.shortNameOrId = shortNameOrId;
                this.name = "";
                this.SkinID = skin;
                this.attachments = new List<AttachmentItemSetup>();
                this.dropChance = 100;
                _def = null;
                enableDropChance = false;
            }

            public Item CreateItem(int amount)
            {
                if (string.IsNullOrEmpty(shortNameOrId)) return null;
                amount = Mathf.Max(1, amount);
                Item result = null;
                ItemDefinition def = GetItemDefinition();
                if (def != null) result = ItemManager.Create(def, amount, SkinID);
                if (result != null && !string.IsNullOrEmpty(name)) result.name = name;

                if (result == null) Debug.LogWarning("Item [{0}] not created", shortNameOrId);
                else if(attachments != null)
                {
                    if (attachments.Count != 0) EnsureArmorSlots(result, attachments.Count);
                    if (attachments.Count != 0 && result.contents != null)
                    {
                        foreach(var attachment in attachments)
                        {
                            var attachmentItem = attachment.CreateItem(1);
                            if (attachmentItem != null && !attachmentItem.MoveToContainer(result.contents)) attachmentItem.Remove();
                        }

                        if (result.GetHeldEntity() is BaseProjectile projectile) projectile.SetLightsOn(true);
                    }
                }

                return result;
            }
            public static bool EnsureArmorSlots(Item item, int count)
            {
                if (item?.info == null || count <= 0) return false;
                if (item.contents != null) return true;
                if (item.info.GetComponent<ItemModContainerArmorSlot>() is not ItemModContainerArmorSlot armorSlot) return false;
                armorSlot.SetSlotAmount(item, Mathf.Min(count, armorSlot.MaxSlots));
                return item.contents != null;
            }
            public ItemDefinition GetItemDefinition()
            {
                if (_def != null) return _def;
                if (string.IsNullOrEmpty(shortNameOrId)) return null;
                return _def = NPCsController.ResolveItemDefinition(shortNameOrId);
            }
            public void ResetCache() => _def = null;
        }
        public struct LootItemSetup
        {
            [JsonProperty(RU ? "Предмет" : "Item")]
            public ItemSetup Item;

            [JsonProperty(RU ? "Количество" : "Amount")]
            public int Amount;
        }
        public struct DeathItemSetup
        {
            [JsonProperty(RU ? "ShortName или ID предмета" : "Item shortname or ID")]
            public string shortNameOrId;

            [JsonProperty(RU ? "Скин предмета" : "Item skin")]
            public ulong SkinID;

            [JsonIgnore] private ItemDefinition _def;

            public DeathItemSetup(string shortNameOrId, ulong skin)
            {
                this.shortNameOrId = shortNameOrId;
                SkinID = skin;
                _def = null;
            }
            public ItemDefinition GetItemDefinition()
            {
                if (_def != null) return _def;
                if (string.IsNullOrEmpty(shortNameOrId)) return null;
                return _def = NPCsController.ResolveItemDefinition(shortNameOrId);
            }
            public void ResetCache() => _def = null;
        }
        public class SetupPhrase
        {
            [JsonProperty(RU ? "Использовать голосовые фразы?" : "Use voice phrases?")]
            public bool Enabled = false;

            [JsonProperty(RU ? "Фразы для состояния добытчика - Miner" : "Phrases for the Miner state")]
            public SetupPhraseMinerState MinerPhrases = new();

            [JsonProperty(RU ? "Фразы для состояния охотника - Hunter" : "Phrases for the Hunter state")]
            public SetupPhraseHunterState HunterPhrases = new();

            [JsonProperty(RU ? "Фразы для состояния боя с игроками и НПС" : "Phrases for the Fight state")]
            public SetupPhraseAttackerState AttackerPhrases = new();

            [JsonProperty(RU ? "Фразы для состояния исследователя - Researcher" : "Phrases for the Researcher state")]
            public SetupPhraseResearcherState ResearcherPhrases = new();

            [JsonProperty(RU ? "Фразы при создании контейнера с ресурсами" : "Phrases when creating a container with resources")]
            public Phrases FullState = new();

            [JsonProperty(RU ? "Фразы при переработке" : "Phrases when recycling")]
            public Phrases RecyclerState = new();

            [JsonProperty(RU ? "Фразы при лечении" : "Phrases when healing")]
            public Phrases MedicalState = new();

            public class SetupPhraseMinerState
            {
                [JsonProperty(RU ? "Фразы при подборе ресурсов" : "Phrases when picking up resources")]
                public Phrases PhrasesPickupCollectable;

                [JsonProperty(RU ? "Фразы при подборе предметов" : "Phrases when picking up items")]
                public Phrases PhrasesPickupItem;

                [JsonProperty(RU ? "Фразы при добыче деревьев" : "Phrases when gathering trees")]
                public Phrases PhrasesMiningTree;

                [JsonProperty(RU ? "Фразы при добыче руды" : "Phrases when mining ore")]
                public Phrases PhrasesMiningOre;

                [JsonProperty(RU ? "Фразы при обыскивании контейнеров" : "Phrases when looting containers")]
                public Phrases PhrasesLooting;

                [JsonProperty(RU ? "Фразы при разбивании контейнеров(бочки, знаки и тд.)" : "Phrases when breaking containers (barrels, signs and etc.)")]
                public Phrases PhrasesBreaking;

                [JsonProperty(RU ? "Фразы при обыскивании трупов" : "Phrases when looting corpses")]
                public Phrases PhrasesLootingCorpse;

                [JsonProperty(RU ? "Фразы при освежевании трупов" : "Phrases when harvesting corpses")]
                public Phrases PhrasesButcherCorpse;
            }
            public class SetupPhraseResearcherState
            {
                [JsonProperty(RU ? "Фразы перед началом движения к точке рт" : "Phrases before starting to move to the monument point")]
                public Phrases PhrasesBeforeMove;

                [JsonProperty(RU ? "Фразы при достижении позиции" : "Phrases when reaching the destination")]
                public Phrases PhrasesAfterMove;
            }
            public class SetupPhraseHunterState
            {
                [JsonProperty(RU ? "Фразы перед началом атаки" : "Phrases before starting to attack")]
                public Phrases PhrasesStartAttack;
            }
            public class SetupPhraseAttackerState
            {
                [JsonProperty(RU ? "Фразы перед началом атаки" : "Phrases before starting to attack")]
                public Phrases PhrasesStartAttack;

                [JsonProperty(RU ? "Фразы когда бот не видит цель атаки" : "Phrases when the bot does not see the target")]
                public Phrases PhrasesNotVisibleTarget;

                [JsonProperty(RU ? "Фразы когда бот убегает от атакующего" : "Phrases when the bot runs away from the attacker")]
                public Phrases PhrasesRunAway;
            }

        }

        protected override void LoadDefaultConfig() => config = Configuration.GetDefault();
        protected override void LoadConfig()
        {
            base.LoadConfig();
            if (config == null)
            {
                LoadConfig<RoamingNPCs, Configuration>(this, LoadDefaultConfig, ref config);
            }
            SaveConfig();
        }
        protected override void SaveConfig()
        {
            Config.WriteObject(config);
            SaveDataConfig(this, config);
        }
        #endregion

        #region Data
        public class RoamingBotData
        {
            [JsonProperty("uid")]
            public ulong SavedUserId;
            [JsonProperty("dn", NullValueHandling = NullValueHandling.Ignore)]
            public string DisplayName;
            [JsonProperty("x")]
            public float X;
            [JsonProperty("y")]
            public float Y;
            [JsonProperty("z")]
            public float Z;
            [JsonProperty("hp")]
            public float Health;
            [JsonProperty("rr", NullValueHandling = NullValueHandling.Ignore)]
            public Dictionary<int, int> RequiredResources;
            [JsonProperty("main", NullValueHandling = NullValueHandling.Ignore)]
            public List<NpcInventorySerializer.SavedItemData> Main;
            [JsonProperty("belt", NullValueHandling = NullValueHandling.Ignore)]
            public List<NpcInventorySerializer.SavedItemData> Belt;
            [JsonProperty("wear", NullValueHandling = NullValueHandling.Ignore)]
            public List<NpcInventorySerializer.SavedItemData> Wear;
            [JsonProperty("eh", NullValueHandling = NullValueHandling.Ignore)]
            public string EquipHash;
            [JsonProperty("st", NullValueHandling = NullValueHandling.Ignore)]
            public List<ulong> Containers;

            [JsonIgnore]
            public Vector3 Position => new Vector3(X, Y, Z);
            [JsonIgnore]
            public bool HasInventory => Main != null || Belt != null || Wear != null;

            public static RoamingBotData From(RoamingNpc npc)
            {
                return new RoamingBotData
                {
                    SavedUserId = npc.userID,
                    DisplayName = npc.displayName,
                    X = npc.transform.position.x,
                    Y = npc.transform.position.y,
                    Z = npc.transform.position.z,
                    Health = npc.Health(),
                    RequiredResources = npc.RequiredResources != null && npc.RequiredResources.Count > 0
                        ? new Dictionary<int, int>(npc.RequiredResources) : null,
                    Main = NpcInventorySerializer.SaveContainer(npc.inventory.containerMain),
                    Belt = NpcInventorySerializer.SaveContainer(npc.inventory.containerBelt),
                    Wear = NpcInventorySerializer.SaveContainer(npc.inventory.containerWear),
                    EquipHash = npc.EquipHash,
                };
            }

            public RoamingBotData WithoutInventory()
            {
                return new RoamingBotData
                {
                    SavedUserId = SavedUserId,
                    DisplayName = DisplayName,
                    X = X,
                    Y = Y,
                    Z = Z,
                    Health = Health,
                    RequiredResources = RequiredResources,
                };
            }

            public static RoamingBotData FromDeath(RoamingNpc npc)
            {
                return new RoamingBotData
                {
                    SavedUserId = npc.userID,
                    DisplayName = npc.displayName,
                };
            }

            public void RestoreTo(RoamingNpc npc)
            {
                if (!string.IsNullOrEmpty(DisplayName) && !HasPresetName(npc.ConfigNPC as BotSetup)) npc.displayName = DisplayName;
                if (Main != null) NpcInventorySerializer.RestoreContainer(npc.inventory.containerMain, Main);
                if (Belt != null) NpcInventorySerializer.RestoreContainer(npc.inventory.containerBelt, Belt);
                if (Wear != null) NpcInventorySerializer.RestoreContainer(npc.inventory.containerWear, Wear);
                RestoreArmorInserts(npc.inventory.containerMain, Main);
                RestoreArmorInserts(npc.inventory.containerBelt, Belt);
                RestoreArmorInserts(npc.inventory.containerWear, Wear);
                if (Health > 0f) npc.SetHealth(Mathf.Min(Health, npc.MaxHealth()));
                if (RequiredResources != null && RequiredResources.Count > 0)
                    npc.RequiredResources = new Dictionary<int, int>(RequiredResources);
            }

            private static void RestoreArmorInserts(ItemContainer container, List<NpcInventorySerializer.SavedItemData> items)
            {
                if (container == null || items == null) return;
                for (int i = 0; i < items.Count; i++)
                {
                    NpcInventorySerializer.SavedItemData data = items[i];
                    if (data?.Mods == null || data.Mods.Count == 0) continue;
                    Item item = container.GetSlot(data.Position);
                    if (item == null || item.info.itemid != data.ItemId || item.contents != null) continue;
                    if (!ItemSetup.EnsureArmorSlots(item, data.Mods.Count)) continue;
                    for (int m = 0; m < data.Mods.Count; m++)
                    {
                        NpcInventorySerializer.SavedItemData modData = data.Mods[m];
                        if (modData == null || modData.ItemId == 0 || modData.Amount == 0) continue;
                        Item mod = ItemManager.CreateByItemID(modData.ItemId, modData.Amount, modData.SkinId);
                        if (mod == null) continue;
                        if (mod.hasCondition)
                        {
                            if (modData.MaxCondition > 0f)
                            {
                                mod.maxCondition = modData.MaxCondition;
                                mod.condition = modData.Condition;
                            }
                        }
                        if (!mod.MoveToContainer(item.contents, modData.Position, false) && !mod.MoveToContainer(item.contents)) mod.Remove();
                    }
                    item.MarkDirty();
                }
            }
        }
        #endregion

        #region Init
        private void Init()
        {
            instance = this;
        }
        private void OnServerInitialized()
        {
            LoadNicknames();
            foreach (BaseNetworkable entity in BaseNetworkable.serverEntities)
                if (entity is Recycler recycler) _recyclers.Add(recycler);
            if (Interface.Oxide.DataFileSystem.ExistsDatafile(DataFilePath))
            {
                Dictionary<string, List<RoamingBotData>> saved = null;
                try
                {
                    saved = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, List<RoamingBotData>>>(DataFilePath);
                }
                catch (Exception ex)
                {
                    Debug.LogError<RoamingNPCs>("Failed to read saved bots from '{0}' - starting without them (corrupt or old data file format): {1}",
                        DataFilePath, ex.Message);
                    BackupCorruptDataFile();
                }
                if (saved != null)
                {
                    foreach (var kv in saved)
                    {
                        object validateResult = Interface.CallHook("OnRoamingNPCDataValidate", kv.Key, kv.Value);
                        if (validateResult is bool isValid && !isValid)
                        {
                            foreach (RoamingBotData data in kv.Value) ReleaseQueuedId(data);
                            Interface.CallHook("OnRoamingNPCRemove", kv.Key);
                            continue;
                        }
                        _savedBotData[kv.Key] = new Queue<RoamingBotData>(kv.Value);
                        foreach (RoamingBotData data in kv.Value)
                        {
                            if (data.SavedUserId == 0) continue;
                            UserIdPool.Instance?.ReserveUserId(data.SavedUserId);
                            RestoreContainers(data);
                        }
                    }
                }
            }
            InitAllSetups();
            foreach (var kv in config.bots)
            {
                if (kv.Value.Enable) SpawnBots(kv.Key, kv.Value);
            }
            var orphanKeys = new List<string>();
            foreach (var kv in _savedBotData)
                if (kv.Value.Count > KeptSnapshots(kv.Key)) orphanKeys.Add(kv.Key);
            for (int i = 0; i < orphanKeys.Count; i++)
            {
                TrimSavedData(orphanKeys[i], KeptSnapshots(orphanKeys[i]));
                Interface.CallHook("OnRoamingNPCRemove", orphanKeys[i]);
            }
            Interface.CallHook("InitRoamingBots");
        }
        private int KeptSnapshots(string name)
        {
            BotSetup setup = config.GetSetup(name);
            return setup != null && setup.Enable ? Mathf.Max(0, setup.GetAmount() - GetPresetBots(name).Count) : 0;
        }
        private void OnServerSave() => SaveBots();
        private void OnNewSave(string filename)
        {
            ClearSavedBotData();
            Interface.Oxide.DataFileSystem.WriteObject(DataFilePath, new Dictionary<string, List<RoamingBotData>>());
        }
        private void ClearSavedBotData()
        {
            if (_savedBotData.Count == 0) return;
            var keys = new List<string>(_savedBotData.Keys);
            foreach (Queue<RoamingBotData> queue in _savedBotData.Values)
            {
                foreach (RoamingBotData data in queue) ReleaseQueuedId(data);
            }
            _savedBotData.Clear();
            for (int i = 0; i < keys.Count; i++)
                Interface.CallHook("OnRoamingNPCRemove", keys[i]);
        }
        private void ReleaseQueuedId(RoamingBotData data)
        {
            if (data == null || data.SavedUserId == 0 || _spawnedBots.ContainsKey(data.SavedUserId)) return;
            UserIdPool.Instance?.ReleaseUserId(data.SavedUserId);
            ForgetContainers(data.SavedUserId);
        }
        private void ForgetContainers(ulong userId)
        {
            if (!_botStashes.TryGetValue(userId, out List<BaseEntity> list)) return;
            for (int i = 0; i < list.Count; i++) if (list[i] != null) _stashOwner.Remove(list[i]);
            _botStashes.Remove(userId);
        }
        private List<ulong> ContainerIds(ulong userId)
        {
            if (!_botStashes.TryGetValue(userId, out List<BaseEntity> list)) return null;
            List<ulong> ids = null;
            for (int i = 0; i < list.Count; i++)
                if (list[i].IsValid()) (ids ??= new List<ulong>()).Add(list[i].net.ID.Value);
            return ids;
        }
        private void RestoreContainers(RoamingBotData data)
        {
            if (data.Containers == null) return;
            for (int i = 0; i < data.Containers.Count; i++)
                if (BaseNetworkable.serverEntities.Find(new NetworkableId(data.Containers[i])) is StorageContainer container && !container.enableSaving)
                    RegisterBotStash(data.SavedUserId, container);
        }
        private void OnEntityTakeDamage(BaseCombatEntity target, HitInfo info)
        {
            if (target == null || info == null) return;
            if (info.InitiatorPlayer is RoamingNpc attacker && target != attacker)
            {
                BotSetup cfg = attacker.ConfigNPC as BotSetup;
                if (cfg != null)
                {
                    float scale = GetScaleDamageTo(cfg, target);
                    if (scale != 1f) info.damageTypes.ScaleAll(scale);
                }
                return;
            }
            if (target is RoamingNpc victim)
            {
                BotSetup cfg = victim.ConfigNPC as BotSetup;
                if (cfg == null) return;
                BaseEntity initiator = info.Initiator;
                if (initiator == null || initiator == victim)
                {
                    info.damageTypes.Scale(DamageType.Drowned, victim.IsSwimming() ? cfg.RateSelfDamageFromWater() : 0f);
                    return;
                }
                float scale = GetScaleDamageFrom(cfg, initiator);
                if (scale != 1f) info.damageTypes.ScaleAll(scale);
            }
        }
        private void SaveBots(bool force = false)
        {
            if (!force && _spawnedBots.Count == 0 && _savedBotData.Count == 0) return;
            var saveData = new Dictionary<string, List<RoamingBotData>>();
            var written = new HashSet<ulong>();
            foreach (var kv in _spawnedBots)
            {
                if (!kv.Value.IsValid()) continue;
                string name = kv.Value.SetupName;
                if (!saveData.TryGetValue(name, out List<RoamingBotData> list))
                    saveData[name] = list = new List<RoamingBotData>();
                RoamingBotData live = RoamingBotData.From(kv.Value);
                live.Containers = ContainerIds(kv.Key);
                list.Add(live);
                written.Add(kv.Key);
            }
            foreach (var kv in _savedBotData)
            {
                foreach (RoamingBotData data in kv.Value)
                {
                    if (data == null || (data.SavedUserId != 0 && !written.Add(data.SavedUserId))) continue;
                    data.Containers = ContainerIds(data.SavedUserId);
                    if (!saveData.TryGetValue(kv.Key, out List<RoamingBotData> list))
                        saveData[kv.Key] = list = new List<RoamingBotData>();
                    list.Add(data);
                }
            }
            Interface.Oxide.DataFileSystem.WriteObject(DataFilePath, saveData);
        }
        private void BackupCorruptDataFile()
        {
            try
            {
                string path = Interface.Oxide.DataFileSystem.GetFile(DataFilePath).Filename;
                if (!File.Exists(path)) return;
                string backup = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fffffff");
                File.Move(path, backup);
                Debug.LogWarning<RoamingNPCs>("Corrupt bots data file saved as '{0}'", backup);
            }
            catch (Exception ex)
            {
                Debug.LogError<RoamingNPCs>("{0}", ex);
            }
        }
        private static float GetScaleDamageTo(BotSetup cfg, BaseEntity target)
        {
            if (target is BasePlayer p) return p.IsNpc ? cfg.RateDamageToNPC() : cfg.RateDamageToPlayer();
            if (target is BaseAnimalNPC) return cfg.RateDamageToAnimals();
            if (target is BaseNPC2 npc2) return npc2.IsAnimal ? cfg.RateDamageToAnimals() : cfg.RateDamageToNPC();
            return 1f;
        }
        private static float GetScaleDamageFrom(BotSetup cfg, BaseEntity initiator)
        {
            if (initiator is BasePlayer p) return p.IsNpc ? cfg.RateSelfDamageFromNPC() : cfg.RateSelfDamageFromPlayer();
            if (initiator is BaseAnimalNPC) return cfg.RateSelfDamageFromAnimals();
            if (initiator is BaseNPC2 npc2) return npc2.IsAnimal ? cfg.RateSelfDamageFromAnimals() : cfg.RateSelfDamageFromNPC();
            return 1f;
        }
        private void Unload()
        {
            _unloading = true;
            SaveBots();
            if (_spawnedBots.Count > 0)
            {
                var toKill = new List<RoamingNpc>(_spawnedBots.Values);
                for (int i = 0; i < toKill.Count; i++)
                {
                    if (!toKill[i].IsValid()) continue;
                    UserIdPool.Instance?.DieUserId(toKill[i].userID);
                    toKill[i].KillNPC();
                }
            }
            _spawnedBots.Clear();
            ClearSavedBotData();
            CancelScheduledRespawns(null);
            _presetAliases.Clear();
            _botStashes.Clear();
            _stashOwner.Clear();
            visibleAdmins.Clear();
            visibleAdminsStash.Clear();
            this.ClearAllPooledCollection(out _);
            instance = null;
        }
        #endregion

        #region API

        public static ItemDefinition FindExactItem(string shortNameOrId)
        {
            if (string.IsNullOrEmpty(shortNameOrId)) return null;
            ItemDefinition result = null;
            if (int.TryParse(shortNameOrId, out int id)) result = ItemManager.FindItemDefinition(id);
            return result ?? ItemManager.FindItemDefinition(shortNameOrId);
        }

        private int GetRNPCsAmount() => _spawnedBots.Count;

        private bool IsRNPC(BasePlayer player)
        {
            if (player == null) return false;
            return _spawnedBots.ContainsKey(player.userID);
        }

        private List<BasePlayer> GetRNPCs()
        {
            var result = new List<BasePlayer>(_spawnedBots.Count);
            foreach (RoamingNpc npc in _spawnedBots.Values)
                result.Add(npc);
            return result;
        }

        private List<BasePlayer> GetRNPCsByPreset(string presetName)
        {
            var result = new List<BasePlayer>();
            foreach (RoamingNpc npc in _spawnedBots.Values)
            {
                if (npc.SetupName == presetName) result.Add(npc);
            }
            return result;
        }

        private BasePlayer GetRNPC(ulong userId)
        {
            _spawnedBots.TryGetValue(userId, out RoamingNpc npc);
            return npc;
        }

        private void LoadNicknames()
        {
            try
            {
                if (Interface.Oxide.DataFileSystem.ExistsDatafile(NicknamesPath))
                {
                    _nicknames = Interface.Oxide.DataFileSystem.ReadObject<List<string>>(NicknamesPath) ?? new List<string>();
                }
                else
                {
                    _nicknames = new List<string>
                    {
                        "xX_NightRaider_Xx", "Pr0_Survivor", "AK47_God", "ToxicRaider99", "PvP_Machine",
                        "BloodBath_PvP", "L33tRust3r", "Cr1mson_Raider", "G0dMode_Rust", "Fr4gs4Days",
                        "MLG_Rustard", "YourBaseDead", "T0xicLegacy", "RustEdge_Pro", "PvPKing2024",
                        "NightCrawler_PvP", "OneSh0tOneKill", "xX_R4ID3R_Xx", "DefinitelyNotCheating", "NakedOnBeach",
                        "CantFindMyRock", "StoneSpearOnly", "JustAFarmer", "IPromiseImFriendly", "PleaseNoRaid",
                        "MyStoneLeg", "BlameTheLag", "StoneSpearsGang", "JustPassingThrough", "IFoundAGun",
                        "NakedWithRock", "TouchGrass_Later", "YourNeighbor_Fr", "JustWantToFarm", "LootGoblin420",
                        "SleepingInBox", "NotARaider_Trust", "FriendlyNaked", "VonKrauss", "Eldritch_Warden",
                        "Sir_Wrecksalot", "Theodric", "Magistrate", "IronCrown", "GrimHarvest",
                        "WarlordAsh", "StoneVeil", "NorthernMercenary", "OldBlood", "Warpath",
                        "IronwoodRex", "DuskWarden", "SilverFang", "Ironpelt", "ColdHarbor",
                        "GraniteFist", "Voidwalker", "CapnRust", "BreadLoafSimon", "FishWithLegs",
                        "YourMomsFridge", "NoodleArms69", "DefinitelyATree", "SadCactus", "CryptoFarmer",
                        "HelicopterJohn", "PotatoWithWings", "RealHuman_NotBot", "SleepyPancake", "TruckNutz_Official",
                        "NoodleBoy99", "GarbageTruck_IRL", "WetSockEnergy", "FrankFromAccounting", "LiterallyJustPete",
                        "OnionRings_PvP", "Schmedley", "BobTheRaider", "player29183712", "DefaultGuy",
                        "gamr2007", "Newbie_lol", "first_rust_lol", "idk_rust", "iamjohn2009",
                        "xDavexx", "LOL_ImNew", "Please_help", "player_1122", "RustBeginner",
                        "ConfusedPlayer", "JustStarted99", "MyFirstRust", "WhereDoIGo", "CanIJoinUrTeam",
                        "NeedFriends_pls", "FoundThisGame", "WhatIsRust"
                    };
                    Interface.Oxide.DataFileSystem.WriteObject(NicknamesPath, _nicknames);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError<RoamingNPCs>("Failed to read nicknames from '{0}' - bots get preset names only: {1}", NicknamesPath, ex.Message);
            }
        }
        internal static bool HasPresetName(BotSetup setup) => !string.IsNullOrWhiteSpace(setup?.Name);
        private string GetRandomNickname()
        {
            if (_nicknames.Count == 0) return null;
            return _nicknames[Random.Range(0, _nicknames.Count)];
        }

        private bool SetRoamingNPCRequiredResources(BasePlayer player, Dictionary<int, int> required)
        {
            if (player is not RoamingNpc bot) return false;
            bot.RequiredResources = required != null ? new Dictionary<int, int>(required) : new Dictionary<int, int>();
            return true;
        }
        private bool ClearRoamingNPCRequiredResources(BasePlayer player)
        {
            if (player is not RoamingNpc bot) return false;
            bot.RequiredResources?.Clear();
            return true;
        }
        private Dictionary<int, int> GetRoamingNPCRequiredResources(BasePlayer player)
        {
            if (player is not RoamingNpc bot || bot.RequiredResources == null) return null;
            return new Dictionary<int, int>(bot.RequiredResources);
        }

        public bool IsBotInCombat(BasePlayer player)
        {
            if (player is not RoamingNpc bot) return false;
            return bot.brain?.StateMachine?.GetCurrentState() is BattleFsmState;
        }
        private bool AlertBotToTarget(BasePlayer player, BaseCombatEntity target)
        {
            if (player is not RoamingNpc bot || !target.IsValid()) return false;
            if (bot.brain is not RoamingBrain rb) return false;
            rb.OnAttackEnemy(target);
            return true;
        }
        private BaseEntity GetBotGatherTarget(BasePlayer player)
        {
            if (player is not RoamingNpc bot) return null;
            if (bot.brain?.StateMachine?.GetCurrentState() is MinerFsmStateBase miner)
                return miner.CurrentMiningTarget;
            return null;
        }
        public string GetBotStateName(BasePlayer player)
        {
            if (player is not RoamingNpc bot) return null;
            return bot.brain?.StateMachine?.CurrentStateName;
        }

        #endregion

        #region Preset API
        private static readonly JsonSerializerSettings EquipHashSettings = new JsonSerializerSettings { ContractResolver = new CustomContractResolver(), Formatting = Formatting.None };

        public void SavePresets() => SaveConfig();

        public bool RenamePreset(string oldName, string newName)
        {
            if (config?.bots == null || string.IsNullOrEmpty(oldName) || string.IsNullOrWhiteSpace(newName) || oldName == newName) return false;
            if (!config.bots.TryGetValue(oldName, out BotSetup setup) || config.bots.ContainsKey(newName)) return false;
            config.bots.Remove(oldName);
            config.bots[newName] = setup;
            foreach (RoamingNpc bot in _spawnedBots.Values)
            {
                if (bot != null && bot.SetupName == oldName) bot.SetupName = newName;
            }
            if (_savedBotData.TryGetValue(oldName, out Queue<RoamingBotData> queue))
            {
                _savedBotData.Remove(oldName);
                if (_savedBotData.TryGetValue(newName, out Queue<RoamingBotData> existing))
                {
                    foreach (RoamingBotData data in queue) existing.Enqueue(data);
                }
                else _savedBotData[newName] = queue;
            }
            for (int i = 0; i < _scheduledRespawns.Count; i++)
            {
                if (_scheduledRespawns[i].SetupName == oldName) _scheduledRespawns[i].SetupName = newName;
            }
            foreach (string alias in new List<string>(_presetAliases.Keys))
            {
                if (_presetAliases[alias] == oldName) _presetAliases[alias] = newName;
            }
            _presetAliases.Remove(newName);
            _presetAliases[oldName] = newName;
            SaveBots(true);
            Interface.CallHook("OnRoamingNPCPresetRenamed", oldName, newName);
            return true;
        }

        public bool RemovePreset(string name)
        {
            if (config?.bots == null || string.IsNullOrEmpty(name) || !config.bots.ContainsKey(name)) return false;
            CancelScheduledRespawns(name);
            List<RoamingNpc> bots = GetPresetBots(name);
            for (int i = 0; i < bots.Count; i++) DespawnWithoutRespawn(bots[i]);
            if (_savedBotData.TryGetValue(name, out Queue<RoamingBotData> queue))
            {
                _savedBotData.Remove(name);
                foreach (RoamingBotData data in queue) ReleaseQueuedId(data);
            }
            config.bots.Remove(name);
            foreach (string alias in new List<string>(_presetAliases.Keys))
            {
                if (_presetAliases[alias] == name) _presetAliases.Remove(alias);
            }
            _presetAliases.Remove(name);
            SaveBots(true);
            Interface.CallHook("OnRoamingNPCPresetRemoved", name);
            return true;
        }

        public int ApplyPresetNow(string name)
        {
            BotSetup preset = config?.GetSetup(name);
            if (preset == null) return 0;
            int count = 0;
            List<RoamingNpc> bots = GetPresetBots(name);
            for (int i = 0; i < bots.Count; i++)
            {
                if (ReequipBot(bots[i], name, preset)) count++;
            }
            return count;
        }

        private const float SyncSpawnInterval = 0.2f;
        public int SyncPresetAmount(string name)
        {
            BotSetup setup = config?.GetSetup(name);
            if (setup == null || !setup.Enable) return 0;
            int target = setup.GetAmount();
            List<RoamingNpc> live = GetPresetBots(name);
            int pending = GetPendingRespawns(name);
            int excess = live.Count + pending - target;
            int change = 0;
            if (excess > 0)
            {
                int cancel = Mathf.Min(excess, pending);
                if (cancel > 0)
                {
                    CancelScheduledRespawns(name, cancel);
                    excess -= cancel;
                    change -= cancel;
                }
                if (excess > 0)
                {
                    List<KeyValuePair<int, RoamingNpc>> ordered = new(live.Count);
                    for (int i = 0; i < live.Count; i++) ordered.Add(new KeyValuePair<int, RoamingNpc>(GetRemovalPriority(live[i]), live[i]));
                    ordered.Sort((a, b) => a.Key.CompareTo(b.Key));
                    for (int i = 0; i < excess && i < ordered.Count; i++)
                    {
                        DespawnWithoutRespawn(ordered[i].Value);
                        change--;
                    }
                }
            }
            else if (excess < 0)
            {
                for (int i = 0; i < -excess; i++) ScheduleRespawn(name, (i + 1) * SyncSpawnInterval);
                change = -excess;
            }
            TrimSavedData(name, Mathf.Max(0, target - GetPresetBots(name).Count));
            return change;
        }

        public int GetPendingRespawns(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            int count = 0;
            for (int i = 0; i < _scheduledRespawns.Count; i++)
            {
                if (_scheduledRespawns[i].SetupName == name) count++;
            }
            return count;
        }

        public string GetEquipHash(BotSetup equipSource, BotSetup flagsFrom = null)
        {
            if (equipSource == null) return null;
            flagsFrom ??= equipSource;
            EquipHashData data = new EquipHashData
            {
                Wear = equipSource.Wear?.items,
                WearLock = flagsFrom.Wear?.CanLock == true,
                Ore = equipSource.ItemsMiningOre?.Items,
                OreRandom = flagsFrom.ItemsMiningOre?.EnableRandomOrder == true,
                Tree = equipSource.ItemsMiningTree?.Items,
                TreeRandom = flagsFrom.ItemsMiningTree?.EnableRandomOrder == true,
                Weapons = equipSource.ItemsWeapon?.Items,
                WeaponsRandom = flagsFrom.ItemsWeapon?.EnableRandomOrder == true,
                UseAmmo = flagsFrom.ItemsWeapon?.CanUseAmmo == true,
                AmountAmmo = flagsFrom.ItemsWeapon?.AmountAmmo ?? 0,
                Butcher = equipSource.ItemsButcher?.Items,
                ButcherRandom = flagsFrom.ItemsButcher?.EnableRandomOrder == true,
                Medical = equipSource.ItemsMedical?.Items,
                MedicalRandom = flagsFrom.ItemsMedical?.EnableRandomOrder == true,
                Loot = equipSource.ItemsOnSpawn,
                DropBelt = flagsFrom.CanDropBeltInventory,
                Blacklist = flagsFrom.deathItemsBlacklist,
            };
            string json = JsonConvert.SerializeObject(data, EquipHashSettings);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= 1099511628211UL;
            }
            return hash.ToString("x16");
        }

        public bool RemoveBot(RoamingNpc bot)
        {
            if (bot == null || !_spawnedBots.TryGetValue(bot.userID, out RoamingNpc registered) || registered != bot) return false;
            DespawnWithoutRespawn(bot);
            return true;
        }

        private sealed class EquipHashData
        {
            public List<ItemSetup> Wear;
            public bool WearLock;
            public List<ItemBot> Ore;
            public bool OreRandom;
            public List<ItemBot> Tree;
            public bool TreeRandom;
            public List<WeaponItemBot> Weapons;
            public bool WeaponsRandom;
            public bool UseAmmo;
            public int AmountAmmo;
            public List<ItemBot> Butcher;
            public bool ButcherRandom;
            public List<AmountItemBot> Medical;
            public bool MedicalRandom;
            public List<LootItemSetup> Loot;
            public bool DropBelt;
            public List<DeathItemSetup> Blacklist;
        }
        private sealed class ScheduledRespawn
        {
            public string SetupName;
            public bool Cancelled;
            public Timer Timer;
        }
        private void ScheduleRespawn(string setupName, float delay)
        {
            ScheduledRespawn entry = new ScheduledRespawn { SetupName = setupName };
            _scheduledRespawns.Add(entry);
            entry.Timer = timer.Once(delay, () =>
            {
                _scheduledRespawns.Remove(entry);
                if (!entry.Cancelled) RespawnByName(entry.SetupName);
            });
        }
        private void CancelScheduledRespawns(string name, int max = int.MaxValue)
        {
            for (int i = _scheduledRespawns.Count - 1; i >= 0 && max > 0; i--)
            {
                ScheduledRespawn entry = _scheduledRespawns[i];
                if (name != null && entry.SetupName != name) continue;
                entry.Cancelled = true;
                if (entry.Timer != null && !entry.Timer.Destroyed) entry.Timer.Destroy();
                _scheduledRespawns.RemoveAt(i);
                max--;
            }
        }
        private List<RoamingNpc> GetPresetBots(string name)
        {
            List<RoamingNpc> result = new();
            foreach (RoamingNpc bot in _spawnedBots.Values)
            {
                if (bot.IsValid() && bot.SetupName == name) result.Add(bot);
            }
            return result;
        }
        private void DespawnWithoutRespawn(RoamingNpc bot)
        {
            if (bot == null) return;
            ulong id = bot.userID;
            bot.SkipDeathRespawn = true;
            if (_spawnedBots.TryGetValue(id, out RoamingNpc registered) && registered == bot) OnBotDied(bot);
            if (bot.IsValid()) bot.Kill();
            UserIdPool.Instance?.ReleaseUserId(id);
            ForgetContainers(id);
        }
        private void TrimSavedData(string name, int keep)
        {
            if (!_savedBotData.TryGetValue(name, out Queue<RoamingBotData> queue) || queue.Count <= keep) return;
            List<RoamingBotData> items = new(queue);
            queue.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                if (i < keep) queue.Enqueue(items[i]);
                else ReleaseQueuedId(items[i]);
            }
            if (queue.Count == 0) _savedBotData.Remove(name);
        }
        private static int GetRemovalPriority(RoamingNpc bot)
        {
            int priority = 0;
            if (bot.SecondsSinceAttacked < 30f) priority += 1000;
            if (bot.brain?.StateMachine?.GetCurrentState() is BattleFsmState battle && battle.CurrentEnemy.IsValid()) priority += 800;
            float nearest = float.MaxValue;
            foreach (BasePlayer player in BasePlayer.activePlayerList)
            {
                if (player == null || !player.IsAlive()) continue;
                float distance = Vector3.Distance(bot.transform.position, player.transform.position);
                if (distance < nearest) nearest = distance;
            }
            if (nearest < 100f) priority += 500;
            if (nearest < 30f) priority += 300;
            return priority;
        }
        private static BotSetup SelectEquipSource(RoamingNpc bot, string setupName, BotSetup preset)
        {
            BotSetup source = Interface.CallHook("OnRoamingNPCSelectEquipment", bot, setupName, preset) as BotSetup;
            if (source == null || source == preset) return preset;
            bool changed = SyncOrder(source.ItemsMiningOre, preset.ItemsMiningOre)
                | SyncOrder(source.ItemsMiningTree, preset.ItemsMiningTree)
                | SyncOrder(source.ItemsWeapon, preset.ItemsWeapon)
                | SyncOrder(source.ItemsButcher, preset.ItemsButcher)
                | SyncOrder(source.ItemsMedical, preset.ItemsMedical);
            if (changed || !source.IsInitialized) source.Init(setupName + " (equipment source)");
            return source;
        }
        private static bool SyncOrder<T>(ItemsList<T> target, ItemsList<T> from) where T : ItemBot
        {
            if (target == null || from == null || target.EnableRandomOrder == from.EnableRandomOrder) return false;
            target.EnableRandomOrder = from.EnableRandomOrder;
            return true;
        }
        private bool ReequipBot(RoamingNpc bot, string setupName, BotSetup preset)
        {
            if (!bot.IsValid() || bot.IsDead() || bot.inventory == null) return false;
            BotSetup source = SelectEquipSource(bot, setupName, preset);
            bot.EquipSource = source;
            bot.EquipHash = GetEquipHash(source, preset);
            if (!bot.EquipmentReady)
            {
                if (bot.PendingRestore?.HasInventory == true) bot.PendingRestore = bot.PendingRestore.WithoutInventory();
                return true;
            }
            PlayerInventory inventory = bot.inventory;
            bot.ClearEquipment();
            source.EquipContainers(inventory, preset);
            if (bot.IsWounded())
            {
                inventory.containerWear.SetLocked(true);
                if (!preset.CanDropBeltInventory) inventory.containerBelt.SetLocked(true);
            }
            bot.SendNetworkUpdate();
            return true;
        }

        public interface IPresetSettings
        {
            string Title { get; }

            object Get(string preset);

            void Set(string preset, object settings);

            string SharedTitle { get; }

            object GetShared();

            void SetShared(object settings);

            IReadOnlyList<string> Choices(string path);
        }

        private static readonly List<IPresetSettings> _presetSettings = new List<IPresetSettings>();

        public static IReadOnlyList<IPresetSettings> PresetSettings => _presetSettings;

        public static void AddPresetSettings(IPresetSettings settings)
        {
            if (settings != null && !_presetSettings.Contains(settings)) _presetSettings.Add(settings);
        }

        public static void RemovePresetSettings(IPresetSettings settings) => _presetSettings.Remove(settings);

        public static bool HasPresetSettings(IPresetSettings settings) => _presetSettings.Contains(settings);
        #endregion

        #region Hooks
        private void OnPlayerWound(BasePlayer player, HitInfo info)
        {
            if (player is not RoamingNpc bot) return;
            BotSetup cfg = bot.ConfigNPC as BotSetup;
            if (cfg == null) return;
            bot.TimesWoundedRoaming++;
            bot.inventory?.containerWear?.SetLocked(true);
            if (!cfg.CanDropBeltInventory) bot.inventory?.containerBelt?.SetLocked(true);
        }
        private void OnPlayerRecovered(BasePlayer player)
        {
            if (player is not RoamingNpc bot) return;
            BotSetup cfg = bot.ConfigNPC as BotSetup;
            if (cfg?.Wear?.CanLock != true) bot.inventory?.containerWear?.SetLocked(false);
            if (cfg?.CanDropBeltInventory == true) bot.inventory?.containerBelt?.SetLocked(false);
        }
        private object OnItemAction(Item item, string action, BasePlayer player)
        {
            if (item == null) return null;
            BasePlayer owner = item.GetOwnerPlayer();
            if (owner is not RoamingNpc bot) return null;
            BotSetup cfg = bot.ConfigNPC as BotSetup;
            if (cfg != null && cfg.InDeathBlackList(item)) return false;
            return null;
        }
        private void OnEntitySpawned(Recycler recycler) => _recyclers.Add(recycler);
        #endregion

        #region Localization
        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Rnpc.NoPermission"] = "Нет прав.",
                ["Rnpc.CmdList"] = "Команды: killall | reinit | checkpos | vis | stashvis | tp | totp",
                ["Rnpc.KilledBots"] = "Убито ботов: {0}",
                ["Rnpc.Reinitialized"] = "Боты переинициализированы.",
                ["Rnpc.CheckPos"] = "Нет воды: {0}\nНет монументов: {1}\nНет шкафов: {2}\nНет игроков: {3}",
                ["Rnpc.BotMarkersOff"] = "Маркеры ботов: выкл.",
                ["Rnpc.BotMarkersOn"] = "Маркеры ботов: вкл.",
                ["Rnpc.StashMarkersOff"] = "Маркеры тайников: выкл.",
                ["Rnpc.StashMarkersOn"] = "Маркеры тайников: вкл.",
                ["Rnpc.NoActiveBots"] = "Нет активных ботов.",
                ["Rnpc.BotsNotFound"] = "Боты не найдены.",
                ["Rnpc.BotTeleported"] = "Бот {0} телепортирован с {1:F1}м. NavMesh={2}",
                ["Rnpc.TeleportedToBot"] = "Перенесён к боту {0} (дистанция {1:F1}м).",
                ["Rnpc.UnknownCmd"] = "Неизвестная команда. Доступно: killall | reinit | checkpos | vis | stashvis | tp | totp",
                ["Rnpc.CmdManager"] = "manager — редактор пресетов (нужен RNPCs Manager Addon)",
                ["Rnpc.ManagerMissing"] = "RNPCs Manager Addon не загружен.",
                ["Rnpc.ManagerInGameOnly"] = "Редактор пресетов открывается только из игры.",
            }, this, "ru");
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Rnpc.NoPermission"] = "No permission.",
                ["Rnpc.CmdList"] = "Commands: killall | reinit | checkpos | vis | stashvis | tp | totp",
                ["Rnpc.KilledBots"] = "Bots killed: {0}",
                ["Rnpc.Reinitialized"] = "Bots reinitialized.",
                ["Rnpc.CheckPos"] = "No water: {0}\nNo monuments: {1}\nNo cupboards: {2}\nNo players: {3}",
                ["Rnpc.BotMarkersOff"] = "Bot markers: off.",
                ["Rnpc.BotMarkersOn"] = "Bot markers: on.",
                ["Rnpc.StashMarkersOff"] = "Stash markers: off.",
                ["Rnpc.StashMarkersOn"] = "Stash markers: on.",
                ["Rnpc.NoActiveBots"] = "No active bots.",
                ["Rnpc.BotsNotFound"] = "Bots not found.",
                ["Rnpc.BotTeleported"] = "Bot {0} teleported from {1:F1}m. NavMesh={2}",
                ["Rnpc.TeleportedToBot"] = "Teleported to bot {0} ({1:F1}m).",
                ["Rnpc.UnknownCmd"] = "Unknown command. Available: killall | reinit | checkpos | vis | stashvis | tp | totp",
                ["Rnpc.CmdManager"] = "manager - preset editor (requires RNPCs Manager Addon)",
                ["Rnpc.ManagerMissing"] = "RNPCs Manager Addon is not loaded.",
                ["Rnpc.ManagerInGameOnly"] = "The preset editor can only be opened in game.",
            }, this, "en");
        }
        private string L(IPlayer p, string key, params object[] args) => GetLangText(lang, this, p?.Id, key, args);
        #endregion
        #region Commands
        [Command("rnpc")]
        private void CmdRnpc(IPlayer iPlayer, string _, string[] args)
        {
            if (!IsAdmin(iPlayer.Id)) { iPlayer.Reply(L(iPlayer, "Rnpc.NoPermission")); return; }
            if (args.Length == 0)
            {
                iPlayer.Reply(L(iPlayer, "Rnpc.CmdList") + "\n" + L(iPlayer, "Rnpc.CmdManager") + AddonCommandsHelp(iPlayer));
                return;
            }
            string[] rest = new string[args.Length - 1];
            for (int i = 1; i < args.Length; i++) rest[i - 1] = args[i];
            switch (args[0].ToLower())
            {
                case "killall":
                    int killed = _spawnedBots.Count;
                    var killallSnapshot = new List<RoamingNpc>(_spawnedBots.Values);
                    for (int i = 0; i < killallSnapshot.Count; i++)
                        if (killallSnapshot[i].IsValid()) DespawnWithoutRespawn(killallSnapshot[i]);
                    _spawnedBots.Clear();
                    CancelScheduledRespawns(null);
                    ClearSavedBotData();
                    _botStashes.Clear();
                    _stashOwner.Clear();
                    SaveBots(true);
                    iPlayer.Reply(L(iPlayer, "Rnpc.KilledBots", killed));
                    break;
                case "reinit":
                    var reinitSnapshot = new List<RoamingNpc>(_spawnedBots.Values);
                    for (int i = 0; i < reinitSnapshot.Count; i++)
                        if (reinitSnapshot[i].IsValid()) DespawnWithoutRespawn(reinitSnapshot[i]);
                    _spawnedBots.Clear();
                    CancelScheduledRespawns(null);
                    InitAllSetups();
                    foreach (var kv in config.bots)
                    {
                        if (!kv.Value.Enable) continue;
                        SpawnBots(kv.Key, kv.Value);
                    }
                    iPlayer.Reply(L(iPlayer, "Rnpc.Reinitialized"));
                    break;
                case "checkpos":
                    BasePlayer admin = iPlayer.Object as BasePlayer;
                    if (admin == null) return;
                    Vector3 pos = admin.transform.position;
                    bool noWater = !WaterLevel.Test(pos, true, true, null);
                    bool noMonuments = Physics.OverlapSphere(pos, 50f, LayerMask.GetMask("Prevent Building")).Length == 0;
                    bool noPlayers = Physics.OverlapSphere(pos, 50f, LayerMask.GetMask("Player (Server)", "Player Movement")).Length == 0;
                    bool hasCupboard = false;
                    Collider[] cols = Physics.OverlapSphere(pos, 50f, LayerMask.GetMask("Default", "Construction", "Deployed"));
                    for (int i = 0; i < cols.Length; i++)
                    {
                        if (cols[i].ToBaseEntity() is BuildingPrivlidge) { hasCupboard = true; break; }
                    }
                    admin.ChatMessage(L(iPlayer, "Rnpc.CheckPos", noWater, noMonuments, !hasCupboard, noPlayers));
                    break;
                case "vis":
                    BasePlayer visPlayer = iPlayer.Object as BasePlayer;
                    if (visPlayer == null) return;
                    if (visibleAdmins.Contains(visPlayer.UserIDString))
                    {
                        visibleAdmins.Remove(visPlayer.UserIDString);
                        iPlayer.Reply(L(iPlayer, "Rnpc.BotMarkersOff"));
                    }
                    else
                    {
                        visibleAdmins.Add(visPlayer.UserIDString);
                        visPlayer.Invoke(() => RendererTextMarkerBots(visPlayer, 0.2f), 0.1f);
                        iPlayer.Reply(L(iPlayer, "Rnpc.BotMarkersOn"));
                    }
                    break;
                case "stashvis":
                    BasePlayer stashPlayer = iPlayer.Object as BasePlayer;
                    if (stashPlayer == null) return;
                    if (visibleAdminsStash.Contains(stashPlayer.UserIDString))
                    {
                        visibleAdminsStash.Remove(stashPlayer.UserIDString);
                        iPlayer.Reply(L(iPlayer, "Rnpc.StashMarkersOff"));
                    }
                    else
                    {
                        visibleAdminsStash.Add(stashPlayer.UserIDString);
                        stashPlayer.Invoke(() => RendererTextMarkerStashes(stashPlayer, 1f), 0.1f);
                        iPlayer.Reply(L(iPlayer, "Rnpc.StashMarkersOn"));
                    }
                    break;
                case "tp":
                    BasePlayer tpAdmin = iPlayer.Object as BasePlayer;
                    if (tpAdmin == null) return;
                    if (_spawnedBots.Count == 0)
                    {
                        iPlayer.Reply(L(iPlayer, "Rnpc.NoActiveBots"));
                        break;
                    }
                    Vector3 tpTarget = tpAdmin.transform.position;
                    RoamingNpc nearest = null;
                    float nearestDist = float.MaxValue;
                    foreach (RoamingNpc npc in _spawnedBots.Values)
                    {
                        if (!npc.IsValid()) continue;
                        float d = Vector3.Distance(npc.transform.position, tpTarget);
                        if (d < nearestDist)
                        {
                            nearestDist = d;
                            nearest = npc;
                        }
                    }
                    if (nearest == null)
                    {
                        iPlayer.Reply(L(iPlayer, "Rnpc.BotsNotFound"));
                        break;
                    }
                    bool tpOk = nearest.navigator?.Warp(tpTarget) ?? false;
                    iPlayer.Reply(L(iPlayer, "Rnpc.BotTeleported", nearest.displayName, nearestDist, tpOk));
                    break;
                case "totp":
                    BasePlayer toTpAdmin = iPlayer.Object as BasePlayer;
                    if (toTpAdmin == null) return;
                    if (_spawnedBots.Count == 0)
                    {
                        iPlayer.Reply(L(iPlayer, "Rnpc.NoActiveBots"));
                        break;
                    }
                    Vector3 toTpFrom = toTpAdmin.transform.position;
                    RoamingNpc toTpNearest = null;
                    float toTpDist = float.MaxValue;
                    foreach (RoamingNpc npc in _spawnedBots.Values)
                    {
                        if (!npc.IsValid()) continue;
                        float d = Vector3.Distance(npc.transform.position, toTpFrom);
                        if (d < toTpDist)
                        {
                            toTpDist = d;
                            toTpNearest = npc;
                        }
                    }
                    if (toTpNearest == null)
                    {
                        iPlayer.Reply(L(iPlayer, "Rnpc.BotsNotFound"));
                        break;
                    }
                    toTpAdmin.Teleport(toTpNearest.transform.position);
                    iPlayer.Reply(L(iPlayer, "Rnpc.TeleportedToBot", toTpNearest.displayName, toTpDist));
                    break;
                case "manager":
                    BasePlayer managerPlayer = iPlayer.Object as BasePlayer;
                    if (managerPlayer == null)
                    {
                        iPlayer.Reply(L(iPlayer, "Rnpc.ManagerInGameOnly"));
                        break;
                    }
                    if (Interface.CallHook("OnRoamingNPCManagerCommand", managerPlayer, rest) == null)
                        iPlayer.Reply(L(iPlayer, "Rnpc.ManagerMissing"));
                    break;
                default:
                    if (Interface.CallHook("OnRoamingNPCCommand", iPlayer, args[0].ToLower(), rest) != null) break;
                    iPlayer.Reply(L(iPlayer, "Rnpc.UnknownCmd") + "\n" + L(iPlayer, "Rnpc.CmdManager") + AddonCommandsHelp(iPlayer));
                    break;
            }
        }

        private static string AddonCommandsHelp(IPlayer iPlayer)
        {
            List<string> lines = new List<string>();
            Interface.CallHook("OnRoamingNPCCommandHelp", iPlayer, lines);
            return lines.Count == 0 ? string.Empty : "\n" + string.Join("\n", lines);
        }
        #endregion

        #region Methods
        public static int TakeDroppedLoot(BaseEntity source, ItemContainer destination, int maxOccupiedSlots, bool? valuableFirst = null)
        {
            if (source == null || source.IsDestroyed || destination?.playerOwner is not RoamingNpc bot || destination != bot.inventory.containerMain) return 0;
            int took = 0;
            if (source is DroppedItemContainer bag)
            {
                if (bag.inventory == null) return 0;
                took = bot.TakeLoot(bag.inventory, maxOccupiedSlots, valuableFirst: valuableFirst);
                if (!bag.IsDestroyed && bag.inventory.itemList.Count == 0) bag.Kill();
            }
            else if (source is DroppedItem drop && bot.WantsLoot(drop.item)
                && destination.itemList.Count < maxOccupiedSlots && !destination.IsFull())
            {
                if (drop.item.MoveToContainer(destination)) took++;
            }
            return took;
        }

        private void SpawnBots(string setupName, BotSetup setup)
        {
            int amount = setup.GetAmount();
            for (int i = 0; i < amount; i++)
            {
                SpawnBot(setupName, setup);
            }
        }
        private const float RestoreNearRadius = 30f;
        private void SpawnBot(string setupName, BotSetup setup)
        {
            if (!IsGameNavmeshReady())
            {
                ScheduleRespawn(setupName, 10f);
                return;
            }
            object cancelResult = Interface.CallHook("OnRoamingNPCSpawn", setupName, setup);
            if (cancelResult != null) return;
            RoamingBotData savedData = null;
            if (_savedBotData.TryGetValue(setupName, out Queue<RoamingBotData> queue) && queue.Count > 0)
                savedData = queue.Dequeue();
            Vector3 spawnPos = Vector3.zero;
            if (savedData != null && savedData.Position != Vector3.zero)
            {
                HelperMap.RestorePositionCheck check = HelperMap.CheckRestorePosition(savedData.Position, out _);
                if (check == HelperMap.RestorePositionCheck.Ok) spawnPos = savedData.Position;
                else if (check == HelperMap.RestorePositionCheck.Isolated
                    && HelperMap.TryFindConnectedPointNear(savedData.Position, RestoreNearRadius, out Vector3 near))
                {
                    spawnPos = near;
                }
            }
            bool placedByHook = false;
            if (spawnPos == Vector3.zero) spawnPos = GetSpawnPosition(setup, out placedByHook);
            if (spawnPos == Vector3.zero)
            {
                if (savedData != null) queue.Enqueue(savedData);
                ScheduleRespawn(setupName, 10f);
                return;
            }
            ulong fixedId = savedData?.SavedUserId ?? 0;
            RoamingNpc npc = BaseCustomNpc.CreateCustomPlayer<RoamingNpc, RoamingBrain, NavigatorNpc>(setup, spawnPos, Quaternion.identity, fixedId);
            if (npc == null) return;
            npc.SetupName = setupName;
            npc.TargetableByNpcs = setup.Controller?.CanAttackedNpcs ?? true;
            npc.AlwaysAvoidSafeZones = setup.Controller?.AlwaysAvoidSafeZones ?? false;
            npc.EquipSource = SelectEquipSource(npc, setupName, setup);
            npc.EquipHash = GetEquipHash(npc.EquipSource, setup);
            if (savedData != null && savedData.HasInventory)
            {
                if (savedData.EquipHash == null || savedData.EquipHash == npc.EquipHash)
                    npc.PendingRestore = savedData;
                else
                {
                    npc.PendingRestore = savedData.WithoutInventory();
                }
            }
            npc.Spawn();
            if (!HasPresetName(setup))
            {
                if (savedData != null && !string.IsNullOrEmpty(savedData.DisplayName))
                    npc.displayName = savedData.DisplayName;
                else if (setup.UseRandomNamesData)
                {
                    string rnd = GetRandomNickname();
                    if (!string.IsNullOrEmpty(rnd)) npc.displayName = rnd;
                }
            }
            _spawnedBots[npc.userID] = npc;
            npc.StartPeriodicRespawnTimer();
            if (!placedByHook) npc.Invoke(npc.CheckSpawnPlace, RoamingNpc.SpawnReachCheckDelay);
            Interface.CallHook("OnSpawnedRoamingNPC", npc);
        }
        private static Vector3 GetSpawnPosition(BotSetup setup, out bool placedByHook)
        {
            object hookPos = Interface.CallHook("GetSleepingBagPosition", setup);
            placedByHook = hookPos is Vector3 sleepingPos && sleepingPos != Vector3.zero;
            if (placedByHook) return (Vector3)hookPos;
            switch (setup.spawnMode)
            {
                case BotSetup.SpawnMode.RoadPoint:
                    if (HelperRoads.TryGetRandomRoadPoint(50, GetRoadKind(setup.roadSpawnMode), out Vector3 roadPos)) return roadPos;
                    break;
                case BotSetup.SpawnMode.SpawnPoint:
                    Vector3 spPos = ServerMgr.FindSpawnPoint(null).pos;
                    if (spPos != Vector3.zero) return spPos;
                    break;
                case BotSetup.SpawnMode.SpawnsDatabase:
                    if (instance?.Spawns != null && !string.IsNullOrEmpty(setup.spawnsDatabaseFileName))
                    {
                        object result = instance.Spawns.CallHook("GetRandomSpawn", setup.spawnsDatabaseFileName);
                        if (result is Vector3 spawnPoint) return spawnPoint;
                    }
                    if (HelperMap.TryGetRandomMapPoint(50, out Vector3 dbFallback)) return dbFallback;
                    break;
                case BotSetup.SpawnMode.RandomPoint:
                default:
                    if (HelperMap.TryGetRandomMapPoint(50, out Vector3 mapPos)) return mapPos;
                    break;
            }
            return ServerMgr.FindSpawnPoint(null).pos;
        }
        private static HelperRoads.RoadKind GetRoadKind(BotSetup.RoadSpawnMode mode)
        {
            switch (mode)
            {
                case BotSetup.RoadSpawnMode.MainRoads: return HelperRoads.RoadKind.Main;
                case BotSetup.RoadSpawnMode.SideRoads: return HelperRoads.RoadKind.Side;
                case BotSetup.RoadSpawnMode.TrailRoads: return HelperRoads.RoadKind.Trail;
                case BotSetup.RoadSpawnMode.Rails: return HelperRoads.RoadKind.Rail;
                default: return HelperRoads.RoadKind.Default;
            }
        }
        internal void OnBotRemoved(RoamingNpc bot)
        {
            if (_unloading || bot == null) return;
            if (!_spawnedBots.TryGetValue(bot.userID, out RoamingNpc registered) || registered != bot) return;
            OnBotDied(bot);
        }
        internal void OnBotDied(RoamingNpc bot)
        {
            if (bot == null) return;
            bot.StopPeriodicRespawnTimer();
            Interface.CallHook("OnRoamingNPCKilled", bot);
            UserIdPool.Instance?.DieUserId(bot.userID);
            _spawnedBots.Remove(bot.userID);
            if (bot.SkipDeathRespawn) return;
            RoamingBotData deathData = RoamingBotData.FromDeath(bot);
            string setupName = bot.SetupName;
            BotSetup setup = config.GetSetup(setupName);
            if (setup == null) return;
            if (!_savedBotData.TryGetValue(setupName, out Queue<RoamingBotData> queue))
            {
                queue = new Queue<RoamingBotData>();
                _savedBotData[setupName] = queue;
            }
            queue.Enqueue(deathData);
            float respawnTime = setup.GetTimerRespawn();
            ScheduleRespawn(setupName, respawnTime);
        }
        public void RespawnByName(string setupName)
        {
            if (!string.IsNullOrEmpty(setupName) && config?.GetSetup(setupName) == null && _presetAliases.TryGetValue(setupName, out string renamed))
                setupName = renamed;
            BotSetup fresh = config?.GetSetup(setupName);
            if (fresh == null || !fresh.Enable) return;
            SpawnBot(setupName, fresh);
        }
        public void PeriodicRespawnBot(RoamingNpc npc) => RespawnFromSnapshot(npc, false);
        public void DespawnBotKeepPosition(RoamingNpc npc) => RespawnFromSnapshot(npc, true);
        private void RespawnFromSnapshot(RoamingNpc npc, bool keepPosition)
        {
            if (!npc.IsValid()) return;
            string setupName = npc.SetupName;
            if (string.IsNullOrEmpty(setupName)) { npc.AdminKill(); return; }
            RoamingBotData snapshot = RoamingBotData.From(npc);
            if (!keepPosition) snapshot.X = snapshot.Y = snapshot.Z = 0f;
            if (!_savedBotData.TryGetValue(setupName, out Queue<RoamingBotData> queue))
                _savedBotData[setupName] = queue = new Queue<RoamingBotData>();
            queue.Enqueue(snapshot);
            npc.SkipDeathRespawn = true;
            OnBotDied(npc);
            npc.AdminKill();
            ScheduleRespawn(setupName, 0.1f);
        }
        private void InitAllSetups()
        {
            if (config?.bots == null) return;
            foreach (var kv in config.bots)
            {
                kv.Value?.Init(kv.Key);
            }
        }
        public void RegisterBotStash(ulong userId, BaseEntity entity)
        {
            if (entity == null) return;
            if (!_botStashes.TryGetValue(userId, out List<BaseEntity> list))
                _botStashes[userId] = list = new List<BaseEntity>();
            list.Add(entity);
            _stashOwner[entity] = userId;
        }
        private void OnEntityKill(StorageContainer container)
        {
            if (container is Recycler recycler) _recyclers.Remove(recycler);
            if (!_stashOwner.TryGetValue(container, out ulong userId)) return;
            _stashOwner.Remove(container);
            if (_botStashes.TryGetValue(userId, out List<BaseEntity> list)) list.Remove(container);
        }
        internal Vector3? GetLastBotStashPos(ulong userId)
        {
            if (!_botStashes.TryGetValue(userId, out List<BaseEntity> list)) return null;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].IsValid()) return list[i].transform.position;
            }
            return null;
        }
        public int CountActiveBotContainers(ulong userId, bool stash)
        {
            if (!_botStashes.TryGetValue(userId, out List<BaseEntity> list)) return 0;
            int count = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                BaseEntity e = list[i];
                if (!e.IsValid()) continue;
                bool isStash = e is StashContainer;
                if (stash == isStash) count++;
            }
            return count;
        }
        private void RendererTextMarkerBots(BasePlayer player, float timerDraw)
        {
            if (player == null || !player.IsConnected || !visibleAdmins.Contains(player.UserIDString))
            {
                if (player != null) visibleAdmins.Remove(player.UserIDString);
                return;
            }
            bool wasAdmin = player.IsAdmin;
            if (!wasAdmin) player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            foreach (RoamingNpc npc in _spawnedBots.Values)
            {
                if (!npc.IsValid()) continue;
                BaseBrainCustomNpc brain = npc.brain;
                FSM.IStatePlayerNpc currentState = brain?.StateMachine?.GetCurrentState();
                string state = brain?.StateMachine?.CurrentStateName ?? "None";
                if (currentState is BattleFsmState combat) state += $" ({combat.CombatStateName})";
                string text = $"{npc.displayName} [{npc.UserIDString}]"
                    + $"\nHP: {npc.Health() / npc.MaxHealth():0%}  State: {state}"
                    + $"\nDist: {npc.Distance(player):0.0}m";
                Debug.DrawText(player, timerDraw, Color.yellow, npc.transform.position + Vector3.up * 2.2f, text);
                if (currentState is RoamingBrain.RoamingFSM.ResearcherFsmState researcher && researcher.CurrentWaypoint != Vector3.zero)
                {
                    Vector3 wp = researcher.CurrentWaypoint;
                    float dist = Vector3.Distance(npc.transform.position, wp);
                    Color c = new Color(0.6f, 1f, 0.6f);
                    Debug.DrawLine(player, timerDraw, c, npc.transform.position + Vector3.up * 1.5f, wp + Vector3.up * 0.5f);
                    Debug.DrawText(player, timerDraw, c, wp + Vector3.up * 1f,
                        $"Researcher: WP {researcher.WaypointIndex + 1}/{researcher.WaypointTotal}\nDist: {dist:0.0}m");
                }
                if (currentState is HelperVehicles.DriveState drive && drive.HasTrip)
                {
                    Vector3 trip = drive.Trip;
                    Color c = new Color(1f, 0.75f, 0.3f);
                    Debug.DrawLine(player, timerDraw, c, npc.transform.position + Vector3.up * 1.5f, trip + Vector3.up * 0.5f);
                    Debug.DrawText(player, timerDraw, c, trip + Vector3.up * 1f,
                        $"Trip ({drive.CurrentPhase}): {drive.Pilot?.Vehicle?.ShortPrefabName ?? "-"}\nDist: {Vector3.Distance(npc.transform.position, trip):0.0}m");
                }
                if (currentState is MinerFsmStateBase miner && miner.CurrentMiningTarget.IsValid())
                {
                    BaseEntity t = miner.CurrentMiningTarget;
                    float pivotDist = t.Distance(npc);
                    Vector3 anchor = (t is TreeEntity || t is ResourceEntity) ? t.transform.position : t.ClosestPoint(npc.transform.position);
                    float anchorDist = Vector3.Distance(npc.transform.position, anchor);
                    Debug.DrawLine(player, timerDraw, Color.cyan, npc.transform.position + Vector3.up * 1.5f, anchor);
                    Debug.DrawText(player, timerDraw, Color.cyan, anchor + Vector3.up * 0.5f,
                        $"{t.ShortPrefabName}\npivot: {pivotDist:0.0}m  anchor: {anchorDist:0.0}m");
                }
                if (currentState is BattleFsmState battle && battle.CurrentEnemy.IsValid())
                {
                    BaseEntity enemyEntity = battle.CurrentEnemy.Enemy;
                    bool visible = battle.IsEnemyVisibleNow();
                    Vector3 markerPos;
                    string markerLabel;
                    if (visible)
                    {
                        markerPos = enemyEntity.CenterPoint();
                        markerLabel = enemyEntity.ShortPrefabName;
                    }
                    else if (battle.HasLastVisible)
                    {
                        markerPos = battle.LastVisiblePos + Vector3.up * 1f;
                        markerLabel = "[LastVisible]";
                    }
                    else if (battle.HasLastNoise)
                    {
                        markerPos = battle.LastNoisePos + Vector3.up * 1f;
                        markerLabel = "[Noise]";
                    }
                    else
                    {
                        markerPos = enemyEntity.CenterPoint();
                        markerLabel = enemyEntity.ShortPrefabName + " (lost LOS)";
                    }
                    float dist = enemyEntity.Distance(npc);
                    Color c = battle.Name == "Hunter" ? new Color(1f, 0.5f, 0f) : (visible ? Color.red : new Color(1f, 0.7f, 0f));
                    Debug.DrawLine(player, timerDraw, c, npc.transform.position + Vector3.up * 1.5f, markerPos);
                    string label = $"{battle.Name}: {markerLabel}\nDist: {dist:0.0}m";
                    Debug.DrawText(player, timerDraw, c, markerPos + Vector3.up * 0.5f, label);
                }
            }
            if (!wasAdmin) player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false);
            player.Invoke(() => RendererTextMarkerBots(player, timerDraw), timerDraw);
        }
        private void RendererTextMarkerStashes(BasePlayer player, float timerDraw)
        {
            if (player == null || !player.IsConnected || !visibleAdminsStash.Contains(player.UserIDString))
            {
                if (player != null) visibleAdminsStash.Remove(player.UserIDString);
                return;
            }
            bool wasAdmin = player.IsAdmin;
            if (!wasAdmin) player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            foreach (var kv in _botStashes)
            {
                _spawnedBots.TryGetValue(kv.Key, out RoamingNpc npc);
                string botName = npc?.displayName ?? kv.Key.ToString();
                List<BaseEntity> stashes = kv.Value;
                for (int i = stashes.Count - 1; i >= 0; i--)
                {
                    BaseEntity stash = stashes[i];
                    if (!stash.IsValid()) { stashes.RemoveAt(i); continue; }
                    string text = $"Stash: {stash.ShortPrefabName} [{botName}]"
                        + $"\nDist: {stash.Distance(player):0.0}m";
                    var lifetime = stash.GetComponent<BotContainerLifetime>();
                    if (lifetime != null && lifetime.HasTimer)
                        text += $"\nTimeLeft: {lifetime.TimeLeft:0}s / {lifetime.Duration:0}s";
                    Debug.DrawText(player, timerDraw, Color.blue, stash.transform.position + Vector3.up * 1.2f, text);
                }
            }
            if (!wasAdmin) player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false);
            player.Invoke(() => RendererTextMarkerStashes(player, timerDraw), timerDraw);
        }
        #endregion

        #region Plugin classes
        public class RoamingNpc : BaseCustomNpc
        {
            public string SetupName;
            public RoamingBotData PendingRestore;
            public bool SkipDeathRespawn;
            public BotSetup EquipSource;
            public string EquipHash;
            public bool EquipmentReady { get; private set; }
            public BotSetup EquipConfig => EquipSource ?? ConfigNPC as BotSetup;
            public Dictionary<int, int> RequiredResources = new();

            public bool RequiresItem(int itemId)
            {
                if (RequiredResources == null || !RequiredResources.TryGetValue(itemId, out int need) || need <= 0) return false;
                int have = (inventory?.containerMain?.GetAmount(itemId, true) ?? 0) + (inventory?.containerBelt?.GetAmount(itemId, true) ?? 0);
                return have < need;
            }
            public bool HasPendingRequired()
            {
                if (RequiredResources == null) return false;
                foreach (KeyValuePair<int, int> kv in RequiredResources)
                {
                    if (kv.Value <= 0) continue;
                    int have = (inventory?.containerMain?.GetAmount(kv.Key, true) ?? 0) + (inventory?.containerBelt?.GetAmount(kv.Key, true) ?? 0);
                    if (have < kv.Value) return true;
                }
                return false;
            }

            public override float AimConeScale => (ConfigNPC as BotSetup)?.BattleState?.AimConeScale ?? 1f;

            public bool ValuesLoot => (ConfigNPC as BotSetup)?.MinerState?.LootValue?.Enable == true;

            public int LootValue(Item item) => (ConfigNPC as BotSetup)?.MinerState?.LootValue?.ValueOf(item.info) ?? (int)item.info.rarity;

            public bool WantsLoot(Item item) => item?.info != null && WantsLoot(item.info);
            public bool WantsLoot(ItemDefinition def)
            {
                if (def == null) return false;
                SetupMining mining = (ConfigNPC as BotSetup)?.MinerState;
                if (mining == null) return true;
                if (!HasPendingRequired() && mining.IsAtItemLimit(this, def.itemid, def.shortname)) return false;
                SetupLootValue value = mining.LootValue;
                if (value == null || !value.Enable) return true;
                return value.ValueOf(def) >= (int)value.MinRarity || UsesItself(def);
            }

            public bool HasWantedLoot(ItemContainer container)
            {
                if (container?.itemList == null) return false;
                for (int i = 0; i < container.itemList.Count; i++)
                    if (WantsLoot(container.itemList[i])) return true;
                return false;
            }

            private bool UsesItself(ItemDefinition def)
            {
                if (RequiresItem(def.itemid) || def.category == ItemCategory.Medical) return true;
                if (ConfigNPC is BotSetup cfg && cfg.NightTorch && def.GetComponent<ItemModEntity>()?.entityPrefab.GetEntity() is ToggleableLightWeapon)
                    return FindNightLight(cfg) == null;
                if (!def.TryGetComponent(out ItemModProjectile ammo)) return false;
                ItemContainer belt = inventory?.containerBelt;
                if (belt?.itemList == null) return false;
                for (int i = 0; i < belt.itemList.Count; i++)
                    if (belt.itemList[i].GetHeldEntity() is BaseProjectile gun && gun.primaryMagazine?.definition != null
                        && (gun.primaryMagazine.definition.ammoTypes & ammo.ammoType) != 0) return true;
                return false;
            }

            public bool IsDepositable(Item item)
            {
                if (item?.info == null || item.amount <= 0) return false;
                if (ConfigNPC is BotSetup cfg && (EquipConfig.IsKeptEquipment(item, item.parent?.playerOwner?.inventory) || cfg.InDeathBlackList(item))) return false;
                if (IsKeptNightLight(item)) return false;
                if (item.info.shortname.StartsWith("ammo.") || item.info.shortname.StartsWith("arrow.")) return false;
                return !(Interface.CallHook("CanBotDepositItem", this, item) is bool allowed) || allowed;
            }

            public int TakeLoot(ItemContainer source, int maxSlots = int.MaxValue, int max = int.MaxValue, bool? valuableFirst = null,
                Func<Item, bool> canTake = null)
            {
                ItemContainer main = inventory?.containerMain;
                if (source?.itemList == null || main == null || source == main) return 0;
                bool valuable = valuableFirst ?? ValuesLoot;
                canTake ??= WantsLoot;
                List<Item> order = Pool.Get<List<Item>>();
                for (int i = source.itemList.Count - 1; i >= 0; i--)
                {
                    Item item = source.itemList[i];
                    if (item?.info != null && canTake(item)) order.Add(item);
                }
                if (valuable) order.Sort((a, b) => LootValue(b).CompareTo(LootValue(a)));
                int took = 0;
                for (int k = 0; k < order.Count && took < max; k++)
                {
                    Item item = order[k];
                    if (item.parent != source || !canTake(item)) continue;
                    if (main.itemList.Count >= maxSlots || main.IsFull())
                    {
                        if (main.IsFull() && item.MoveToContainer(main)) { took++; continue; }
                        Item cheap = valuable ? CheapestDepositable(main, LootValue(item)) : null;
                        if (cheap == null) continue;
                        int slot = item.position;
                        item.RemoveFromContainer();
                        if (!cheap.MoveToContainer(source, slot))
                        {
                            if (!item.MoveToContainer(source, slot)) item.Drop(transform.position + Vector3.up, Vector3.zero);
                            break;
                        }
                    }
                    if (!item.MoveToContainer(main))
                    {
                        if (item.parent == null && !item.MoveToContainer(source)) item.Drop(transform.position + Vector3.up, Vector3.zero);
                        continue;
                    }
                    took++;
                }
                Pool.FreeUnmanaged(ref order);
                return took;
            }

            private Item CheapestDepositable(ItemContainer main, int below)
            {
                Item cheapest = null;
                int cheapestValue = below;
                for (int i = 0; i < main.itemList.Count; i++)
                {
                    Item item = main.itemList[i];
                    if (!IsDepositable(item)) continue;
                    int value = LootValue(item);
                    if (value < cheapestValue) { cheapest = item; cheapestValue = value; }
                }
                return cheapest;
            }

            private int _researcherFailCount;
            private Vector3 _researcherLastFailPos = Vector3.zero;
            private const float ResearcherFailMoveThreshold = 5f;
            private const int ResearcherFailSuicideThreshold = 3;

            public void OnResearcherFailure()
            {
                Vector3 now = transform.position;
                if (_researcherLastFailPos != Vector3.zero && Vector3.Distance(_researcherLastFailPos, now) >= ResearcherFailMoveThreshold)
                {
                    _researcherFailCount = 0;
                }
                _researcherFailCount++;
                _researcherLastFailPos = now;
                if (_researcherFailCount >= ResearcherFailSuicideThreshold)
                {
                    _researcherFailCount = 0;
                    _researcherLastFailPos = Vector3.zero;
                    if (this.IsValid())
                    {
                        if (TryRelocateStuck()) return;
                        SuicideNPC();
                    }
                }
            }
            private const float RelocatePlayerCheckRadius = 100f;
            private const float RelocateSearchCycles = 50f;
            private const int RelocateCandidates = 5;
            private const int ReachMonumentChecks = 2;
            private const float ReachMonumentSnap = 20f;
            internal const float SpawnReachCheckDelay = 2f;
            private bool TryRelocateStuck()
            {
                if (HasPlayersNearby(RelocatePlayerCheckRadius))
                {
                    return false;
                }
                INavigator nav = navigator;
                if (nav == null) return false;
                for (int i = 0; i < RelocateCandidates; i++)
                {
                    if (!HelperMap.TryGetRandomMapPoint(RelocateSearchCycles, out Vector3 point)) continue;
                    if (!ReachesMonument(nav, point)) continue;
                    if (!nav.Warp(point)) return false;
                    return true;
                }
                return false;
            }
            public bool ReachesMonument(INavigator nav, Vector3 from)
            {
                List<MonumentInfo> monuments = (ConfigNPC as BotSetup)?.ResearcherState?.AllowedMonuments;
                if (monuments == null || monuments.Count == 0) return true;
                int mask = 1 << NavMesh.GetAreaFromName("Walkable");
                int first = Random.Range(0, monuments.Count), step = Mathf.Max(1, monuments.Count / ReachMonumentChecks);
                for (int i = 0; i < ReachMonumentChecks && i < monuments.Count; i++)
                {
                    Vector3 edge = monuments[(first + i * step) % monuments.Count].ClosestPointOnBounds(from);
                    HelperMap.ToGroundPoint(ref edge);
                    if (!HelperMap.SampleNavTyped(edge, ReachMonumentSnap, NavAgentTypeID, mask, out Vector3 target)) continue;
                    if (nav.HasRouteBetween(from, target, out _)) return true;
                }
                return false;
            }
            internal void CheckSpawnPlace()
            {
                if (!this.IsValid() || !IsAlive()) return;
                INavigator nav = navigator;
                if (nav == null || ReachesMonument(nav, transform.position)) return;
                TryRelocateStuck();
            }
            public void OnResearcherSuccess()
            {
                _researcherFailCount = 0;
                _researcherLastFailPos = Vector3.zero;
            }

            private Timer _periodicRespawnTimer;
            public void StartPeriodicRespawnTimer()
            {
                BotSetup cfg = ConfigNPC as BotSetup;
                if (cfg?.EnablePeriodicRespawn != true) return;
                StopPeriodicRespawnTimer();
                _periodicRespawnTimer = instance?.timer.Every(cfg.GetPeriodicRespawnInterval(), CheckPeriodicRespawn);
            }
            public void StopPeriodicRespawnTimer()
            {
                if (_periodicRespawnTimer != null && !_periodicRespawnTimer.Destroyed)
                {
                    _periodicRespawnTimer.Destroy();
                    _periodicRespawnTimer = null;
                }
            }
            private void CheckPeriodicRespawn()
            {
                if (!this.IsValid()) { StopPeriodicRespawnTimer(); return; }
                BotSetup cfg = ConfigNPC as BotSetup;
                if (cfg?.EnablePeriodicRespawn != true) return;
                if (BusyForReinit()) return;
                if (HasPlayersNearby(cfg.GetPeriodicRespawnPlayerCheckRadius())) return;
                StopPeriodicRespawnTimer();
                instance?.DespawnBotKeepPosition(this);
            }
            private bool BusyForReinit()
            {
                IFSM machine = brain?.StateMachine;
                if (!(machine is RoamingBrain.RoamingFSM fsm)) return false;
                FSM.IStatePlayerNpc state = machine.GetCurrentState();
                return state != fsm.RootIdleState && state != fsm.ResearcherState && state != fsm.MinerState && state != fsm.FullState
                    && state != fsm.MetabolismState;
            }
            private bool HasPlayersNearby(float radius)
            {
                List<BasePlayer> nearby = Pool.Get<List<BasePlayer>>();
                Vis.Entities(transform.position, radius, nearby, LayerMask.GetMask("Player (Server)"));
                bool found = false;
                for (int i = 0; i < nearby.Count; i++)
                {
                    BasePlayer p = nearby[i];
                    if (p == null || p == this) continue;
                    if (p.userID.IsSteamId()) { found = true; break; }
                }
                Pool.FreeUnmanaged(ref nearby);
                return found;
            }

            public int TimesWoundedRoaming;
            private PersonalityBot? _randomPersonality;
            private PersonalityBot? _hookPersonality;
            private float _nextPersonalityHook;
            private const float PersonalityHookInterval = 1f;

            public PersonalityBot EffectivePersonality
            {
                get
                {
                    BotSetup cfg = ConfigNPC as BotSetup;
                    if (cfg == null) return PersonalityBot.Friendly;
                    if (Time.time >= _nextPersonalityHook)
                    {
                        _nextPersonalityHook = Time.time + PersonalityHookInterval;
                        _hookPersonality = Interface.CallHook("GetPersonality", this) is PersonalityBot hp && hp != PersonalityBot.Unknown ? hp : null;
                    }
                    if (_hookPersonality.HasValue) return _hookPersonality.Value;
                    if (!cfg.EnableRandomPersonality) return cfg.Personality;
                    _randomPersonality ??= (PersonalityBot)Random.Range(1, 4);
                    return _randomPersonality.Value;
                }
            }

            protected override float DestroyPercent => (ConfigNPC as BotSetup)?.DestroyPercent() ?? 0f;

            protected override void ClearContainerIfDead(ItemContainer container)
            {
                if (container == null) return;
                BotSetup cfg = ConfigNPC as BotSetup;
                if (cfg == null) return;
                if (container == inventory?.containerWear)
                {
                    if (!cfg.KeepClothesNPCCorpse) container.Clear();
                }
                else if (container == inventory?.containerBelt)
                {
                    if (!cfg.CanDropBeltInventory) container.Clear();
                }
            }

            private bool? _initFromConfig;
            public override bool ShouldInitContainersFromConfig()
            {
                bool fromConfig = PendingRestore?.HasInventory != true && (EquipSource == null || EquipSource == ConfigNPC);
                _initFromConfig = fromConfig;
                return fromConfig;
            }
            public override void OnContainersInitialized()
            {
                RoamingBotData restore = PendingRestore;
                PendingRestore = null;
                if (restore?.HasInventory == true)
                {
                    restore.RestoreTo(this);
                    ApplyEquipLocks();
                }
                else
                {
                    BotSetup preset = ConfigNPC as BotSetup;
                    BotSetup source = EquipConfig;
                    if (preset != null && source != null)
                    {
                        if (_initFromConfig != true) source.EquipContainers(inventory, preset);
                        else if (source != preset)
                        {
                            ClearEquipment();
                            source.EquipContainers(inventory, preset);
                        }
                    }
                    restore?.RestoreTo(this);
                }
                EquipmentReady = true;
            }
            private void ApplyEquipLocks()
            {
                BotSetup preset = ConfigNPC as BotSetup;
                BotSetup source = EquipConfig;
                if (preset == null || source == null || inventory == null) return;
                if (preset.Wear?.CanLock == true) inventory.containerWear.SetLocked(true);
                if (!preset.CanDropBeltInventory && source.itemsGiveBot.Count > 0) inventory.containerBelt.SetLocked(true);
            }
            public void ClearEquipment()
            {
                PlayerInventory inv = inventory;
                if (inv == null) return;
                EquipWeapon(-1);
                inv.containerWear.SetLocked(false);
                inv.containerBelt.SetLocked(false);
                inv.containerMain.SetLocked(false);
                inv.containerWear.Clear();
                inv.containerBelt.Clear();
                inv.containerMain.Clear();
            }
            public override void DestroyShared()
            {
                instance?.OnBotRemoved(this);
                base.DestroyShared();
            }
            public override void OnDied(HitInfo info)
            {
                instance?.OnBotDied(this);
                _nightHands.Release(this);
                ApplyDeathItemFiltering();
                base.OnDied(info);
            }
            private void ApplyDeathItemFiltering()
            {
                BotSetup cfg = ConfigNPC as BotSetup;
                if (cfg == null || inventory == null) return;
                BotSetup equip = EquipConfig;
                List<Item> all = new();
                if (inventory.containerMain?.itemList != null) all.AddRange(inventory.containerMain.itemList);
                if (inventory.containerWear?.itemList != null) all.AddRange(inventory.containerWear.itemList);
                if (inventory.containerBelt?.itemList != null) all.AddRange(inventory.containerBelt.itemList);
                for (int i = all.Count - 1; i >= 0; i--)
                {
                    Item it = all[i];
                    if (it == null) continue;
                    if (cfg.InDeathBlackList(it))
                    {
                        it.RemoveFromContainer();
                        it.Remove();
                        continue;
                    }
                    ItemSetup? entry = equip.FindDropChanceEntry(it);
                    if (entry == null || !entry.Value.enableDropChance || !WouldDropOnDeath(it.parent, cfg)) continue;
                    if (Random.Range(0, 100) >= entry.Value.dropChance)
                    {
                        it.RemoveFromContainer();
                        it.Remove();
                    }
                }
            }
            private bool WouldDropOnDeath(ItemContainer container, BotSetup cfg)
            {
                if (container == null || inventory == null) return false;
                return DropsOnDeath(cfg, container.IsLocked(), container == inventory.containerWear, container == inventory.containerBelt);
            }
            public static bool DropsOnDeath(BotSetup cfg, bool locked, bool wear, bool belt)
            {
                if (cfg.Corpse == DeadCorpse.PlayerCorpse) return !locked;
                if (locked) return cfg.Corpse == DeadCorpse.Backpack;
                if (wear) return cfg.KeepClothesNPCCorpse;
                if (belt) return cfg.CanDropBeltInventory;
                return true;
            }
            public override bool EligibleForWounding(HitInfo info)
            {
                BotSetup cfg = ConfigNPC as BotSetup;
                if (cfg?.allowWounded != true) return false;
                if (TimesWoundedRoaming >= 1) return false;
                return base.EligibleForWounding(info);
            }
            public override void GiveItem(Item item, GiveItemReason reason = GiveItemReason.Generic, GiveItemOptions options = GiveItemOptions.None)
            {
                if (item == null) return;
                Interface.CallHook("OnGiveBotItem", this, item);
                base.GiveItem(item, reason, options);
                if (CanWearFound() && (item.parent == inventory.containerMain || item.parent == inventory.containerBelt)) TryWearFound(item);
            }

            private const int BackpackWearSlot = 7;

            public bool CanWearFound() => (ConfigNPC as BotSetup)?.Wear?.CanUseFoundWear == true && EquipmentReady && !IsDead() && !IsWounded()
                && inventory?.containerWear != null;

            public int FoundWearSlot(Item item)
            {
                ItemModWearable mod = item?.info?.ItemModWearable;
                ItemContainer wear = inventory?.containerWear;
                if (mod == null || wear == null || !item.info.isWearable || mod.blocksEquipping || item.parent == wear) return -1;
                for (int i = 0; i < wear.itemList.Count; i++)
                {
                    ItemModWearable worn = wear.itemList[i]?.info?.ItemModWearable;
                    if (worn != null && !mod.CanExistWith(worn)) return -1;
                }
                if (item.IsBackpack()) return wear.capacity > BackpackWearSlot && wear.GetSlot(BackpackWearSlot) == null ? BackpackWearSlot : -1;
                for (int i = 0; i < wear.capacity && i < BackpackWearSlot; i++)
                {
                    if (wear.GetSlot(i) == null) return i;
                }
                return -1;
            }

            public void TryWearFound(Item item)
            {
                int slot = FoundWearSlot(item);
                if (slot < 0 || !inventory.CanWearItem(item, false, slot) || !item.MoveToContainer(inventory.containerWear, slot, false)) return;
            }

            public void CollectCarried(List<Item> into)
            {
                if (inventory?.containerMain?.itemList != null) into.AddRange(inventory.containerMain.itemList);
                if (inventory?.containerBelt?.itemList != null) into.AddRange(inventory.containerBelt.itemList);
            }

            public void WearFoundSince(List<Item> before)
            {
                if (!CanWearFound()) return;
                List<Item> now = Pool.Get<List<Item>>();
                CollectCarried(now);
                for (int i = 0; i < now.Count; i++)
                {
                    Item item = now[i];
                    if (item?.info == null || !item.info.isWearable || before.Contains(item)) continue;
                    TryWearFound(item);
                }
                Pool.FreeUnmanaged(ref now);
            }

            private readonly BotHands _nightHands = new();
            private float _nextNightLightCheck;
            private const float NightLightInterval = 1f;

            public bool HoldsNightLight => _nightHands.Held != null && GetActiveItem() == _nightHands.Held;

            internal void UpdateNightLight()
            {
                BotSetup cfg = ConfigNPC as BotSetup;
                FSM.IStatePlayerNpc state = brain?.StateMachine?.GetCurrentState();
                Item light = _nightHands.Held;
                if (cfg == null || !CanHoldNightLight(cfg, state) || (light != null && NightLightRank(light, cfg) == 0))
                {
                    if (!(state is BattleFsmState battle && battle.WantsArmedCombat)) _nightHands.Release(this);
                    return;
                }
                Item held = GetActiveItem();
                if (light == null || held != light)
                {
                    if (held != null || Time.time < _nextNightLightCheck) return;
                    _nextNightLightCheck = Time.time + NightLightInterval;
                    Item found = FindNightLight(cfg);
                    if (found == null || !_nightHands.Hold(this, found)) return;
                    light = _nightHands.Held;
                }
                BaseEntity entity = light.GetHeldEntity();
                if (entity is ToggleableLightWeapon torch)
                {
                    if (!torch.HasFlag(Flags.On)) torch.SetIsOn(true);
                    if (light.condition < light.maxCondition) light.condition = light.maxCondition;
                }
                else if (entity is BaseProjectile weapon && !weapon.LightsOn()) weapon.SetLightsOn(true);
            }

            private bool CanHoldNightLight(BotSetup cfg, FSM.IStatePlayerNpc state)
            {
                if (!cfg.NightTorch && !cfg.NightFlashlightWeapon) return false;
                if (TOD_Sky.Instance == null || TOD_Sky.Instance.SunZenith < 90f) return false;
                if (!IsAlive() || IsWounded() || isMounted || IsSwimming() || IsNpcSleeping || inventory?.containerBelt == null) return false;
                return state is FSM.IdleState or RoamingBrain.RoamingFSM.ResearcherFsmState or RoamingBrain.RoamingFSM.FullFsmState
                    or RoamingBrain.RoamingFSM.RecyclerFsmState;
            }

            public bool IsKeptNightLight(Item item)
            {
                BotSetup cfg = ConfigNPC as BotSetup;
                return cfg != null && NightLightRank(item, cfg) > 0 && (item == _nightHands.Held || item == FindNightLight(cfg));
            }

            private Item FindNightLight(BotSetup cfg)
            {
                Item best = null;
                int bestRank = 0;
                FindNightLight(inventory.containerBelt, cfg, ref best, ref bestRank);
                FindNightLight(inventory.containerMain, cfg, ref best, ref bestRank);
                return best;
            }

            private static void FindNightLight(ItemContainer container, BotSetup cfg, ref Item best, ref int bestRank)
            {
                if (container?.itemList == null) return;
                foreach (Item item in container.itemList)
                {
                    int rank = NightLightRank(item, cfg);
                    if (rank <= bestRank) continue;
                    best = item;
                    bestRank = rank;
                }
            }

            private static int NightLightRank(Item item, BotSetup cfg)
            {
                if (item?.info == null || item.isBroken) return 0;
                BaseEntity prefab = item.info.GetComponent<ItemModEntity>()?.entityPrefab.GetEntity();
                if (cfg.NightFlashlightWeapon && prefab is BaseProjectile && HasLightMod(item)) return 2;
                if (cfg.NightTorch && prefab is ToggleableLightWeapon) return 1;
                return 0;
            }

            private static bool HasLightMod(Item weapon)
            {
                if (weapon.contents?.itemList == null) return false;
                foreach (Item mod in weapon.contents.itemList)
                {
                    if (mod?.info.GetComponent<ItemModEntity>()?.entityPrefab.GetEntity() is ProjectileWeaponMod { isLight: true }) return true;
                }
                return false;
            }
        }

        public class RoamingBrain : BaseBrainCustomNpc
        {
            protected override bool CanUseFindNearestEntities => true;
            protected override bool CanUseStates => true;
            protected override int OverlayLayerFindNearestEntities =>
                LayerMask.GetMask("Player (Server)", "AI", "Default", "World", "Tree", "Deployed", "Physics Debris", "Ragdoll");

            protected override bool CanAddNearestEntity(BaseEntity entity)
            {
                if (entity is BaseCorpse corpse)
                    return (CustomNpc?.ConfigNPC as BotSetup)?.MinerState?.CanMining(corpse) == true && base.CanAddNearestEntity(entity);
                if (base.CanAddNearestEntity(entity)) return true;
                return entity is CollectibleEntity or DroppedItem or ResourceEntity;
            }
            public override void InitNPC()
            {
                base.InitNPC();
                StateMachine = FSM.GetPoolFSM<RoamingFSM>(CustomNpc);
            }
            public override void DestroyShared()
            {
                FSM.SetPoolFSM<RoamingFSM>(ref StateMachine);
                base.DestroyShared();
            }
            public override void OnAttackEnemy(BaseCombatEntity enemy)
            {
                base.OnAttackEnemy(enemy);
                if (StateMachine.IsValid() && StateMachine is RoamingFSM fsm) fsm.OnAttackEnemy(enemy);
            }
            protected override void BrainTick()
            {
                base.BrainTick();
                (CustomNpc as RoamingNpc)?.UpdateNightLight();
            }

            public class RoamingFSM : FSM
            {
                private MinerFsmState _minerState;
                private FullFsmState _fullState;
                private RecyclerFsmState _recyclerState;
                private AttackerFsmState _attackerState;
                private HunterFsmState _hunterState;
                private MetabolismFsmState _metabolismState;
                private ResearcherFsmState _researcherState;
                public const float MetabolismBattlePercent = 0.35f;
                public const float MetabolismBattleExitPercent = 0.5f;
                private BaseBrainCustomNpc Brain => Owner?.brain;

                public AttackerFsmState AttackerState => _attackerState;
                public HunterFsmState HunterState => _hunterState;
                public MetabolismFsmState MetabolismState => _metabolismState;
                public MinerFsmState MinerState => _minerState;
                public FullFsmState FullState => _fullState;
                public ResearcherFsmState ResearcherState => _researcherState;

                protected override void Start()
                {
                    _minerState      = BaseStatePlayerNpc.GetPoolState<MinerFsmState>(this);
                    _fullState       = BaseStatePlayerNpc.GetPoolState<FullFsmState>(this);
                    _recyclerState   = BaseStatePlayerNpc.GetPoolState<RecyclerFsmState>(this);
                    _attackerState   = BaseStatePlayerNpc.GetPoolState<AttackerFsmState>(this);
                    _hunterState     = BaseStatePlayerNpc.GetPoolState<HunterFsmState>(this);
                    _metabolismState = BaseStatePlayerNpc.GetPoolState<MetabolismFsmState>(this);
                    _researcherState = BaseStatePlayerNpc.GetPoolState<ResearcherFsmState>(this);
                }
                protected override void InitFSM(BaseStatePlayerNpc idleState)
                {
                    InitFullFSM(idleState);
                }
                private void InitFullFSM(BaseStatePlayerNpc idleState)
                {
                    idleState.AddTickTransfer(_attackerState);
                    idleState.AddTickTransfer(_metabolismState);
                    idleState.AddTickTransfer(_hunterState);
                    idleState.AddTickTransfer(_recyclerState, () => _recyclerState.HasTask && !_minerState.HasTask);
                    idleState.AddTickTransfer(_fullState);
                    idleState.AddTickTransfer(_researcherState, () => idleState.TimerState > 5f && _researcherState.HasTask);
                    idleState.AddTickTransfer(_minerState);

                    _attackerState.AddTickTransfer(_metabolismState, () => _metabolismState.HasTask && Brain?.PercentHeal() < MetabolismBattlePercent);
                    _attackerState.AddCompletedTransfer(idleState);
                    _attackerState.AddFailureTransfer(idleState);

                    _hunterState.AddTickTransfer(_attackerState, () => _attackerState.HasTask);
                    _hunterState.AddTickTransfer(_metabolismState, () => _metabolismState.HasTask && Brain?.PercentHeal() < MetabolismBattlePercent);
                    _hunterState.AddCompletedTransfer(idleState);
                    _hunterState.AddFailureTransfer(idleState);

                    _metabolismState.AddTickTransfer(_attackerState, () => _attackerState.HasTask && Brain?.PercentHeal() >= MetabolismBattleExitPercent);
                    _metabolismState.AddTickTransfer(_hunterState, () => _hunterState.HasTask && Brain?.PercentHeal() >= MetabolismBattleExitPercent);
                    _metabolismState.AddCompletedTransfer(idleState);
                    _metabolismState.AddFailureTransfer(idleState);

                    _researcherState.AddTickTransfer(_attackerState);
                    _researcherState.AddTickTransfer(_hunterState);
                    _researcherState.AddTickTransfer(_metabolismState);
                    _researcherState.AddTickTransfer(_recyclerState, () => _recyclerState.HasTask && !_minerState.HasTask);
                    _researcherState.AddTickTransfer(_minerState);
                    _researcherState.AddCompletedTransfer(idleState, () => true);
                    _researcherState.AddFailureTransfer(idleState, () => true);

                    _minerState.AddTickTransfer(_attackerState);
                    _minerState.AddTickTransfer(_hunterState);
                    _minerState.AddTickTransfer(_metabolismState, () => _metabolismState.HasTask && Brain?.PercentHeal() < MetabolismBattlePercent);
                    _minerState.AddTickTransfer(_recyclerState, () => Owner.inventory.containerMain.IsFull() && _recyclerState.HasTask);
                    _minerState.AddTickTransfer(_fullState);
                    _minerState.AddCompletedTransfer(idleState);
                    _minerState.AddFailureTransfer(idleState);

                    _fullState.AddTickTransfer(_attackerState);
                    _fullState.AddTickTransfer(_hunterState);
                    _fullState.AddTickTransfer(_metabolismState);
                    _fullState.AddCompletedTransfer(idleState);
                    _fullState.AddFailureTransfer(idleState);

                    _recyclerState.AddTickTransfer(_attackerState);
                    _recyclerState.AddTickTransfer(_hunterState);
                    _recyclerState.AddTickTransfer(_metabolismState);
                    _recyclerState.AddCompletedTransfer(idleState);
                    _recyclerState.AddFailureTransfer(idleState);

                    Interface.CallHook("OnInitRoamingFSM", this, idleState);
                }
                protected override void OnDestroy()
                {
                    Interface.CallHook("OnDestroyRoamingFSM", this);
                    BaseStatePlayerNpc.SetPoolState(ref _minerState);
                    BaseStatePlayerNpc.SetPoolState(ref _fullState);
                    BaseStatePlayerNpc.SetPoolState(ref _recyclerState);
                    BaseStatePlayerNpc.SetPoolState(ref _attackerState);
                    BaseStatePlayerNpc.SetPoolState(ref _hunterState);
                    BaseStatePlayerNpc.SetPoolState(ref _metabolismState);
                    BaseStatePlayerNpc.SetPoolState(ref _researcherState);
                }
                private static void SayPhrase(BaseCustomNpc owner, string phrase)
                {
                    BotSetup cfg = owner?.ConfigNPC as BotSetup;
                    if (cfg?.Phrases?.Enabled != true) return;
                    Instance?.PlayVoiceFile<RoamingNPCs>(owner as RoamingNpc, owner.transform.position, 100f, phrase);
                }
                public void OnAttackEnemy(BaseCombatEntity enemy)
                {
                    if (_attackerState.IsValid) ((IAttackState)_attackerState).OnAttack(enemy);
                    if (_hunterState.IsValid) ((IAttackState)_hunterState).OnAttack(enemy);
                    if (_metabolismState.IsValid) _metabolismState.NoteAttacker(enemy);
                }

                public abstract class RoamingFsmStateBase : RouterState
                {
                    protected override void OnSayPhrase(string phrase) => SayPhrase(Owner, phrase);
                    public override bool CanPassHazardTrigger(Vector3 hazardCenter) => false;
                }

                public abstract class BuilderStateBase<TController> : RoamingFsmStateBase where TController : MonoBehaviour
                {
                    protected RoamingNpc Bot => Owner as RoamingNpc;
                    protected TController Controller => Owner?.gameObject?.GetComponent<TController>();
                    protected bool IsReady => Bot != null && Bot.IsAlive() && Controller != null;

                    protected override BaseEntity GetChaseEnemy => null;
                    protected override float MinDistanceMovedEnemyForAddPoint => 0f;
                }

                public abstract class RoamingAttackFsmStateBase : BattleFsmState
                {
                    protected override float AbandonBanDuration => (Owner?.ConfigNPC as BotSetup)?.BattleState?.AbandonBanDuration ?? 35f;

                    protected override void OnSayPhrase(string phrase) => SayPhrase(Owner, phrase);
                    protected BotSetup EquipConfig => (Owner as RoamingNpc)?.EquipConfig ?? Owner?.ConfigNPC as BotSetup;
                    protected static bool ContainsItem(List<ItemBot> list, ItemDefinition def) => IndexOfItem(list, def) >= 0;
                    protected static int IndexOfItem(List<ItemBot> list, ItemDefinition def)
                    {
                        if (list == null || def == null) return -1;
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (list[i]?.ItemConfig.GetItemDefinition() == def) return i;
                        }
                        return -1;
                    }
                    protected bool HasAmmoFor(BaseProjectile weapon)
                    {
                        if (weapon?.primaryMagazine == null) return false;
                        if (weapon.primaryMagazine.contents > 0) return true;
                        return Owner.IsValid() && Owner.HasAmmoForWeapon(weapon);
                    }
                    protected bool HasAmmoForInfo(ItemDefinition info)
                        => info?.GetComponent<ItemModEntity>()?.entityPrefab.GetEntity() is BaseProjectile bp && Owner.HasAmmoForWeapon(bp);
                    protected static bool IsFirearmInfo(ItemDefinition info)
                    {
                        if (info == null) return false;
                        ItemModEntity modEnt = info.GetComponent<ItemModEntity>();
                        return modEnt?.entityPrefab.GetEntity() is BaseProjectile and not Speargun;
                    }
                    protected int MoveItemToFreeBeltSlot(Item item)
                    {
                        return item.TryMoveItemToFreeBeltSlot(Owner?.inventory?.containerBelt, out int slot) ? slot : -1;
                    }
                    protected override bool CanUseAsFirearm(Item item)
                    {
                        BotSetup cfg = EquipConfig;
                        return item != null && cfg?.ItemsWeapon != null && IndexOfItem(cfg.ItemsWeapon.ItemsProjectile, item.info) >= 0;
                    }
                    protected int FindBestWeaponSlot(BotSetup cfg, bool priorityMelee)
                    {
                        if (cfg?.ItemsWeapon == null || Owner?.inventory == null) return -1;
                        bool isSwimming = Owner.IsSwimming();

                        int beltMeleeSlot = -1, beltMeleePrio = int.MaxValue;
                        int beltRangedSlot = -1, beltRangedPrio = int.MaxValue;
                        int beltToolMeleeSlot = -1;
                        ItemContainer belt = Owner.inventory.containerBelt;
                        if (belt != null)
                        {
                            for (int i = 0; i < belt.capacity; i++)
                            {
                                Item slot = belt.GetSlot(i);
                                if (slot?.GetHeldEntity() is not AttackEntity ae) continue;
                                if (ae is BaseProjectile bp)
                                {
                                    if (isSwimming && ae is not Speargun) continue;
                                    if (!HasAmmoFor(bp)) continue;
                                    int prio = IndexOfItem(cfg.ItemsWeapon.ItemsProjectile, slot.info);
                                    if (prio < 0) continue;
                                    if (prio < beltRangedPrio) { beltRangedSlot = i; beltRangedPrio = prio; }
                                }
                                else if (ae is BaseMelee)
                                {
                                    int prio = IndexOfItem(cfg.ItemsWeapon.ItemsMelee, slot.info);
                                    if (prio < 0)
                                    {
                                        if (beltToolMeleeSlot < 0) beltToolMeleeSlot = i;
                                        continue;
                                    }
                                    if (prio < beltMeleePrio) { beltMeleeSlot = i; beltMeleePrio = prio; }
                                }
                            }
                        }

                        Item mainMeleeItem = null; int mainMeleePrio = int.MaxValue;
                        Item mainRangedItem = null; int mainRangedPrio = int.MaxValue;
                        ItemContainer main = Owner.inventory.containerMain;
                        if (main?.itemList != null)
                        {
                            for (int i = 0; i < main.itemList.Count; i++)
                            {
                                Item slot = main.itemList[i];
                                if (slot?.info == null) continue;
                                int rPrio = IndexOfItem(cfg.ItemsWeapon.ItemsProjectile, slot.info);
                                if (rPrio >= 0)
                                {
                                    if (isSwimming && IsFirearmInfo(slot.info)) continue;
                                    if (!HasAmmoForInfo(slot.info)) continue;
                                    if (rPrio < mainRangedPrio) { mainRangedItem = slot; mainRangedPrio = rPrio; }
                                    continue;
                                }
                                int mPrio = IndexOfItem(cfg.ItemsWeapon.ItemsMelee, slot.info);
                                if (mPrio >= 0 && mPrio < mainMeleePrio) { mainMeleeItem = slot; mainMeleePrio = mPrio; }
                            }
                        }

                        int bestRangedSlot = beltRangedSlot;
                        int bestRangedPrio = beltRangedPrio;
                        if (mainRangedItem != null && mainRangedPrio < bestRangedPrio)
                        {
                            int newSlot = MoveItemToFreeBeltSlot(mainRangedItem);
                            if (newSlot >= 0) { bestRangedSlot = newSlot; bestRangedPrio = mainRangedPrio; }
                        }
                        int bestMeleeSlot = beltMeleeSlot;
                        int bestMeleePrio = beltMeleePrio;
                        if (mainMeleeItem != null && mainMeleePrio < bestMeleePrio)
                        {
                            int newSlot = MoveItemToFreeBeltSlot(mainMeleeItem);
                            if (newSlot >= 0) { bestMeleeSlot = newSlot; bestMeleePrio = mainMeleePrio; }
                        }

                        int chosen = priorityMelee
                            ? (bestMeleeSlot >= 0 ? bestMeleeSlot : bestRangedSlot)
                            : (bestRangedSlot >= 0 ? bestRangedSlot : bestMeleeSlot);
                        if (chosen < 0 && isSwimming) chosen = beltToolMeleeSlot;
                        return chosen;
                    }
                    protected bool HasUsableWeapon(BotSetup cfg)
                    {
                        if (cfg?.ItemsWeapon == null || Owner?.inventory == null) return false;
                        bool isSwimming = Owner.IsSwimming();
                        ItemContainer belt = Owner.inventory.containerBelt;
                        if (belt == null) return false;
                        bool beltHasFreeSlot = false;
                        for (int i = 0; i < belt.capacity; i++)
                        {
                            Item slot = belt.GetSlot(i);
                            if (slot == null)
                            {
                                beltHasFreeSlot = true;
                                continue;
                            }
                            if (slot.GetHeldEntity() is not AttackEntity ae) continue;
                            if (ae is BaseProjectile bp)
                            {
                                if (isSwimming && ae is not Speargun) continue;
                                if (!ContainsItem(cfg.ItemsWeapon.ItemsProjectile, slot.info)) continue;
                                if (HasAmmoFor(bp)) return true;
                            }
                            else if (ae is BaseMelee)
                            {
                                if (isSwimming || ContainsItem(cfg.ItemsWeapon.ItemsMelee, slot.info)) return true;
                            }
                        }
                        if (!beltHasFreeSlot) return false;
                        ItemContainer main = Owner.inventory.containerMain;
                        if (main?.itemList == null) return false;
                        for (int i = 0; i < main.itemList.Count; i++)
                        {
                            Item item = main.itemList[i];
                            if (item?.info == null) continue;
                            if (ContainsItem(cfg.ItemsWeapon.ItemsProjectile, item.info))
                            {
                                if (isSwimming && IsFirearmInfo(item.info)) continue;
                                if (HasAmmoForInfo(item.info)) return true;
                                continue;
                            }
                            if (ContainsItem(cfg.ItemsWeapon.ItemsMelee, item.info)) return true;
                        }
                        return false;
                    }
                }

                public class ResearcherFsmState : RoamingFsmStateBase
                {
                    private readonly List<Vector3> _points = new();
                    private readonly HashSet<MonumentInfo> _visited = new();
                    private MonumentInfo _currentMonument;
                    private readonly Dictionary<MonumentInfo, float> _unreachableUntil = new();
                    private readonly List<MonumentInfo> _unreachableSeries = new();
                    private int _unreachableInRow;
                    private const float UnreachableMemory = 1800f;
                    private const int UnreachableSeriesLimit = 3;
                    private bool _monumentUnreachable;
                    private int _currentIndex;
                    private bool _hasDestination;
                    private bool _escaping;
                    private const float EscapeBudget = 60f;
                    private const int HomeSearchTries = 2;
                    private float _suicideBudget;
                    private const float ExpectedRoamSpeed = 3.5f;
                    private const float TravelSlack = 2.5f;

                    public Vector3 CurrentWaypoint => _hasDestination && _currentIndex < _points.Count ? _points[_currentIndex] : Vector3.zero;
                    public int WaypointIndex => _currentIndex;
                    public int WaypointTotal => _points.Count;

                    public MonumentInfo CurrentMonument => _currentMonument;

                    public void ContinueCurrentMonument() => _continueMonument = _currentMonument != null;

                    private bool _continueMonument;

                    public override string Name => "Researcher";
                    protected override BaseEntity GetChaseEnemy => null;
                    protected override float MinDistanceMovedEnemyForAddPoint => 0f;

                    protected override void OnDestroy()
                    {
                        base.OnDestroy();
                        _points.Clear();
                        _visited.Clear();
                        _unreachableUntil.Clear();
                        _unreachableSeries.Clear();
                        _unreachableInRow = 0;
                        _monumentUnreachable = false;
                        _currentMonument = null;
                        _continueMonument = false;
                        _currentIndex = 0;
                        _hasDestination = false;
                        _escaping = false;
                        _selection = null;
                        _suicideBudget = 0f;
                    }
                    protected override void EnterState()
                    {
                        base.EnterState();
                        ResetStuck();
                        _points.Clear();
                        _currentIndex = 0;
                        _hasDestination = false;
                        _escaping = false;
                        _monumentUnreachable = false;
                        _selection = null;
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.ResearcherState == null)
                        {
                            return;
                        }
                        MonumentInfo monument = _continueMonument && _currentMonument != null && !_visited.Contains(_currentMonument)
                            ? _currentMonument : PickNextMonument(cfg.ResearcherState);
                        _continueMonument = false;
                        if (monument == null)
                        {
                            return;
                        }
                        _currentMonument = monument;
                        _selection = SelectPoints(monument, cfg.ResearcherState);
                        AdvanceSelection();
                    }

                    private IEnumerator<bool> _selection;
                    private const double SelectionFrameBudgetMs = 3d;
                    private readonly List<Vector3> _selOwn = new();

                    private void AdvanceSelection()
                    {
                        if (_selection == null) return;
                        double start = Time.realtimeSinceStartupAsDouble;
                        bool more;
                        do more = _selection.MoveNext();
                        while (more && ElapsedMs(start) < SelectionFrameBudgetMs);
                        if (more) return;
                        _selection = null;
                        FinishSelection();
                    }

                    private static double ElapsedMs(double start) => (Time.realtimeSinceStartupAsDouble - start) * 1000d;

                    private void FinishSelection()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        MonumentInfo monument = _currentMonument;
                        if (cfg?.ResearcherState == null || monument == null || !Owner.IsValid()) return;
                        if (_points.Count == 0)
                        {
                            if (Navigator != null && Navigator.TryEscapeTrap())
                            {
                                _escaping = true;
                                ForgetUnreachableSeries();
                                _unreachableInRow = 0;
                                return;
                            }
                            _unreachableInRow++;
                            if (_unreachableInRow <= UnreachableSeriesLimit)
                            {
                                _unreachableUntil[monument] = Time.time + UnreachableMemory;
                                _unreachableSeries.Add(monument);
                                _monumentUnreachable = true;
                                return;
                            }
                            ForgetUnreachableSeries();
                            return;
                        }
                        _unreachableInRow = 0;
                        _unreachableSeries.Clear();
                        _hasDestination = true;
                        float baseTime = cfg.ResearcherState.GetTimerSuicide();
                        if (baseTime <= 0f)
                        {
                            _suicideBudget = 0f;
                        }
                        else
                        {
                            float dist = Vector3.Distance(Owner.transform.position, _points[0]);
                            _suicideBudget = Mathf.Max(baseTime, dist / ExpectedRoamSpeed * TravelSlack) + TimerState;
                        }
                        SetTarget(_points[0]);
                        TrySayPhrase(cfg.Phrases?.ResearcherPhrases?.PhrasesBeforeMove.Phrase, 0f);
                    }
                    private IEnumerator<bool> DropUnreachableSteps()
                    {
                        int home = -1, homeTries = 0;
                        for (int i = 0; i < _points.Count; i++)
                        {
                            if (Navigator == null) yield break;
                            bool keep = CheckForward(i, ref home, ref homeTries);
                            if (!keep)
                            {
                                _points.RemoveAt(i--);
                            }
                            yield return true;
                        }
                        if (home < 0) yield break;
                        Vector3 homePoint = _points[home];
                        for (int i = _points.Count - 1; i >= 0; i--)
                        {
                            if (i == home) continue;
                            if (Navigator == null) yield break;
                            bool back = Navigator.CanReturnFrom(_points[i], homePoint);
                            if (!back)
                            {
                                _points.RemoveAt(i);
                                if (i < home) home--;
                            }
                            yield return true;
                        }
                    }

                    private bool CheckForward(int i, ref int home, ref int homeTries)
                    {
                        Vector3 point = _points[i];
                        if (home >= 0)
                            return Navigator.HasWorldPath(_points[home], point) || Navigator.HasRouteBetween(_points[home], point, out _);
                        if (homeTries >= HomeSearchTries || _selOwn.Contains(point)) return false;
                        homeTries++;
                        if (!Navigator.HasRouteBetween(Owner.transform.position, point, out _)) return false;
                        home = i;
                        return true;
                    }
                    private MonumentInfo PickNextMonument(SetupResearcher setup)
                    {
                        List<MonumentInfo> monuments = setup.AllowedMonuments;
                        if (monuments.Count == 0) return null;
                        float now = Time.time;
                        var allowed = Pool.Get<List<MonumentInfo>>();
                        CollectPickable(monuments, now, true, allowed);
                        if (allowed.Count == 0)
                        {
                            _visited.Clear();
                            CollectPickable(monuments, now, false, allowed);
                            if (allowed.Count == 0)
                            {
                                _unreachableUntil.Clear();
                                _unreachableSeries.Clear();
                                allowed.AddRange(monuments);
                            }
                            MonumentInfo fallback = allowed[Random.Range(0, allowed.Count)];
                            Pool.FreeUnmanaged(ref allowed);
                            return fallback;
                        }
                        MonumentInfo result = allowed[Random.Range(0, allowed.Count)];
                        Pool.FreeUnmanaged(ref allowed);
                        return result;
                    }

                    private void CollectPickable(List<MonumentInfo> monuments, float now, bool skipVisited, List<MonumentInfo> result)
                    {
                        result.Clear();
                        for (int i = 0; i < monuments.Count; i++)
                        {
                            MonumentInfo monument = monuments[i];
                            if (_unreachableUntil.TryGetValue(monument, out float until) && until > now) continue;
                            if (skipVisited && _visited.Contains(monument)) continue;
                            result.Add(monument);
                        }
                    }

                    private void ForgetUnreachableSeries()
                    {
                        for (int i = 0; i < _unreachableSeries.Count; i++) _unreachableUntil.Remove(_unreachableSeries[i]);
                        _unreachableSeries.Clear();
                    }
                    protected override void LeaveState()
                    {
                        _selection = null;
                        if (Owner.IsValid() && (Owner as RoamingNpc)?.HoldsNightLight != true) Owner.EquipWeapon(-1);
                        base.LeaveState();
                    }
                    protected override bool CanEnterState()
                    {
                        if (HelperMonuments.Instance == null || !HelperMonuments.Instance.IsInitMonuments) return false;
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.ResearcherState == null) return false;
                        return cfg.ResearcherState.AllowedMonuments.Count > 0;
                    }
                    protected override ResponseFromUpdateState UpdateState(float delta)
                    {
                        base.UpdateState(delta);
                        if (_selection != null)
                        {
                            AdvanceSelection();
                            if (_selection != null) return ResponseFromUpdateState.NONE;
                        }
                        if (_escaping)
                        {
                            bool walking = Navigator != null && Navigator.Moving && !Navigator.ReachedPosition(Owner.transform.position);
                            if (!IsStuck && walking && TimerState < EscapeBudget) return ResponseFromUpdateState.NONE;
                            _escaping = false;
                            return ReportFailure();
                        }
                        if (!_hasDestination)
                        {
                            if (_monumentUnreachable)
                            {
                                return ResponseFromUpdateState.Failure;
                            }
                            return ReportFailure();
                        }
                        if (IsStuck)
                        {
                            if (StuckReasonLatched == StuckReason.SafeZone) return ResponseFromUpdateState.Failure;
                            return ReportFailure();
                        }
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (_suicideBudget > 0 && TimerState > _suicideBudget)
                        {
                            return ReportFailure();
                        }
                        if (modeRouter == IRouterState.ModeRouter.Finish)
                        {
                            TrySayPhrase(cfg?.Phrases?.ResearcherPhrases?.PhrasesAfterMove.Phrase, 30f);
                            _currentIndex++;
                            if (_currentIndex < _points.Count)
                            {
                                SetTarget(_points[_currentIndex]);
                                return ResponseFromUpdateState.NONE;
                            }
                            _visited.Add(_currentMonument);
                            (Owner as RoamingNpc)?.OnResearcherSuccess();
                            return ResponseFromUpdateState.Completed;
                        }
                        return ResponseFromUpdateState.NONE;
                    }
                    private ResponseFromUpdateState ReportFailure()
                    {
                        (Owner as RoamingNpc)?.OnResearcherFailure();
                        return ResponseFromUpdateState.Failure;
                    }
                    private const float NavMeshSampleRadius = 6f;

                    private IEnumerator<bool> SelectPoints(MonumentInfo monument, SetupResearcher setup)
                    {
                        _points.Clear();
                        _selOwn.Clear();
                        Vector3 center = monument.transform.position + monument.Bounds.center;
                        Vector3 size = monument.Bounds.size / 2f;
                        int max = setup.MaxPoints;
                        int ownWanted = Mathf.Clamp(Mathf.RoundToInt(max * setup.NavMeshShare), 0, max - 1);
                        var instance = ownWanted > 0 ? FindSavedNavInstance(monument) : null;
                        int groundWanted = instance != null ? max - ownWanted : max;
                        int areaMask = 1 << NavMesh.GetAreaFromName("Walkable");
                        int attempts = groundWanted * 4;
                        for (int i = 0; i < attempts && _points.Count < groundWanted; i++)
                        {
                            TryAddGroundPoint(center, size, areaMask);
                            yield return true;
                        }
                        if (instance != null && _points.Count > 0 && instance.TryNearestSurface(_points[0], out Vector3 reference))
                        {
                            for (int i = 0; i < ownWanted * MonumentNavMeshAttemptsPerPoint && _selOwn.Count < ownWanted; i++)
                            {
                                if (!instance.IsAlive) break;
                                TryAddMonumentNavMeshPoint(instance, center, size, reference, areaMask);
                                yield return true;
                            }
                            if (_selOwn.Count > 0)
                            {
                                _selMixed.Clear();
                                for (int g = 0, o = 0; g < _points.Count || o < _selOwn.Count; )
                                {
                                    if (g < _points.Count) _selMixed.Add(_points[g++]);
                                    if (o < _selOwn.Count) _selMixed.Add(_selOwn[o++]);
                                }
                                _points.Clear();
                                _points.AddRange(_selMixed);
                            }
                        }
                        var drop = DropUnreachableSteps();
                        while (drop.MoveNext()) yield return true;
                    }

                    private readonly List<Vector3> _selMixed = new();
                    private readonly List<PathStep> _selRoute = new();

                    private void TryAddGroundPoint(Vector3 center, Vector3 size, int areaMask)
                    {
                        Vector3 point = center + new Vector3(
                            Random.Range(-size.x, size.x),
                            0f,
                            Random.Range(-size.z, size.z));
                        point.y = TerrainMeta.HeightMap.GetHeight(point);
                        if (!HelperMap.SampleNavTyped(point, NavMeshSampleRadius, BaseCustomNpc.NavAgentTypeID, areaMask, out Vector3 onMesh)) return;
                        if (IsPointTooDeep(onMesh)) return;
                        if (IsNearAny(onMesh, _points, null)) return;
                        _points.Add(onMesh);
                    }

                    private const int MonumentNavMeshAttemptsPerPoint = 10;
                    private const float MinPointSpacing = 4f;
                    private const float WorldNavMeshSnap = 1f, WorldNavMeshMaxDrop = 0.6f;

                    private static bool IsNearAny(Vector3 point, List<Vector3> first, List<Vector3> second)
                    {
                        float min = MinPointSpacing * MinPointSpacing;
                        for (int i = 0; i < first.Count; i++) if ((first[i] - point).sqrMagnitude < min) return true;
                        if (second != null) for (int i = 0; i < second.Count; i++) if ((second[i] - point).sqrMagnitude < min) return true;
                        return false;
                    }

                    private static HelperSavedNavMesh.SavedNavInstance FindSavedNavInstance(MonumentInfo monument)
                    {
                        var store = HelperSavedNavMesh.Instance;
                        if (store == null || !HelperSavedNavMesh.UseInNavigator || monument == null) return null;
                        foreach (var mesh in store.All)
                        {
                            if (mesh == null || !mesh.IsValid) continue;
                            for (int i = 0; i < mesh.Instances.Count; i++)
                            {
                                var instance = mesh.Instances[i];
                                if (instance.Monument == monument && instance.IsAlive) return instance;
                            }
                        }
                        return null;
                    }

                    private void TryAddMonumentNavMeshPoint(HelperSavedNavMesh.SavedNavInstance instance, Vector3 center, Vector3 size,
                                                            Vector3 reference, int areaMask)
                    {
                        Vector3 probe = center + new Vector3(Random.Range(-size.x, size.x), Random.Range(-size.y, size.y), Random.Range(-size.z, size.z));
                        if (!instance.TryNearestSurface(probe, out Vector3 point)) return;
                        if (IsNearAny(point, _points, _selOwn)) return;
                        if (HelperMap.SampleNavTyped(point, WorldNavMeshSnap, BaseCustomNpc.NavAgentTypeID, areaMask, out Vector3 onWorld)
                            && Mathf.Abs(onWorld.y - point.y) <= WorldNavMeshMaxDrop) return;
                        if (IsPointTooDeep(point)) return;
                        if (instance.TryBuildRoute(reference, point, _selRoute, out _, out _) != HelperSavedNavMesh.NavPathResult.Complete) return;
                        _selOwn.Add(point);
                    }
                }

                public class AttackerFsmState : RoamingAttackFsmStateBase
                {
                    public override string Name => "Attacker";
                    private PersonalityBot? Personality => (Owner as RoamingNpc)?.EffectivePersonality;
                    private bool IsBattleActive => ParentFSM != null && ParentFSM.IsActive(this);
                    public override bool WantsArmedCombat => Personality != PersonalityBot.Friendly;
                    public override bool AlwaysFlee => Personality == PersonalityBot.Friendly;
                    public override bool ShouldForceFlee() => !Owner.IsSwimming() && GetWeaponSlot() < 0;
                    public override bool CanEnterWithoutVisibility => Personality == PersonalityBot.Aggressive;
                    public override bool CanHearOutsideBrainRadius => Personality == PersonalityBot.Aggressive;
                    public override bool HearsMovementNoise => Personality == PersonalityBot.Aggressive;
                    public override bool ReactsToAITargeting => Personality != PersonalityBot.Friendly;
                    public override float ForgetTimeout => (Owner?.ConfigNPC as BotSetup)?.BattleState?.ForgetTimer ?? base.ForgetTimeout;
                    public override float EngagementHpTimeout => Personality == PersonalityBot.Aggressive ? 0f : base.EngagementHpTimeout;
                    public override float AggressorTimeout => Personality == PersonalityBot.Aggressive ? float.MaxValue : base.AggressorTimeout;
                    public override float DuckChance => (Owner?.ConfigNPC as BotSetup)?.BattleState?.DuckChance ?? base.DuckChance;
                    public override bool CoverPriorityAboveFlee => Personality == PersonalityBot.Aggressive;

                    public override float GetMaxAttackDistance()
                    {
                        float range = base.GetMaxAttackDistance();
                        if (!CurrentWeapon || CurrentWeapon.IsMelee || !CurrentEnemy.IsValid() || Owner == null) return range;
                        BaseCombatEntity enemy = CurrentEnemy.Enemy;
                        if (!ReferenceEquals(Owner.lastAttacker, enemy) || Owner.SecondsSinceAttacked > ReturnFireWindow) return range;
                        float distance = Vector3.Distance(Owner.transform.position, enemy.transform.position);
                        return distance > range ? Mathf.Min(distance + 1f, ReturnFireMaxDistance) : range;
                    }
                    private const float ReturnFireWindow = 10f;
                    private const float ReturnFireMaxDistance = 45f;
                    public override NpcNoiseIntensity HearingIntensityThreshold =>
                        Personality == PersonalityBot.Aggressive ? NpcNoiseIntensity.Low : NpcNoiseIntensity.Medium;

                    protected override void OnEnterBattle()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        TrySayPhrase(cfg?.Phrases?.AttackerPhrases?.PhrasesStartAttack.Phrase, 0f);
                    }
                    protected override void LeaveState()
                    {
                        _battleTargetCache?.Reset();
                        base.LeaveState();
                    }
                    protected override void OnDestroy()
                    {
                        _battleTargetCache?.Reset();
                        base.OnDestroy();
                    }
                    public override void OnEnterSearch()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        TrySayPhrase(cfg?.Phrases?.AttackerPhrases?.PhrasesNotVisibleTarget.Phrase, 0f);
                    }
                    public override int GetWeaponSlot()
                    {
                        return FindBestWeaponSlot(EquipConfig, priorityMelee: false);
                    }
                    private TargetSearchCache _battleTargetCache;
                    private const float BattleScanThrottle = 0.25f;
                    public override BaseCombatEntity FindBattleEnemy()
                    {
                        return (_battleTargetCache ??= new TargetSearchCache(BattleScanThrottle, FindBattleEnemyInternal)).GetOrSearch();
                    }
                    private BaseCombatEntity FindBattleEnemyInternal()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.BattleState == null) return null;
                        bool requireHostile = Personality != PersonalityBot.Aggressive || ShouldForceFlee();
                        float radius = HasUsableRangedWeapon(EquipConfig) ? cfg.BattleState.RadiusWeaponAttacked : cfg.BattleState.RadiusMeleeAttacked;
                        foreach (BaseCombatEntity entity in Brain.GetNearestEntity<BaseCombatEntity>(null))
                        {
                            if (entity.Distance(Owner) > radius) continue;
                            if (!CanTargetBattleEnemy(entity)) continue;
                            if (requireHostile && !IsAggressiveTarget(entity)) continue;
                            return entity;
                        }
                        return null;
                    }
                    private bool HasUsableRangedWeapon(BotSetup cfg)
                    {
                        if (cfg?.ItemsWeapon == null || Owner?.inventory?.containerBelt == null) return false;
                        for (int i = 0; i < Owner.inventory.containerBelt.capacity; i++)
                        {
                            Item slot = Owner.inventory.containerBelt.GetSlot(i);
                            if (slot?.GetHeldEntity() is not BaseProjectile bp) continue;
                            if (!ContainsItem(cfg.ItemsWeapon.ItemsProjectile, slot.info)) continue;
                            if (HasAmmoFor(bp)) return true;
                        }
                        return false;
                    }
                    public override bool CanTargetBattleEnemy(BaseCombatEntity entity)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        SetupBattle b = cfg?.BattleState;
                        if (b == null) return false;
                        if (!entity.IsValid() || !entity.IsAlive() || entity == Owner) return false;
                        if (IsAbandonBlacklisted(entity)) return false;
                        if (entity.IsSafeZone()) return false;
                        if (IsTargetInTurretRange(entity) && (Brain == null || !Brain.IsAggressiveFrom(entity))) return false;
                        if (entity is NPCShopKeeper shopkeeper && !shopkeeper.canBeHurt)
                        {
                            return false;
                        }
                        if (entity is BaseAnimalNPC || (entity is BaseNPC2 animalNpc2 && animalNpc2.IsAnimal))
                        {
                            if (!IsBattleActive || Brain == null || !Brain.IsAggressiveFrom(entity)) return false;
                            return true;
                        }
                        if (entity is RoamingNpc)
                        {
                            if (b._ignoreRNPC) return false;
                        }
                        else if (entity.GetType().Name == "CourierNpc")
                        {
                            if (b._ignoreCouriers) return false;
                        }
                        else if (entity is BasePlayer player)
                        {
                            bool isNpc = player.IsNpc;
                            if (isNpc && b._ignoreNPCs) return false;
                            if (isNpc && b._ignoreNpcSpawn && player.GetType().Name == "CustomScientistNpc") return false;
                            if (!isNpc && b._ignoreRealPlayers) return false;
                            if (!isNpc && player.IsSleeping() && b._ignoreSleepingPlayers) return false;
                            if (!isNpc && b._ignorePVEPlayer && instance?.WarMode != null
                                && instance.WarMode.Call("GetEntityMode", player) is string warMode && warMode == "pve") return false;
                            if (isNpc && player.isMounted && b._ignoreBotsInVehicles) return false;
                        }
                        else if (entity is BaseNPC2)
                        {
                            if (b._ignoreNPCs) return false;
                        }
                        else
                        {
                            return false;
                        }
                        object hookResult = Interface.CallHook("CanRoamingNPCTarget", Owner, entity);
                        if (hookResult is bool hookBool) return hookBool;
                        return true;
                    }
                    private bool IsAggressiveTarget(BaseCombatEntity entity)
                    {
                        if (entity is BasePlayer player)
                        {
                            if (!player.IsNpc) return player.IsHostile();
                            if (player is global::HumanNPC human && human.Brain?.Senses?.Memory != null)
                            {
                                var memory = human.Brain.Senses.Memory;
                                return memory.Targets.Contains(Owner) || memory.Threats.Contains(Owner);
                            }
                            if (player is BaseCustomNpc) return true;
                            bool hitUs = Brain != null && Brain.IsAggressiveFrom(entity);
                            return hitUs;
                        }
                        if (entity is BaseNPC2) return IsAITargetingMe(entity);
                        return Brain != null && Brain.IsAggressiveFrom(entity);
                    }
                }

                public class HunterFsmState : RoamingAttackFsmStateBase
                {
                    private const float HunterMaxChaseDistance = 100f;
                    private float _nextHuntTime;

                    public override string Name => "Hunter";
                    public override float MaxChaseDistance => HunterMaxChaseDistance;
                    public override bool UseSensors => false;
                    public override bool UseCover => false;
                    public override bool UseFlee => false;
                    public override bool UseSearch => false;
                    public override float EngagementHpTimeout => 30f;
                    public override float ForgetTimeout => float.MaxValue;
                    private const float HunterAcquireRadius = 60f;
                    private const float PackPenaltyRadius = 15f;
                    private const int PackThreshold = 2;
                    private const float HuntCooldown = 5f;
                    private const float NoWeaponRecheckInterval = 1f;
                    private float _noWeaponUntil;

                    protected override void OnEnterBattle()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        TrySayPhrase(cfg?.Phrases?.HunterPhrases?.PhrasesStartAttack.Phrase, 0f);
                    }
                    protected override bool CanEnterState()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.HunterState == null) return false;
                        if (Time.time < _nextHuntTime)
                        {
                            if (!IsHitByCurrentEnemy()) return false;
                        }
                        if (!HasHuntWeapon())
                        {
                            CurrentEnemy = default;
                            return false;
                        }
                        return base.CanEnterState();
                    }
                    protected override void LeaveState()
                    {
                        _nextHuntTime = Time.time + HuntCooldown;
                        base.LeaveState();
                    }
                    private bool IsHitByCurrentEnemy()
                    {
                        BaseCombatEntity enemy = CurrentEnemy.Enemy;
                        return enemy.IsValid() && enemy.IsAlive() && Brain != null && Brain.IsAggressiveFrom(enemy);
                    }
                    protected override void OnDestroy()
                    {
                        _nextHuntTime = 0f;
                        _huntTargetCache?.Reset();
                        _noWeaponUntil = 0f;
                        base.OnDestroy();
                    }
                    private bool HasHuntWeapon()
                    {
                        float now = Time.time;
                        if (now < _noWeaponUntil) return false;
                        if (HasUsableWeapon(EquipConfig))
                        {
                            return true;
                        }
                        _noWeaponUntil = now + NoWeaponRecheckInterval;
                        return false;
                    }
                    public override int GetWeaponSlot()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        bool priorityMelee = cfg?.HunterState?.PriorityMelee ?? true;
                        return FindBestWeaponSlot(EquipConfig, priorityMelee);
                    }
                    private TargetSearchCache _huntTargetCache;
                    private const float HuntScanThrottle = 0.5f;
                    public override BaseCombatEntity FindBattleEnemy()
                    {
                        return (_huntTargetCache ??= new TargetSearchCache(HuntScanThrottle, FindBattleEnemyInternal)).GetOrSearch();
                    }
                    private BaseCombatEntity FindBattleEnemyInternal()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.HunterState == null) return null;
                        BaseCombatEntity best = null;
                        float bestScore = float.MinValue;
                        float radiusSqr = HunterAcquireRadius * HunterAcquireRadius;
                        foreach (BaseCombatEntity entity in Brain.GetNearestEntity<BaseCombatEntity>(null))
                        {
                            if ((entity.transform.position - Owner.transform.position).sqrMagnitude > radiusSqr) continue;
                            if (!CanTargetBattleEnemy(entity)) continue;
                            float score = ComputeHuntScore(entity);
                            if (score > bestScore) { bestScore = score; best = entity; }
                        }
                        return best;
                    }
                    private float ComputeHuntScore(BaseCombatEntity entity)
                    {
                        float dist = entity.Distance(Owner);
                        float hp = entity.Health();
                        float score = 100f / (1f + hp / 100f);
                        score /= 1f + dist / 30f;
                        score *= GetAnimalTypeWeight(entity);
                        if (!IsAggressiveAnimal(entity)) score += 0.5f;
                        if (CountNearbyHostiles(entity) > PackThreshold) score *= 0.5f;
                        return score;
                    }
                    private static float GetAnimalTypeWeight(BaseCombatEntity entity)
                    {
                        string n = entity.ShortPrefabName;
                        if (n.Contains("bear")) return 0.3f;
                        if (n.Contains("tiger")) return 0.3f;
                        if (n.Contains("panther")) return 0.4f;
                        if (n.Contains("crocodile")) return 0.4f;
                        if (n.Contains("wolf")) return 0.5f;
                        if (n.Contains("horse")) return 0.8f;
                        if (n.Contains("stag") || n.Contains("deer")) return 1.2f;
                        if (n.Contains("chicken")) return 1.5f;
                        return 1.0f;
                    }
                    private int CountNearbyHostiles(BaseCombatEntity center)
                    {
                        int count = 0;
                        float r2 = PackPenaltyRadius * PackPenaltyRadius;
                        Vector3 cpos = center.transform.position;
                        foreach (BaseCombatEntity e in Brain.GetNearestEntity<BaseCombatEntity>(null))
                        {
                            if (e == center || !e.IsValid() || !e.IsAlive()) continue;
                            if (e is not BaseAnimalNPC && !(e is BaseNPC2 n2 && n2.IsAnimal)) continue;
                            if ((e.transform.position - cpos).sqrMagnitude > r2) continue;
                            count++;
                            if (count > PackThreshold) return count;
                        }
                        return count;
                    }
                    public override bool CanTargetBattleEnemy(BaseCombatEntity entity)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        SetupHunting h = cfg?.HunterState;
                        if (h == null) return false;
                        if (!entity.IsValid() || !entity.IsAlive() || entity == Owner) return false;
                        if (IsAbandonBlacklisted(entity)) return false;
                        if (entity.IsSafeZone()) return false;
                        if (IsTargetInTurretRange(entity) && (Brain == null || !Brain.IsAggressiveFrom(entity))) return false;
                        bool isAnimal = entity is BaseAnimalNPC || (entity is BaseNPC2 n2 && n2.IsAnimal);
                        if (!isAnimal) return false;
                        if (Brain != null && Brain.IsAggressiveFrom(entity)) return true;
                        if (!h.CanHuntPlayerLivestock && entity.IsPlayerLivestock()) return false;
                        if (!h.CanHunting(entity)) return false;
                        return h.CanHunt || IsAggressiveAnimal(entity);
                    }
                    private static readonly HashSet<string> PredatorPrefabNames = new()
                    {
                        "wolf2", "bear", "polarbear", "panther", "tiger", "crocodile", "boar"
                    };
                    private bool IsAggressiveAnimal(BaseCombatEntity entity)
                    {
                        if (Brain != null && Brain.IsAggressiveFrom(entity)) return true;
                        if (entity is BaseAnimalNPC animal)
                        {
                            if (animal.brain == null) return false;
                            bool inCombatState = animal.brain.CurrentState is AnimalBrain.ChaseState or AnimalBrain.AttackState;
                            if (!inCombatState) return false;
                            var events = animal.brain.Events;
                            return events?.Memory?.Entity?.Get(events.CurrentInputMemorySlot) == Owner;
                        }
                        if (entity is BaseNPC2 npc2 && npc2.IsAnimal)
                        {
                            return PredatorPrefabNames.Contains(npc2.ShortPrefabName) && IsAITargetingMe(npc2);
                        }
                        return false;
                    }
                }

                public class MetabolismFsmState : MetabolismFsmStateBase
                {
                    public override string Name => "Metabolism";

                    public override bool CanPassHazardTrigger(Vector3 hazardCenter) => false;

                    protected override void OnFleeEntered()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        TrySayPhrase(cfg?.Phrases?.AttackerPhrases?.PhrasesRunAway.Phrase, 0f);
                    }
                    protected override void OnSayPhrase(string phrase) => SayPhrase(Owner, phrase);
                    protected override void OnConsumed(MetabolismDemand demand, Item item)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        TrySayPhrase(cfg?.Phrases?.MedicalState.Phrase, 30f);
                    }
                    protected override BaseCombatEntity GetBattleThreat(out Vector3 pos)
                    {
                        pos = Vector3.zero;
                        if (ParentFSM is not RoamingFSM fsm) return null;
                        BaseCombatEntity enemy = ReadThreat(fsm.AttackerState, ref pos);
                        if (pos != Vector3.zero) return enemy;
                        return ReadThreat(fsm.HunterState, ref pos);
                    }
                }

                public class MinerFsmState : MinerFsmStateBase
                {
                    #region Override Methods
                    protected override void EnterState()
                    {
                        base.EnterState();
                    }
                    protected override void LeaveState()
                    {
                        ResetTargetCache();
                        base.LeaveState();
                    }
                    protected override void OnDestroy()
                    {
                        ResetTargetCache();
                        base.OnDestroy();
                    }
                    public override bool CanPassHazardTrigger(Vector3 hazardCenter) => false;
                    protected override void ResetTargetCache()
                    {
                        _cachedMiningTarget = null;
                        _nextMiningScan = 0f;
                    }

                    protected override ResponseFromUpdateState UpdateState(float delta)
                    {
                        ResponseFromUpdateState resp = base.UpdateState(delta);
                        return resp;
                    }
                    protected override void OnSayPhrase(string phrase) => SayPhrase(Owner, phrase);
                    protected override bool CanEnterState()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.MinerState == null) return false;
                        if (!base.CanEnterState()) return false;
                        if (IsActionCooldown && TargetRequiresStrike(FindMiningTarget())) return false;
                        return true;
                    }
                    private BaseEntity _cachedMiningTarget;
                    private float _nextMiningScan;
                    private const float MiningScanThrottle = 1f;
                    protected override BaseEntity FindMiningTarget()
                    {
                        if (Time.time < _nextMiningScan && (_cachedMiningTarget == null || _cachedMiningTarget.IsValid()))
                            return _cachedMiningTarget;
                        _nextMiningScan = Time.time + MiningScanThrottle;
                        return _cachedMiningTarget = FindMiningTargetInternal();
                    }
                    private BaseEntity FindMiningTargetInternal()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.MinerState == null) return null;
                        BaseEntity best = null;
                        float bestScore = float.MinValue;
                        float maxRadiusSqr = MaxMiningRadius * MaxMiningRadius;
                        foreach (BaseEntity entity in Brain.GetNearestEntity<BaseEntity>(null))
                        {
                            if (!IsValidMinerCandidate(entity, cfg, maxRadiusSqr)) continue;
                            float score = ComputeTargetScore(entity);
                            if (score > bestScore) { bestScore = score; best = entity; }
                        }
                        foreach (CollectibleEntity entity in CollectibleHelper.GetCollectibleEntity(Owner.transform.position, MaxMiningRadius))
                        {
                            if (!IsValidMinerCandidate(entity, cfg, maxRadiusSqr)) continue;
                            float score = ComputeTargetScore(entity);
                            if (score > bestScore) { bestScore = score; best = entity; }
                        }
                        return best;
                    }
                    private bool IsValidMinerCandidate(BaseEntity entity, BotSetup cfg, float maxRadiusSqr)
                    {
                        if (!entity.IsValid()) return false;
                        if (IsStuckBlacklisted(entity)) return false;
                        if ((entity.transform.position - Owner.transform.position).sqrMagnitude > maxRadiusSqr) return false;
                        if (IsTargetInSafeZone(entity)) return false;
                        if (!cfg.MinerState.CanMining(entity)) return false;
                        if (!CanMineWithCurrentTools(entity)) return false;
                        if (entity is ResourceEntity resNode && !ResourceIsWorthMining(resNode)) return false;
                        if (!HasNeededItemsRespectingLimits(entity, cfg)) return false;
                        if (instance?.DeployableNature?.Call<bool>("IsDeployableNature", entity) ?? false) return false;
                        object hookResult = Interface.CallHook("CanRoamingNPCTargetResource", Owner, entity);
                        if (hookResult is bool hookBool && !hookBool) return false;
                        return true;
                    }
                    private bool ResourceIsWorthMining(ResourceEntity res)
                    {
                        if (res.ShortPrefabName.Contains("cactus")) return false;
                        ResourceDispenser disp = res.GetComponent<ResourceDispenser>();
                        if (disp == null) return false;
                        if (disp.containedItems != null)
                            foreach (var it in disp.containedItems) if (it != null && it.amount > 0f && it.itemDef != null) return true;
                        if (disp.finishBonus != null)
                            foreach (var it in disp.finishBonus) if (it != null && it.amount > 0f && it.itemDef != null) return true;
                        return false;
                    }
                    private bool HasNeededItemsRespectingLimits(BaseEntity entity, BotSetup cfg)
                    {
                        SetupMining ms = cfg?.MinerState;
                        bool limits = ms?.LootAmountLimitations != null && ms.LootAmountLimitations.Count > 0 && !HasActiveRequired();
                        if (!limits && ms?.LootValue?.Enable != true) return true;
                        switch (entity)
                        {
                            case CollectibleEntity coll:
                                if (coll.itemList == null || Owner is not RoamingNpc bot) return true;
                                for (int i = 0; i < coll.itemList.Length; i++)
                                    if (bot.WantsLoot(coll.itemList[i]?.itemDef)) return true;
                                return false;
                            case DroppedItem dropped:
                                return dropped.item?.info == null || ShouldTakeItem(dropped.item);
                            case ResourceEntity res:
                                if (!limits) return true;
                                ResourceDispenser disp = res.GetComponent<ResourceDispenser>();
                                if (disp == null) return true;
                                if (disp.containedItems != null)
                                {
                                    foreach (var it in disp.containedItems)
                                    {
                                        if (it?.itemDef == null) continue;
                                        if (!ms.IsAtItemLimit(Owner, it.itemDef.itemid, it.itemDef.shortname)) return true;
                                    }
                                }
                                if (disp.finishBonus != null)
                                {
                                    foreach (var it in disp.finishBonus)
                                    {
                                        if (it?.itemDef == null) continue;
                                        if (!ms.IsAtItemLimit(Owner, it.itemDef.itemid, it.itemDef.shortname)) return true;
                                    }
                                }
                                return false;
                            case LootContainer cont:
                                if (cont.inventory?.itemList == null) return true;
                                for (int i = 0; i < cont.inventory.itemList.Count; i++)
                                {
                                    var it = cont.inventory.itemList[i];
                                    if (it?.info != null && ShouldTakeItem(it)) return true;
                                }
                                return false;
                            default:
                                return true;
                        }
                    }
                    protected override bool CanMineWithCurrentTools(BaseEntity entity)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (entity is BaseCorpse corpse)
                        {
                            bool canButcher = (cfg?.MinerState?.CanButcher(corpse) ?? false) && FindKnifeSlot() >= 0;
                            bool canLoot = corpse is LootableCorpse && (cfg?.MinerState?.CanLootedCorpse == true);
                            return canButcher || canLoot;
                        }
                        if (entity is TreeEntity || entity is ResourceEntity)
                            return HasLivingToolFor(entity);
                        return base.CanMineWithCurrentTools(entity);
                    }
                    private bool HasLivingToolFor(BaseEntity entity)
                    {
                        ItemContainer belt = Owner?.inventory?.containerBelt;
                        if (belt == null) return false;
                        bool forTree = entity is TreeEntity || EntityYieldsWood(entity);
                        for (int i = 0; i < belt.capacity; i++)
                        {
                            Item item = belt.GetSlot(i);
                            if (item?.GetHeldEntity() is not BaseMelee melee || !HelperBotItems.IsGatherTool(melee, forTree)) continue;
                            if (item.isBroken) continue;
                            if (TryFuelTool(melee)) return true;
                        }
                        return false;
                    }
                    private static bool TargetRequiresStrike(BaseEntity entity)
                    {
                        if (entity is TreeEntity || entity is ResourceEntity) return true;
                        if (entity is LootContainer loot && IsBarrelOrSign(loot)) return true;
                        return false;
                    }
                    protected override bool CanActOnTarget(BaseEntity entity)
                    {
                        if (!base.CanActOnTarget(entity)) return false;
                        if (instance?.DeployableNature?.Call<bool>("IsDeployableNature", entity) ?? false) return false;
                        object hookResult = Interface.CallHook("CanRoamingNPCTargetResource", Owner, entity);
                        if (hookResult is bool hookBool && !hookBool) return false;
                        return true;
                    }
                    protected override Vector3? GetHomePoint()
                    {
                        if (Owner == null) return null;
                        return instance?.GetLastBotStashPos(Owner.userID);
                    }
                    protected override bool ShouldTakeItem(Item item)
                    {
                        if (!base.ShouldTakeItem(item)) return false;
                        RoamingNpc bot = Owner as RoamingNpc;
                        if (bot != null && bot.CanWearFound() && bot.FoundWearSlot(item) >= 0) return true;
                        if (bot != null && !bot.WantsLoot(item)) return false;
                        if (item.info.category == ItemCategory.Attire && CalculateProtectionChange(item) <= 0f) return false;
                        return true;
                    }
                    protected override bool TransferContainerItems(ItemContainer from) =>
                        Owner is RoamingNpc bot ? bot.TakeLoot(from, canTake: ShouldTakeItem) > 0 : base.TransferContainerItems(from);
                    protected override bool HasActiveRequired() => (Owner as RoamingNpc)?.HasPendingRequired() ?? false;
                    protected override bool MatchesRequired(BaseEntity entity)
                    {
                        RoamingNpc bot = Owner as RoamingNpc;
                        if (bot == null || !bot.HasPendingRequired()) return false;
                        switch (entity)
                        {
                            case CollectibleEntity coll:
                                if (coll.itemList == null) return false;
                                for (int i = 0; i < coll.itemList.Length; i++)
                                {
                                    var it = coll.itemList[i];
                                    if (it?.itemDef != null && bot.RequiresItem(it.itemDef.itemid)) return true;
                                }
                                return false;
                            case DroppedItem dropped:
                                return dropped.item?.info != null && bot.RequiresItem(dropped.item.info.itemid);
                            case ResourceEntity res:
                                ResourceDispenser disp = res.GetComponent<ResourceDispenser>();
                                if (disp == null) return false;
                                if (disp.containedItems != null)
                                    foreach (var it in disp.containedItems)
                                        if (it?.itemDef != null && bot.RequiresItem(it.itemDef.itemid)) return true;
                                if (disp.finishBonus != null)
                                    foreach (var it in disp.finishBonus)
                                        if (it?.itemDef != null && bot.RequiresItem(it.itemDef.itemid)) return true;
                                return false;
                            case LootContainer loot:
                                if (loot.inventory?.itemList == null) return false;
                                for (int i = 0; i < loot.inventory.itemList.Count; i++)
                                {
                                    var it = loot.inventory.itemList[i];
                                    if (it?.info != null && bot.RequiresItem(it.info.itemid)) return true;
                                }
                                return false;
                            case LootableCorpse corpse:
                                if (corpse.containers == null) return false;
                                for (int c = 0; c < corpse.containers.Length; c++)
                                {
                                    var cont = corpse.containers[c];
                                    if (cont?.itemList == null) continue;
                                    for (int i = 0; i < cont.itemList.Count; i++)
                                    {
                                        var it = cont.itemList[i];
                                        if (it?.info != null && bot.RequiresItem(it.info.itemid)) return true;
                                    }
                                }
                                return false;
                        }
                        return false;
                    }
                    private float CalculateProtectionChange(Item candidate)
                    {
                        if (candidate?.info == null) return 0f;
                        if (!candidate.info.TryGetComponent<ItemModWearable>(out ItemModWearable newMod)) return 0f;
                        float gained = SumAllProtection(newMod, candidate);
                        float removed = 0f;
                        ItemContainer wear = Owner?.inventory?.containerWear;
                        if (wear?.itemList != null)
                        {
                            for (int i = 0; i < wear.itemList.Count; i++)
                            {
                                Item worn = wear.itemList[i];
                                if (worn == null || worn == candidate) continue;
                                if (!worn.info.TryGetComponent<ItemModWearable>(out ItemModWearable wornMod)) continue;
                                if (!newMod.CanExistWith(wornMod)) removed += SumAllProtection(wornMod, worn);
                            }
                        }
                        return gained - removed;
                    }
                    private static float SumAllProtection(ItemModWearable mod, Item item)
                    {
                        float total = 0f;
                        total += mod.GetProtection(item, DamageType.Bullet);
                        total += mod.GetProtection(item, DamageType.Arrow);
                        total += mod.GetProtection(item, DamageType.Bite);
                        total += mod.GetProtection(item, DamageType.Bleeding);
                        total += mod.GetProtection(item, DamageType.Blunt);
                        total += mod.GetProtection(item, DamageType.Cold);
                        total += mod.GetProtection(item, DamageType.Explosion);
                        total += mod.GetProtection(item, DamageType.Radiation);
                        total += mod.GetProtection(item, DamageType.Slash);
                        total += mod.GetProtection(item, DamageType.Stab);
                        return total;
                    }
                    protected override BaseEntity FindSmartPickupTarget()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg?.MinerState == null) return null;
                        float radiusSqr = SmartPickupRadius * SmartPickupRadius;
                        foreach (BaseEntity entity in Brain.GetNearestEntity<BaseEntity>(null))
                        {
                            if (!IsValidPickupCandidate(entity, cfg, radiusSqr)) continue;
                            return entity;
                        }
                        foreach (CollectibleEntity entity in CollectibleHelper.GetCollectibleEntity(Owner.transform.position, SmartPickupRadius))
                        {
                            if (!IsValidPickupCandidate(entity, cfg, radiusSqr)) continue;
                            return entity;
                        }
                        return null;
                    }
                    private bool IsValidPickupCandidate(BaseEntity entity, BotSetup cfg, float radiusSqr)
                    {
                        if (!entity.IsValid()) return false;
                        if (!(entity is CollectibleEntity) && !(entity is DroppedItem)) return false;
                        if ((entity.transform.position - Owner.transform.position).sqrMagnitude > radiusSqr) return false;
                        if (IsStuckBlacklisted(entity)) return false;
                        if (!cfg.MinerState.CanMining(entity)) return false;
                        if (!CanActOnTarget(entity)) return false;
                        if (entity is DroppedItem dropped && (dropped.item == null || !ShouldTakeItem(dropped.item))) return false;
                        if (!HasActiveRequired() && !HasNeededItemsRespectingLimits(entity, cfg)) return false;
                        return true;
                    }

                    protected override void OnPickupCollectible(CollectibleEntity entity)
                    {
                        TrySayMinerPhrase(mp => mp.PhrasesPickupCollectable.Phrase);
                    }
                    protected override void OnPickupDropped(DroppedItem entity) => TrySayMinerPhrase(mp => mp.PhrasesPickupItem.Phrase);
                    protected override void PerformAction(BaseEntity entity)
                    {
                        RoamingNpc bot = Owner as RoamingNpc;
                        if (bot == null || !bot.CanWearFound())
                        {
                            base.PerformAction(entity);
                            return;
                        }
                        List<Item> before = Pool.Get<List<Item>>();
                        bot.CollectCarried(before);
                        base.PerformAction(entity);
                        if (bot.IsValid()) bot.WearFoundSince(before);
                        Pool.FreeUnmanaged(ref before);
                    }
                    protected override void OnLootCorpse(LootableCorpse corpse) => TrySayMinerPhrase(mp => mp.PhrasesLootingCorpse.Phrase);
                    protected override void OnLootContainer(LootContainer loot) => TrySayMinerPhrase(mp => mp.PhrasesLooting.Phrase);
                    protected override void OnMiningTree(TreeEntity tree) => TrySayMinerPhrase(mp => mp.PhrasesMiningTree.Phrase);
                    protected override void OnMiningOre(BaseEntity entity) => TrySayMinerPhrase(mp => mp.PhrasesMiningOre.Phrase);
                    protected override void OnBreakingBarrel(BaseEntity entity) => TrySayMinerPhrase(mp => mp.PhrasesBreaking.Phrase);
                    protected override void OnButcherCorpse(BaseCorpse corpse)
                    {
                        TrySayMinerPhrase(mp => mp.PhrasesButcherCorpse.Phrase);
                    }
                    protected override bool ShouldButcherCorpse(BaseCorpse corpse)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        return cfg?.MinerState?.CanButcher(corpse) ?? false;
                    }
                    protected override bool ConsumesToolFuel(BaseMelee tool)
                    {
                        if (tool is not Chainsaw) return false;
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        return cfg?.MinerState?.CanFuelUseFromChainsaw ?? false;
                    }
                    #endregion

                    #region Methods
                    private void TrySayMinerPhrase(Func<SetupPhrase.SetupPhraseMinerState, string> getter)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        SetupPhrase.SetupPhraseMinerState mp = cfg?.Phrases?.MinerPhrases;
                        if (mp == null) return;
                        TrySayPhrase(getter(mp), 30f);
                    }
                    #endregion
                }

                public class FullFsmState : RoamingFsmStateBase
                {
                    #region Fields And Properties
                    private const float DropCupboardCheckRadius = 30f;
                    private const float DropPreventBuildingRadius = 1f;
                    private const int DropOverlapBufferSize = 64;
                    private const float RetryAfterFailDelay = 10f;
                    private const int EscalateAfterFails = 3;
                    private float _nextRetryTime;
                    private int _consecutiveFails;
                    private bool _limitChecked;
                    private const float WanderMin = 100f;
                    private const float WanderMax = 200f;
                    private const float WanderNavmeshSnap = 8f;
                    private const int WanderTargetTries = 6;
                    private const float GroundCheckInterval = 0.3f;
                    private float _nextGroundCheck;
                    private const float FullWanderTimeout = 600f;
                    private static readonly int GroundCheckLayers = LayerMask.GetMask("World", "Terrain", "Default", "Construction", "Deployed");
                    private static readonly int DropPreventBuildingLayer = LayerMask.GetMask("Prevent Building");
                    private static readonly int DropBuildingCheckLayers = LayerMask.GetMask("Default", "Construction", "Deployed");
                    private static readonly int DropDeployedLayer = LayerMask.NameToLayer("Deployed");
                    private static readonly Collider[] DropOverlapBuffer = new Collider[DropOverlapBufferSize];

                    public override string Name => "Full";
                    protected override BaseEntity GetChaseEnemy => null;
                    protected override float MinDistanceMovedEnemyForAddPoint => 0f;
                    #endregion

                    #region Override Methods
                    protected override void OnDestroy()
                    {
                        _nextRetryTime = 0f;
                        _consecutiveFails = 0;
                        base.OnDestroy();
                    }
                    protected override void EnterState()
                    {
                        base.EnterState();
                        _nextGroundCheck = 0f;
                        _limitChecked = false;
                        PickNewWanderTarget();
                    }
                    protected override void LeaveState()
                    {
                        _nextRetryTime = Time.time + RetryAfterFailDelay;
                        if (Owner.IsValid() && (Owner as RoamingNpc)?.HoldsNightLight != true) Owner.EquipWeapon(-1);
                        base.LeaveState();
                    }
                    protected override bool CanEnterState()
                    {
                        if (Owner.WaterFactorNoWaves() >= 0.65f) return false;
                        if (!Owner.inventory.containerMain.IsFull()) return false;
                        if (Time.time < _nextRetryTime) return false;
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg == null) return false;
                        if (!cfg.FullState.Stash.Enable && !cfg.FullState.Box.Enable) return false;
                        if (CountDepositable() == 0)
                        {
                            _nextRetryTime = Time.time + RetryAfterFailDelay;
                            return false;
                        }
                        if (Interface.CallHook("OnBotLootToHome", Owner, false) is bool home && home) return false;
                        if (cfg.FullState.DiscardAtLimit) return true;
                        GetContainerRoom(cfg, out bool stashAllowed, out bool boxAllowed);
                        if (stashAllowed || boxAllowed)
                        {
                            return true;
                        }
                        return false;
                    }
                    protected override ResponseFromUpdateState UpdateState(float delta)
                    {
                        if (Owner.WaterFactorNoWaves() >= 0.65f) return ResponseFromUpdateState.Failure;
                        if (!Owner.inventory.containerMain.IsFull()) return ResponseFromUpdateState.Completed;
                        if (!_limitChecked)
                        {
                            _limitChecked = true;
                            if (TryDiscardAtLimit())
                            {
                                _consecutiveFails = 0;
                                return ResponseFromUpdateState.Completed;
                            }
                        }
                        base.UpdateState(delta);
                        if (TimerState > FullWanderTimeout) { _consecutiveFails++; return ResponseFromUpdateState.Failure; }
                        if (Time.time >= _nextGroundCheck)
                        {
                            _nextGroundCheck = Time.time + GroundCheckInterval;
                            bool relaxed = _consecutiveFails >= EscalateAfterFails;
                            if (HelperMap.TryGetGroundUnderBody(Owner, out Vector3 ground) && IsValidStashPosition(ground, Owner.userID, relaxed)
                                && Interface.CallHook("CanRoamingNPCStash", Owner, ground) == null)
                            {
                                Navigator?.Stop();
                                if (TryDepositItems(ground)) { _consecutiveFails = 0; return ResponseFromUpdateState.Completed; }
                                _consecutiveFails++;
                                return ResponseFromUpdateState.Failure;
                            }
                        }
                        if (IsStuck) { ResetStuck(); PickNewWanderTarget(); }
                        else if (modeRouter == IRouterState.ModeRouter.Finish || modeRouter == IRouterState.ModeRouter.Idle) PickNewWanderTarget();
                        return ResponseFromUpdateState.NONE;
                    }
                    #endregion

                    #region Methods
                    private void PickNewWanderTarget()
                    {
                        Vector3 here = Owner.transform.position;
                        Vector3 pos = here;
                        Vector3 bestPos = Vector3.zero;
                        float bestDepth = float.MaxValue;
                        bool avoidSafeZones = Owner.AvoidSafeZonesNow;
                        for (int i = 0; i < WanderTargetTries; i++)
                        {
                            Vector3 dir = new Vector3(Random.Range(-1f, 1f), 0f, Random.Range(-1f, 1f));
                            if (dir.sqrMagnitude < 0.01f) dir = Owner.eyes.BodyForward();
                            dir = dir.normalized;
                            pos = here + dir * Random.Range(WanderMin, WanderMax);
                            HelperMap.ToGroundPoint(ref pos);
                            if (!HelperBuildingNavMesh.SampleWorldNavmesh(pos, WanderNavmeshSnap, out Vector3 onMesh))
                            {
                                continue;
                            }
                            pos = onMesh;
                            if (avoidSafeZones && HelperSafeZones.IsWayBlocked(here, pos))
                            {
                                continue;
                            }
                            float depth = WanderLegMaxDepth(here, pos);
                            if (depth <= 0f && !IsPointTooDeep(pos))
                            {
                                bestPos = pos;
                                break;
                            }
                            if (depth < bestDepth) { bestDepth = depth; bestPos = pos; }
                        }
                        if (bestPos != Vector3.zero) pos = bestPos;
                        else
                        {
                            Stop();
                            return;
                        }
                        SetTarget(pos);
                    }
                    private static float WanderLegMaxDepth(Vector3 from, Vector3 to)
                    {
                        float maxDepth = 0f;
                        for (int step = 1; step <= 3; step++)
                        {
                            Vector3 p = Vector3.Lerp(from, to, step * 0.25f);
                            if (TerrainMeta.HeightMap != null) p.y = TerrainMeta.HeightMap.GetHeight(p);
                            var water = WaterLevel.GetWaterInfo(p, waves: false, volumes: false);
                            if (water.isValid)
                            {
                                float depth = water.surfaceLevel - p.y;
                                if (depth > maxDepth) maxDepth = depth;
                            }
                        }
                        return maxDepth;
                    }
                    public static bool TryGetStashGroundPoint(BasePlayer bot, out Vector3 ground)
                    {
                        return HelperMap.TryGetGroundUnderBody(bot, out ground);
                    }

                    public static bool IsValidStashPosition(Vector3 pos, ulong ownerId, bool relaxed = false)
                    {
                        var water = WaterLevel.GetWaterInfo(pos, waves: false, volumes: true);
                        if (water.overallDepth > 0.05f) return false;
                        if (TerrainMeta.HeightMap != null && TerrainMeta.HeightMap.GetHeight(pos) < WaterSystem.OceanLevel - 0.1f) return false;
                        if (HelperSafeZones.IsPointInside(pos)) return false;
                        if (!HelperMap.IsInTerrain(pos, 1f, 4f)) return false;
                        if (!relaxed && HelperMonuments.Instance != null && HelperMonuments.Instance.HasMonument(pos)) return false;
                        if (!relaxed && HelperRoads.CheckRoad(pos)) return false;
                        if (!Physics.Raycast(pos + Vector3.up * 2f, Vector3.down, out var hit, 5f, GroundCheckLayers, QueryTriggerInteraction.Ignore)) return false;
                        if (hit.normal.y < 0.7f) return false;
                        if (!HelperMap.IsOnStaticSupport(pos, GroundCheckLayers)) return false;
                        int preventCount = Physics.OverlapSphereNonAlloc(pos, DropPreventBuildingRadius, DropOverlapBuffer, DropPreventBuildingLayer, QueryTriggerInteraction.Collide);
                        if (preventCount > 0) return false;
                        int aroundCount = Physics.OverlapSphereNonAlloc(pos, DropCupboardCheckRadius, DropOverlapBuffer, DropBuildingCheckLayers, QueryTriggerInteraction.Collide);
                        if (aroundCount >= DropOverlapBuffer.Length) return false;
                        for (int i = 0; i < aroundCount; i++)
                        {
                            Collider col = DropOverlapBuffer[i];
                            if (col == null) continue;
                            if (col.ToBaseEntity() is BuildingPrivlidge bp)
                            {
                                if (ownerId == 0UL || !bp.IsAuthed(ownerId)) return false;
                                continue;
                            }
                            string colName = col.name;
                            if (colName.Contains("ice_sheet") || colName.Contains("iceberg") || colName.Contains("shore_ice")
                                || colName.Contains("cliff") || colName.Contains("rocks") || colName.Contains("rock_formation")) return false;
                            if (col.gameObject.layer == DropDeployedLayer) return false;
                        }
                        return true;
                    }
                    private bool TryDepositItems(Vector3 pos)
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg == null) return false;
                        int depositable = CountDepositable();
                        if (depositable == 0) return false;
                        GetContainerRoom(cfg, out bool stashAllowed, out bool boxAllowed);
                        IItemContainerEntity container = null;
                        bool boxFirst = depositable > StashSlots && boxAllowed;
                        if (boxFirst) container = cfg.FullState.CreateBox(pos);
                        if (container == null && stashAllowed) container = cfg.FullState.CreateStash(pos);
                        if (container == null && boxAllowed && !boxFirst) container = cfg.FullState.CreateBox(pos);
                        if (container == null)
                        {
                            if (!stashAllowed && !boxAllowed && cfg.FullState.DiscardAtLimit)
                                return DiscardDepositable() > 0 && !Owner.inventory.containerMain.IsFull();
                            return false;
                        }
                        instance?.RegisterBotStash(Owner.userID, container as BaseEntity);
                        TrySayPhrase(cfg.Phrases?.FullState.Phrase, 30f);
                        List<Item> items = Pool.Get<List<Item>>();
                        items.AddRange(Owner.inventory.containerMain.itemList);
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (IsDepositable(items[i])) items[i].MoveToContainer(container.inventory);
                        }
                        Pool.FreeUnmanaged(ref items);
                        if (container is StashContainer stash && cfg.FullState.Stash.CanHideStash) stash.SetHidden(true);
                        return !Owner.inventory.containerMain.IsFull();
                    }
                    private bool TryDiscardAtLimit()
                    {
                        BotSetup cfg = Owner?.ConfigNPC as BotSetup;
                        if (cfg == null || !cfg.FullState.DiscardAtLimit) return false;
                        GetContainerRoom(cfg, out bool stashAllowed, out bool boxAllowed);
                        if (stashAllowed || boxAllowed) return false;
                        return DiscardDepositable() > 0 && !Owner.inventory.containerMain.IsFull();
                    }

                    private void GetContainerRoom(BotSetup cfg, out bool stashAllowed, out bool boxAllowed)
                    {
                        ulong uid = Owner.userID;
                        int stashes = instance?.CountActiveBotContainers(uid, true) ?? 0;
                        int boxes = instance?.CountActiveBotContainers(uid, false) ?? 0;
                        stashAllowed = cfg.FullState.Stash.Enable && (cfg.FullState.Stash.MaxStash <= 0 || stashes < cfg.FullState.Stash.MaxStash);
                        boxAllowed = cfg.FullState.Box.Enable && (cfg.FullState.Box.MaxBox <= 0 || boxes < cfg.FullState.Box.MaxBox);
                    }

                    private int DiscardDepositable()
                    {
                        ItemContainer main = Owner.inventory.containerMain;
                        int stacks = 0;
                        for (int i = main.itemList.Count - 1; i >= 0; i--)
                        {
                            if (i >= main.itemList.Count) continue;
                            Item item = main.itemList[i];
                            if (!IsDepositable(item)) continue;
                            stacks++;
                            item.RemoveFromContainer();
                            item.Remove();
                        }
                        return stacks;
                    }

                    private const int StashSlots = 6;
                    private bool IsDepositable(Item item) => (Owner as RoamingNpc)?.IsDepositable(item) == true;
                    private int CountDepositable()
                    {
                        int count = 0;
                        foreach (Item item in Owner.inventory.containerMain.itemList)
                            if (IsDepositable(item)) count++;
                        return count;
                    }
                    #endregion
                }

                public class RecyclerFsmState : RoamingFsmStateBase
                {
                    #region Fields And Properties
                    private static readonly HashSet<Recycler> Claimed = new();
                    private Recycler _recycler;
                    private readonly List<Item> _loaded = new();
                    private bool _started;
                    private Vector3 _stand;
                    private float _arriveBy;
                    private float _recycleBy;
                    private float _returnUntil;
                    private float _nextRetry;
                    private float _nextRecycle;
                    private float _nextSearch;
                    private bool _searchedFull;
                    private float _nextRouteRetry;
                    private float _nextVetoCheck;
                    private int _routeRetries;
                    private Recycler _found;
                    private Vector3 _foundStand;

                    private const int InputSlots = 6;
                    private const float UseDistance = 3f;
                    private const float SearchInterval = 5f;
                    private const float RetryAfterFail = 30f;
                    private const int MaxReachChecks = 3;
                    private const int MaxRouteRetries = 2;
                    private const float UnusableTTL = 600f;
                    private const float ReturnTime = 600f;
                    private const float RecycleTimeout = 300f;
                    private const float RecycleInterval = 600f;
                    private const float TravelBase = 20f;
                    private const float TravelSpeed = 3.5f;
                    private const float TravelSlack = 2.5f;

                    public override string Name => "Recycler";
                    protected override BaseEntity GetChaseEnemy => null;
                    protected override float MinDistanceMovedEnemyForAddPoint => 0f;
                    #endregion

                    #region Override Methods
                    protected override void OnDestroy()
                    {
                        Release();
                        _found = null;
                        _nextRetry = 0f;
                        _nextRecycle = 0f;
                        _nextSearch = 0f;
                        _searchedFull = false;
                        base.OnDestroy();
                    }
                    protected override bool CanEnterState()
                    {
                        if (!Owner.IsValid() || Owner.IsSwimming() || Owner.IsSafeZone() || Time.time < _nextRetry) return false;
                        if (ParentFSM?.GetCurrentState() == this) return false;
                        SetupRecycling setup = (Owner.ConfigNPC as BotSetup)?.RecyclerState;
                        if (setup?.Enable != true) return false;
                        bool full = Owner.inventory.containerMain.IsFull();
                        if (Time.time >= _nextSearch || full != _searchedFull)
                        {
                            _nextSearch = Time.time + SearchInterval;
                            _searchedFull = full;
                            if (_recycler != null) _found = CanReturn(setup) ? _recycler : null;
                            else if (Time.time < _nextRecycle && !full) _found = null;
                            else _found = CountRecyclable(setup) >= Mathf.Max(1, setup.MinStacks) ? FindRecycler(setup) : null;
                        }
                        return _found != null && (_found == _recycler || !Claimed.Contains(_found));
                    }
                    protected override void EnterState()
                    {
                        base.EnterState();
                        if (_found != null)
                        {
                            _recycler = _found;
                            _stand = _foundStand;
                            _found = null;
                        }
                        _returnUntil = 0f;
                        _routeRetries = 0;
                        if (_recycler == null) return;
                        Claimed.Add(_recycler);
                        _arriveBy = Time.time + TravelBase + Vector3.Distance(Owner.transform.position, _stand) / TravelSpeed * TravelSlack;
                        SetTarget(_stand);
                    }
                    protected override void LeaveState()
                    {
                        Navigator?.ClearFacingDirectionOverride();
                        if (_recycler.IsValid() && HasOwnItems()) _returnUntil = Time.time + ReturnTime;
                        else Release();
                        base.LeaveState();
                    }
                    protected override ResponseFromUpdateState UpdateState(float delta)
                    {
                        if (!_recycler.IsValid() || Owner.IsSwimming() || Owner.IsSafeZone()) return Fail(false);
                        if (Time.time >= _nextVetoCheck)
                        {
                            _nextVetoCheck = Time.time + 1f;
                            if (Interface.CallHook("CanRoamingNPCTargetResource", Owner, _recycler) is bool allowed && !allowed)
                            {
                                return Fail(false);
                            }
                        }
                        if (!IsNear(_recycler))
                        {
                            base.UpdateState(delta);
                            if (IsStuck)
                            {
                                bool safeZone = StuckReasonLatched == StuckReason.SafeZone;
                                if (safeZone || _routeRetries >= MaxRouteRetries)
                                {
                                    return Fail(!safeZone);
                                }
                                _routeRetries++;
                                ResetStuck();
                                SetTarget(_stand);
                                return ResponseFromUpdateState.NONE;
                            }
                            if (Time.time > _arriveBy)
                            {
                                return Fail(true);
                            }
                            if (modeRouter == IRouterState.ModeRouter.Idle && Time.time >= _nextRouteRetry)
                            {
                                _nextRouteRetry = Time.time + 1f;
                                SetTarget(_stand);
                            }
                            if (modeRouter != IRouterState.ModeRouter.Finish) return ResponseFromUpdateState.NONE;
                            if (!IsNear(_recycler))
                            {
                                return Fail(true);
                            }
                        }
                        if (modeRouter == IRouterState.ModeRouter.Moved) Stop();
                        Vector3 look = _recycler.CenterPoint() - Owner.eyes.position;
                        if (look.sqrMagnitude > 0.01f) Navigator?.SetFacingDirectionOverride(look.normalized);
                        if (!_started)
                        {
                            if (!IsFree(_recycler))
                            {
                                return Fail(true);
                            }
                            BotSetup cfg = Owner.ConfigNPC as BotSetup;
                            if (cfg == null || Load(cfg.RecyclerState) == 0) return Fail(false);
                            _recycler.StartRecycling();
                            _started = true;
                            _recycleBy = Time.time + RecycleTimeout;
                            TrySayPhrase(cfg.Phrases?.RecyclerState.Phrase, 30f);
                            return ResponseFromUpdateState.NONE;
                        }
                        if (_recycler.IsOn() && Time.time < _recycleBy) return ResponseFromUpdateState.NONE;
                        if (_recycler.IsOn()) _recycler.StopRecycling();
                        Collect();
                        Release();
                        _nextRecycle = Time.time + RecycleInterval;
                        return ResponseFromUpdateState.Completed;
                    }
                    #endregion

                    #region Methods
                    private ResponseFromUpdateState Fail(bool unusable)
                    {
                        if (unusable && _recycler != null) Owner.BlacklistTarget(_recycler, UnusableTTL);
                        _nextRetry = Time.time + RetryAfterFail;
                        return ResponseFromUpdateState.Failure;
                    }

                    private Recycler FindRecycler(SetupRecycling setup)
                    {
                        HashSet<Recycler> all = instance?._recyclers;
                        if (all == null || all.Count == 0) return null;
                        Vector3 here = Owner.transform.position;
                        float maxSqr = setup.Radius * setup.Radius;
                        List<Recycler> near = Pool.Get<List<Recycler>>();
                        foreach (Recycler recycler in all)
                        {
                            if (!recycler.IsValid() || (recycler.transform.position - here).sqrMagnitude > maxSqr) continue;
                            if (Claimed.Contains(recycler) || Owner.IsTargetBlacklisted(recycler) || !IsUsable(recycler)) continue;
                            near.Add(recycler);
                        }
                        near.Sort((a, b) => (a.transform.position - here).sqrMagnitude.CompareTo((b.transform.position - here).sqrMagnitude));
                        Recycler result = null;
                        for (int i = 0; i < near.Count && i < MaxReachChecks; i++)
                        {
                            if (TryStand(near[i], out _foundStand))
                            {
                                result = near[i];
                                break;
                            }
                            Owner.BlacklistTarget(near[i], UnusableTTL);
                        }
                        Pool.FreeUnmanaged(ref near);
                        return result;
                    }

                    private bool CanReturn(SetupRecycling setup)
                    {
                        if (Time.time > _returnUntil || !_recycler.IsValid() || Owner.IsTargetBlacklisted(_recycler) || !HasOwnItems())
                        {
                            Release();
                            return false;
                        }
                        if ((_recycler.transform.position - Owner.transform.position).sqrMagnitude > setup.Radius * setup.Radius) return false;
                        if (Interface.CallHook("CanRoamingNPCTargetResource", Owner, _recycler) is bool allowed && !allowed) return false;
                        return TryStand(_recycler, out _foundStand);
                    }

                    private static bool IsFree(Recycler recycler) => !recycler.IsOn() && !recycler.IsOpen() && recycler.inventory.itemList.Count == 0
                        && recycler.GetRecyclerState() != Recycler.RecyclerState.Unpowered;

                    private bool IsUsable(Recycler recycler)
                    {
                        if (!IsFree(recycler) || recycler.GetBuildingPrivilege() != null) return false;
                        if (HelperSafeZones.IsPointInside(recycler.transform.position)) return false;
                        return !(Interface.CallHook("CanRoamingNPCTargetResource", Owner, recycler) is bool allowed && !allowed);
                    }

                    private bool TryStand(Recycler recycler, out Vector3 stand)
                    {
                        stand = Vector3.zero;
                        if (Navigator == null) return false;
                        Vector3 side = recycler.ClosestPoint(Owner.transform.position);
                        return Navigator.TryNearestWalkable(side, UseDistance - 0.5f, out stand)
                               && (recycler.ClosestPoint(stand) - stand).sqrMagnitude <= UseDistance * UseDistance
                               && Navigator.CanReachPoint(stand);
                    }

                    private bool IsNear(Recycler recycler)
                    {
                        Vector3 pos = Owner.transform.position;
                        return (recycler.ClosestPoint(pos) - pos).sqrMagnitude <= UseDistance * UseDistance;
                    }

                    private int Load(SetupRecycling setup)
                    {
                        List<Item> items = Pool.Get<List<Item>>();
                        items.AddRange(Owner.inventory.containerMain.itemList);
                        int slot = 0;
                        for (int i = 0; i < items.Count && slot < InputSlots; i++)
                        {
                            if (!IsRecyclable(items[i], setup) || !items[i].MoveToContainer(_recycler.inventory, slot)) continue;
                            _loaded.Add(items[i]);
                            slot++;
                        }
                        Pool.FreeUnmanaged(ref items);
                        return _loaded.Count;
                    }

                    private void Collect()
                    {
                        List<Item> items = Pool.Get<List<Item>>();
                        items.AddRange(_recycler.inventory.itemList);
                        for (int i = 0; i < items.Count; i++)
                            if (IsOwn(items[i])) items[i].MoveToContainer(Owner.inventory.containerMain);
                        Pool.FreeUnmanaged(ref items);
                    }

                    private bool IsOwn(Item item) => item.position >= InputSlots || _loaded.Contains(item);

                    private bool HasOwnItems()
                    {
                        foreach (Item item in _recycler.inventory.itemList)
                            if (IsOwn(item)) return true;
                        return false;
                    }

                    private void Release()
                    {
                        if (_recycler != null) Claimed.Remove(_recycler);
                        _recycler = null;
                        _loaded.Clear();
                        _started = false;
                        _returnUntil = 0f;
                    }

                    private int CountRecyclable(SetupRecycling setup)
                    {
                        int count = 0;
                        foreach (Item item in Owner.inventory.containerMain.itemList)
                            if (IsRecyclable(item, setup)) count++;
                        return count;
                    }

                    private bool IsRecyclable(Item item, SetupRecycling setup)
                    {
                        ItemDefinition def = item?.info;
                        if (def?.Blueprint == null || def.category == ItemCategory.Food) return false;
                        if (setup.ComponentsOnly && def.category != ItemCategory.Component) return false;
                        if (setup.Exclude.Contains(def.shortname)) return false;
                        return (Owner as RoamingNpc)?.IsDepositable(item) == true;
                    }
                    #endregion
                }
            }
        }

        #endregion
    }
}

namespace Oxide.Plugins.RoamingNPCex
{
    public class BotContainerLifetime : MonoBehaviour
    {
        public float Duration { get; private set; }
        public float KillTime { get; private set; }
        public bool HasTimer => KillTime > 0f;
        public float TimeLeft => HasTimer ? Mathf.Max(0f, KillTime - Time.time) : -1f;

        public void StartTimer(float seconds)
        {
            CancelInvoke(nameof(KillEntity));
            Duration = seconds;
            if (seconds <= 0f) { KillTime = 0f; return; }
            KillTime = Time.time + seconds;
            Invoke(nameof(KillEntity), seconds);
        }

        private void KillEntity()
        {
            var ent = GetComponent<BaseEntity>();
            if (ent != null && !ent.IsDestroyed) ent.Kill();
        }

        private void OnDestroy()
        {
            CancelInvoke(nameof(KillEntity));
        }
    }
}
