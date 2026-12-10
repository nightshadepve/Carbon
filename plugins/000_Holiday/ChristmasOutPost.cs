using Facepunch;
using Newtonsoft.Json;
using Oxide.Core;
using ProtoBuf;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;


namespace Oxide.Plugins
{
    [Info("ChristmasOutPost", "CrazyRust", "1.0.11")]
    [Description("Merry christmas everyone!")]
    public class ChristmasOutPost : RustPlugin
    {
        private PluginConfig _config;
        private DeployableBoomBox boombox = new DeployableBoomBox();
        string[] XmasTreeDecorations =
        {
             "xmas.decoration.baubels",
             "xmas.decoration.candycanes",
             "xmas.decoration.gingerbreadmen",
             "xmas.decoration.lights",
             "xmas.decoration.pinecone",
             "xmas.decoration.star",
             "xmas.decoration.tinsel",
        };

        protected override void LoadDefaultConfig()
        {
            Puts("Loaded default config.");
            _config = PluginConfig.DefaultConfig();
            _config.PluginVersion = Version;
            SaveConfig();
            Puts("Default configuration creation is complete!");
        }
        protected override void LoadConfig()
        {
            base.LoadConfig();
            _config = Config.ReadObject<PluginConfig>();
            if (_config.PluginVersion < Version) UpdateConfigValues();
        }
        private void UpdateConfigValues()
        {
            Puts("Config new version detected! Updating..");
            if (_config.PluginVersion < new VersionNumber(1, 0, 4))
            {
                _config.RespawnTime = 1800;
            }
            if (_config.PluginVersion < new VersionNumber(1, 0, 5))
            {
                _config.Crates = new HashSet<CrateConfig>
                    {
                      new CrateConfig
                      {
                        Prefab = "assets/bundled/prefabs/radtown/crate_normal.prefab",
                            Position = "(-19.050, 0.241, 15.599)",
                            Rotation = "(0, 59.704, 0)",
                            Customloot = false,
                            CustomLoot = new LootConfig
                            {
                                Min = 1, Max = 1, Minmax = false,
                                Items = new List<ItemConfig> { new ItemConfig { ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, Chance = 100f, IsBluePrint = false, SkinId = 0, Name = "" } }
                            }
                      },
                      new CrateConfig
                      {
                        Prefab = "assets/bundled/prefabs/radtown/crate_normal_2.prefab",
                            Position = "(-17.354, 0.138, 14.583)",
                            Rotation = "(0, 0, 0)",
                            Customloot = false,
                            CustomLoot = new LootConfig
                            {
                                Min = 1, Max = 1, Minmax = false,
                                Items = new List<ItemConfig> { new ItemConfig { ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, Chance = 100f, IsBluePrint = false, SkinId = 0, Name = "" } }
                            }
                      },
                      new CrateConfig
                      {
                        Prefab = "assets/prefabs/misc/xmas/sleigh/presentdrop.prefab",
                            Position = "(-14.597, 0.129, 16.591)",
                            Rotation = "(0, 0, 0)",
                            Customloot = false,
                            CustomLoot = new LootConfig
                            {
                                Min = 1, Max = 1, Minmax = false,
                                Items = new List<ItemConfig> { new ItemConfig { ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, Chance = 100f, IsBluePrint = false, SkinId = 0, Name = "" } }
                            }
                      }

                };
            }
             if (_config.PluginVersion < new VersionNumber(1, 0, 8))
             {


                new CrateConfig
                {
                    deleteloot = false,
                };
                
                    _config.drop = true;
                    _config.dropsec = 1800;
                    _config.DropItems = new List<DroppItemConfig> 
                    { 
                        new DroppItemConfig 
                        {
                            ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, SkinId = 0, Name = "" 
                        },
                        new DroppItemConfig
                        {
                            ShortName = "xmas.present.medium", MinAmount = 3, MaxAmount = 6, SkinId = 0, Name = ""
                        },
                        new DroppItemConfig
                        {
                            ShortName = "xmas.present.large", MinAmount = 3, MaxAmount = 6, SkinId = 0, Name = ""
                        }
                    };
             }
            if (_config.PluginVersion < new VersionNumber(1, 0, 10))
            {
                _config.chatIcon = 0; 
            }

            _config.PluginVersion = Version;
            Puts("Config update completed!");
            SaveConfig();
        }
        protected override void SaveConfig() => Config.WriteObject(_config);
        public class BasePlayerConfig
        {
            [JsonProperty("Name")] public string Name { get; set; }
            [JsonProperty("Wear items")] public HashSet<NpcWear> WearItems { get; set; }
        }
        public class NpcWear
        {
            [JsonProperty("ShortName")] public string ShortName { get; set; }
            [JsonProperty("SkinID (0 - default)")] public ulong SkinId { get; set; }
        }
        public class CrateConfig
        {
            
            [JsonProperty("Prefab")] public string Prefab { get; set; }
            [JsonProperty("Position")] public string Position { get; set; }
            [JsonProperty("Rotation")] public string Rotation { get; set; }
            [JsonProperty("Are you deleting the original loot from the crate?")] public bool deleteloot { get; set; }
            [JsonProperty("Use custom loot?")] public bool Customloot { get; set; }
            [JsonProperty("CustomLoot")] public LootConfig CustomLoot { get; set; }
        }
        public class LootConfig
        {
            [JsonProperty("Minimum items")] public int Min { get; set; }
            [JsonProperty("Maximum items")] public int Max { get; set; }
            [JsonProperty("Use minimum - maxium?")] public bool Minmax { get; set; }
            [JsonProperty("List of items")] public List<ItemConfig> Items { get; set; }
        }
        public class ItemConfig
        {
            [JsonProperty("ShortName")] public string ShortName { get; set; }
            [JsonProperty("Minimum")] public int MinAmount { get; set; }
            [JsonProperty("Maximum")] public int MaxAmount { get; set; }
            [JsonProperty("Chance")] public float Chance { get; set; }
            [JsonProperty("Give blueprint?")] public bool IsBluePrint { get; set; }
            [JsonProperty("SkinID")] public ulong SkinId { get; set; }
            [JsonProperty("Displayname")] public string Name { get; set; }
        }
        public class DroppItemConfig
        {
            [JsonProperty("ShortName")] public string ShortName { get; set; }
            [JsonProperty("Minimum")] public int MinAmount { get; set; }
            [JsonProperty("Maximum")] public int MaxAmount { get; set; }
            [JsonProperty("SkinID")] public ulong SkinId { get; set; }
            [JsonProperty("Displayname")] public string Name { get; set; }
        }
        private class PluginConfig
        {
            [JsonProperty("Version")] public VersionNumber PluginVersion { get; set; }
            [JsonProperty("Activate radio in Outpost")] public bool useRadio { get; set; }
            [JsonProperty("RadioLink")] public string RadioLink { get; set; }
            [JsonProperty("Chat icon")] public ulong chatIcon { get; set; }
            [JsonProperty("Crates respawn time (sec.)")] public int RespawnTime { get; set; }
            [JsonProperty("List of lootable crates inside the Outpost")] public HashSet<CrateConfig> Crates { get; set; }
            [JsonProperty("Dancing Npc name and outfit")] public BasePlayerConfig Npc { get; set; }
            [JsonProperty("The NPC should dropp random items?")] public bool drop { get; set; }
            [JsonProperty("How many seconds should the NPC throw items?")] public int dropsec { get; set; }
            [JsonProperty("List of items dropped by NPCs")] public List<DroppItemConfig> DropItems { get; set; }

            public static PluginConfig DefaultConfig()
            {
                return new PluginConfig
                {
                    PluginVersion = new VersionNumber(),
                    useRadio = true,
                    RadioLink = "https://christmasfm.cdnstream1.com/2547_128.mp3",
                    chatIcon = 0,
                    RespawnTime = 1800,
                    Crates = new HashSet<CrateConfig>
                    {
                      new CrateConfig
                      {
                        Prefab = "assets/bundled/prefabs/radtown/crate_normal.prefab",
                            Position = "(-19.050, 0.241, 15.599)",
                            Rotation = "(0, 59.704, 0)",
                            deleteloot = false,
                            Customloot = false,
                            CustomLoot = new LootConfig
                            {
                                Min = 1, Max = 1, Minmax = false,
                                Items = new List<ItemConfig> { new ItemConfig { ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, Chance = 100f, IsBluePrint = false, SkinId = 0, Name = "" } }
                            }
                      },
                      new CrateConfig
                      {
                        Prefab = "assets/bundled/prefabs/radtown/crate_normal_2.prefab",
                            Position = "(-17.354, 0.138, 14.583)",
                            Rotation = "(0, 0, 0)",
                            deleteloot = false,
                            Customloot = false,
                            CustomLoot = new LootConfig
                            {
                                Min = 1, Max = 1, Minmax = false,
                                Items = new List<ItemConfig> { new ItemConfig { ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, Chance = 100f, IsBluePrint = false, SkinId = 0, Name = "" } }
                            }
                      },
                      new CrateConfig
                      {
                        Prefab = "assets/prefabs/misc/xmas/sleigh/presentdrop.prefab",
                            Position = "(-14.597, 0.129, 16.591)",
                            Rotation = "(0, 0, 0)",
                            deleteloot = false,
                            Customloot = false,
                            CustomLoot = new LootConfig
                            {
                                Min = 1, Max = 1, Minmax = false,
                                Items = new List<ItemConfig> { new ItemConfig { ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, Chance = 100f, IsBluePrint = false, SkinId = 0, Name = "" } }
                            }
                      }

                    },
                    drop = true,
                    dropsec = 1800,
                    Npc = new BasePlayerConfig
                    {
                        Name = "Santa Claus",
                        WearItems = new HashSet<NpcWear>
                        {
                            new NpcWear { ShortName = "jacket.snow", SkinId = 797164454 },
                            new NpcWear { ShortName = "pants", SkinId = 561429577 },
                            new NpcWear { ShortName = "shoes.boots", SkinId = 2673890130 },
                            new NpcWear { ShortName = "santahat", SkinId = 0 }
                        }
                    },
                    DropItems = new List<DroppItemConfig> { 
                        new DroppItemConfig 
                        { 
                            ShortName = "xmas.present.small", MinAmount = 3, MaxAmount = 6, SkinId = 0, Name = "" 
                        },
                        new DroppItemConfig
                        {
                            ShortName = "xmas.present.medium", MinAmount = 3, MaxAmount = 6, SkinId = 0, Name = ""
                        },
                        new DroppItemConfig
                        {
                            ShortName = "xmas.present.large", MinAmount = 3, MaxAmount = 6, SkinId = 0, Name = ""
                        }
                    }
                };
            }
        }
        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Prefix"] = "<color=#ff0000>ChristmasOutPost</color>",
                ["Message"] = "<color=#339933>Merry Christmas!</color>"            
            }, this);
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Prefix"] = "<color=#ff0000>ChristmasOutPost</color>",
                ["Message"] = "<color=#339933>Boldog Karácsonyt!</color>"

            }, this, "hu");
        }
        private void GetMessage(BasePlayer player, string message)
        {
            if (player != null) Player.Message(player, lang.GetMessage(message, this, player.UserIDString), lang.GetMessage("Prefix", this, player.UserIDString), _config.chatIcon);
        }
        void OnServerInitialized()
        {
            if (GetMonument() == null)
            {
                PrintError("The Outpost monument is not on the map. The plugin cannot be loaded!");
                NextTick(() => Interface.Oxide.UnloadPlugin(Name));
                
            }
            else
            {
                SpawnStart();
            }
        }
        object OnNpcConversationStart(NPCTalking npcTalking, BasePlayer player, ConversationData conversationData)
        {
            if (player == null || npcTalking == null) return null;
            if (npcTalking.ShortPrefabName == "bandit_conversationalist" && Entities.Contains(npcTalking))
             {
                player.Heal(20);
                if (player._health < player._maxHealth || player.metabolism.hydration.value < player.metabolism.hydration.max || player.metabolism.calories.value < player.metabolism.calories.max)
                {
                    player.metabolism.hydration.Add(40);
                    player.metabolism.calories.Add(150);
                    Effect.server.Run("assets/prefabs/tools/medical syringe/effects/inject_self.prefab", player.transform.position);
                }
                GetMessage(player, "Message");
                return false;
             }
           
            return null;
        }
        public struct Prefab { public string Path; public Vector3 Pos; public Vector3 Rot; public ulong Skin; }
        private object OnEntityTakeDamage(DecorDeployable decorDeployable, HitInfo info)
        {
            if (decorDeployable != null && Entities.Contains(decorDeployable)) return true;
            else return null;
        }
        private object OnEntityTakeDamage(DeployableBoomBox box, HitInfo info)
        {
            if (box != null && Entities.Contains(box)) return true;
            else return null;
        }
        private void OnEntityKill(LootContainer entity)
        {
            if (Xmascrates.Contains(entity))
            {
                Xmascrates.Remove(entity);
                NextTick(() =>
                {
                    if (Xmascrates.IsEmpty())
                    {
                        timer.Once(_config.RespawnTime, SpawnCrates);
                        return;
                    }
                });
            }
        }
        private HashSet<Prefab> Prefabs { get; } = new HashSet<Prefab>
        {
            new Prefab { Path = "assets/prefabs/deployable/rug/rug.deployed.prefab", Pos = new Vector3(-15.052f, 2.897f, 47.827f), Rot = new Vector3(0f, 80.109f, 90f), Skin = 1225299046 },
            new Prefab { Path = "assets/prefabs/deployable/rug/rug.deployed.prefab", Pos = new Vector3(-19.052f, 3.094f, -57.086f), Rot = new Vector3(180f, 79.921f, 270f), Skin = 1225299046 },
            new Prefab { Path = "assets/prefabs/deployable/rug/rug.deployed.prefab", Pos = new Vector3(-14.897f, 3.094f, -57.887f), Rot = new Vector3(180f, 79.921f, 270f), Skin = 1225299046 },
            new Prefab { Path = "assets/prefabs/deployable/rug/rug.deployed.prefab", Pos = new Vector3(-31.403f, 5.125f, 7.254f), Rot = new Vector3(0f, 90f, 90f), Skin = 2898698365 },
            new Prefab { Path = "assets/prefabs/deployable/rug/rug.deployed.prefab", Pos = new Vector3(-19.453f, 2.897f, 48.678f), Rot = new Vector3(0f, 80.258f, 90f), Skin = 1225299046 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-14.038f, 7.024f, 48.425f), Rot = new Vector3(270f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-17.317f, 7.024f, 48.425f), Rot = new Vector3(270f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-20.433f, 7.024f, 48.425f), Rot = new Vector3(270f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-20.402f, 7.322f, -57.710f), Rot = new Vector3(90f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-14.015f, 7.322f, -57.710f), Rot = new Vector3(90f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-17.197f, 7.322f, -57.710f), Rot = new Vector3(90f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-26.739f, 6.144f, -3.406f), Rot = new Vector3(270f, 90f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-26.739f, 6.144f, -6.288f), Rot = new Vector3(270f, 90f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-26.739f, 6.144f, -9.146f), Rot = new Vector3(270f, 90f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-10.064f, 2.987f, 14.765f), Rot = new Vector3(90f, 94.432f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-10.090f, 2.987f, 11.791f), Rot = new Vector3(90f, 86.590f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-24.566f, 1.613f, 14.785f), Rot = new Vector3(0f, 90f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-24.566f, 1.613f, 11.688f), Rot = new Vector3(0f, 90f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-9.903f, 2.987f, 8.787f), Rot = new Vector3(0f, 270f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-9.999f, 2.987f, 5.629f), Rot = new Vector3(0f, 273.940f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-10.027f, 2.987f, 2.732f), Rot = new Vector3(0f, 266.674f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-9.903f, 2.987f, -0.349f), Rot = new Vector3(0f, 270f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-5.465f, 2.977f, 16.319f), Rot = new Vector3(0f, 355.316f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-8.570f, 2.977f, 16.319f), Rot = new Vector3(0f, 355.316f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(-2.441f, 2.977f, 16.293f), Rot = new Vector3(0f, 3.932f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/christmas_lights/xmas.lightstring.deployed.prefab", Pos = new Vector3(0.639f, 2.977f, 16.214f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/xmastree/xmas_tree.deployed.prefab", Pos = new Vector3(-17.395f, 0.133f, 16.638f), Rot = new Vector3(359.005f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-24.833f, 3.744f, 8.771f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-24.833f, 3.744f, 11.724f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-24.833f, 3.744f, 14.737f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-9.774f, 3.706f, -3.323f), Rot = new Vector3(0f, 180f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-9.750f, 3.701f, -30.312f), Rot = new Vector3(0f, 180f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(4.136f, 3.701f, -18.270f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-24.812f, 3.654f, 5.783f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/doorgarland/doorgarland.deployed.prefab", Pos = new Vector3(-24.812f, 3.654f, 2.747f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/snowman/snowman.deployed.prefab", Pos = new Vector3(-23.401f, 0.241f, 13.599f), Rot = new Vector3(0f, 90f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/snowman/snowman.deployed.prefab", Pos = new Vector3(-18.857f, 0.811f, 1.620f), Rot = new Vector3(0f, 157.642f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/pookie/pookie_deployed.prefab", Pos = new Vector3(-17.447f, 0.19f, 17.651f), Rot = new Vector3(0f, 0f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/pookie/pookie_deployed.prefab", Pos = new Vector3(-15.241f, 1.782f, 31.417f), Rot = new Vector3(0f, 152.761f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/snow_machine/models/snowmachine.prefab", Pos = new Vector3(-11.565f, 0.229f, 11.740f), Rot = new Vector3(0f, 309.779f, 0f), Skin = 0 },
            new Prefab { Path = "assets/prefabs/misc/xmas/advent_calendar/advendcalendar.deployed.prefab", Pos = new Vector3(-11.092f, 0.245f, 14.247f), Rot = new Vector3(0f, 270f, 0f), Skin = 0 },
        };

        private MonumentInfo Monument = null;
        private HashSet<BaseEntity> Entities { get; } = new HashSet<BaseEntity>();
        private HashSet<BaseEntity> Xmascrates { get; } = new HashSet<BaseEntity>();
        private BasePlayer Npc { get; set; } = null;
        private void SpawnStart()
        {
            Monument = GetMonument();
            SpawnEntities();
            SpawnCrates();
            SpawnNpcs();
            timer.Once(3f, SpawnBoomBox);
        }
        private Vector3 GetGlobalPosition(Vector3 localPosition) => Monument.transform.TransformPoint(localPosition);
        private Quaternion GetGlobalRotation(Vector3 localRotation) => Monument.transform.rotation * Quaternion.Euler(localRotation);
        private void SpawnEntities()
        {
            foreach (Prefab prefab in Prefabs)
            {
                BaseEntity entity = GameManager.server.CreateEntity(prefab.Path, Monument.transform.TransformPoint(prefab.Pos), Monument.transform.rotation * Quaternion.Euler(prefab.Rot));
                GroundWatch groundWatch = entity.GetComponent<GroundWatch>();
                if (groundWatch != null) UnityEngine.Object.DestroyImmediate(groundWatch);

                DestroyOnGroundMissing destroyOnGroundMissing = entity.GetComponent<DestroyOnGroundMissing>();
                if (destroyOnGroundMissing != null) UnityEngine.Object.DestroyImmediate(destroyOnGroundMissing);
                
                entity.Spawn();
                entity.skinID = prefab.Skin;
                entity.SendNetworkUpdate();

                if (entity is StabilityEntity stabilityEntity)
                {
                    stabilityEntity.grounded = true;
                }
                if (entity is BaseCombatEntity baseCombatEntity)
                {
                    baseCombatEntity.pickup.enabled = false;
                }
                entity.EnableSaving(false);
                Entities.Add(entity);
                if (entity is ChristmasTree tree)
                {
                   
                    foreach (var itemShortName in XmasTreeDecorations)
                    {
                        var item = ItemManager.CreateByName(itemShortName);
                        if (item == null)
                            continue;
                      //  tree.OnItemAddedOrRemoved(item, true);
                        item.MoveToContainer(tree.inventory);
                    }
                    tree.networkEntityScale = true;
                    tree.transform.localScale = new Vector3(2f, 2f, 2f);
                    tree.SetFlagLocal(BaseEntity.Flags.Busy, true);
                    tree.SendNetworkUpdate();
                }              
                if (entity is SnowMachine snowmachine)
                {                       
                        snowmachine.SetFlagLocal(BaseEntity.Flags.Busy, true);
                        timer.In(1f, () =>
                        {
                            snowmachine.SetFlagLocal(BaseEntity.Flags.Reserved10, true);
                            snowmachine.StartSetFlags(BaseEntity.FlagsUpdateMode.SendNetworkUpdate);
                            snowmachine.SendNetworkUpdate();
                        });             
                }

            }

        }
        public void SpawnCrates()
        { 
            foreach (CrateConfig crateConfig in _config.Crates)
            {
                LootContainer crate = GameManager.server.CreateEntity(crateConfig.Prefab, GetGlobalPosition(crateConfig.Position.ToVector3()), GetGlobalRotation(crateConfig.Rotation.ToVector3())) as LootContainer;
                crate.enableSaving = false;
                crate.Spawn();
               
                if(crateConfig.Customloot)
                {
                    NextTick(() =>
                    {
                        if (crateConfig.deleteloot) crate.inventory.Clear();
                        AddToCustomLoot(crate.inventory, crateConfig.CustomLoot);
                    });
                }
                Xmascrates.Add(crate);
            }
            Puts("Christmas presents spawning in Outpost");
        }
        private void SpawnNpcs()
        {
            Npc = GameManager.server.CreateEntity("assets/prefabs/npc/bandit/shopkeepers/bandit_conversationalist.prefab", GetGlobalPosition(new Vector3(-19.170f, 0.212f, 18.131f))) as BasePlayer;
            Npc.enableSaving = false;
           // Npc.userID = 12432342;
            Npc.displayName = _config.Npc.Name;
            Npc.name = _config.Npc.Name;
            Npc._name = _config.Npc.Name;
            Npc._lastSetName = _config.Npc.Name;
            Npc.Spawn();
            NextTick(() =>
            {
                Npc.inventory.containerWear.Clear();
                foreach (Item item in _config.Npc.WearItems.Select(x => ItemManager.CreateByName(x.ShortName, 1, x.SkinId)))
                {
                    item?.MoveToContainer(Npc.inventory.containerWear);
                }
            });
            
            timer.Every(_config.dropsec, () =>
            {
                if (Npc == null) return;
                ConsoleNetwork.BroadcastToAllClients($"cinematic_play wave {Npc.userID.ToString()} 1", Array.Empty<object>());
                Quaternion rotation = Quaternion.Euler(UnityEngine.Random.Range(-180f, 180f), UnityEngine.Random.Range(-180f, 180f), UnityEngine.Random.Range(-180f, 180f));
                Vector3 vVelocity = new Vector3(UnityEngine.Random.Range(-0.5f, 0.5f), UnityEngine.Random.Range(-1f, -3f), UnityEngine.Random.Range(-0.5f, 0.5f));
                List<DroppItemConfig> configs = Pool.Get<List<DroppItemConfig>>();
                foreach (DroppItemConfig config in _config.DropItems) configs.Add(config);
                DroppItemConfig config1 = configs.GetRandom();
                int count = UnityEngine.Random.Range(config1.MinAmount, config1.MaxAmount);
                Item item1 = ItemManager.CreateByName(config1.ShortName, count, config1.SkinId);
                item1.name = config1.Name;
                    item1.Drop(Npc.inventory.containerMain.dropPosition, Npc.inventory.containerMain.dropVelocity);
                Pool.FreeUnmanaged(ref configs);
            });
            Entities.Add(Npc);
        }
        private void SpawnBoomBox()
        {

            boombox = GameManager.server.CreateEntity("assets/prefabs/voiceaudio/boombox/boombox.deployed.static.prefab", GetGlobalPosition(new Vector3(-24.580f, 2.678f, 13.242f))) as DeployableBoomBox;
            boombox.transform.rotation = GetGlobalRotation(new Vector3(0f, 90f, 0f));
            boombox.EnableSaving(false);
            boombox.Spawn();
            UnityEngine.Object.Destroy(boombox.GetComponent<GroundWatch>());
            UnityEngine.Object.Destroy(boombox.GetComponent<DestroyOnGroundMissing>());
            boombox.BoxController.ConditionLossRate = 0;
            boombox.pickup.enabled = false;

          /*  boombox.BoxController.SetFlag(BaseEntity.Flags.Reserved8, true);
            boombox.BoxController.SetFlag(BaseEntity.Flags.Busy, true);
            boombox.BoxController.CurrentRadioIp = _config.RadioLink;
            boombox.BoxController.ConditionLossRate = 0;
            boombox.pickup.enabled = false;
            boombox.BoxController.baseEntity.ClientRPC(RpcTarget.NetworkGroup("OnRadioIPChanged"), boombox.BoxController.CurrentRadioIp);
            if (_config.useRadio)
            {
                if (!boombox.BoxController.IsOn())
                {
                    boombox.BoxController.ServerTogglePlay(true);
                }
            }
            boombox.BoxController.baseEntity.SendNetworkUpdate();*/

            boombox.SetFlagLocal(BaseEntity.Flags.On, true);
            boombox.SetFlagLocal(BaseEntity.Flags.Busy, true);
            boombox.SetFlagLocal(BaseEntity.Flags.Locked, true);
            boombox.BoxController.CurrentRadioIp = _config.RadioLink;
            boombox.SendNetworkUpdate();

            Entities.Add(boombox);
        }
        void Unload()
        {
            foreach (var entitis in Entities.ToArray())
            {
                entitis.Kill();
            }
            foreach (var entitis in Xmascrates.ToArray())
            {
                if (entitis != null)
                {
                    entitis.Kill();
                }
            }
           
        }

        public MonumentInfo GetMonument()
        {
            var list = Facepunch.Pool.Get<List<MonumentInfo>>();
            try
            {
                foreach (MonumentInfo monument in TerrainMeta.Path.Monuments)
                {
                    if (monument.displayPhrase.english != "Outpost") continue;
                    list.Add(monument);
                }
                MonumentInfo result = list.Count > 0 ? list.GetRandom() : null;

                return result;
            }
            finally 
            {
                Facepunch.Pool.FreeUnmanaged(ref list);
            }
        }
        private void AddToCustomLoot(ItemContainer container, LootConfig lootTable)
        {
            if (lootTable.Minmax)
            {
                HashSet<int> indexMove = new HashSet<int>();
                int count = UnityEngine.Random.Range(lootTable.Min, lootTable.Max + 1);
                while (indexMove.Count < count)
                {
                    for (int i = 0; i < lootTable.Items.Count; i++)
                    {
                        if (indexMove.Contains(i)) continue;
                        if (SpawnIntoContainer(container, lootTable.Items[i]))
                        {
                            indexMove.Add(i);
                            if (indexMove.Count == count) break;
                        }
                    }
                }
                indexMove = null;
            }
            else foreach (ItemConfig item in lootTable.Items) SpawnIntoContainer(container, item);
        }

        private bool SpawnIntoContainer(ItemContainer container, ItemConfig config)
        {
            if (UnityEngine.Random.Range(0f, 100f) > config.Chance) return false;
            Item item = config.IsBluePrint ? ItemManager.CreateByName("blueprintbase") : ItemManager.CreateByName(config.ShortName, UnityEngine.Random.Range(config.MinAmount, config.MaxAmount + 1), config.SkinId);
            if (item == null)
            {
                PrintWarning($"Failed to create item! ({config.ShortName})");
                return false;
            }
            if (config.IsBluePrint) item.blueprintTarget = ItemManager.FindItemDefinition(config.ShortName).itemid;
            if (!string.IsNullOrEmpty(config.Name)) item.name = config.Name;
            if (container.capacity < container.itemList.Count + 1) container.capacity++;
            if (!item.MoveToContainer(container))
            {
                item.Remove();
                return false;
            }
            return true;
        }
    }
}
