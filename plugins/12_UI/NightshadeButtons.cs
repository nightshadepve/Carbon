// NightshadeButtons
// Quick-command buttons under the hotbar. Each button is the owner's PNG
// (the art already contains the label) plus a transparent click target.
// Images are read from carbon/data/Nightshade/NightshadeButtons and sent
// through ImageLibrary.AddImageData. They are never downloaded from a URL.
//
// The vanilla belt sits at anchor 0.5 0, roughly x -200..+180, bottom y 18 to 20.
// The bottom row is 84 x 19.6875 (512:120), gap 3, Y 0, shifted -10, and only
// holds the public buttons. It recenters when one is hidden.
// Admin and Event Manager are 60px squares in line with the belt, just to the
// right of the 6th slot (x 184, then 248), bottom y 18. They are drawn only
// while a loot panel is open. Pressing Tab does not tell the server.

using System;
using System.Collections.Generic;
using System.Globalization;

#if !NIGHTSHADE_BUTTONS_TESTS
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Cui;
#endif

namespace Oxide.Plugins
{
    public static class NightshadeButtonsRules
    {
        public const string PermUse = "nightshadebuttons.use";
        public const string PermAdmin = "nightshadebuttons.admin";
        public const string PermWipe = "nightshadeshop.wipelock";
        public const string DefaultAnchor = "0.5 0";
        public const float DefaultWidth = 84f;
        public const float DefaultHeight = 19.6875f;
        public const float DefaultGap = 3f;
        public const float DefaultY = 0f;
        public const float DefaultOffsetX = -10f;
        // 1.0.0 stock. Migrated only when a config still has these exact values.
        public const float LegacyWidth = 60f;
        public const float LegacyHeight = 14.0625f;
        public const float LegacyGap = 2f;
        public const float LegacyY = 2f;
        public const float HotbarLeft = -200f;
        public const float HotbarRight = 180f;
        public const float HotbarBottom = 18f;
        // Six 60px slots with a 4px gap fill -200..180. Tiles continue that row.
        public const float BeltSlot = 60f;
        public const float BeltSlotGap = 4f;
        public const float DefaultTileSize = BeltSlot;
        public const float DefaultTileGap = BeltSlotGap;
        public const float DefaultTileX = HotbarRight + BeltSlotGap;
        public const float DefaultTileY = HotbarBottom;
        public const string DefaultTileLayer = "Overlay";
        public const string LegacyAdminImage = "btn_admin.png";
        public const string LegacyEventsImage = "btn_events.png";
        public const string TileAdminImage = "tile_admin.png";
        public const string TileEventsImage = "tile_events.png";
        public const string AdminCommand = "chat.say /padmin";
        public const string EventsCommand = "chat.say /nsevents";

        public struct StockButton
        {
            public string Image;
            public string Command;
            public string Permission;
            public int Order;
            public bool InventoryOnly;
        }

        // INFO and SHOP stay public (including wipe day). OUTPOST and BANDIT use
        // nightshadeshop.wipelock, the permission default_unlocked grants.
        // ADMIN and EVENT MANAGER are inventory tiles and use nightshadebuttons.admin.
        public static readonly StockButton[] Stock = new StockButton[]
        {
            new StockButton { Image = "btn_info.png", Command = "chat.say /info", Permission = "", Order = 0, InventoryOnly = false },
            new StockButton { Image = "btn_outpost.png", Command = "chat.say /outpost", Permission = PermWipe, Order = 1, InventoryOnly = false },
            new StockButton { Image = "btn_shop.png", Command = "chat.say /shop", Permission = "", Order = 2, InventoryOnly = false },
            new StockButton { Image = "btn_bandit.png", Command = "chat.say /bandit", Permission = PermWipe, Order = 3, InventoryOnly = false },
            new StockButton { Image = TileAdminImage, Command = AdminCommand, Permission = PermAdmin, Order = 4, InventoryOnly = true },
            new StockButton { Image = TileEventsImage, Command = EventsCommand, Permission = PermAdmin, Order = 5, InventoryOnly = true }
        };

        public static void Row(int count, float width, float height, float gap, float offsetX, float y, out float left, out float bottom, out float right, out float top)
        {
            if (count < 0) count = 0;
            if (gap < 0f) gap = 0f;
            float total = count <= 0 ? 0f : (count * width) + ((count - 1) * gap);
            left = offsetX - (total * 0.5f);
            right = left + total;
            bottom = y;
            top = y + height;
        }

        public static void Tile(int index, float originX, float originY, float size, float gap, out float x0, out float y0, out float x1, out float y1)
        {
            if (index < 0) index = 0;
            if (gap < 0f) gap = 0f;
            x0 = originX + (index * (size + gap));
            y0 = originY;
            x1 = x0 + size;
            y1 = y0 + size;
        }

        public static bool IsLegacyWideAdmin(string image, string command, string permission)
        {
            return SameText(image, LegacyAdminImage) && SameText(command, AdminCommand) && SameText(permission, PermAdmin);
        }

        public static bool IsLegacyWideEvents(string image, string command, string permission)
        {
            return SameText(image, LegacyEventsImage) && SameText(command, EventsCommand) && SameText(permission, PermAdmin);
        }

        public static bool SameText(string a, string b)
        {
            if (a == null) a = "";
            if (b == null) b = "";
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        public static void Slot(int index, float width, float gap, float height, out float x0, out float y0, out float x1, out float y1)
        {
            if (index < 0) index = 0;
            if (gap < 0f) gap = 0f;
            x0 = index * (width + gap);
            y0 = 0f;
            x1 = x0 + width;
            y1 = height;
        }

        // any: a button with both a permission and a group is shown when either matches.
        // all: both have to match. An empty gate is not checked.
        public static bool Gate(bool permSet, bool permOk, bool groupSet, bool groupOk, bool any)
        {
            if (!permSet && !groupSet) return true;
            if (permSet && groupSet) return any ? (permOk || groupOk) : (permOk && groupOk);
            if (permSet) return permOk;
            return groupOk;
        }

        public static bool Close(float value, float expected)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return false;
            return Math.Abs(value - expected) <= 0.02f;
        }

        // True only when width, height, and gap are all still the 1.0.0 defaults.
        public static bool IsLegacySize(float width, float height, float gap)
        {
            return Close(width, LegacyWidth) && Close(height, LegacyHeight) && Close(gap, LegacyGap);
        }

        public static bool IsOlder(string haveText, string needText)
        {
            System.Version have;
            System.Version need;
            if (!TryVersion(haveText, out have)) return true;
            if (!TryVersion(needText, out need)) return false;
            return have < need;
        }

        public static bool TryVersion(string text, out System.Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim();
            int dots = 0;
            for (int i = 0; i < text.Length; i++)
                if (text[i] == '.') dots++;
            while (dots < 2)
            {
                text += ".0";
                dots++;
            }
            // System.Version, not the plugin Version property on BaseHookable.
            return System.Version.TryParse(text, out version);
        }

        public static bool TryAnchor(string text, out string normal)
        {
            normal = DefaultAnchor;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return false;
            float x;
            float y;
            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return false;
            if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return false;
            if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)) return false;
            normal = Px(x) + " " + Px(y);
            return true;
        }

        public static bool SafeImageFile(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string text = name.Trim();
            if (text.Length < 5 || text.Length > 80) return false;
            if (!text.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
            if (text.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.';
                if (!ok) return false;
            }
            return true;
        }

        public static string Px(float value)
        {
            return value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        public static string Check()
        {
            float expect = 120f / 512f;
            float aspect = DefaultHeight / DefaultWidth;
            if (Math.Abs(aspect - expect) > 0.00001f) return "button aspect is not 512:120";
            float leftEdge;
            float bottomEdge;
            float rightEdge;
            float topEdge;
            Row(6, DefaultWidth, DefaultHeight, DefaultGap, DefaultOffsetX, DefaultY, out leftEdge, out bottomEdge, out rightEdge, out topEdge);
            if (bottomEdge < -0.5f || bottomEdge > 1.5f) return "bottom is not near the screen edge";
            // Belt slot bottom is about y 18. A top near 19.7 only crosses the lower padding.
            if (topEdge < HotbarBottom - 0.6f || topEdge > HotbarBottom + 2.2f) return "top is not just under the belt";
            if (Math.Abs(((leftEdge + rightEdge) * 0.5f) - DefaultOffsetX) > 0.01f) return "six-button row is not centered on the belt";
            if (!IsLegacySize(LegacyWidth, LegacyHeight, LegacyGap)) return "legacy size not detected";
            if (IsLegacySize(DefaultWidth, DefaultHeight, DefaultGap)) return "new size looks like the 1.0.0 size";
            if (IsLegacySize(LegacyWidth, LegacyHeight, DefaultGap)) return "a custom gap looks like the 1.0.0 size";
            if (!Close(LegacyY, 2f)) return "legacy Y";
            float c6;
            float c4;
            float c2;
            if (!Center(6, out c6) || !Center(4, out c4) || !Center(2, out c2)) return "row is not centered";
            if (Math.Abs(c6 - c4) > 0.01f || Math.Abs(c4 - c2) > 0.01f) return "hidden buttons do not collapse to the same center";
            if (!SlotsFit()) return "button slots overlap";
            if (!TilesLineUp()) return "inventory tiles are not in line with the belt";
            if (!IsOlder(null, "1.0.2") || !IsOlder("1.0.1", "1.0.2") || !IsOlder("1.0.0", "1.0.2")) return "older configs are not detected";
            if (IsOlder("1.0.2", "1.0.2") || IsOlder("1.1.0", "1.0.2")) return "current config is treated as older";
            if (!Gate(false, false, false, false, true)) return "public button hidden";
            if (!Gate(true, true, false, false, true) || Gate(true, false, false, false, true)) return "permission gate";
            if (!Gate(false, false, true, true, true) || Gate(false, false, true, false, true)) return "group gate";
            if (!Gate(true, true, true, false, true) || !Gate(true, false, true, true, true)) return "any gate";
            if (Gate(true, false, true, false, true)) return "any gate allowed nobody";
            if (Gate(true, true, true, false, false) || !Gate(true, true, true, true, false)) return "all gate";
            if (Stock == null || Stock.Length != 6) return "stock button count";
            if (!StockOk(0, "btn_info.png", "chat.say /info", "", false)) return "info button";
            if (!StockOk(1, "btn_outpost.png", "chat.say /outpost", PermWipe, false)) return "outpost button";
            if (!StockOk(2, "btn_shop.png", "chat.say /shop", "", false)) return "shop button";
            if (!StockOk(3, "btn_bandit.png", "chat.say /bandit", PermWipe, false)) return "bandit button";
            if (!StockOk(4, TileAdminImage, AdminCommand, PermAdmin, true)) return "admin tile";
            if (!StockOk(5, TileEventsImage, EventsCommand, PermAdmin, true)) return "events tile";
            if (!IsLegacyWideAdmin(LegacyAdminImage, AdminCommand, PermAdmin)) return "legacy admin not detected";
            if (IsLegacyWideAdmin(TileAdminImage, AdminCommand, PermAdmin)) return "new admin tile looks legacy";
            if (IsLegacyWideAdmin(LegacyAdminImage, "chat.say /other", PermAdmin)) return "custom admin command looks legacy";
            if (!IsLegacyWideEvents(LegacyEventsImage, EventsCommand, PermAdmin)) return "legacy events not detected";
            if (IsLegacyWideEvents(TileEventsImage, EventsCommand, PermAdmin)) return "new events tile looks legacy";
            if (!SafeImageFile("btn_info.png")) return "safe file rejected a png";
            if (SafeImageFile("../x.png") || SafeImageFile("a/b.png") || SafeImageFile("http://x.png") || SafeImageFile("btn.txt")) return "safe file accepted a bad name";
            string anchor;
            if (!TryAnchor("0.5 0", out anchor) || anchor != "0.5 0") return "anchor";
            if (TryAnchor("nope", out anchor)) return "bad anchor accepted";
            return null;
        }

        private static bool StockOk(int index, string image, string command, string permission, bool inventoryOnly)
        {
            if (index < 0 || index >= Stock.Length) return false;
            StockButton button = Stock[index];
            if (button.Order != index) return false;
            if (button.InventoryOnly != inventoryOnly) return false;
            if (!string.Equals(button.Image, image, StringComparison.Ordinal)) return false;
            if (!string.Equals(button.Command, command, StringComparison.Ordinal)) return false;
            if (!string.Equals(button.Permission ?? "", permission ?? "", StringComparison.Ordinal)) return false;
            return SafeImageFile(button.Image);
        }

        private static bool TilesLineUp()
        {
            float x0;
            float y0;
            float x1;
            float y1;
            Tile(0, DefaultTileX, DefaultTileY, DefaultTileSize, DefaultTileGap, out x0, out y0, out x1, out y1);
            if (Math.Abs(x0 - (HotbarRight + BeltSlotGap)) > 0.01f) return false;
            if (Math.Abs(y0 - HotbarBottom) > 0.01f) return false;
            if (Math.Abs((x1 - x0) - BeltSlot) > 0.01f) return false;
            if (x0 < HotbarRight - 0.05f) return false;
            float x2;
            float y2;
            float x3;
            float y3;
            Tile(1, DefaultTileX, DefaultTileY, DefaultTileSize, DefaultTileGap, out x2, out y2, out x3, out y3);
            if (Math.Abs(x2 - (x1 + BeltSlotGap)) > 0.01f) return false;
            if (Math.Abs(y2 - y0) > 0.01f) return false;
            if (Math.Abs((y1 - y0) - BeltSlot) > 0.01f) return false;
            return true;
        }

        private static bool Center(int count, out float center)
        {
            float left;
            float bottom;
            float right;
            float top;
            Row(count, DefaultWidth, DefaultHeight, DefaultGap, DefaultOffsetX, DefaultY, out left, out bottom, out right, out top);
            center = (left + right) * 0.5f;
            return Math.Abs(center - DefaultOffsetX) < 0.01f;
        }

        private static bool SlotsFit()
        {
            float step = DefaultWidth + DefaultGap;
            for (int i = 0; i < 6; i++)
            {
                float x0;
                float y0;
                float x1;
                float y1;
                Slot(i, DefaultWidth, DefaultGap, DefaultHeight, out x0, out y0, out x1, out y1);
                if (Math.Abs((x1 - x0) - DefaultWidth) > 0.01f) return false;
                if (Math.Abs(x0 - (i * step)) > 0.01f) return false;
                if (i > 0 && x0 < ((i - 1) * step) + DefaultWidth - 0.01f) return false;
            }
            return true;
        }
    }
}

#if !NIGHTSHADE_BUTTONS_TESTS
namespace Oxide.Plugins
{
    [Info("NightshadeButtons", "Nightshade", "1.0.2")]
    [Description("Quick command buttons under the hotbar. Art is loaded from the data folder, not from a URL.")]
    public class NightshadeButtons : RustPlugin
    {
        private const string Root = "NightshadeButtons";
        private const string Tiles = "NightshadeButtons.Tiles";
        private const string ConfigVersion = "1.0.2";
        private const int ImageMaxBytes = 3145728;
        private const string HitColor = "0 0 0 0.02";

#pragma warning disable 0649
        [PluginReference]
        private Plugin ImageLibrary;
#pragma warning restore 0649

        private Settings config;
        private bool alive = true;
        private bool imagesStarted;
        private bool reloadPending;
        private ulong reloadUser;
        private int libTries;
        private int artPolls;
        private Timer artTimer;
        private Timer retryTimer;
        private Timer lootTimer;
        private readonly Dictionary<ulong, string> tileShown = new Dictionary<ulong, string>();
        private readonly Dictionary<string, Art> arts = new Dictionary<string, Art>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> warned = new HashSet<string>(StringComparer.Ordinal);

        private class Art
        {
            public string File;
            public string Key;
            public string Png;
            public bool Queued;
            public bool Failed;
        }

        [JsonObject(MemberSerialization.OptIn)]
        private class ButtonDef
        {
            [JsonProperty("Image")] public string Image = "";
            [JsonProperty("Command")] public string Command = "";
            [JsonProperty("Permission")] public string Permission = "";
            [JsonProperty("Group")] public string Group = "";
            [JsonProperty("Order")] public int Order;
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Show only in inventory")] public bool InventoryOnly;
        }

        [JsonObject(MemberSerialization.OptIn)]
        private class Settings
        {
            [JsonProperty("Config version")] public string Version = ConfigVersion;
            [JsonProperty("Require use permission")] public bool RequireUsePermission = false;
            [JsonProperty("Hide while dead")] public bool HideWhileDead = true;
            [JsonProperty("Hide while wounded")] public bool HideWhileWounded = true;
            [JsonProperty("Hide while sleeping")] public bool HideWhileSleeping = true;
            [JsonProperty("Layer")] public string Layer = "Overlay";
            [JsonProperty("Anchor")] public string Anchor = NightshadeButtonsRules.DefaultAnchor;
            [JsonProperty("Offset X")] public float OffsetX = NightshadeButtonsRules.DefaultOffsetX;
            [JsonProperty("Y")] public float Y = NightshadeButtonsRules.DefaultY;
            [JsonProperty("Button width")] public float ButtonWidth = NightshadeButtonsRules.DefaultWidth;
            [JsonProperty("Button height")] public float ButtonHeight = NightshadeButtonsRules.DefaultHeight;
            [JsonProperty("Gap")] public float Gap = NightshadeButtonsRules.DefaultGap;
            [JsonProperty("Inventory tile layer")] public string TileLayer = NightshadeButtonsRules.DefaultTileLayer;
            [JsonProperty("Inventory tile anchor")] public string TileAnchor = NightshadeButtonsRules.DefaultAnchor;
            [JsonProperty("Inventory tile X")] public float TileX = NightshadeButtonsRules.DefaultTileX;
            [JsonProperty("Inventory tile Y")] public float TileY = NightshadeButtonsRules.DefaultTileY;
            [JsonProperty("Inventory tile size")] public float TileSize = NightshadeButtonsRules.DefaultTileSize;
            [JsonProperty("Inventory tile gap")] public float TileGap = NightshadeButtonsRules.DefaultTileGap;
            [JsonProperty("Button gate (any or all)")] public string Gate = "any";
            [JsonProperty("Buttons")] public List<ButtonDef> Buttons;
        }

        private static List<ButtonDef> DefaultButtons()
        {
            List<ButtonDef> list = new List<ButtonDef>();
            NightshadeButtonsRules.StockButton[] stock = NightshadeButtonsRules.Stock;
            for (int i = 0; i < stock.Length; i++)
            {
                NightshadeButtonsRules.StockButton item = stock[i];
                ButtonDef button = new ButtonDef();
                button.Image = item.Image;
                button.Command = item.Command;
                button.Permission = item.Permission ?? "";
                button.Group = "";
                button.Order = item.Order;
                button.Enabled = true;
                button.InventoryOnly = item.InventoryOnly;
                list.Add(button);
            }
            return list;
        }

        protected override void LoadDefaultConfig()
        {
            config = new Settings();
            config.Buttons = DefaultButtons();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            JObject raw = null;
            try { raw = Config.ReadObject<JObject>(); }
            catch { raw = null; }
            try { config = Config.ReadObject<Settings>() ?? new Settings(); }
            catch (Exception ex)
            {
                PrintWarning("Invalid config, using defaults: " + ex.Message);
                config = new Settings();
                raw = null;
            }
            bool changed = Repair();
            if (NightshadeButtonsRules.IsOlder(raw == null ? null : Token(raw, "Config version"), ConfigVersion))
            {
                // 1.0.0 shipped 60 x 14.0625, gap 2, Y 2. Only those untouched values move.
                if (NightshadeButtonsRules.IsLegacySize(config.ButtonWidth, config.ButtonHeight, config.Gap))
                {
                    config.ButtonWidth = NightshadeButtonsRules.DefaultWidth;
                    config.ButtonHeight = NightshadeButtonsRules.DefaultHeight;
                    config.Gap = NightshadeButtonsRules.DefaultGap;
                    if (NightshadeButtonsRules.Close(config.Y, NightshadeButtonsRules.LegacyY))
                        config.Y = NightshadeButtonsRules.DefaultY;
                }
                MigrateLegacyTiles();
                config.Version = ConfigVersion;
                changed = true;
            }
            if (changed) SaveConfig();
        }

        protected override void SaveConfig()
        {
            if (config == null) config = new Settings();
            Config.WriteObject(config, true);
        }

        private bool Repair()
        {
            bool changed = false;
            if (config == null)
            {
                config = new Settings();
                changed = true;
            }
            if (config.Buttons == null)
            {
                config.Buttons = DefaultButtons();
                changed = true;
            }
            else
            {
                for (int i = config.Buttons.Count - 1; i >= 0; i--)
                {
                    if (config.Buttons[i] != null) continue;
                    config.Buttons.RemoveAt(i);
                    changed = true;
                }
                for (int i = 0; i < config.Buttons.Count; i++)
                {
                    ButtonDef button = config.Buttons[i];
                    if (button.Image == null) { button.Image = ""; changed = true; }
                    if (button.Command == null) { button.Command = ""; changed = true; }
                    if (button.Permission == null) { button.Permission = ""; changed = true; }
                    if (button.Group == null) { button.Group = ""; changed = true; }
                }
            }
            if (string.IsNullOrWhiteSpace(config.Layer)) { config.Layer = "Overlay"; changed = true; }
            string anchor;
            if (!NightshadeButtonsRules.TryAnchor(config.Anchor, out anchor))
            {
                config.Anchor = NightshadeButtonsRules.DefaultAnchor;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(config.Gate)) { config.Gate = "any"; changed = true; }
            changed |= RepairNumber(ref config.OffsetX, NightshadeButtonsRules.DefaultOffsetX);
            changed |= RepairNumber(ref config.Y, NightshadeButtonsRules.DefaultY);
            changed |= RepairNumber(ref config.ButtonWidth, NightshadeButtonsRules.DefaultWidth);
            changed |= RepairNumber(ref config.ButtonHeight, NightshadeButtonsRules.DefaultHeight);
            changed |= RepairNumber(ref config.Gap, NightshadeButtonsRules.DefaultGap);
            changed |= RepairNumber(ref config.TileX, NightshadeButtonsRules.DefaultTileX);
            changed |= RepairNumber(ref config.TileY, NightshadeButtonsRules.DefaultTileY);
            changed |= RepairNumber(ref config.TileSize, NightshadeButtonsRules.DefaultTileSize);
            changed |= RepairNumber(ref config.TileGap, NightshadeButtonsRules.DefaultTileGap);
            if (string.IsNullOrWhiteSpace(config.TileLayer)) { config.TileLayer = NightshadeButtonsRules.DefaultTileLayer; changed = true; }
            string tileAnchor;
            if (!NightshadeButtonsRules.TryAnchor(config.TileAnchor, out tileAnchor))
            {
                config.TileAnchor = NightshadeButtonsRules.DefaultAnchor;
                changed = true;
            }
            if (config.Version == null) { config.Version = ConfigVersion; changed = true; }
            return changed;
        }

        private void MigrateLegacyTiles()
        {
            if (config == null || config.Buttons == null) return;
            for (int i = 0; i < config.Buttons.Count; i++)
            {
                ButtonDef button = config.Buttons[i];
                if (button == null || button.InventoryOnly) continue;
                if (NightshadeButtonsRules.IsLegacyWideAdmin(button.Image, button.Command, button.Permission))
                {
                    button.Image = NightshadeButtonsRules.TileAdminImage;
                    button.InventoryOnly = true;
                }
                else if (NightshadeButtonsRules.IsLegacyWideEvents(button.Image, button.Command, button.Permission))
                {
                    button.Image = NightshadeButtonsRules.TileEventsImage;
                    button.InventoryOnly = true;
                }
            }
        }

        private static bool RepairNumber(ref float value, float fallback)
        {
            if (!float.IsNaN(value) && !float.IsInfinity(value)) return false;
            value = fallback;
            return true;
        }

        private static string Token(JObject raw, string key)
        {
            if (raw == null) return null;
            JToken token = raw[key];
            if (token == null || token.Type == JTokenType.Null) return null;
            return token.ToString();
        }

        private void Init()
        {
            string rulesError = NightshadeButtonsRules.Check();
            if (!string.IsNullOrEmpty(rulesError))
                PrintError("NightshadeButtons rules check failed: " + rulesError);
            if (config == null) config = new Settings();
            RegisterPerms();
            cmd.AddChatCommand("nsbuttons", this, nameof(CmdChat));
            // ConsoleSystem.Arg.Args is Facepunch.StringView[] on Carbon. CmdConsole does not index it.
            cmd.AddConsoleCommand("nsbuttons", this, nameof(CmdConsole));
        }

        private void OnServerInitialized()
        {
            timer.Once(1f, delegate { QueueImages(false); });
            lootTimer = timer.Every(0.25f, PollLoot);
        }

        private void Unload()
        {
            alive = false;
            if (artTimer != null) artTimer.Destroy();
            if (retryTimer != null) retryTimer.Destroy();
            if (lootTimer != null) lootTimer.Destroy();
            artTimer = null;
            retryTimer = null;
            lootTimer = null;
            DestroyAll();
        }

        private void RegisterPerms()
        {
            permission.RegisterPermission(NightshadeButtonsRules.PermUse, this);
            permission.RegisterPermission(NightshadeButtonsRules.PermAdmin, this);
            if (config == null || config.Buttons == null) return;
            for (int i = 0; i < config.Buttons.Count; i++)
            {
                ButtonDef button = config.Buttons[i];
                if (button == null || string.IsNullOrWhiteSpace(button.Permission)) continue;
                string perm = button.Permission.Trim();
                if (!perm.StartsWith("nightshadebuttons.", StringComparison.OrdinalIgnoreCase)) continue;
                if (!permission.PermissionExists(perm, this))
                    permission.RegisterPermission(perm, this);
            }
        }

        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                ["Prefix"] = "<color=#b084ff>[Nightshade]</color> ",
                ["NoPermission"] = "You do not have permission to do that.",
                ["Reloading"] = "Reloading button images.",
                ["Reloaded"] = "Button images reloaded. {0} ready, {1} missing.",
                ["ImageLibrary"] = "ImageLibrary is not loaded. Buttons stay hidden until it is."
            }, this);
        }

        private void OnPlayerConnected(BasePlayer player) => ShowSoon(player);

        private void OnPlayerRespawned(BasePlayer player) => ShowSoon(player);

        private void OnPlayerSleepEnded(BasePlayer player) => ShowSoon(player);

        private void OnPlayerSleep(BasePlayer player) => Show(player);

        private void OnPlayerDeath(BasePlayer player, HitInfo info) => Show(player);

        private void OnPlayerWound(BasePlayer player, HitInfo info) => Show(player);

        private void OnPlayerRecovered(BasePlayer player) => ShowSoon(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            CuiHelper.DestroyUi(player, Root);
            CuiHelper.DestroyUi(player, Tiles);
            ulong id;
            if (ulong.TryParse(player.UserIDString, out id)) tileShown.Remove(id);
        }

        // Tab does not open a server loot session. CanBeLooted rejects the player
        // looting themselves, PlayerTick has no inventory bit, and BUTTON has no
        // inventory key. HasOpenedLoot only tracks radiation. These hooks, plus the
        // IsLooting poll, are what the server actually reports.
        private void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            NextTick(delegate { if (alive) SyncTiles(player); });
        }

        private void OnLootPlayer(BasePlayer player, BasePlayer target)
        {
            NextTick(delegate { if (alive) SyncTiles(player); });
        }

        private void OnPlayerLootEnd(PlayerLoot inventory)
        {
            BasePlayer player = PlayerOf(inventory);
            NextTick(delegate { if (alive) SyncTiles(player); });
        }

        private void OnLootEntityEnd(BasePlayer player, BaseEntity entity)
        {
            NextTick(delegate { if (alive) SyncTiles(player); });
        }

        // Membership changes, including NightshadeDefaultUnlocked clearing default_unlocked on wipe.
        private void OnUserPermissionGranted(string id, string perm)
        {
            if (!CaresAboutPerm(perm)) return;
            NextTick(delegate { if (alive) RefreshId(id); });
        }

        private void OnUserPermissionRevoked(string id, string perm) => OnUserPermissionGranted(id, perm);

        private void OnUserGroupAdded(string id, string group)
        {
            NextTick(delegate { if (alive) RefreshId(id); });
        }

        private void OnUserGroupRemoved(string id, string group) => OnUserGroupAdded(id, group);

        private void OnGroupPermissionGranted(string group, string perm)
        {
            if (!CaresAboutPerm(perm) && !GroupReferenced(group)) return;
            NextTick(delegate { if (alive) RedrawAll(); });
        }

        private void OnGroupPermissionRevoked(string group, string perm) => OnGroupPermissionGranted(group, perm);

        private void OnPluginLoaded(Plugin plugin)
        {
            if (plugin == null || plugin.Name != "ImageLibrary") return;
            libTries = 0;
            QueueImages(true);
        }

        // Chat args are string[]. This command does not read them.
        private void CmdChat(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!IsButtonsAdmin(player))
            {
                player.ChatMessage(Msg("NoPermission", player));
                return;
            }
            Reload(player, null);
        }

        // Args is Facepunch.StringView[] on Carbon. Read nothing from it; this command takes no tokens.
        private void CmdConsole(ConsoleSystem.Arg arg)
        {
            if (arg == null) return;
            if (arg.Connection == null)
            {
                Reload(null, arg);
                return;
            }
            BasePlayer player = arg.Connection.player as BasePlayer;
            if (player == null || !IsButtonsAdmin(player))
            {
                arg.ReplyWith(Format("NoPermission", player));
                return;
            }
            Reload(player, arg);
        }

        private bool IsButtonsAdmin(BasePlayer player)
        {
            if (player == null) return false;
            if (player.IsAdmin) return true;
            return permission.UserHasPermission(player.UserIDString, NightshadeButtonsRules.PermAdmin);
        }

        private void Reload(BasePlayer player, ConsoleSystem.Arg arg)
        {
            LoadConfig();
            RegisterPerms();
            reloadPending = true;
            reloadUser = 0UL;
            if (player != null)
            {
                ulong id;
                if (ulong.TryParse(player.UserIDString, out id)) reloadUser = id;
            }
            Tell(player, arg, "Reloading");
            QueueImages(true);
        }

        private void FinishReload()
        {
            if (!reloadPending) return;
            reloadPending = false;
            int ready = 0;
            int missing = 0;
            foreach (KeyValuePair<string, Art> pair in arts)
            {
                if (pair.Value != null && !string.IsNullOrEmpty(pair.Value.Png) && !pair.Value.Failed) ready++;
                else missing++;
            }
            BasePlayer player = reloadUser == 0UL ? null : BasePlayer.FindByID(reloadUser);
            Tell(player, null, "Reloaded", ready.ToString(CultureInfo.InvariantCulture), missing.ToString(CultureInfo.InvariantCulture));
        }

        private void QueueImages(bool force)
        {
            if (!alive) return;
            imagesStarted = true;
            BuildArts(force);
            if (ImageLibrary == null || !ImageLibrary.IsLoaded)
            {
                libTries++;
                if (libTries >= 4)
                {
                    PrintWarning(Format("ImageLibrary", null));
                    MarkUnstoredFailed();
                    RedrawAll();
                    FinishReload();
                    return;
                }
                if (retryTimer != null) retryTimer.Destroy();
                float delay = libTries * 5f;
                retryTimer = timer.Once(delay, delegate
                {
                    retryTimer = null;
                    QueueImages(false);
                });
                return;
            }
            libTries = 0;
            foreach (KeyValuePair<string, Art> pair in arts)
                Submit(pair.Value);
            artPolls = 0;
            if (artTimer != null)
            {
                artTimer.Destroy();
                artTimer = null;
            }
            if (arts.Count == 0)
            {
                RedrawAll();
                FinishReload();
                return;
            }
            SchedulePoll();
        }

        private void BuildArts(bool force)
        {
            HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (config != null && config.Buttons != null)
            {
                for (int i = 0; i < config.Buttons.Count; i++)
                {
                    ButtonDef button = config.Buttons[i];
                    if (button == null || !button.Enabled) continue;
                    if (!NightshadeButtonsRules.SafeImageFile(button.Image))
                    {
                        WarnKey(button.Image ?? "", "Skipping button image '" + (button.Image ?? "") + "'. Use a png file name with no folders.");
                        continue;
                    }
                    string file = button.Image.Trim();
                    keep.Add(file);
                    Art art;
                    if (!arts.TryGetValue(file, out art))
                    {
                        art = new Art();
                        art.File = file;
                        art.Key = "NightshadeButtons." + file;
                        arts[file] = art;
                    }
                    if (force)
                    {
                        art.Failed = false;
                        art.Queued = false;
                        art.Png = null;
                    }
                }
            }
            List<string> drop = new List<string>();
            foreach (KeyValuePair<string, Art> pair in arts)
                if (!keep.Contains(pair.Key)) drop.Add(pair.Key);
            for (int i = 0; i < drop.Count; i++) arts.Remove(drop[i]);
        }

        private void Submit(Art art)
        {
            if (art == null || art.Queued || art.Failed) return;
            string path = ArtPath(art.File);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                art.Failed = true;
                art.Png = null;
                Warn(art, "Button image is missing (" + path + ").");
                return;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes == null || bytes.Length < 8 || bytes.Length > ImageMaxBytes || !IsPng(bytes))
                {
                    art.Failed = true;
                    art.Png = null;
                    Warn(art, "Button image is empty, not a png, or larger than 3 MB (" + path + ").");
                    return;
                }
                object added = ImageLibrary.Call("AddImageData", art.Key, bytes, 0UL, (Action)null);
                if (!(added is bool) || !(bool)added)
                    added = ImageLibrary.Call("AddImageData", art.Key, bytes, 0UL);
                if (!(added is bool) || !(bool)added)
                {
                    art.Failed = true;
                    Warn(art, "ImageLibrary did not accept " + art.File + ".");
                    return;
                }
                art.Queued = true;
            }
            catch (Exception ex)
            {
                art.Failed = true;
                art.Png = null;
                Warn(art, "Could not read " + art.File + ": " + ex.Message);
            }
        }

        private void MarkUnstoredFailed()
        {
            foreach (KeyValuePair<string, Art> pair in arts)
            {
                Art art = pair.Value;
                if (art == null || art.Failed || !string.IsNullOrEmpty(art.Png)) continue;
                art.Failed = true;
            }
        }

        private void SchedulePoll()
        {
            if (!alive || artTimer != null) return;
            artTimer = timer.Once(1f, PollArt);
        }

        private void PollArt()
        {
            artTimer = null;
            if (!alive) return;
            bool changed = false;
            foreach (KeyValuePair<string, Art> pair in arts)
            {
                Art art = pair.Value;
                if (art == null || art.Failed || !art.Queued) continue;
                string png = ReadPng(art);
                if (string.IsNullOrEmpty(png) || png == art.Png) continue;
                art.Png = png;
                changed = true;
            }
            artPolls++;
            bool pending = false;
            foreach (KeyValuePair<string, Art> pair in arts)
            {
                Art art = pair.Value;
                if (art == null || art.Failed) continue;
                if (!art.Queued || string.IsNullOrEmpty(art.Png)) pending = true;
            }
            if (changed) RedrawAll();
            if (pending && artPolls < 8)
            {
                SchedulePoll();
                return;
            }
            if (pending)
            {
                foreach (KeyValuePair<string, Art> pair in arts)
                {
                    Art art = pair.Value;
                    if (art == null || art.Failed || !string.IsNullOrEmpty(art.Png)) continue;
                    art.Failed = true;
                    Warn(art, "ImageLibrary did not store " + art.File + ".");
                }
            }
            RedrawAll();
            FinishReload();
        }

        private string ReadPng(Art art)
        {
            if (ImageLibrary == null || !ImageLibrary.IsLoaded || art == null) return null;
            try
            {
                object has = ImageLibrary.Call("HasImage", art.Key, 0UL);
                if (!(has is bool) || !(bool)has) return null;
                string png = ImageLibrary.Call<string>("GetImage", art.Key, 0UL);
                if (string.IsNullOrEmpty(png) || png == "0" || png == "NONE_0" || png == "LOADING_0") return null;
                return png;
            }
            catch (Exception ex)
            {
                art.Failed = true;
                Warn(art, "ImageLibrary could not return " + art.File + ": " + ex.Message);
                return null;
            }
        }

        private string ArtPath(string file)
        {
            if (!NightshadeButtonsRules.SafeImageFile(file)) return "";
            string root = Interface.Oxide == null ? "" : (Interface.Oxide.DataDirectory ?? "");
            return Path.Combine(root, "Nightshade", "NightshadeButtons", file.Trim());
        }

        private static bool IsPng(byte[] bytes)
        {
            return bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
        }

        private void Warn(Art art, string message)
        {
            if (art == null) return;
            WarnKey(art.File, message);
        }

        private void WarnKey(string key, string message)
        {
            if (string.IsNullOrEmpty(key)) key = message;
            if (!warned.Add(key)) return;
            PrintWarning(message);
        }

        private void ShowSoon(BasePlayer player)
        {
            if (player == null || !alive) return;
            ulong id;
            if (!ulong.TryParse(player.UserIDString, out id)) return;
            timer.Once(1f, delegate
            {
                if (!alive) return;
                BasePlayer found = BasePlayer.FindByID(id);
                if (found != null) Show(found);
            });
        }

        private void RefreshId(string id)
        {
            ulong value;
            if (!TrySteamId(id, out value)) return;
            BasePlayer player = BasePlayer.FindByID(value);
            if (player == null || !player.IsConnected) return;
            Show(player);
        }

        private static bool TrySteamId(string id, out ulong value)
        {
            value = 0UL;
            if (string.IsNullOrEmpty(id)) return false;
            int n = 0;
            while (n < id.Length && id[n] >= '0' && id[n] <= '9') n++;
            if (n < 15) return false;
            return ulong.TryParse(id.Substring(0, n), out value);
        }

        private void RedrawAll()
        {
            if (!alive || BasePlayer.activePlayerList == null) return;
            foreach (BasePlayer player in BasePlayer.activePlayerList)
            {
                if (player == null) continue;
                Show(player);
            }
        }

        private void DestroyAll()
        {
            if (BasePlayer.activePlayerList != null)
            {
                foreach (BasePlayer player in BasePlayer.activePlayerList)
                {
                    if (player == null) continue;
                    CuiHelper.DestroyUi(player, Root);
                    CuiHelper.DestroyUi(player, Tiles);
                }
            }
            if (BasePlayer.sleepingPlayerList != null)
            {
                foreach (BasePlayer player in BasePlayer.sleepingPlayerList)
                {
                    if (player == null) continue;
                    CuiHelper.DestroyUi(player, Root);
                    CuiHelper.DestroyUi(player, Tiles);
                }
            }
            tileShown.Clear();
        }

        private void Show(BasePlayer player)
        {
            if (!alive || player == null || !player.IsConnected) return;
            ShowBar(player);
            SyncTiles(player);
        }

        private void ShowBar(BasePlayer player)
        {
            if (!imagesStarted || config == null || !CanSeeBar(player))
            {
                CuiHelper.DestroyUi(player, Root);
                return;
            }
            List<ButtonDef> visible = Visible(player);
            if (Waiting(visible)) return;
            List<ButtonDef> drawn = new List<ButtonDef>();
            for (int i = 0; i < visible.Count; i++)
            {
                Art art;
                if (!TryArt(visible[i], out art)) continue;
                if (art.Failed || string.IsNullOrEmpty(art.Png)) continue;
                if (string.IsNullOrWhiteSpace(visible[i].Command)) continue;
                drawn.Add(visible[i]);
            }
            if (drawn.Count == 0)
            {
                CuiHelper.DestroyUi(player, Root);
                return;
            }
            CuiHelper.AddUi(player, Build(drawn));
        }

        private bool CanSeeBar(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return false;
            if (config.HideWhileDead && player.IsDead()) return false;
            if (config.HideWhileWounded && player.IsWounded()) return false;
            if (config.HideWhileSleeping && player.IsSleeping()) return false;
            if (config.RequireUsePermission && !permission.UserHasPermission(player.UserIDString, NightshadeButtonsRules.PermUse))
                return false;
            return true;
        }

        private List<ButtonDef> Visible(BasePlayer player)
        {
            List<ButtonDef> list = new List<ButtonDef>();
            if (config.Buttons == null) return list;
            for (int i = 0; i < config.Buttons.Count; i++)
            {
                ButtonDef button = config.Buttons[i];
                if (button == null || !button.Enabled || button.InventoryOnly) continue;
                if (!Allowed(player, button)) continue;
                list.Add(button);
            }
            list.Sort(CompareButtons);
            return list;
        }

        private static int CompareButtons(ButtonDef a, ButtonDef b)
        {
            int order = a.Order.CompareTo(b.Order);
            if (order != 0) return order;
            return string.Compare(a.Image ?? "", b.Image ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private bool Allowed(BasePlayer player, ButtonDef button)
        {
            if (player == null || button == null) return false;
            string perm = button.Permission == null ? "" : button.Permission.Trim();
            string group = button.Group == null ? "" : button.Group.Trim();
            bool permSet = perm.Length > 0;
            bool groupSet = group.Length > 0;
            bool permOk = permSet && permission.UserHasPermission(player.UserIDString, perm);
            bool groupOk = groupSet && permission.UserHasGroup(player.UserIDString, group);
            bool any = config == null || !string.Equals(config.Gate, "all", StringComparison.OrdinalIgnoreCase);
            return NightshadeButtonsRules.Gate(permSet, permOk, groupSet, groupOk, any);
        }

        private bool Waiting(List<ButtonDef> visible)
        {
            for (int i = 0; i < visible.Count; i++)
            {
                if (!NightshadeButtonsRules.SafeImageFile(visible[i].Image)) continue;
                Art art;
                if (!arts.TryGetValue(visible[i].Image.Trim(), out art)) return true;
                if (art.Failed) continue;
                if (string.IsNullOrEmpty(art.Png)) return true;
            }
            return false;
        }

        private bool TryArt(ButtonDef button, out Art art)
        {
            art = null;
            if (button == null || !NightshadeButtonsRules.SafeImageFile(button.Image)) return false;
            return arts.TryGetValue(button.Image.Trim(), out art);
        }

        private CuiElementContainer Build(List<ButtonDef> drawn)
        {
            float width = config.ButtonWidth;
            float height = config.ButtonHeight;
            float gap = config.Gap;
            if (float.IsNaN(width) || width <= 0f) width = NightshadeButtonsRules.DefaultWidth;
            if (float.IsNaN(height) || height <= 0f) height = NightshadeButtonsRules.DefaultHeight;
            if (float.IsNaN(gap) || gap < 0f) gap = 0f;
            float left;
            float bottom;
            float right;
            float top;
            NightshadeButtonsRules.Row(drawn.Count, width, height, gap, config.OffsetX, config.Y, out left, out bottom, out right, out top);
            string anchor = config.Anchor;
            string ignored;
            if (!NightshadeButtonsRules.TryAnchor(anchor, out ignored)) anchor = NightshadeButtonsRules.DefaultAnchor;
            string layer = string.IsNullOrEmpty(config.Layer) ? "Overlay" : config.Layer;
            CuiElementContainer ui = new CuiElementContainer();
            ui.Add(new CuiPanel
            {
                Image = { Color = "0 0 0 0" },
                RectTransform =
                {
                    AnchorMin = anchor,
                    AnchorMax = anchor,
                    OffsetMin = NightshadeButtonsRules.Px(left) + " " + NightshadeButtonsRules.Px(bottom),
                    OffsetMax = NightshadeButtonsRules.Px(right) + " " + NightshadeButtonsRules.Px(top)
                }
            }, layer, Root, Root);
            for (int i = 0; i < drawn.Count; i++)
            {
                Art art;
                if (!TryArt(drawn[i], out art) || string.IsNullOrEmpty(art.Png)) continue;
                float x0;
                float y0;
                float x1;
                float y1;
                NightshadeButtonsRules.Slot(i, width, gap, height, out x0, out y0, out x1, out y1);
                string name = Root + "." + i.ToString(CultureInfo.InvariantCulture);
                string boxMin = NightshadeButtonsRules.Px(x0) + " " + NightshadeButtonsRules.Px(y0);
                string boxMax = NightshadeButtonsRules.Px(x1) + " " + NightshadeButtonsRules.Px(y1);
                ui.Add(new CuiElement
                {
                    Name = name,
                    Parent = Root,
                    Components =
                    {
                        new CuiRawImageComponent
                        {
                            Png = art.Png,
                            Color = "1 1 1 1",
                            Sprite = "assets/content/textures/generic/fulltransparent.tga"
                        },
                        new CuiRectTransformComponent
                        {
                            AnchorMin = "0 0",
                            AnchorMax = "0 0",
                            OffsetMin = boxMin,
                            OffsetMax = boxMax
                        }
                    }
                });
                // The art already includes the label. A near-transparent hit target sits on top
                // because a fully clear CUI button does not receive clicks.
                ui.Add(new CuiButton
                {
                    Button = { Command = drawn[i].Command.Trim(), Color = HitColor },
                    RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" },
                    Text = { Text = "" }
                }, name, name + ".Hit");
            }
            return ui;
        }

        // Pressing Tab does not notify the server. IsLooting is true only while a
        // loot panel is open (a container, a corpse, another player). A short poll
        // covers a hook the loot path did not raise.
        private void PollLoot()
        {
            if (!alive || BasePlayer.activePlayerList == null) return;
            foreach (BasePlayer player in BasePlayer.activePlayerList)
            {
                if (player == null) continue;
                SyncTiles(player);
            }
        }

        private void SyncTiles(BasePlayer player)
        {
            if (!alive || player == null || !player.IsConnected) return;
            ulong id;
            if (!ulong.TryParse(player.UserIDString, out id)) return;
            string signature = TileSignature(player);
            string previous;
            if (tileShown.TryGetValue(id, out previous) && previous == signature) return;
            tileShown[id] = signature;
            if (signature.Length == 0)
            {
                CuiHelper.DestroyUi(player, Tiles);
                return;
            }
            CuiHelper.AddUi(player, BuildTiles(player));
        }

        private string TileSignature(BasePlayer player)
        {
            if (!imagesStarted || config == null || !CanSeeTiles(player)) return "";
            List<ButtonDef> tiles = InventoryTiles(player);
            if (Waiting(tiles)) return "";
            string text = "";
            for (int i = 0; i < tiles.Count; i++)
            {
                Art art;
                if (!TryArt(tiles[i], out art) || art.Failed || string.IsNullOrEmpty(art.Png)) continue;
                if (string.IsNullOrWhiteSpace(tiles[i].Command)) continue;
                if (text.Length > 0) text += "|";
                text += tiles[i].Image.Trim() + "=" + art.Png;
            }
            return text;
        }

        private bool CanSeeTiles(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return false;
            if (config.HideWhileDead && player.IsDead()) return false;
            if (config.HideWhileWounded && player.IsWounded()) return false;
            if (config.HideWhileSleeping && player.IsSleeping()) return false;
            return IsInventoryOpen(player);
        }

        private static bool IsInventoryOpen(BasePlayer player)
        {
            if (player == null || player.inventory == null || player.inventory.loot == null) return false;
            return player.inventory.loot.IsLooting();
        }

        private static BasePlayer PlayerOf(PlayerLoot inventory)
        {
            if (inventory == null) return null;
            BasePlayer player = inventory.baseEntity as BasePlayer;
            if (player != null) return player;
            if (BasePlayer.activePlayerList == null) return null;
            foreach (BasePlayer candidate in BasePlayer.activePlayerList)
            {
                if (candidate == null || candidate.inventory == null) continue;
                if (candidate.inventory.loot == inventory) return candidate;
            }
            return null;
        }

        private List<ButtonDef> InventoryTiles(BasePlayer player)
        {
            List<ButtonDef> list = new List<ButtonDef>();
            if (config == null || config.Buttons == null) return list;
            for (int i = 0; i < config.Buttons.Count; i++)
            {
                ButtonDef button = config.Buttons[i];
                if (button == null || !button.Enabled || !button.InventoryOnly) continue;
                if (!Allowed(player, button)) continue;
                list.Add(button);
            }
            list.Sort(CompareButtons);
            return list;
        }

        private CuiElementContainer BuildTiles(BasePlayer player)
        {
            List<ButtonDef> drawn = new List<ButtonDef>();
            List<ButtonDef> tiles = InventoryTiles(player);
            for (int i = 0; i < tiles.Count; i++)
            {
                Art art;
                if (!TryArt(tiles[i], out art) || art.Failed || string.IsNullOrEmpty(art.Png)) continue;
                if (string.IsNullOrWhiteSpace(tiles[i].Command)) continue;
                drawn.Add(tiles[i]);
            }
            float size = config.TileSize;
            float gap = config.TileGap;
            if (float.IsNaN(size) || size <= 0f) size = NightshadeButtonsRules.DefaultTileSize;
            if (float.IsNaN(gap) || gap < 0f) gap = 0f;
            string anchor = config.TileAnchor;
            string ignored;
            if (!NightshadeButtonsRules.TryAnchor(anchor, out ignored)) anchor = NightshadeButtonsRules.DefaultAnchor;
            string layer = string.IsNullOrEmpty(config.TileLayer) ? NightshadeButtonsRules.DefaultTileLayer : config.TileLayer;
            float span = drawn.Count <= 0 ? 0f : (drawn.Count * size) + ((drawn.Count - 1) * gap);
            CuiElementContainer ui = new CuiElementContainer();
            ui.Add(new CuiPanel
            {
                Image = { Color = "0 0 0 0" },
                RectTransform =
                {
                    AnchorMin = anchor,
                    AnchorMax = anchor,
                    OffsetMin = NightshadeButtonsRules.Px(config.TileX) + " " + NightshadeButtonsRules.Px(config.TileY),
                    OffsetMax = NightshadeButtonsRules.Px(config.TileX + span) + " " + NightshadeButtonsRules.Px(config.TileY + size)
                }
            }, layer, Tiles, Tiles);
            for (int i = 0; i < drawn.Count; i++)
            {
                Art art;
                if (!TryArt(drawn[i], out art) || string.IsNullOrEmpty(art.Png)) continue;
                float x0;
                float y0;
                float x1;
                float y1;
                NightshadeButtonsRules.Tile(i, 0f, 0f, size, gap, out x0, out y0, out x1, out y1);
                string name = Tiles + "." + i.ToString(CultureInfo.InvariantCulture);
                string boxMin = NightshadeButtonsRules.Px(x0) + " " + NightshadeButtonsRules.Px(y0);
                string boxMax = NightshadeButtonsRules.Px(x1) + " " + NightshadeButtonsRules.Px(y1);
                ui.Add(new CuiElement
                {
                    Name = name,
                    Parent = Tiles,
                    Components =
                    {
                        new CuiRawImageComponent
                        {
                            Png = art.Png,
                            Color = "1 1 1 1",
                            Sprite = "assets/content/textures/generic/fulltransparent.tga"
                        },
                        new CuiRectTransformComponent
                        {
                            AnchorMin = "0 0",
                            AnchorMax = "0 0",
                            OffsetMin = boxMin,
                            OffsetMax = boxMax
                        }
                    }
                });
                ui.Add(new CuiButton
                {
                    Button = { Command = drawn[i].Command.Trim(), Color = HitColor },
                    RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" },
                    Text = { Text = "" }
                }, name, name + ".Hit");
            }
            return ui;
        }

        private bool CaresAboutPerm(string perm)
        {
            if (string.IsNullOrEmpty(perm)) return false;
            if (perm.Equals(NightshadeButtonsRules.PermUse, StringComparison.OrdinalIgnoreCase)) return true;
            if (perm.Equals(NightshadeButtonsRules.PermAdmin, StringComparison.OrdinalIgnoreCase)) return true;
            if (config == null || config.Buttons == null) return false;
            for (int i = 0; i < config.Buttons.Count; i++)
            {
                ButtonDef button = config.Buttons[i];
                if (button == null || string.IsNullOrWhiteSpace(button.Permission)) continue;
                if (button.Permission.Trim().Equals(perm, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private bool GroupReferenced(string group)
        {
            if (string.IsNullOrEmpty(group) || config == null || config.Buttons == null) return false;
            for (int i = 0; i < config.Buttons.Count; i++)
            {
                ButtonDef button = config.Buttons[i];
                if (button == null || string.IsNullOrWhiteSpace(button.Group)) continue;
                if (button.Group.Trim().Equals(group, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private void Tell(BasePlayer player, ConsoleSystem.Arg arg, string key, params object[] args)
        {
            string body = Format(key, player, args);
            if (arg != null) arg.ReplyWith(body);
            if (player != null && player.IsConnected)
                player.ChatMessage(Msg(key, player, args));
            Puts(body);
        }

        private string Msg(string key, BasePlayer player, params object[] args)
        {
            return Format("Prefix", player) + Format(key, player, args);
        }

        private string Format(string key, BasePlayer player, params object[] args)
        {
            string text = lang.GetMessage(key, this, player == null ? null : player.UserIDString);
            if (args != null && args.Length > 0)
                text = string.Format(CultureInfo.InvariantCulture, text, args);
            return text;
        }
    }
}
#endif

#if NIGHTSHADE_BUTTONS_TESTS
public static class NightshadeButtonsRulesTest
{
    public static int Main()
    {
        string error = Oxide.Plugins.NightshadeButtonsRules.Check();
        if (!string.IsNullOrEmpty(error))
        {
            System.Console.Error.WriteLine(error);
            return 1;
        }
        System.Console.WriteLine("ok");
        return 0;
    }
}
#endif
