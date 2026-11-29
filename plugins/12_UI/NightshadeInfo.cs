using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Cui;
using UnityEngine;
using UnityEngine.UI;

namespace Oxide.Plugins
{
    [Info("NightshadeInfo", "Nightshade", "2.1.3")]
    [Description("Nightshade illustrated player handbook and independent event dashboard.")]
    public class NightshadeInfo : RustPlugin
    {
        private const string AdminPermission = "nightshadeinfo.admin";
        private const string Root = "NightshadeInfo";
        private const string DataPath = "Nightshade/NightshadeInfo/Players";
        private const string UiCommand = "nightshadeinfo.ui";
        private const string LogoImageKey = "NightshadeInfo.Logo.v21";
        private const string QrImageKey = "NightshadeInfo.Qr.v21";
        private const int ImageMaxBytes = 3145728;

#pragma warning disable 0649
        [PluginReference] private Plugin NightshadePVPWeekend;

        // plugins.Find avoids a missing-plugin warning after the rename. The old name still answers if it is loaded.
        private Plugin WeekendPlugin()
        {
            if (NightshadePVPWeekend != null && NightshadePVPWeekend.IsLoaded) return NightshadePVPWeekend;
            Plugin legacy = plugins.Find("NightshadeRaidProtection");
            if (legacy != null && legacy.IsLoaded) return legacy;
            return null;
        }
        [PluginReference("Nightshade Purge Status")] private Plugin PurgeStatus;
        [PluginReference] private Plugin ServerRewards;
        [PluginReference] private Plugin ImageLibrary;
        private int imageTries;
        private bool imageWaiting;
        private bool logoQueued;
        private bool qrQueued;
        private bool logoGaveUp;
        private bool qrGaveUp;
        private readonly HashSet<string> imageWarned = new HashSet<string>(StringComparer.Ordinal);
#pragma warning restore 0649

        private Settings settings;
        private Stored stored;
        private TimeZoneInfo zone;
        private bool zoneFallback;
        private Timer clock;
        private bool statusLogged;
        private string rulesetCache = string.Empty;
        private float rulesetChecked = -30f;
        private readonly Dictionary<ulong, View> open = new Dictionary<ulong, View>();
        private readonly Dictionary<string, int[]> commands = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);

        private class View
        {
            public int Page;
            public int Tab;
            public bool Home;
            public string EventSignature;
            public Snap LastStatus;
            public Dictionary<string, int> PreviewCounts;
            public int PreviewArtRevision;
            public float PreviewWidth;
        }

        private class Settings
        {
            [JsonProperty("Toggle commands")] public List<string> ToggleCommands = new List<string>();
            [JsonProperty("Show on first join")] public bool ShowOnFirstJoin;
            [JsonProperty("Logo URL")] public string LogoUrl = "";
            [JsonProperty("Logo image file")] public string LogoImage = "logo.png";
            [JsonProperty("Server name")] public string ServerName = "Nightshade";
            [JsonProperty("Server tag")] public string ServerTag = "Solo/Duo";
            [JsonProperty("Use decorative info border artwork")] public bool UseBorder = true;
            [JsonProperty("Border artwork relative to data folder")] public string BorderFile = "Nightshade/NightshadeInfo/Art/border.png";
            [JsonProperty("Additional command directory entries")] public List<GuideEntry> ExtraCommands = new List<GuideEntry>();
            [JsonProperty("Panel width")] public float PanelWidth = 800f;
            [JsonProperty("Panel height")] public float PanelHeight = 420f;
            [JsonProperty("Accent color")] public string Accent = "#A267D3";
            [JsonProperty("PvE color")] public string PveColor = "#3DDC84";
            [JsonProperty("PvP color")] public string PvpColor = "#FF4D4D";
            [JsonProperty("Warning color")] public string WarnColor = "#D58D7C";
            [JsonProperty("Text color")] public string TextColor = "#E8DDD5";
            [JsonProperty("Muted color")] public string MutedColor = "#A39BB0";
            [JsonProperty("Panel color")] public string PanelColor = "#0E0E12";
            [JsonProperty("Panel opacity (0-100)")] public float PanelOpacity = 94f;
            [JsonProperty("Dim color")] public string DimColor = "#000000";
            [JsonProperty("Dim opacity (0-100)")] public float DimOpacity = 72f;
            [JsonProperty("Time zone id")] public string TimeZoneId = "America/New_York";
            [JsonProperty("Count admins in online")] public bool CountAdmins = false;
            [JsonProperty("Status refresh seconds")] public float RefreshSeconds = 5f;
            [JsonProperty("Wipe")] public WipeCfg Wipe = new WipeCfg();
            [JsonProperty("Purge")] public PurgeCfg Purge = new PurgeCfg();
            [JsonProperty("Labels")] public Labels Labels = new Labels();
            [JsonProperty("Built-in content revision")] public int ContentRevision = 0;
            [JsonProperty("Pages", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Page> Pages = new List<Page>();
        }

        private class WipeCfg
        {
            [JsonProperty("Weekday")] public string Weekday = "Thursday";
            [JsonProperty("Ordinal in month (1 = first)")] public int Ordinal = 1;
            [JsonProperty("Hour")] public int Hour = 14;
            [JsonProperty("Minute")] public int Minute = 0;
            [JsonProperty("Label")] public string Label = "First Thursday \u00B7 2:00 PM Eastern";
        }

        private class PurgeCfg
        {
            [JsonProperty("Days before wipe")] public int DaysBeforeWipe = 2;
            [JsonProperty("Start hour")] public int StartHour = 14;
            [JsonProperty("Start minute")] public int StartMinute = 0;
            [JsonProperty("Color")] public string Color = "#FF8C1A";
        }

        private class Labels
        {
            [JsonProperty("PvE name")] public string PveName = "PVE";
            [JsonProperty("PvP name")] public string PvpName = "PVP";
            [JsonProperty("Purge name")] public string PurgeName = "PURGE";
            [JsonProperty("PvE detail")] public string PveDetail = "Weekday. Monuments and events are still PvP.";
            [JsonProperty("PvP detail")] public string PvpDetail = "Friday 8:00 PM to Monday 3:00 AM Eastern.";
            [JsonProperty("Purge detail")] public string PurgeDetail = "Tuesday of wipe week until the Thursday wipe.";
            [JsonProperty("Manual purge detail")] public string ManualPurgeDetail = "A manual purge is on.";
            [JsonProperty("PvP waiting")] public string PvpWaiting = "Time until PvP weekend";
            [JsonProperty("PvP active")] public string PvpActive = "PvP weekend ends in";
            [JsonProperty("Purge waiting")] public string PurgeWaiting = "Time until Purge";
            [JsonProperty("Purge active")] public string PurgeActive = "Purge ends in";
            [JsonProperty("PvP unavailable")] public string PvpUnavailable = "Weekend window unavailable";
            [JsonProperty("Wipe title")] public string WipeTitle = "Next wipe";
            [JsonProperty("Wipe in")] public string WipeIn = "in {time}";
            [JsonProperty("Online")] public string Online = "Online {online}";
            [JsonProperty("Sleepers")] public string Sleepers = "Sleepers {sleepers}";
            [JsonProperty("Reward points")] public string RewardPoints = "{amount} RP";
        }

        private class Page
        {
            [JsonProperty("Id")] public string Id;
            [JsonProperty("Required permission")] public string RequiredPermission;
            [JsonProperty("Sidebar title")] public string Title;
            [JsonProperty("Enabled")] public bool Enabled = true;
            [JsonProperty("Layout (home or sections)")] public string Layout = "sections";
            [JsonProperty("Commands")] public List<string> Commands = new List<string>();
            [JsonProperty("Tabs", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Tab> Tabs = new List<Tab>();
        }

        private class Tab
        {
            [JsonProperty("Title")] public string Title;
            [JsonProperty("Commands")] public List<string> Commands = new List<string>();
            [JsonProperty("Columns", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Column> Columns = new List<Column>();
            [JsonProperty("Show status")] public bool ShowStatus;
            [JsonProperty("About", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Block> About = new List<Block>();
            [JsonProperty("Rules title")] public string RulesTitle;
            [JsonProperty("Rules", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Block> Rules = new List<Block>();
            [JsonProperty("Discord title")] public string DiscordTitle;
            [JsonProperty("Discord lines", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Line> DiscordLines = new List<Line>();
            [JsonProperty("Discord invite")] public string DiscordInvite;
            [JsonProperty("Discord QR URL")] public string DiscordQr;
            [JsonProperty("Discord QR invite min")] public string DiscordQrInviteMin = "0.2379 0.3154";
            [JsonProperty("Discord QR invite max")] public string DiscordQrInviteMax = "0.5849 0.4096";
            [JsonProperty("Buttons", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Btn> Buttons = new List<Btn>();
        }

        private class Column
        {
            [JsonProperty("Blocks", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Block> Blocks = new List<Block>();
        }

        private class Block
        {
            [JsonProperty("Heading")] public string Heading;
            [JsonProperty("Lines", ObjectCreationHandling = ObjectCreationHandling.Replace)]
            public List<Line> Lines = new List<Line>();
        }

        private class Line
        {
            [JsonProperty("Text")] public string Text;
            [JsonProperty("Tone (body, accent, warn, muted)")] public string Tone = "body";
        }

        private class Btn
        {
            [JsonProperty("Label")] public string Label = string.Empty;
            [JsonProperty("Command")] public string Command = string.Empty;
        }

        private class Stored
        {
            public Dictionary<string, bool> Seen = new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        private class Snap
        {
            public string ModeValue;
            public string ModeDetail;
            public string ModeColor;
            public string PvpValue;
            public string PvpDetail;
            public string PurgeValue;
            public string PurgeDetail;
            public string Online;
            public string PlayersDetail;
        }

        protected override void LoadDefaultConfig()
        {
            settings = Defaults();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            bool save = false;
            try { settings = Config.ReadObject<Settings>(); }
            catch (Exception ex)
            {
                PrintWarning("NightshadeInfo config could not be read. Using defaults. " + ex.Message);
                settings = null;
            }
            if (settings == null || settings.Pages == null || settings.Pages.Count == 0)
            {
                settings = Defaults();
                save = true;
            }
            Normalize(settings);
            // One-time upgrade: refresh the stock player guide while retaining local branding and settings.
            // Back up config/NightshadeInfo.json before installing; custom pages should be reviewed.
            if (settings.ContentRevision < 7)
            {
                if (settings.ContentRevision < 6) { var fresh = Defaults(); settings.Pages = fresh.Pages; }
                settings.PanelWidth = 800f; settings.PanelHeight = 420f; settings.BorderFile = "Nightshade/NightshadeInfo/Art/border.png"; settings.UseBorder = true;
                settings.ContentRevision = 7;
                save = true;
                PrintWarning("NightshadeInfo layout upgraded to revision 7. Existing revision 6 pages preserved; older stock pages refreshed.");
            }
            if (!SafeImageName(settings.LogoImage)) settings.LogoImage = "logo.png";
            else settings.LogoImage = settings.LogoImage.Trim();
            if (ClearHttpImages()) save = true;
            if (save) SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(settings, true);

        private void Init()
        {
            try { stored = Interface.Oxide.DataFileSystem.ReadObject<Stored>(DataPath) ?? new Stored(); }
            catch { stored = new Stored(); }
            if (stored.Seen == null) stored.Seen = new Dictionary<string, bool>(StringComparer.Ordinal);
            zone = ResolveZone(settings.TimeZoneId, out zoneFallback);
            permission.RegisterPermission(AdminPermission, this);
            IndexCommands();
            foreach (string command in commands.Keys)
                cmd.AddChatCommand(command, this, nameof(CmdChat));
            cmd.AddConsoleCommand(UiCommand, this, nameof(CmdUi));
            cmd.AddConsoleCommand("nightshadeinfo.eventsdebug", this, nameof(CmdEventsDebug));
        }

        private void OnServerInitialized()
        {
            if (zoneFallback)
                PrintWarning("Time zone '" + settings.TimeZoneId + "' was not found. Using an Eastern fallback for the wipe clock.");
            float rate = Mathf.Max(5f, settings.RefreshSeconds);
            clock = timer.Every(rate, Tick);
            timer.Once(1f, QueueImages);
            timer.Once(2f, QueueEventImages);
            timer.Once(2f, QueueSharedBorder);
            timer.Every(30f, QueueSharedBorder);
            timer.Every(30f, QueueEventImages);
        }

        private void OnPluginLoaded(Plugin plugin)
        {
            if (plugin != null && plugin.Name == "ImageLibrary") { imageIds.Clear(); artworkRevision++; logoQueued = false; qrQueued = false; logoGaveUp = false; qrGaveUp = false; imageTries = 0; QueueImages(); sharedBorderQueued = false; themeQueued.Clear(); QueueSharedBorder(); eventImagesQueued.Clear(); timer.Once(1f, QueueEventImages); }
        }

        private void Unload()
        {
            if (clock != null) clock.Destroy();
            foreach (BasePlayer player in BasePlayer.activePlayerList)
            {
                if (player != null) CuiHelper.DestroyUi(player, Root);
            }
            open.Clear();
            SaveData();
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            if (player == null || settings == null || !settings.ShowOnFirstJoin) return;
            string id = player.UserIDString;
            bool seen;
            if (stored.Seen.TryGetValue(id, out seen) && seen) return;
            timer.Once(4f, () =>
            {
                if (player == null || !player.IsConnected) return;
                if (stored.Seen.ContainsKey(id)) return;
                stored.Seen[id] = true;
                SaveData();
                Show(player, 0, 0);
            });
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            open.Remove(player.userID);
        }

        private void CmdChat(BasePlayer player, string command, string[] args)
        {
            if (player == null || string.IsNullOrEmpty(command)) return;
            string key = command.Trim().TrimStart('/').ToLowerInvariant();
            int[] target;
            if (!commands.TryGetValue(key, out target)) target = new[] { 0, 0 };
            View current;
            if (open.TryGetValue(player.userID, out current))
            {
                if (IsToggle(key) || (current.Page == target[0] && current.Tab == target[1]))
                {
                    Close(player);
                    return;
                }
            }
            Show(player, target[0], target[1]);
        }

        private void CmdUi(ConsoleSystem.Arg arg)
        {
            BasePlayer player = arg.Player();
            if (player == null || arg.Args == null || arg.Args.Length == 0) return;
            string action = (string)arg.Args[0];
            if (action == "close") Close(player);
            else if (action == "hold") return;
            else if (action == "page" && arg.Args.Length > 1) Show(player, Parse((string)arg.Args[1]), 0);
            else if (action == "tab" && arg.Args.Length > 2) Show(player, Parse((string)arg.Args[1]), Parse((string)arg.Args[2]));
            else if (action == "run" && arg.Args.Length > 3) RunButton(player, Parse((string)arg.Args[1]), Parse((string)arg.Args[2]), Parse((string)arg.Args[3]));
        }

        private void Show(BasePlayer player, int pageIndex, int tabIndex)
        {
            if (player == null || settings.Pages == null || settings.Pages.Count == 0) return;
            pageIndex = Mathf.Clamp(pageIndex, 0, settings.Pages.Count - 1);
            Page page = settings.Pages[pageIndex];
            if (!CanView(player, page)) { SendReply(player, "You do not have permission to view this page."); return; }
            if (page.Tabs == null || page.Tabs.Count == 0) tabIndex = 0;
            else tabIndex = Mathf.Clamp(tabIndex, 0, page.Tabs.Count - 1);
            bool home = page.Layout == "home";
            open[player.userID] = new View { Page = pageIndex, Tab = tabIndex, Home = home };

            var container = new CuiElementContainer();
            container.Add(new CuiElement
            {
                Name = Root,
                Parent = "Overlay",
                DestroyUi = Root,
                Components =
                {
                    new CuiImageComponent { BlocksRaycast = false, Color = "0 0 0 0" },
                    new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" },
                    new CuiNeedsCursorComponent(),
                    new CuiNeedsKeyboardComponent()
                }
            });

            float width = Mathf.Clamp(settings.PanelWidth, 640f, 1100f);
            float height = Mathf.Clamp(settings.PanelHeight, 340f, 720f);
            Button(container, Root, Root + ".Dim", UiCommand + " close", Hex(settings.DimColor, settings.DimOpacity / 100f), 0f, 0f, 1f, 1f, true);
            string frame = Root + ".Frame";
            Box(container, frame, Root, Hex("#100A18"),
                "0.5 0.5", "0.5 0.5", Px(-width / 2f, -height / 2f), Px(width / 2f, height / 2f), null);
            string window = Root + ".Window";
            Box(container, window, frame, Hex(settings.PanelColor, settings.PanelOpacity / 100f),
                "0 0", "1 1", "16 17", "-16 -18",
                null, true);
            width -= 32f; height -= 35f;
            Box(container, window + ".Accent", window, Hex(settings.Accent), "0 1", "1 1", "0 -3", "0 0", null);

            DrawHeader(container, window, width);
            DrawSidebar(container, window, height, pageIndex, player);
            DrawContent(container, window, width, height, page, pageIndex, tabIndex, player);
            DrawSharedBorder(container, frame);
            CuiHelper.AddUi(player, container);
        }

        private void Close(BasePlayer player)
        {
            if (player == null) return;
            open.Remove(player.userID);
            CuiHelper.DestroyUi(player, Root);
        }

        private void DrawHeader(CuiElementContainer container, string window, float width)
        {
            const float header = 42f;
            Box(container, window + ".Header", window, Hex("#120E16", 0.72f), "0 1", "1 1", "0 -" + F(header), "0 0", null);
            Theme(container, window + ".HeaderArt", window + ".Header", "header");
            Box(container, window + ".HeaderLine", window + ".Header", Hex(settings.Accent, 0.35f), "0 0", "1 0", "0 0", "0 1", null);
            string logo = LogoPng();
            if (!string.IsNullOrEmpty(logo))
            {
                container.Add(new CuiElement
                {
                    Name = window + ".Logo",
                    Parent = window + ".Header",
                    Components =
                    {
                        new CuiRawImageComponent
                        { BlocksRaycast = false,
                            Png = logo,
                            Color = "1 1 1 1",
                            Sprite = "assets/content/textures/generic/fulltransparent.tga"
                        },
                        new CuiRectTransformComponent { AnchorMin = "0 0.5", AnchorMax = "0 0.5", OffsetMin = "27 -15", OffsetMax = "57 15" }
                    }
                });
            }
            string serverName = string.IsNullOrEmpty(settings.ServerName) ? "Nightshade" : settings.ServerName;
            float nameX = 63f;
            float nameW = Mathf.Clamp(serverName.Length * 12.2f, 96f, 260f);
            Label(container, window + ".Name", window + ".Header", serverName, Hex("#F4F1EA"), 18, TextAnchor.MiddleLeft, true,
                "0 0.5", "0 0.5", F(nameX) + " -16", F(nameX + nameW) + " 16");
            string tag = settings.ServerTag ?? string.Empty;
            if (tag.Length > 0)
            {
                float tagW = Mathf.Clamp(tag.Length * 7.2f + 18f, 72f, 120f);
                float tagX = nameX + nameW + 8f;
                Box(container, window + ".Tag", window + ".Header", Hex(settings.Accent, 0.22f), "0 0.5", "0 0.5",
                    F(tagX) + " -11", F(tagX + tagW) + " 11", null);
                Box(container, window + ".TagEdge", window + ".Tag", Hex(settings.Accent, 0.55f), "0 0", "1 1", "0 0", "0 0", null);
                Box(container, window + ".TagFill", window + ".Tag", Hex("#1A1224", 0.92f), "0 0", "1 1", "1 1", "-1 -1", null);
                Label(container, window + ".TagText", window + ".TagFill", tag, Hex(settings.Accent), 11, TextAnchor.MiddleCenter, true,
                    "0 0", "1 1", "0 0", "0 0");
            }
            Button(container, window + ".Header", window + ".Close", UiCommand + " close", Hex("#2A2033", 0.95f), width - 45f, 8f, 24f, 24f, false);
            Label(container, window + ".CloseX", window + ".Close", "\u2715", Hex("#F4F1EA"), 16, TextAnchor.MiddleCenter, true, "0 0", "1 1", "0 0", "0 0");
        }

        private void DrawSidebar(CuiElementContainer container, string window, float height, int selected, BasePlayer player)
        {
            const float side = 118f;
            const float header = 42f;
            Box(container, window + ".Side", window, Hex("#08070B", 0.62f), "0 0", "0 1", "0 0", F(side) + " -" + F(header), null);
            Box(container, window + ".SideLine", window + ".Side", Hex("#FFFFFF", 0.06f), "1 0", "1 1", "-1 0", "0 0", null);
            float y = 8f;
            float navHeight = Mathf.Min(32f, (height - header - 16f) / Math.Max(1, settings.Pages.Count) - 3f);
            for (int i = 0; i < settings.Pages.Count; i++)
            {
                Page page = settings.Pages[i];
                if (!CanView(player, page)) continue;
                bool on = i == selected;
                string color = on ? Hex(settings.Accent, 0.46f) : Hex("#FFFFFF", 0.035f);
                Button(container, window + ".Side", window + ".Nav." + i, UiCommand + " page " + i, color, 10f, y, side - 20f, navHeight, false);
                Theme(container, window + ".NavArt." + i, window + ".Nav." + i, on ? "nav_selected" : "nav");
                Theme(container, window + ".NavIcon." + i, window + ".Nav." + i, "icon_" + page.Id, "0 0.5", "0 0.5", "6 -8", "22 8");
                if (on) Box(container, window + ".NavBar." + i, window + ".Nav." + i, Hex(settings.Accent), "0 0", "0 1", "0 5", "4 -5", null);
                Label(container, window + ".NavText." + i, window + ".Nav." + i, page.Title ?? page.Id, on ? Hex("#F4F1EA") : Hex(settings.MutedColor),
                    page.Id == "active" ? 10 : 11, TextAnchor.MiddleLeft, true, "0 0", "1 1", "25 0", "-3 0");
                y += navHeight + 3f;
                
            }
        }

        private void DrawContent(CuiElementContainer container, string window, float width, float height, Page page, int pageIndex, int tabIndex, BasePlayer player)
        {
            const float side = 118f;
            const float header = 42f;
            float contentW = width - side;
            float contentH = height - header;
            string content = window + ".Content";
            Box(container, content, window, "0 0 0 0", "0 0", "1 1", F(side) + " 0", "0 -" + F(header), null);

            Tab tab = page.Tabs != null && page.Tabs.Count > 0 ? page.Tabs[tabIndex] : null;
            float top = 0f;
            bool multi = page.Layout != "home" && page.Tabs != null && page.Tabs.Count > 1;
            if (page.Layout != "home")
            {
                string title = page.Title ?? page.Id ?? string.Empty;
                Label(container, content + ".Title", content, title.ToUpperInvariant(), Hex("#F4F1EA"), 15, TextAnchor.MiddleLeft, true,
                    "0 1", "1 1", "16 -30", "-16 -6");
                Box(container, content + ".TitleLine", content, Hex(settings.Accent, 0.8f), "0 1", "0 1", "16 -33", "58 -31", null);
                top = multi ? 72f : 38f;
            }
            if (multi)
            {
                float x = 16f;
                for (int i = 0; i < page.Tabs.Count; i++)
                {
                    string title = page.Tabs[i].Title ?? ("Page " + (i + 1));
                    float w = (contentW - 32f - 6f * (page.Tabs.Count - 1)) / page.Tabs.Count;
                    bool on = i == tabIndex;
                    Button(container, content, content + ".Tab." + i, UiCommand + " tab " + pageIndex + " " + i,
                        on ? Hex(settings.Accent, 0.5f) : Hex("#FFFFFF", 0.05f), x, 38f, w, 26f, false);
                    Theme(container, content + ".TabArt." + i, content + ".Tab." + i, on ? "nav_selected" : "tab");
                    if (on) Box(container, content + ".TabBar." + i, content + ".Tab." + i, Hex(settings.Accent), "0 0", "1 0", "8 0", "-8 2", null);
                    Label(container, content + ".TabText." + i, content + ".Tab." + i, title, on ? Hex("#F4F1EA") : Hex(settings.MutedColor),
                        12, TextAnchor.MiddleCenter, true, "0 0", "1 1", "0 0", "0 0");
                    x += w + 6f;
                }
            }

            bool discord = page.Layout == "discord";
            float gutter = discord ? 230f : 0f;
            float viewH = Mathf.Max(1f, contentH - top - 14f);
            float innerW = contentW - 28f - gutter - (page.Layout == "home" ? 10f : 0f);
            var body = new CuiElementContainer();
            float y = 8f;
            string scroll = content + ".Scroll";
            if (page.Layout == "home") DrawHome(body, scroll, tab, player, innerW, ref y);
            else if (page.Layout == "active") DrawActive(body, scroll, player, innerW, ref y);
            else if (page.Id == "commands" || page.Id == "admin") DrawCommandGuide(body, scroll, player, page.Id == "admin", tab == null ? "" : tab.Title, innerW, ref y);
            else if (discord) DrawDiscordText(body, scroll, tab, innerW, ref y);
            else DrawSections(body, scroll, tab, pageIndex, tabIndex, innerW, ref y);
            y += 16f;

            container.Add(new CuiElement
            {
                Name = scroll,
                Parent = content,
                Components =
                {
                    new CuiImageComponent { BlocksRaycast = true, Color = "0 0 0 0.001" },
                    new CuiScrollViewComponent
                    {
                        Vertical = true,
                        Horizontal = false,
                        VerticalNormalizedPosition = 1f,
                        MovementType = ScrollRect.MovementType.Clamped,
                        Elasticity = 0.1f,
                        Inertia = true,
                        DecelerationRate = 0.25f,
                        ScrollSensitivity = 28f,
                        ContentTransform = new CuiRectTransform
                        {
                            AnchorMin = "0 1",
                            AnchorMax = "1 1",
                            OffsetMin = "0 -" + F(Mathf.Max(y, viewH)),
                            OffsetMax = "0 0"
                        },
                        VerticalScrollbar = new CuiScrollbar
                        {
                            Size = 8f,
                            AutoHide = y <= viewH,
                            HandleColor = Hex(settings.Accent, 0.85f),
                            TrackColor = "1 1 1 0.06",
                            HighlightColor = Hex(settings.Accent),
                            PressedColor = Hex(settings.Accent)
                        }
                    },
                    new CuiRectTransformComponent
                    {
                        AnchorMin = "0 0",
                        AnchorMax = "1 1",
                        OffsetMin = "14 " + F(10f),
                        OffsetMax = (discord ? "-230" : "-10") + " -" + F(top + 4f)
                    }
                }
            });
            foreach (CuiElement element in body) container.Add(element);
            if (discord) DrawQrCard(container, content, tab, top);
        }

        private void DrawHome(CuiElementContainer c, string parent, Tab tab, BasePlayer player, float width, ref float y)
        {
            if (tab == null) tab = new Tab();
            if (tab.ShowStatus) DrawStatus(c, parent, player, width, ref y);
            float gap = 6f, w = (width - gap * 2f) / 3f;
            HomeTile(c,parent,"Welcome","welcome",0,y,w,92f,"WELCOME", "Solo / Duo (max 2)\nPvE weekdays / PvP weekends\nMonuments and events: PvP\nWipe: " + (settings.Wipe.Label ?? "See server schedule"));
            HomeTile(c,parent,"Quick","quick",w+gap,y,w,92f,"QUICK COMMANDS", "/shop     /st\n/active    /events\n/vip        /discord\n/commands");
            HomeTile(c,parent,"Start","start",2*(w+gap),y,w,92f,"WHERE TO START", "/rules - gameplay rules\n/commands - your commands\n/systems - server mechanics");
            y += 98f;
            string panel = parent + ".Preview";
            float size = PreviewSize(width), h = PreviewTop + size + PreviewBadgeGap + PreviewBadgeHeight + 12f;
            Box(c,panel,parent,Hex("#17101F"),"0 1","0 1",Px(0,-(y+h)),Px(width,-y),null);
            Theme(c,panel+".Art",panel,"section");
            Label(c,panel+".Title",panel,"LIVE EVENT PREVIEW",Hex("#F4E6C8"),13,TextAnchor.MiddleLeft,true,"0 1","1 1","10 -22","-98 -4");
            Box(c,panel+".TitleLine",panel,Hex(settings.Accent,0.65f),"0 1","1 1","10 -25","-10 -24",null);
            Box(c,panel+".TitleGlow",panel,Hex("#A4DB37",0.9f),"0 1","0 1","10 -25","48 -24",null);
            int activePage = settings.Pages.FindIndex(p => p != null && p.Id == "active");
            if (activePage >= 0) {
                Button(c,panel,panel+".Open",UiCommand+" page "+activePage,Hex("#442253"),width-92,5,80,17,false);
                Theme(c,panel+".OpenArt",panel+".Open","tab");
                Label(c,panel+".OpenText",panel+".Open","VIEW ALL",Hex("#F4F1EA"),10,TextAnchor.MiddleCenter,true,"0 0","1 1","0 0","0 0");
            }
            var counts = EventSnapshot(player);
            string[] keys = { "PatrolHeli", "ArmoredTrain", "Cargo", "Bradley" };
            for (int i=0;i<keys.Length;i++) DrawPreviewCard(c,panel,keys[i],counts[keys[i]],PreviewX(width,size,i),PreviewTop,size);
            View view; if (open.TryGetValue(player.userID,out view)) { view.EventSignature = PreviewSignature(counts); view.PreviewCounts = counts; view.PreviewArtRevision = artworkRevision; view.PreviewWidth = width; }
            y += h+10;
            // Preserve configurable detailed Home content below the compact dashboard.
            if (tab.About != null) foreach (Block block in tab.About) DrawBlock(c,parent,block,0,width,ref y);
        }
        private void HomeTile(CuiElementContainer c,string parent,string id,string art,float x,float y,float w,float h,string heading,string text)
        {
            string name=parent+".Tile."+id;
            Box(c,name,parent,Hex("#1A1224"),"0 1","0 1",Px(x,-(y+h)),Px(x+w,-y),null);
            Theme(c,name+".Art",name,art);
            Label(c,name+".Title",name,heading,Hex("#F4E6C8"),12,TextAnchor.MiddleLeft,true,"0 1","1 1","9 -23","-7 -4");
            Box(c,name+".Line",name,Hex("#A4DB37",.8f),"0 1","1 1","9 -25","-10 -24",null);
            Label(c,name+".Text",name,text,Hex(settings.TextColor),11,TextAnchor.UpperLeft,false,"0 0","1 1","9 6","-7 -30");
        }
        private const float PreviewTop = 31f;
        private const float PreviewBadgeGap = 4f;
        private const float PreviewBadgeHeight = 16f;
        private static float PreviewSize(float width) => Mathf.Min(94f, (width - 24f) / 4f - 8f);
        private static float PreviewX(float width, float size, int index)
        {
            float step = (width - 24f) / 4f;
            return 12f + index * step + (step - size) / 2f;
        }
        private void DrawPreviewCard(CuiElementContainer c,string parent,string key,int n,float x,float y,float size)
        {
            string name=parent+".Preview."+key;
            float total = size + PreviewBadgeGap + PreviewBadgeHeight;
            Box(c,name,parent,"0 0 0 0","0 1","0 1",Px(x,-(y+total)),Px(x+size,-y),null);
            string png=n>0?StoredPng("NightshadeInfo.Event.v21."+key,eventImagesQueued.Contains(key),false):ThemePng("idle_"+key);
            bool dimFallback = n <= 0 && string.IsNullOrEmpty(png);
            if (string.IsNullOrEmpty(png)) png=StoredPng("NightshadeInfo.Event.v21."+key,eventImagesQueued.Contains(key),false);
            string artBottom = Px(0,PreviewBadgeGap+PreviewBadgeHeight);
            if (!string.IsNullOrEmpty(png)) c.Add(new CuiElement {Name=name+".Art",Parent=name,Components={new CuiRawImageComponent{ BlocksRaycast = false,Png=png,Color=dimFallback?"0.6 0.6 0.6 1":"1 1 1 1"},new CuiRectTransformComponent{AnchorMin="0 0",AnchorMax="1 1",OffsetMin=artBottom,OffsetMax="0 0"}}});
            else Label(c,name+".Fallback",name,EventNames[Array.IndexOf(EventKeys,key)],Hex(settings.TextColor),11,TextAnchor.MiddleCenter,true,"0 0","1 1",artBottom,"0 0");
            string badge=name+".Badge";
            Box(c,badge,name,Hex(n>0?"#9CDD22":n<0?settings.WarnColor:"#665575"),"0 0","1 0","5 0",Px(-5,PreviewBadgeHeight),null);
            Box(c,badge+".Fill",badge,Hex(n>0?"#263B0B":"#281F33"),"0 0","1 1","1 1","-1 -1",null);
            Label(c,name+".State",badge+".Fill",n>0?"ACTIVE":n<0?"UNKNOWN":"INACTIVE",Hex(n>0?"#B6F53C":n<0?settings.WarnColor:settings.MutedColor),10,TextAnchor.MiddleCenter,true,"0 0","1 1","0 0","0 0");
        }

        private void DrawSections(CuiElementContainer container, string parent, Tab tab, int pageIndex, int tabIndex, float width, ref float y)
        {
            if (tab == null) return;
            int columns = tab.Columns == null ? 0 : tab.Columns.Count;
            if (columns <= 0)
            {
                y += 8f;
                return;
            }
            if (columns == 1)
            {
                foreach (Block block in tab.Columns[0].Blocks) DrawBlock(container, parent, block, 0f, width, ref y);
            }
            else
            {
                float gap = 16f;
                float colW = (width - gap * (columns - 1)) / columns;
                float bottom = y;
                for (int i = 0; i < columns; i++)
                {
                    float colY = y;
                    float x = i * (colW + gap);
                    if (tab.Columns[i].Blocks != null)
                    {
                        foreach (Block block in tab.Columns[i].Blocks) DrawBlock(container, parent, block, x, colW, ref colY);
                    }
                    if (colY > bottom) bottom = colY;
                }
                y = bottom;
            }
            if (tab.Buttons != null)
            {
                float x = 0f;
                y += 8f;
                for (int i = 0; i < tab.Buttons.Count; i++)
                {
                    Btn button = tab.Buttons[i];
                    if (button == null || string.IsNullOrEmpty(button.Label)) continue;
                    float w = Mathf.Clamp(button.Label.Length * 7.6f + 28f, 110f, 280f);
                    Button(container, parent, parent + ".Btn." + pageIndex + "." + tabIndex + "." + i,
                        UiCommand + " run " + pageIndex + " " + tabIndex + " " + i, Hex(settings.Accent, 0.85f), x, y, w, 30f, false);
                    Label(container, parent + ".BtnText." + i, parent + ".Btn." + pageIndex + "." + tabIndex + "." + i, button.Label,
                        Hex("#1A1022"), 12, TextAnchor.MiddleCenter, true, "0 0", "1 1", "0 0", "0 0");
                    x += w + 8f;
                }
                y += 38f;
            }
        }

        private void DrawDiscordText(CuiElementContainer container, string parent, Tab tab, float width, ref float y)
        {
            if (tab == null) tab = new Tab();
            if (!string.IsNullOrEmpty(tab.DiscordTitle))
                DrawHeading(container, parent, tab.DiscordTitle, 0f, width, ref y);
            if (tab.DiscordLines != null)
            {
                var block = new Block { Lines = tab.DiscordLines };
                DrawBlock(container, parent, block, 0f, width, ref y);
            }
        }

        private void DrawQrCard(CuiElementContainer container, string parent, Tab tab, float top)
        {
            float w = 205f;
            float h = 235f;
            float y = top + 8f;
            string card = parent + ".Qr";
            Box(container, card + ".Edge", parent, Hex(settings.Accent, 0.4f), "1 1", "1 1", Px(-(w + 16f), -(y + h)), Px(-12f, -y), null);
            Box(container, card, card + ".Edge", Hex("#16131C", 0.98f), "0 0", "1 1", "1 1", "-1 -1", null);
            string qr = tab == null || string.IsNullOrEmpty(tab.DiscordInvite) || tab.DiscordInvite == "discord.gg/dFmeweQmsy" ? QrPng() : null;
            if (!string.IsNullOrEmpty(qr))
            {
                container.Add(new CuiElement
                {
                    Name = card + ".Img",
                    Parent = card,
                    Components =
                    {
                        new CuiRawImageComponent
                        { BlocksRaycast = false,
                            Png = qr,
                            Color = "1 1 1 1",
                            Sprite = "assets/content/textures/generic/fulltransparent.tga"
                        },
                        new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1", OffsetMin = "9 40", OffsetMax = "-9 -8" }
                    }
                });
            }
            else
            {
                Box(container, card + ".Img", card, "0 0 0 0", "0 0", "1 1", "6 6", "-6 -6", null);
            }
            string invite = tab != null && !string.IsNullOrEmpty(tab.DiscordInvite) ? tab.DiscordInvite : "discord.gg/dFmeweQmsy";
            string inviteMin = tab != null && !string.IsNullOrEmpty(tab.DiscordQrInviteMin) ? tab.DiscordQrInviteMin : "0.2379 0.3154";
            string inviteMax = tab != null && !string.IsNullOrEmpty(tab.DiscordQrInviteMax) ? tab.DiscordQrInviteMax : "0.5849 0.4096";
            container.Add(new CuiElement
            {
                Name = card + ".Invite",
                Parent = card,
                Components =
                {
                    new CuiInputFieldComponent
                    {
                        Text = invite,
                        FontSize = 10,
                        Font = "robotocondensed-bold.ttf",
                        Align = TextAnchor.MiddleCenter,
                        Color = Hex("#F4F1EA"),
                        CharsLimit = 64,
                        ReadOnly = true,
                        NeedsKeyboard = true
                    },
                    new CuiRectTransformComponent
                    {
                        AnchorMin = "0 0",
                        AnchorMax = "1 0",
                        OffsetMin = "6 5",
                        OffsetMax = "-6 32"
                    }
                }
            });
        }

        private void DrawStatus(CuiElementContainer container, string parent, BasePlayer player, float width, ref float y)
        {
            Snap snap = ReadStatus(player);
            View view; if (open.TryGetValue(player.userID, out view)) view.LastStatus = snap;
            float gap = 6f;
            float cardW = (width - gap * 3f) / 4f;
            float cardH = 58f;
            DrawCard(container, parent, "Mode", 0f, y, cardW, cardH, snap.ModeColor, "MODE", snap.ModeValue, snap.ModeDetail, snap.ModeColor);
            DrawCard(container, parent, "Pvp", cardW + gap, y, cardW, cardH, settings.PvpColor, "PVP WEEKEND", snap.PvpValue, snap.PvpDetail, "#F4F1EA");
            DrawCard(container, parent, "Purge", (cardW + gap) * 2f, y, cardW, cardH, settings.Purge.Color, "PURGE", snap.PurgeValue, snap.PurgeDetail, "#F4F1EA");
            DrawCard(container, parent, "Pop", (cardW + gap) * 3f, y, cardW, cardH, settings.Accent, "PLAYERS / RP", snap.Online, snap.PlayersDetail, "#F4F1EA");
            y += cardH + 7f;
        }

        private void DrawCard(CuiElementContainer container, string parent, string key, float x, float y, float w, float h, string bar, string title, string value, string detail, string valueColor)
        {
            string name = "NightshadeInfo.St." + key;
            Box(container, name + ".Edge", parent, Hex("#FFFFFF", 0.08f), "0 1", "0 1", Px(x, -(y + h)), Px(x + w, -y), null);
            Box(container, name, name + ".Edge", Hex("#16131C", 0.98f), "0 0", "1 1", "1 1", "-1 -1", null);
            Theme(container, name + ".Art", name, "card");
            Box(container, name + ".Bar", name, Hex(bar), "0 0", "0 1", "3 8", "5 -8", null);
            Theme(container,name+".StatusIcon",name,"status_"+key,"0 1","0 1","9 -16","22 -3");
            Label(container, name + ".K", name, title ?? string.Empty, Hex(settings.MutedColor), 9, TextAnchor.UpperLeft, true, "0 1", "1 1", "25 -16", "-5 -4");
            Label(container, name + ".V", name, value ?? string.Empty, Hex(valueColor), 12, TextAnchor.UpperLeft, true, "0 1", "1 1", "10 -32", "-5 -17");
            Label(container, name + ".D", name, detail ?? string.Empty, Hex(settings.TextColor), 10, TextAnchor.UpperLeft, false, "0 1", "1 1", "10 -55", "-5 -33");
        }

        private void DrawHeading(CuiElementContainer container, string parent, string text, float x, float width, ref float y)
        {
            Label(container, parent + ".H." + F(x) + "." + F(y), parent, text, Hex(settings.Accent), 16, TextAnchor.MiddleLeft, true,
                "0 1", "0 1", Px(x, -(y + 24f)), Px(x + width, -y));
            y += 32f;
        }

        private void DrawBlock(CuiElementContainer container, string parent, Block block, float x, float width, ref float y)
        {
            if (block == null) return;
            if (!string.IsNullOrEmpty(block.Heading))
            {
                Theme(container, parent + ".BlockArt." + F(x) + "." + F(y), parent, "tab", "0 1", "0 1", Px(x,-(y+24)), Px(x+width,-y));
                Label(container, parent + ".B." + F(x) + "." + F(y), parent, block.Heading, Hex(settings.Accent), 13, TextAnchor.UpperLeft, true,
                    "0 1", "0 1", Px(x+8, -(y + 20f)), Px(x + width-8, -(y+3f)));
                Box(container, parent + ".U." + F(x) + "." + F(y), parent, Hex(settings.Accent, 0.85f), "0 1", "0 1",
                    Px(x, -(y + 22f)), Px(x + Mathf.Min(48f, width), -(y + 20f)), null);
                y += 30f;
            }
            if (block.Lines == null) return;
            foreach (Line line in block.Lines)
            {
                if (line == null || string.IsNullOrEmpty(line.Text))
                {
                    y += 10f;
                    continue;
                }
                int rows = Rows(Visible(line.Text), width-12f, 13);
                float h = rows * 18f;
                Label(container, parent + ".L." + F(x) + "." + F(y), parent, line.Text, Tone(line), 13, TextAnchor.UpperLeft, false,
                    "0 1", "0 1", Px(x, -(y + h)), Px(x + width, -y));
                y += h + 8f;
            }
            y += 14f;
        }

        private void Tick()
        {
            if (open.Count == 0) return;
            var ids = new List<ulong>(open.Keys);
            foreach (ulong id in ids)
            {
                View view;
                if (!open.TryGetValue(id, out view)) continue;
                BasePlayer player = BasePlayer.FindByID(id);
                if (player == null || !player.IsConnected)
                {
                    open.Remove(id);
                    continue;
                }
                Page page = settings.Pages[view.Page];
                if (!CanView(player, page)) { Close(player); continue; }
                if (view.Home) { RefreshHomePreview(player, view); if (page.Tabs != null && page.Tabs.Count > view.Tab && page.Tabs[view.Tab].ShowStatus) PushStatus(player); }
                else if (page.Layout == "active" && view.EventSignature != EventSignature(EventSnapshot(player))) Show(player, view.Page, view.Tab);
            }
        }

        private void RefreshHomePreview(BasePlayer player, View view)
        {
            var counts = EventSnapshot(player);
            string signature = PreviewSignature(counts);
            if (view.EventSignature == signature) return;
            float width = view.PreviewWidth;
            if (width <= 0f) return;
            float size = PreviewSize(width);
            string panel = Root + ".Window.Content.Scroll.Preview";
            string[] keys = { "PatrolHeli", "ArmoredTrain", "Cargo", "Bradley" };
            var c = new CuiElementContainer();
            for (int i = 0; i < keys.Length; i++)
            {
                int previous;
                if (view.PreviewArtRevision == artworkRevision && view.PreviewCounts != null && view.PreviewCounts.TryGetValue(keys[i], out previous) && previous == counts[keys[i]]) continue;
                CuiHelper.DestroyUi(player, panel + ".Preview." + keys[i]);
                DrawPreviewCard(c, panel, keys[i], counts[keys[i]], PreviewX(width,size,i), PreviewTop, size);
            }
            if (c.Count > 0) CuiHelper.AddUi(player, c);
            view.EventSignature = PreviewSignature(counts);
            view.PreviewCounts = counts;
            view.PreviewArtRevision = artworkRevision;
        }

        private void PushStatus(BasePlayer player)
        {
            Snap snap = ReadStatus(player);
            View view; if (!open.TryGetValue(player.userID, out view)) return;
            Snap previous = view.LastStatus;
            var container = new CuiElementContainer();
            if (previous == null || previous.ModeValue != snap.ModeValue || previous.ModeColor != snap.ModeColor) UpdateText(container, "NightshadeInfo.St.Mode.V", snap.ModeValue, Hex(snap.ModeColor), 12, true, TextAnchor.UpperLeft);
            if (previous == null || previous.ModeDetail != snap.ModeDetail) UpdateText(container, "NightshadeInfo.St.Mode.D", snap.ModeDetail, Hex(settings.TextColor), 10, false, TextAnchor.UpperLeft);
            if (previous == null || previous.ModeColor != snap.ModeColor) UpdateImage(container, "NightshadeInfo.St.Mode.Bar", Hex(snap.ModeColor));
            if (previous == null || previous.PvpValue != snap.PvpValue) UpdateText(container, "NightshadeInfo.St.Pvp.V", snap.PvpValue, Hex("#F4F1EA"), 12, true, TextAnchor.UpperLeft);
            if (previous == null || previous.PvpDetail != snap.PvpDetail) UpdateText(container, "NightshadeInfo.St.Pvp.D", snap.PvpDetail, Hex(settings.TextColor), 10, false, TextAnchor.UpperLeft);
            if (previous == null || previous.PurgeValue != snap.PurgeValue) UpdateText(container, "NightshadeInfo.St.Purge.V", snap.PurgeValue, Hex("#F4F1EA"), 12, true, TextAnchor.UpperLeft);
            if (previous == null || previous.PurgeDetail != snap.PurgeDetail) UpdateText(container, "NightshadeInfo.St.Purge.D", snap.PurgeDetail, Hex(settings.TextColor), 10, false, TextAnchor.UpperLeft);
            if (previous == null || previous.Online != snap.Online) UpdateText(container, "NightshadeInfo.St.Pop.V", snap.Online, Hex("#F4F1EA"), 12, true, TextAnchor.UpperLeft);
            if (previous == null || previous.PlayersDetail != snap.PlayersDetail) UpdateText(container, "NightshadeInfo.St.Pop.D", snap.PlayersDetail, Hex(settings.TextColor), 10, false, TextAnchor.UpperLeft);
            view.LastStatus = snap;
            if (container.Count > 0) CuiHelper.AddUi(player, container);
        }

        private Snap ReadStatus(BasePlayer player)
        {
            var snap = new Snap();
            Labels labels = settings.Labels ?? new Labels();
            bool weekend = false;
            double weekendSeconds = 0d;
            string weekendSource = ReadWeekend(out weekend, out weekendSeconds);

            bool manual = false;
            double manualEnd = 0d;
            string manualSource = ReadManualPurge(out manual, out manualEnd);
            bool rulesetPurge = RulesetIsPurge();

            DateTime now = DateTime.UtcNow;
            DateTime purgeStart;
            DateTime wipe;
            PurgeWindow(out purgeStart, out wipe);
            bool scheduled = now >= purgeStart && now < wipe;
            bool purge = manual || rulesetPurge || scheduled;
            string purgeColor = settings.Purge != null && !string.IsNullOrEmpty(settings.Purge.Color) ? settings.Purge.Color : "#FF8C1A";
            if (purge)
            {
                snap.ModeValue = labels.PurgeName;
                snap.ModeColor = purgeColor;
                snap.ModeDetail = "Until the wipe";
            }
            else if (weekend)
            {
                snap.ModeValue = labels.PvpName;
                snap.ModeColor = settings.PvpColor;
                snap.ModeDetail = "Weekend window";
            }
            else
            {
                snap.ModeValue = labels.PveName;
                snap.ModeColor = settings.PveColor;
                snap.ModeDetail = "Outside weekend / purge";
            }

            snap.PvpDetail = "Fri 8 PM - Mon 3 AM ET";
            // A negative countdown is the full-server force with no scheduled end.
            if (weekend && weekendSeconds < 0d) snap.PvpValue = "On";
            else snap.PvpValue = (weekend ? "Ends in " : "Starts in ") + FormatDur(weekendSeconds);
            double purgeSeconds;
            if (purge)
            {
                DateTime end = wipe;
                if (manual)
                {
                    DateTime manualAt;
                    if (TryUnix(manualEnd, out manualAt) && manualAt > now && (!scheduled || manualAt > wipe))
                        end = manualAt;
                }
                purgeSeconds = (end - now).TotalSeconds;
            }
            else purgeSeconds = (purgeStart - now).TotalSeconds;
            snap.PurgeValue = (purge ? "Ends in " : "Starts in ") + FormatDur(purgeSeconds);

            string wipeLabel = settings.Wipe == null || string.IsNullOrEmpty(settings.Wipe.Label) ? "First Thursday \u00B7 2:00 PM Eastern" : settings.Wipe.Label;
            snap.PurgeDetail = "Wipe: " + TimeZoneInfo.ConvertTimeFromUtc(wipe, zone).ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture) + " ET";
            int online = 0;
            foreach (BasePlayer other in BasePlayer.activePlayerList)
            {
                if (other == null) continue;
                if (!settings.CountAdmins && other.IsAdmin) continue;
                online++;
            }
            int sleepers = BasePlayer.sleepingPlayerList == null ? 0 : BasePlayer.sleepingPlayerList.Count;
            string onlineText = labels.Online.Replace("{online}", online.ToString(CultureInfo.InvariantCulture));
            string sleeperText = labels.Sleepers.Replace("{sleepers}", sleepers.ToString(CultureInfo.InvariantCulture));
            string points = labels.RewardPoints.Replace("{amount}", RewardPoints(player));
            snap.Online = onlineText;
            snap.PlayersDetail = sleeperText + "\n" + points;
            if (!statusLogged)
            {
                statusLogged = true;
                string purgeSource = scheduled ? "built-in schedule" : "built-in schedule (not in window)";
                if (manual) purgeSource = manualSource + (scheduled ? " + built-in schedule" : "");
                else if (rulesetPurge) purgeSource = "TruePVE ruleset purge" + (scheduled ? " + built-in schedule" : "");
                Puts("NightshadeInfo status: PvP from " + weekendSource + (weekend && weekendSeconds < 0d ? " (full force, no scheduled end)" : "") + ". Purge from " + purgeSource + ". Mode " + snap.ModeValue + ".");
            }
            return snap;
        }

        private string ReadWeekend(out bool active, out double seconds)
        {
            object flag;
            object left;
            if (TryPair(WeekendPlugin(), "API_IsPvPActive", "API_SecondsUntilPvPChange", out flag, out left) && flag is bool)
            {
                active = (bool)flag;
                seconds = left != null ? ToDouble(left) : LocalSeconds(active);
                return "NightshadePVPWeekend.Call";
            }
            if (TryHookPair("API_IsPvPActive", "API_SecondsUntilPvPChange", out flag, out left) && flag is bool)
            {
                active = (bool)flag;
                seconds = left != null ? ToDouble(left) : LocalSeconds(active);
                return "Interface.CallHook";
            }
            LocalWeekend(out active, out seconds);
            return "built-in Eastern schedule";
        }

        private string ReadManualPurge(out bool active, out double endUnix)
        {
            active = false;
            endUnix = 0d;
            object flag;
            object stamp;
            if (NightshadePurgeStatusLoaded() && TryPair(PurgeStatus, "API_IsPurgeActive", "API_GetPurgeEndTimestamp", out flag, out stamp) && flag is bool)
            {
                active = (bool)flag;
                if (stamp != null) endUnix = ToDouble(stamp);
                return "NightshadePurgeStatus.Call";
            }
            if (TryHookPair("API_IsPurgeActive", "API_GetPurgeEndTimestamp", out flag, out stamp) && flag is bool)
            {
                active = (bool)flag;
                if (stamp != null) endUnix = ToDouble(stamp);
                return "Interface.CallHook";
            }
            return "none";
        }

        private bool NightshadePurgeStatusLoaded()
        {
            return PurgeStatus != null && PurgeStatus.IsLoaded;
        }

        private static bool TryPair(Plugin plugin, string flagName, string valueName, out object flag, out object value)
        {
            flag = null;
            value = null;
            if (plugin == null || !plugin.IsLoaded) return false;
            try
            {
                flag = plugin.Call(flagName);
                value = plugin.Call(valueName);
                return flag != null || value != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryHookPair(string flagName, string valueName, out object flag, out object value)
        {
            flag = null;
            value = null;
            try
            {
                flag = Interface.CallHook(flagName);
                value = Interface.CallHook(valueName);
                return flag != null || value != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool RulesetIsPurge()
        {
            if (UnityEngine.Time.realtimeSinceStartup - rulesetChecked < 5f) return rulesetCache == "purge";
            rulesetChecked = UnityEngine.Time.realtimeSinceStartup;
            rulesetCache = string.Empty;
            try
            {
                string path = Path.Combine(Interface.Oxide.ConfigDirectory, "TruePVE.json");
                if (!File.Exists(path)) return false;
                JObject obj = JObject.Parse(File.ReadAllText(path));
                JToken token = obj["Default RuleSet"];
                rulesetCache = token == null ? string.Empty : token.ToString().Trim();
            }
            catch (Exception)
            {
                rulesetCache = string.Empty;
            }
            return string.Equals(rulesetCache, "purge", StringComparison.OrdinalIgnoreCase);
        }

        private double LocalSeconds(bool active)
        {
            bool localActive;
            double seconds;
            LocalWeekend(out localActive, out seconds);
            return seconds;
        }

        private void LocalWeekend(out bool active, out double seconds)
        {
            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
            int daysSinceFriday = ((int)local.DayOfWeek - (int)DayOfWeek.Friday + 7) % 7;
            DateTime start = local.Date.AddDays(-daysSinceFriday).AddHours(20);
            DateTime end = start.AddDays(2).AddHours(7);
            if (local < start)
            {
                active = false;
                seconds = (start - local).TotalSeconds;
                return;
            }
            if (local < end)
            {
                active = true;
                seconds = (end - local).TotalSeconds;
                return;
            }
            active = false;
            seconds = (start.AddDays(7) - local).TotalSeconds;
        }

        private static bool TryUnix(double seconds, out DateTime utc)
        {
            utc = DateTime.UtcNow;
            if (seconds < 1000000000d || seconds > 20000000000d) return false;
            try
            {
                utc = DateTimeOffset.FromUnixTimeSeconds((long)seconds).UtcDateTime;
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        private void PurgeWindow(out DateTime startUtc, out DateTime wipeUtc)
        {
            wipeUtc = NextWipeUtc();
            PurgeCfg purge = settings.Purge ?? new PurgeCfg();
            DateTime wipeLocal = TimeZoneInfo.ConvertTimeFromUtc(wipeUtc, zone);
            int days = purge.DaysBeforeWipe < 0 ? 0 : purge.DaysBeforeWipe;
            int hour = Mathf.Clamp(purge.StartHour, 0, 23);
            int minute = Mathf.Clamp(purge.StartMinute, 0, 59);
            DateTime startLocal = wipeLocal.Date.AddDays(-days).AddHours(hour).AddMinutes(minute);
            startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified), zone);
        }

        private string RewardPoints(BasePlayer player)
        {
            if (player == null || ServerRewards == null || !ServerRewards.IsLoaded) return "-";
            object points = ServerRewards.Call("CheckPoints", player.userID);
            if (points == null) return "-";
            return ToDouble(points).ToString("N0", CultureInfo.InvariantCulture);
        }

        private DateTime NextWipeUtc()
        {
            WipeCfg wipe = settings.Wipe ?? new WipeCfg();
            DateTime localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
            int year = localNow.Year;
            int month = localNow.Month;
            DateTime candidate = NthWeekday(year, month, wipe);
            if (localNow >= candidate)
            {
                month++;
                if (month > 12)
                {
                    month = 1;
                    year++;
                }
                candidate = NthWeekday(year, month, wipe);
            }
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(candidate, DateTimeKind.Unspecified), zone);
        }

        private static DateTime NthWeekday(int year, int month, WipeCfg wipe)
        {
            DayOfWeek day = ParseDay(wipe.Weekday);
            int ordinal = wipe.Ordinal < 1 ? 1 : wipe.Ordinal;
            int hour = Mathf.Clamp(wipe.Hour, 0, 23);
            int minute = Mathf.Clamp(wipe.Minute, 0, 59);
            var first = new DateTime(year, month, 1, hour, minute, 0, DateTimeKind.Unspecified);
            int delta = ((int)day - (int)first.DayOfWeek + 7) % 7;
            DateTime result = first.AddDays(delta + 7 * (ordinal - 1));
            if (result.Month != month) result = result.AddDays(-7);
            return result;
        }

        private void RunButton(BasePlayer player, int pageIndex, int tabIndex, int buttonIndex)
        {
            if (pageIndex < 0 || pageIndex >= settings.Pages.Count) return;
            Page page = settings.Pages[pageIndex];
            if (!CanView(player, page)) { SendReply(player, "You do not have permission to view this page."); return; }
            if (page.Tabs == null || tabIndex < 0 || tabIndex >= page.Tabs.Count) return;
            Tab tab = page.Tabs[tabIndex];
            if (tab.Buttons == null || buttonIndex < 0 || buttonIndex >= tab.Buttons.Count) return;
            Btn button = tab.Buttons[buttonIndex];
            if (button == null || string.IsNullOrEmpty(button.Command)) return;
            string command = button.Command.Trim();
            if (command.StartsWith("/")) player.SendConsoleCommand("chat.say " + command);
            else player.SendConsoleCommand(command);
        }

        private void IndexCommands()
        {
            commands.Clear();
            if (settings.ToggleCommands != null)
            {
                foreach (string command in settings.ToggleCommands) AddCommand(command, 0, 0);
            }
            for (int p = 0; p < settings.Pages.Count; p++)
            {
                Page page = settings.Pages[p];
                if (page == null || !page.Enabled) continue;
                if (page.Commands != null)
                {
                    foreach (string command in page.Commands) AddCommand(command, p, 0);
                }
                if (page.Tabs == null) continue;
                for (int t = 0; t < page.Tabs.Count; t++)
                {
                    if (page.Tabs[t].Commands == null) continue;
                    foreach (string command in page.Tabs[t].Commands) AddCommand(command, p, t);
                }
            }
            if (commands.Count == 0) commands["info"] = new[] { 0, 0 };
        }

        private void AddCommand(string command, int page, int tab)
        {
            if (string.IsNullOrEmpty(command)) return;
            string key = command.Trim().TrimStart('/').ToLowerInvariant();
            if (key.Length == 0) return;
            commands[key] = new[] { page, tab };
        }

        private bool IsToggle(string key)
        {
            if (settings.ToggleCommands == null) return key == "info";
            foreach (string command in settings.ToggleCommands)
            {
                if (string.Equals(command.Trim().TrimStart('/'), key, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private void SaveData()
        {
            Interface.Oxide.DataFileSystem.WriteObject(DataPath, stored);
        }

        private bool ClearHttpImages()
        {
            if (settings == null) return false;
            bool changed = false;
            if (IsHttp(settings.LogoUrl))
            {
                settings.LogoUrl = "";
                changed = true;
            }
            if (settings.Pages == null) return changed;
            foreach (Page page in settings.Pages)
            {
                if (page == null || page.Tabs == null) continue;
                foreach (Tab tab in page.Tabs)
                {
                    if (tab == null || !IsHttp(tab.DiscordQr)) continue;
                    tab.DiscordQr = "";
                    changed = true;
                }
            }
            return changed;
        }

        private static bool IsHttp(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private static bool SafeImageName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string text = name.Trim();
            if (text.IndexOf('/') >= 0 || text.IndexOf('\\') >= 0 || text.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            return text.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        }

        private void QueueImages()
        {
            if (imageWaiting) return;
            if ((logoQueued || logoGaveUp) && (qrQueued || qrGaveUp)) return;
            if (ImageLibrary == null || !ImageLibrary.IsLoaded)
            {
                imageTries++;
                if (imageTries >= 4)
                {
                    if (!logoQueued) logoGaveUp = true;
                    if (!qrQueued) qrGaveUp = true;
                    WarnImage("ImageLibrary is not loaded. The info panel opens without its logo and Discord picture.");
                    return;
                }
                imageWaiting = true;
                float delay = imageTries * 5f;
                timer.Once(delay, () =>
                {
                    imageWaiting = false;
                    QueueImages();
                });
                return;
            }
            if (!logoQueued && !logoGaveUp)
                TryStore(settings == null || !SafeImageName(settings.LogoImage) ? "logo.png" : settings.LogoImage.Trim(), LogoImageKey, ref logoQueued, ref logoGaveUp);
            if (!qrQueued && !qrGaveUp)
                TryStore("discord.png", QrImageKey, ref qrQueued, ref qrGaveUp);
        }

        private void TryStore(string fileName, string key, ref bool queued, ref bool gaveUp)
        {
            string path = Path.Combine(Interface.Oxide.DataDirectory, "Nightshade", "NightshadeInfo", fileName);
            if (!File.Exists(path))
            {
                gaveUp = true;
                WarnImage("Image file is missing (" + path + "). The info panel opens without it. Remote image URLs are not downloaded.");
                return;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes == null || bytes.Length < 8 || bytes.Length > ImageMaxBytes || !IsPng(bytes))
                {
                    gaveUp = true;
                    WarnImage("Image file is empty, not a png, or larger than 3 MB (" + path + "). The info panel opens without it.");
                    return;
                }
                object added = ImageLibrary.Call("AddImageData", key, bytes, 0UL, (Action)null);
                if (!(added is bool) || !(bool)added)
                {
                    gaveUp = true;
                    WarnImage("ImageLibrary did not accept " + fileName + ". The info panel opens without it.");
                    return;
                }
                queued = true;
            }
            catch (Exception ex)
            {
                gaveUp = true;
                WarnImage("Could not read " + fileName + ": " + ex.Message + ". The info panel opens without it.");
            }
        }

        private static bool IsPng(byte[] bytes)
        {
            return bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
        }

        private void WarnImage(string message)
        {
            if (string.IsNullOrEmpty(message) || !imageWarned.Add(message)) return;
            PrintWarning(message);
        }

        private readonly Dictionary<string, string> imageIds = new Dictionary<string, string>(StringComparer.Ordinal);
        private int artworkRevision;
        private string StoredPng(string key, bool queued, bool gaveUp)
        {
            if (gaveUp || !queued || ImageLibrary == null || !ImageLibrary.IsLoaded) return null;
            string cached; if (imageIds.TryGetValue(key, out cached)) return cached;
            try
            {
                object stored = ImageLibrary.Call("HasImage", key, 0UL);
                if (!(stored is bool) || !(bool)stored) return null;
                string png = ImageLibrary.Call<string>("GetImage", key, 0UL);
                if (string.IsNullOrEmpty(png) || png == "0" || png == "NONE_0") return null;
                imageIds[key] = png; artworkRevision++;
                return png;
            }
            catch (Exception ex)
            {
                WarnImage("ImageLibrary could not return " + key + ": " + ex.Message);
                return null;
            }
        }

        private string LogoPng()
        {
            if (!logoQueued && !logoGaveUp) QueueImages();
            return StoredPng(LogoImageKey, logoQueued, logoGaveUp);
        }

        private string QrPng()
        {
            if (!qrQueued && !qrGaveUp) QueueImages();
            return StoredPng(QrImageKey, qrQueued, qrGaveUp);
        }

        private static void Normalize(Settings value)
        {
            if (value.ToggleCommands == null) value.ToggleCommands = new List<string>();
            if (value.Pages == null) value.Pages = new List<Page>();
            if (value.Wipe == null) value.Wipe = new WipeCfg();
            if (value.Purge == null) value.Purge = new PurgeCfg();
            if (value.Labels == null) value.Labels = new Labels();
            foreach (Page page in value.Pages)
            {
                if (page.Commands == null) page.Commands = new List<string>();
                if (page.Tabs == null) page.Tabs = new List<Tab>();
                foreach (Tab tab in page.Tabs)
                {
                    if (tab.Commands == null) tab.Commands = new List<string>();
                    if (tab.Columns == null) tab.Columns = new List<Column>();
                    if (tab.About == null) tab.About = new List<Block>();
                    if (tab.RulesTitle == null) tab.RulesTitle = string.Empty;
                    if (tab.Rules == null) tab.Rules = new List<Block>();
                    if (tab.DiscordLines == null) tab.DiscordLines = new List<Line>();
                    if (tab.Buttons == null) tab.Buttons = new List<Btn>();
                    foreach (Column column in tab.Columns)
                    {
                        if (column.Blocks == null) column.Blocks = new List<Block>();
                        foreach (Block block in column.Blocks)
                            if (block.Lines == null) block.Lines = new List<Line>();
                    }
                    foreach (Block block in tab.About)
                        if (block != null && block.Lines == null) block.Lines = new List<Line>();
                    foreach (Block block in tab.Rules)
                        if (block != null && block.Lines == null) block.Lines = new List<Line>();
                }
            }
        }

        private string Tone(Line line)
        {
            if (line.Text != null && (line.Text.Contains("<color") || line.Text.Contains("<size") || line.Text.Contains("<b>")))
                return "1 1 1 1";
            string tone = line.Tone ?? "body";
            if (tone == "warn") return Hex(settings.WarnColor);
            if (tone == "muted") return Hex(settings.MutedColor);
            if (tone == "accent") return Hex(settings.Accent);
            return Hex(settings.TextColor);
        }

        private static int Rows(string text, float width, int size)
        {
            if (string.IsNullOrEmpty(text)) return 1;
            int per = Math.Max(18, (int)(width / (size * 0.48f)));
            int rows = 1;
            int col = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    rows++;
                    col = 0;
                    continue;
                }
                col++;
                if (col >= per)
                {
                    rows++;
                    col = 0;
                }
            }
            return rows;
        }

        private static string Visible(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text ?? string.Empty;
            var builder = new System.Text.StringBuilder(text.Length);
            bool tag = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '<') { tag = true; continue; }
                if (text[i] == '>') { tag = false; continue; }
                if (!tag) builder.Append(text[i]);
            }
            return builder.ToString();
        }

        private static void UpdateText(CuiElementContainer container, string name, string text, string color, int size, bool bold, TextAnchor align)
        {
            container.Add(new CuiElement
            {
                Name = name,
                Update = true,
                Components =
                {
                    new CuiTextComponent
                    { BlocksRaycast = false,
                        Text = text ?? string.Empty,
                        FontSize = size,
                        Align = align,
                        Color = color,
                        Font = bold ? "robotocondensed-bold.ttf" : "robotocondensed-regular.ttf"
                    }
                }
            });
        }

        private static void UpdateImage(CuiElementContainer container, string name, string color)
        {
            container.Add(new CuiElement
            {
                Name = name,
                Update = true,
                Components = { new CuiImageComponent { BlocksRaycast = false, Color = color } }
            });
        }

        private static void Box(CuiElementContainer container, string name, string parent, string color, string anchorMin, string anchorMax, string offsetMin, string offsetMax, string material, bool blocksRaycast = false)
        {
            var image = new CuiImageComponent { BlocksRaycast = blocksRaycast, Color = color };
            if (!string.IsNullOrEmpty(material)) image.Material = material;
            container.Add(new CuiElement
            {
                Name = name,
                Parent = parent,
                Components =
                {
                    image,
                    new CuiRectTransformComponent { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }
            });
        }

        private static void Button(CuiElementContainer container, string parent, string name, string command, string color, float x, float y, float w, float h, bool normalized)
        {
            CuiRectTransformComponent rect = normalized
                ? new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1" }
                : new CuiRectTransformComponent { AnchorMin = "0 1", AnchorMax = "0 1", OffsetMin = Px(x, -(y + h)), OffsetMax = Px(x + w, -y) };
            container.Add(new CuiElement
            {
                Name = name,
                Parent = parent,
                Components =
                {
                    new CuiButtonComponent { BlocksRaycast = true, Interactable = true, Command = command, Color = color },
                    rect
                }
            });
        }

        private static void Label(CuiElementContainer container, string name, string parent, string text, string color, int size, TextAnchor align, bool bold, string anchorMin, string anchorMax, string offsetMin, string offsetMax)
        {
            container.Add(new CuiElement
            {
                Name = name,
                Parent = parent,
                Components =
                {
                    new CuiTextComponent
                    { BlocksRaycast = false,
                        Text = text ?? string.Empty,
                        FontSize = size,
                        Align = align,
                        Color = color,
                        Font = bold ? "robotocondensed-bold.ttf" : "robotocondensed-regular.ttf"
                    },
                    new CuiRectTransformComponent { AnchorMin = anchorMin, AnchorMax = anchorMax, OffsetMin = offsetMin, OffsetMax = offsetMax }
                }
            });
        }

        private static string Hex(string hex, float alpha = -1f)
        {
            if (string.IsNullOrEmpty(hex)) return "1 1 1 1";
            hex = hex.Trim().TrimStart('#');
            if (hex.Length < 6) return "1 1 1 1";
            byte r = byte.Parse(hex.Substring(0, 2), NumberStyles.HexNumber);
            byte g = byte.Parse(hex.Substring(2, 2), NumberStyles.HexNumber);
            byte b = byte.Parse(hex.Substring(4, 2), NumberStyles.HexNumber);
            float a = alpha >= 0f ? Mathf.Clamp01(alpha) : 1f;
            return (r / 255f).ToString("0.###", CultureInfo.InvariantCulture) + " "
                + (g / 255f).ToString("0.###", CultureInfo.InvariantCulture) + " "
                + (b / 255f).ToString("0.###", CultureInfo.InvariantCulture) + " "
                + a.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
        private static string Px(float x, float y) => F(x) + " " + F(y);

        private static int Parse(string value)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        private static double ToDouble(object value)
        {
            if (value is double) return (double)value;
            if (value is float) return (float)value;
            if (value is int) return (int)value;
            if (value is long) return (long)value;
            double parsed;
            return value != null && double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : 0d;
        }

        private static string FormatDur(double seconds)
        {
            if (seconds < 0d) seconds = 0d;
            TimeSpan span = TimeSpan.FromSeconds(seconds);
            if (span.TotalDays >= 1d) return (int)span.TotalDays + "d " + span.Hours + "h";
            if (span.TotalHours >= 1d) return (int)span.TotalHours + "h " + span.Minutes.ToString("00", CultureInfo.InvariantCulture) + "m";
            if (span.TotalMinutes >= 1d) return (int)span.TotalMinutes + "m " + span.Seconds.ToString("00", CultureInfo.InvariantCulture) + "s";
            return Math.Max(0, (int)span.TotalSeconds) + "s";
        }

        private static DayOfWeek ParseDay(string name)
        {
            DayOfWeek day;
            if (!string.IsNullOrEmpty(name) && Enum.TryParse(name, true, out day)) return day;
            return DayOfWeek.Thursday;
        }

        private static TimeZoneInfo ResolveZone(string id, out bool fallback)
        {
            fallback = false;
            if (!string.IsNullOrEmpty(id))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch (TimeZoneNotFoundException) { }
                catch (InvalidTimeZoneException) { }
            }
            string[] ids = { "America/New_York", "Eastern Standard Time", "US/Eastern" };
            foreach (string candidate in ids)
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
                catch (TimeZoneNotFoundException) { }
                catch (InvalidTimeZoneException) { }
            }
            fallback = true;
            try
            {
                TimeZoneInfo.TransitionTime start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
                TimeZoneInfo.TransitionTime end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
                TimeZoneInfo.AdjustmentRule rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2007, 1, 1), new DateTime(9999, 12, 31), TimeSpan.FromHours(1), start, end);
                return TimeZoneInfo.CreateCustomTimeZone("Nightshade-Eastern", TimeSpan.FromHours(-5), "Eastern Time", "EST", "EDT", new[] { rule });
            }
            catch
            {
                return TimeZoneInfo.CreateCustomTimeZone("Nightshade-Eastern-EST", TimeSpan.FromHours(-5), "Eastern Time", "EST");
            }
        }

        private bool CanView(BasePlayer player, Page page)
        {
            if (player == null || page == null || !page.Enabled) return false;
            string required = page.Id == "admin" ? AdminPermission : page.RequiredPermission;
            return string.IsNullOrEmpty(required) || permission.UserHasPermission(player.UserIDString, required);
        }

        private static readonly string[] EventKeys = { "PatrolHeli", "Harbor", "ArmoredTrain", "Defend", "Bradley", "AirDrop", "Raids", "Purge", "Cargo", "Convoy", "Dungeon", "DeepSea" };
        private static readonly string[] EventNames = { "Karen", "Harbor", "Train", "Defendable", "Bradley", "Airdrop", "Raids", "Purge", "Cargo", "Convoy", "Dungeon", "Deep Sea" };
        private readonly HashSet<string> eventImagesQueued = new HashSet<string>();
        private void QueueEventImages()
        {
            if (ImageLibrary == null || !ImageLibrary.IsLoaded) return;
            foreach (string key in EventKeys)
            {
                if (eventImagesQueued.Contains(key)) continue;
                string path = Path.Combine(Interface.Oxide.DataDirectory, "Nightshade", "NightshadeInfo", "Events", key + ".png");
                try
                {
                    if (!File.Exists(path)) { WarnImage("Missing event artwork: " + path); continue; }
                    byte[] bytes = File.ReadAllBytes(path);
                    if (bytes.Length < 8 || bytes.Length > ImageMaxBytes || !IsPng(bytes)) continue;
                    object result = ImageLibrary.Call("AddImageData", "NightshadeInfo.Event.v21." + key, bytes, 0UL, (Action)null);
                    if (result is bool && (bool)result) eventImagesQueued.Add(key);
                }
                catch (Exception ex) { WarnImage("Event artwork " + key + ": " + ex.Message); }
            }
        }

        private string eventSource = "Independent event tracking (single entity registry pass, 15-second cache)";
        private Dictionary<string, int> eventCounts;
        private float nextEventScan;

        private Plugin FindEventPlugin(string name, string alternate = null)
        {
            Plugin p = plugins.Find(name);
            if ((p == null || !p.IsLoaded) && alternate != null) p = plugins.Find(alternate);
            return p != null && p.IsLoaded ? p : null;
        }

        private int EventQuery(string key, Func<int> query)
        {
            try { return query(); }
            catch (Exception ex) { WarnImage("Event tracking " + key + ": " + ex.Message); return -1; }
        }

        private Dictionary<string, int> EventSnapshot(BasePlayer player)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (eventCounts != null && now < nextEventScan) return eventCounts;
            nextEventScan = now + 15f;
            foreach (string key in ThemeKeys) ThemePng(key);
            foreach (string key in EventKeys) StoredPng("NightshadeInfo.Event.v21." + key, eventImagesQueued.Contains(key), false);
            var result = new Dictionary<string, int>();
            foreach (string key in EventKeys) result[key] = -1;
            // One pass over Rust's entity registry; avoid repeated Unity scene searches.
            var convoy = FindEventPlugin("Convoy");
            bool convoyAnswered = false, convoyActive = false;
            try
            {
                foreach (string key in new[] { "PatrolHeli", "Bradley", "AirDrop", "Cargo", "Harbor", "Dungeon" }) result[key] = 0;
                foreach (var networkable in BaseNetworkable.serverEntities)
                {
                    var entity = networkable as BaseEntity;
                    if (entity == null || entity.IsDestroyed) continue;
                    var heli = entity as PatrolHelicopter;
                    if (heli != null && heli.OwnerID == 0) result["PatrolHeli"]++;
                    if (entity is BradleyAPC && entity.OwnerID == 0) result["Bradley"]++;
                    if (entity is SupplyDrop) result["AirDrop"]++;
                    var ship = entity as CargoShip;
                    if (ship != null) result[ship.IsShipDocked ? "Harbor" : "Cargo"]++;
                    if (entity is BasePortal && entity.OwnerID == 10203040505UL) result["Dungeon"]++;
                    if (convoy != null && !convoyActive)
                    {
                        var vehicle = entity as BaseVehicle;
                        object raw = null;
                        if (vehicle != null) raw = convoy.Call("IsConvoyVehicle", vehicle);
                        if (!(raw is bool) && heli != null) raw = convoy.Call("IsConvoyHeli", heli);
                        if (raw is bool) { convoyAnswered = true; convoyActive = (bool)raw; }
                    }
                }
            }
            catch (Exception ex)
            {
                foreach (string key in new[] { "PatrolHeli", "Bradley", "AirDrop", "Cargo", "Harbor", "Dungeon" }) result[key] = -1;
                convoyAnswered = false; convoyActive = false;
                WarnImage("Entity tracking: " + ex.Message);
            }
            result["Convoy"] = convoyActive ? 1 : (convoyAnswered ? 0 : -1);
            result["DeepSea"] = EventQuery("Deep Sea", () => {
                var manager = PointEntity<DeepSeaManager>.ServerInstance;
                return manager != null && (manager.IsOpen() || manager.IsBusy()) ? 1 : 0;
            });
            result["ArmoredTrain"] = EventQuery("Train", () => {
                var p = FindEventPlugin("ArmoredTrain");
                if (p == null) return -1;
                object raw = p.Call("IsArmoredTrainActive");
                return raw is bool ? ((bool)raw ? 1 : 0) : -1;
            });
            result["Raids"] = EventQuery("Raids", () => {
                var p = FindEventPlugin("RaidableBases", "Raidable Bases");
                if (p == null) return -1;
                object raw = p.Call("GetAllEventsCount");
                return raw is int ? (int)raw : -1;
            });
            result["Defend"] = EventQuery("Defendable", () => {
                var p = FindEventPlugin("DefendableHomes");
                if (p == null) return -1;
                object raw = p.Call("GetCurrentActiveEvents");
                var events = raw as System.Collections.IDictionary;
                if (events != null) return events.Count;
                // This API returns null when idle; confirm through the actual controller collection.
                var prop = p.GetType().GetProperty("Controllers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                object controllers = prop == null ? null : prop.GetValue(p, null);
                var count = controllers == null ? null : controllers.GetType().GetProperty("Count");
                return count == null ? -1 : Convert.ToInt32(count.GetValue(controllers, null));
            });
            result["Purge"] = EventQuery("Purge", () => ReadStatus(player).ModeValue == settings.Labels.PurgeName ? 1 : 0);
            eventCounts = result;
            return result;
        }

        private void CmdEventsDebug(ConsoleSystem.Arg arg)
        {
            if (arg.Player() != null && !arg.Player().IsAdmin && !permission.UserHasPermission(arg.Player().UserIDString, AdminPermission)) return;
            nextEventScan = 0f;
            var counts = EventSnapshot(arg.Player());
            arg.ReplyWith(eventSource);
            foreach (string key in EventKeys)
                arg.ReplyWith(key + ": " + counts[key] + " | artwork=" + (!string.IsNullOrEmpty(StoredPng("NightshadeInfo.Event.v21." + key, eventImagesQueued.Contains(key), false))));
        }
        private string PreviewSignature(Dictionary<string, int> counts)
        {
            return artworkRevision + ":" + counts["PatrolHeli"] + ":" + counts["ArmoredTrain"] + ":" + counts["Cargo"] + ":" + counts["Bradley"];
        }
        private string EventSignature(Dictionary<string, int> counts)
        {
            if (counts == null) return "unavailable";
            var sb = new System.Text.StringBuilder();
            sb.Append(artworkRevision).Append('|');
            foreach (string key in EventKeys) { int n; counts.TryGetValue(key, out n); sb.Append(n).Append('|'); }
            return sb.ToString();
        }
        private void DrawActive(CuiElementContainer c, string parent, BasePlayer player, float width, ref float y)
        {
            var counts = EventSnapshot(player);
            View view;
            if (open.TryGetValue(player.userID, out view)) view.EventSignature = EventSignature(counts);
            if (counts.ContainsValue(-1)) {
                Label(c, parent + ".EventWarning", parent, "Some event statuses are not verified yet.", Hex(settings.WarnColor), 12, TextAnchor.MiddleLeft, false, "0 1", "0 1", Px(0, -(y+22)), Px(width, -y));
                y += 26;
            }
            DrawEventGroup(c, parent, width, ref y, counts, true);
            Box(c, parent + ".EventDivider", parent, Hex(settings.Accent, 0.65f), "0 1", "0 1", Px(0, -(y+2)), Px(width, -y), null);
            Theme(c,parent+".EventDividerArt",parent,"divider","0 1","0 1",Px(0,-(y+8)),Px(width,-y));
            y += 16;
            DrawEventGroup(c, parent, width, ref y, counts, false);
        }
        private void DrawEventGroup(CuiElementContainer c, string parent, float width, ref float y, Dictionary<string, int> counts, bool active)
        {
            string heading = active ? "ACTIVE NOW" : "NOT CURRENTLY RUNNING / UNVERIFIED";
            string section = parent + (active ? ".LiveHeading" : ".IdleHeading");
            Box(c, section, parent, Hex("#21172C"), "0 1", "0 1", Px(0,-(y+24)), Px(width,-y), null);
            Theme(c,section+".Art",section,"tab");
            Box(c, section+".Dot", section, Hex(active ? settings.PveColor : settings.MutedColor), "0 0.5", "0 0.5", "8 -3", "14 3", null);
            Label(c, section+".Label", section, heading, Hex("#F4F1EA"), 12, TextAnchor.MiddleLeft, true, "0 0", "1 1", "22 0", "-8 0");
            y += 30;
            const int columns = 4;
            const float gap = 8;
            float w = (width - gap * (columns - 1)) / columns;
            int index = 0;
            for (int i=0; i<EventKeys.Length; i++)
            {
                string key = EventKeys[i]; int n; counts.TryGetValue(key, out n);
                if ((n > 0) != active) continue;
                float x = (index % columns) * (w + gap), top = y + (index / columns) * (w + 26 + gap);
                string name = parent + ".Event." + key;
                Box(c, name, parent, Hex("#16131C"), "0 1", "0 1", Px(x, -(top+w+24)), Px(x+w, -top), null);
                string png = active ? StoredPng("NightshadeInfo.Event.v21." + key, eventImagesQueued.Contains(key), false) : ThemePng("idle_"+key);
                if (string.IsNullOrEmpty(png)) png = StoredPng("NightshadeInfo.Event.v21." + key, eventImagesQueued.Contains(key), false);
                if (!string.IsNullOrEmpty(png)) c.Add(new CuiElement { Name = name + ".Art", Parent = name, Components = { new CuiRawImageComponent { BlocksRaycast = false, Png = png, Color = active || !string.IsNullOrEmpty(ThemePng("idle_"+key)) ? "1 1 1 1" : "0.6 0.6 0.6 1" }, new CuiRectTransformComponent { AnchorMin = "0 0", AnchorMax = "1 1", OffsetMin = "0 24", OffsetMax = "0 0" } } });
                else Label(c, name + ".Fallback", name, EventNames[i], Hex(settings.TextColor), 12, TextAnchor.MiddleCenter, true, "0 0", "1 1", "2 24", "-2 0");
                Label(c, name + ".State", name, active ? (n > 1 ? "ACTIVE x" + n : "ACTIVE") : (n < 0 ? "UNKNOWN" : "OFFLINE"), Hex(active ? settings.PveColor : (n < 0 ? settings.WarnColor : settings.MutedColor)), 11, TextAnchor.MiddleCenter, true, "0 0", "1 0", "0 0", "0 24");
                index++;
            }
            if (index == 0) { DrawHeading(c, parent, active ? (counts.ContainsValue(-1) ? "No confirmed active events." : "No tracked events are running.") : "All tracked events are running.", 0, width, ref y); }
            else y += ((index + columns - 1) / columns) * (w + 26 + gap);
        }
        private static Page ActivePage() => new Page { Id = "active", Title = "Active Events", Layout = "active", Commands = new List<string> { "active" }, Tabs = new List<Tab> { new Tab { Title = "Active Events" } } };
        private static Page AdminPage() => new Page { Id = "admin", Title = "Admin", RequiredPermission = AdminPermission, Commands = new List<string> { "admininfo" }, Tabs = new List<Tab> {
            new Tab { Title = "Server & Events", Columns = new List<Column> { Col(Bk("EVENT MANAGEMENT", L("/nsevents - event scheduler (nightshadeevents.admin)."), L("/purge start [duration], extend [duration], stop, status - purge management (nightshadepurgestatus.admin).")), Bk("PVP MANAGEMENT", L("/nspvptest, /nspvppvp, /nspvpwhy - PvP diagnostics (nightshadepvpweekend.admin)."), L("nspvp.faketime, nspvp.window, nspvp.forcepvp, nspvp.pvpweekend, nspvp.why, nspvp.check, nspvp.debug - console tools.")), Bk("ACCESS", L("This guide does not grant underlying command permissions."))) } },
            new Tab
                    {
                        Title = "Builder",
                        Commands = new List<string> { "raidbuilderinfo", "raidbuildinfo", "raidguide" },
                        Columns = new List<Column>
                        {
                            Col(Bk("RAIDBASE BUILDER",
                                L("\u2022 Raidbase builder access is admin-only after vetting. This is not a public toy box.", "warn"),
                                L("\u2022 For players approved to help build or test raidbase content."),
                                L("\u2022 Permissions are assigned by an admin only after vetting."),
                                L("\u2022 Do not share commands, bases, or access with unapproved players."),
                                L("/raid ready [pve|pvp], /raid start [pve|pvp], /raid cancel, /raid end confirm, /raid reload - restricted builder operations."),
                                L("/raidbaseready, /raidbasereload - restricted aliases."),
                                L("\u2022 /raidbasestart \u2014 start a player raidbase build session"),
                                L("\u2022 /raidreadypve \u2014 mark the saved raidbase ready for PvE"),
                                L("\u2022 /raidreadypvp \u2014 mark the saved raidbase ready for PvP"),
                                L("\u2022 /raidbaseend \u2014 end the active raidbase session"),
                                L("\u2022 Build clean, playable bases with accessible paths and fair loot flow."),
                                L("\u2022 Avoid traps that softlock players, exploit terrain, or create impossible raid paths."),
                                L("\u2022 Ask an admin before making major format changes.")))
                        }
                    }
        } };

        private static Settings Defaults()
        {
            return new Settings
            {
                ToggleCommands = new List<string> { "info", "start" },
                ShowOnFirstJoin = false,
                ContentRevision = 7,
                LogoUrl = "",
                ServerName = "Nightshade",
                ServerTag = "Solo / Duo",
                Pages = new List<Page> { HomePage(), RulesPage(), CommandsPage(), SystemsPage(), EventsPage(), ActivePage(), VipPage(), AdminPage(), DiscordPage() }
            };
        }

        private static Page HomePage()
        {
            return new Page
            {
                Id = "home",
                Title = "Home",
                Layout = "home",
                Commands = new List<string> { "info", "start" },
                Tabs = new List<Tab>
                {
                    new Tab
                    {
                        Title = "Home",
                        ShowStatus = true,
                        About = new List<Block>
                        {
                            Bk("WELCOME",
                                L("\u2022 Nightshade is a cozy-but-feral solo/duo server. Max team size is 2."),
                                L("\u2022 The week is PvE. PvP weekend is Friday 8:00 PM to Monday 3:00 AM Eastern."),
                                L("\u2022 Purge is Tuesday of wipe week at 2:00 PM Eastern until the Thursday wipe. Serverwide FAFO."),
                                L("\u2022 Monuments and events are always PvP."),
                                L("\u2022 Vanilla gathering on resources, components, and food."),
                                L("\u2022 10x+ stack sizes, with exceptions for balance."),
                                L("\u2022 Monthly wipe: first Thursday at 2:00 PM Eastern, unless Discord says otherwise."),
                                L("\u2022 Custom progression through /shop, Skill Tree, events, and VIP perks."),
                                L("\u2022 Event loot is public. Hacked crates, supply drops, and heli or Bradley crates are not locked."),
                                L("\u2022 Base storage and sleeper death loot follow Nightshade protection rules.")),
                            Bk("WHERE TO START",
                                L("\u2022 Rules has the full list. Discord has the invite and a QR code."),
                                L("\u2022 Commands is next. /shop is there when you want to spend RP."))
                        }
                    }
                }
            };
        }

        private static Page RulesPage()
        {
            return new Page
            {
                Id = "rules",
                Title = "Rules",
                Commands = new List<string> { "rules", "rule" },
                Tabs = new List<Tab>
                {
                    new Tab
                    {
                        Title = "Rules",
                        Columns = new List<Column>
                        {
                            Col(
                                Bk("TEAMS",
                                    L("\u2022 Solo/duo only. Max team size is 2.")),
                                Bk("BASES & BUILDING",
                                    L("\u2022 No raiding, damaging, griefing, laddering, walling in, trapping, or messing with player bases outside the PvP weekend and Purge.", "warn"),
                                    L("\u2022 PvP weekend is Friday 8:00 PM to Monday 3:00 AM Eastern."),
                                    L("\u2022 Purge is Tuesday of wipe week at 2:00 PM Eastern until the Thursday wipe."),
                                    L("\u2022 Do not block roads, monuments, caves, vendors, event areas, or another player's build.", "warn"),
                                    L("\u2022 Build for style, defense, roleplay, and deeply suspicious architecture. That part is encouraged.")),
                                Bk("LOOT & OWNERSHIP",
                                    L("\u2022 Do not take from another player's boxes, furnaces, or TC storage.", "warn"),
                                    L("\u2022 You and your Rust teammate can open each other's placed boxes, furnaces, fridges, lockers, and vending storage. TC auth does not. A code lock still applies. /share can open one container. Anyone else has to destroy it, and raid protection stops that damage while it is on."),
                                    L("\u2022 Sleeping players cannot be looted, including during PvP weekend and Purge.", "warn"),
                                    L("\u2022 Event loot is open to anyone and is not locked."),
                                    L("\u2022 Hacked crates, supply drops, and heli or Bradley crates from events are public."),
                                    L("\u2022 If a base box says the loot is not yours, it is not yours.", "warn")),
                                Bk("PVP",
                                    L("\u2022 Monuments and events are always PvP.", "warn"),
                                    L("\u2022 Raiding and PvP are allowed during the PvP weekend and during Purge."),
                                    L("\u2022 Outside those, do not attack, bait, exploit rules, or play loophole lawyer.", "warn")),
                                Bk("COMMUNITY",
                                    L("\u2022 No hate speech, harassment, stalking, threats, doxxing, slurs, cheating, exploiting, or ban evading.", "warn"),
                                    L("\u2022 Trash talk can be spicy. Do not make it personal, creepy, or radioactive."),
                                    L("\u2022 Admins have final say on edge cases. If you have to say \"technically,\" step away from the crime scene.")))
                        }
                    }
                }
            };
        }

        private class GuideEntry
        {
            public string Category, Plugin, Command, Description, Permission;
            public bool Admin;
        }
        private static GuideEntry G(string category, string plugin, string command, string description, string required, bool admin = false)
        { return new GuideEntry { Category=category, Plugin=plugin, Command=command, Description=description, Permission=required, Admin=admin }; }
        private static readonly GuideEntry[] Guide = {
            G("General", "", "/info /start", "Open the server handbook", "", false),
            G("General", "", "/rules /rule", "Server rules", "", false),
            G("General", "", "/commands /cmds /command", "Your available commands", "", false),
            G("General", "", "/systems /sys", "Server systems", "", false),
            G("General", "", "/events /eventinfo /help", "Event guides", "", false),
            G("General", "", "/active", "Live event dashboard", "", false),
            G("General", "", "/vip /vipinfo", "Membership benefits", "", false),
            G("General", "", "/discord /discordinfo", "Discord information", "", false),
            G("General", "", "/hordehelp /hordeshelp", "Defendable Homes guide", "", false),
            G("General", "", "/rbinfo /raidablebasesinfo", "Raidable Bases guide", "", false),
            G("General", "", "/pvpinfo /pvpzonesinfo", "PvP rules", "", false),
            G("General", "", "/viphelp /donationinfo /donateinfo", "Donation information", "", false),
            G("General", "NightshadeLootProtection", "/loot", "Inspect container ownership", "", false),
            G("General", "NightshadeLootProtection", "/share", "Manage container sharing", "", false),
            G("General", "NightshadePVPWeekend", "/raidredeem 6h | 1d | weekend", "Redeem a shield voucher at your TC", "", false),
            G("General", "NightshadePVPWeekend", "/raidredeem 1h", "Legacy voucher", "", false),
            G("General", "NightshadePVPWeekend", "/raidshield", "Inspect shield status", "", false),
            G("General", "NightshadePVPWeekend", "/raidvoucher", "Legacy voucher command", "", false),
            G("General", "NightshadeChat", "/chat", "Chat settings", "", false),
            G("General", "NightshadeChat", "/cname", "Customize name", "nightshadechat.customname", false),
            G("Building", "RemoverTool", "/remove", "Remove owned structures", "removertool.normal|removertool.all", false),
            G("Building", "NightshadeLocker", "/nslock", "Lock and door settings", "nightshadelocker.use|nightshadelocker.admin", false),
            G("Building", "NightshadeLocker", "/nslock closer | uncloser | closetoggle", "Automatic door closing (additional ownership checks)", "nightshadelocker.autoclose", false),
            G("Building", "NightshadeRecycler", "/pickuprecycler /pickupslotmachine", "Pick up owned deployables", "nightshaderecycler.pickup|nightshaderecycler.admin", false),
            G("Building", "WirelessPower", "/power", "Wireless power", "wirelesspower.use", false),
            G("Building", "SignArtist", "/sil /sili", "Apply an image", "signartist.url", false),
            G("Building", "SignArtist", "/silt", "Apply text", "signartist.text", false),
            G("Progression", "SkillTree", "/st /skills /skilltree", "Skill Tree", "skilltree.chat", false),
            G("Progression", "SkillTree", "/togglebc", "Toggle bonus crafting", "skilltree.togglebc", false),
            G("Progression", "Backpacks", "/backpack /backpack.open", "Open backpack", "backpacks.use", false),
            G("Progression", "Backpacks", "/backpack.next /backpack.prev /backpack.previous", "Backpack pages", "backpacks.use", false),
            G("Progression", "Backpacks", "/backpack.fetch", "Retrieve items", "backpacks.fetch&backpacks.use", false),
            G("Cosmetics", "Skinner", "/skin /s /skinbox /sb", "Skin menu", "skinner.default", false),
            G("Cosmetics", "Skinner", "/skinitem /si /skindeployed /sd", "Skin deployed items", "skinner.items", false),
            G("Cosmetics", "Skinner", "/skincraft /sc", "Crafting skins", "skinner.craft", false),
            G("Cosmetics", "Skinner", "/skininv /sinv", "Inventory skins", "skinner.skininv", false),
            G("Cosmetics", "Skinner", "/skincon /scon", "Container skins", "skinner.skincon", false),
            G("Cosmetics", "Skinner", "/skinbase /skinbuilding", "Building skins", "skinner.skinbase", false),
            G("Cosmetics", "Skinner", "/skinall /sall", "All items", "skinner.skinall", false),
            G("Cosmetics", "Skinner", "/skinauto /sauto", "Auto skinning", "skinner.skinauto", false),
            G("Cosmetics", "Skinner", "/skinteam /stm", "Team skins", "skinner.skinteam", false),
            G("Cosmetics", "Skinner", "/skinrequest", "Request workshop skin", "skinner.skinrequest", false),
            G("Events & VIP", "VIPPerks", "/afk", "AFK mode", "vipperks.vip|vipperks.vipx", false),
            G("Events & VIP", "NPCHealthBar", "/npcbar", "NPC health bar", "npchealthbar.use", false),
            G("Events & VIP", "DefendableHomes", "/checkfoundations", "Check event foundations", "", false),
            G("Server & Events", "NightshadeEvents", "/nsevents", "Event scheduler", "nightshadeevents.admin", true),
            G("Server & Events", "NightshadePurgeStatus", "/purge start | extend | stop | status", "Purge management", "nightshadepurgestatus.admin", true),
            G("Server & Events", "NightshadePVPWeekend", "/nspvptest /nspvppvp /nspvpwhy", "PvP diagnostics", "nightshadepvpweekend.admin", true),
            G("Builder", "NightshadeRaidbase", "/raid ready [pve|pvp] /raidbaseready", "Prepare raid base", "nightshade.raidbase.ready|nightshade.raidbase.admin", true),
            G("Builder", "NightshadeRaidbase", "/raidreadypve /raidreadypvp", "Prepare mode", "nightshade.raidbase.ready|nightshade.raidbase.admin", true),
            G("Builder", "NightshadeRaidbase", "/raid start [pve|pvp] /raidbasestart", "Start raid base", "nightshade.raidbase.start|nightshade.raidbase.admin", true),
            G("Builder", "NightshadeRaidbase", "/raid cancel /raid end confirm /raidbaseend", "Stop raid base", "nightshade.raidbase.start|nightshade.raidbase.admin", true),
            G("Builder", "NightshadeRaidbase", "/raid reload /raidbasereload", "Reload loot", "nightshade.raidbase.admin|nightshade.raidbase.admin", true)
        };
        private bool GuidePermission(BasePlayer player, string expression)
        {
            if (string.IsNullOrWhiteSpace(expression)) return true;
            foreach (string alternative in expression.Split('|'))
            {
                bool all = true;
                foreach (string part in alternative.Split('&'))
                { if (!permission.UserHasPermission(player.UserIDString, part.Trim())) { all = false; break; } }
                if (all) return true;
            }
            return false;
        }
        private readonly Dictionary<string, JObject> guideConfigCache = new Dictionary<string, JObject>();
        private float guideConfigExpiry;
        private JObject GuideConfig(string plugin)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now >= guideConfigExpiry) { guideConfigCache.Clear(); guideConfigExpiry = now + 30f; }
            JObject value;
            if (guideConfigCache.TryGetValue(plugin, out value)) return value;
            try { value = JObject.Parse(File.ReadAllText(Path.Combine(Interface.Oxide.ConfigDirectory, plugin + ".json"))); }
            catch { value = null; }
            guideConfigCache[plugin] = value;
            return value;
        }
        private string GuideAliases(JToken token, string fallback)
        {
            if (token == null) return fallback;
            var result = new List<string>();
            if (token is JArray) { foreach (JToken item in token) { string v = item.ToString().Trim().TrimStart('/'); if (v.Length > 0) result.Add("/" + v); } }
            else { string v = token.ToString().Trim().TrimStart('/'); if (v.Length > 0) result.Add("/" + v); }
            return string.Join(" ", result.ToArray());
        }
        private void DrawCommandGuide(CuiElementContainer c, string parent, BasePlayer player, bool admin, string category, float width, ref float y)
        {
            if (admin && !permission.UserHasPermission(player.UserIDString, AdminPermission)) return;
            var entries = new List<GuideEntry>(Guide);
            if (settings.ExtraCommands != null) entries.AddRange(settings.ExtraCommands);
            if (!admin && category == "Progression")
            {
                JObject shop = GuideConfig("NightshadeShop");
                if (shop != null) {
                    string req = (bool?)shop["Require Use Permission (nightshadeshop.use)"] == true ? "nightshadeshop.use|nightshadeshop.admin" : "";
                    entries.Add(G(category,"NightshadeShop",GuideAliases(shop["Chat Commands"],"/shop /store"),"RP market",req));
                    entries.Add(G(category,"NightshadeShop","/perks /vipdailykit /vip4daykit","Open shop Kits tab; claiming requires kit eligibility",req));
                }
                JObject cases = GuideConfig("Cases");
                if (cases != null) entries.Add(G(category,"Cases",GuideAliases(cases["Commands"] ?? cases["Команды"],"/cases /opencase"),"Cases menu",(string)(cases["Permission (ex: cases.use)"] ?? cases["Разрешение (например: cases.use)"]) ?? ""));
            }
            int shown = 0;
            DrawHeading(c,parent,admin ? "AUTHORIZED COMMANDS" : "YOUR AVAILABLE COMMANDS",0,width,ref y);
            foreach (GuideEntry e in entries)
            {
                if (e == null || e.Admin != admin || e.Category != category || string.IsNullOrWhiteSpace(e.Command)) continue;
                if (!string.IsNullOrEmpty(e.Plugin) && FindEventPlugin(e.Plugin) == null) continue;
                if (!GuidePermission(player,e.Permission)) continue;
                string command = e.Command;
                if (e.Plugin == "NightshadeLocker" && command == "/nslock") { JObject cfg=GuideConfig(e.Plugin); if(cfg!=null) command=GuideAliases(cfg["Chat commands"],command); }
                if (e.Plugin == "NightshadeChat" && command == "/chat") { JObject cfg=GuideConfig(e.Plugin); if(cfg!=null) command=GuideAliases(cfg["Menu chat command"],command); }
                string row = parent + ".Guide." + shown++;
                float h = Mathf.Max(38f, Rows(command,width-20,12)*16f + Rows(e.Description,width-20,11)*15f + 10f);
                Box(c,row,parent,Hex(shown%2==0?"#1C1426":"#15101D",0.96f),"0 1","0 1",Px(0,-(y+h)),Px(width,-y),null);
                Label(c,row+".Command",row,command,Hex(settings.Accent),12,TextAnchor.UpperLeft,true,"0 0","1 1","10 4","-8 -5");
                float commandH=Rows(command,width-20,12)*16f;
                Label(c,row+".Description",row,e.Description,Hex(settings.TextColor),11,TextAnchor.UpperLeft,false,"0 0","1 1","10 3",Px(-8,-5-commandH));
                y += h+4;
            }
            if (shown==0) DrawHeading(c,parent,"No verified commands available in this category.",0,width,ref y);
        }
        private const string SharedBorderKey = "NightshadeInfo.Art.v21.border";
        private bool sharedBorderQueued;
        private readonly HashSet<string> themeQueued = new HashSet<string>();
        private static readonly string[] ThemeKeys = { "border", "card", "divider", "header", "icon_active", "icon_admin", "icon_commands", "icon_discord", "icon_events", "icon_home", "icon_rules", "icon_systems", "icon_vip", "idle_AirDrop", "idle_ArmoredTrain", "idle_Bradley", "idle_Cargo", "idle_Convoy", "idle_DeepSea", "idle_Defend", "idle_Dungeon", "idle_Harbor", "idle_PatrolHeli", "idle_Purge", "idle_Raids", "nav", "nav_selected", "quick", "section", "start", "tab", "welcome", "status_Mode", "status_Pvp", "status_Purge", "status_Pop" };
        private void QueueSharedBorder()
        {
            if (ImageLibrary == null || !ImageLibrary.IsLoaded) return;
            foreach (string key in ThemeKeys)
            {
                if (themeQueued.Contains(key)) continue;
                try {
                    string path = Path.Combine(Interface.Oxide.DataDirectory, "Nightshade", "NightshadeInfo", "Art", key + ".png");
                    if (!File.Exists(path)) { WarnImage("Missing theme artwork: " + path); continue; }
                    byte[] bytes = File.ReadAllBytes(path);
                    if (bytes.Length > ImageMaxBytes || bytes.Length < 8 || !IsPng(bytes)) continue;
                    object result = ImageLibrary.Call("AddImageData", "NightshadeInfo.Art.v21." + key, bytes, 0UL, (Action)null);
                    if (result is bool && (bool)result) themeQueued.Add(key);
                } catch(Exception ex) { WarnImage("Theme artwork " + key + ": " + ex.Message); }
            }
            sharedBorderQueued = themeQueued.Contains("border");
        }
        private string ThemePng(string key) => StoredPng("NightshadeInfo.Art.v21." + key, themeQueued.Contains(key), false);
        private void Theme(CuiElementContainer c, string name, string parent, string key, string amin = "0 0", string amax = "1 1", string omin = "0 0", string omax = "0 0")
        {
            string png = ThemePng(key);
            if (string.IsNullOrEmpty(png)) return;
            c.Add(new CuiElement { Name=name, Parent=parent, Components={new CuiRawImageComponent { BlocksRaycast = false,Png=png,Color="1 1 1 1",Sprite="assets/content/textures/generic/fulltransparent.tga"},new CuiRectTransformComponent {AnchorMin=amin,AnchorMax=amax,OffsetMin=omin,OffsetMax=omax}} });
        }
        private void DrawSharedBorder(CuiElementContainer c,string frame)
        {
            if (settings.UseBorder) Theme(c,frame+".Artwork",frame,"border");
        }

        private static Page CommandsPage() => new Page { Id = "commands", Title = "Commands", Commands = new List<string> { "commands", "cmds", "command" }, Tabs = GuideTabs("General", "Building", "Progression", "Cosmetics", "Events & VIP") };
        private static List<Tab> GuideTabs(params string[] names) { var tabs = new List<Tab>(); foreach (string name in names) tabs.Add(new Tab { Title = name }); return tabs; }

        private static Page SystemsPage()
        {
            return new Page
            {
                Id = "systems",
                Title = "Systems",
                Commands = new List<string> { "systems", "sys" },
                Tabs = new List<Tab>
                {
                    new Tab
                    {
                        Title = "Systems",
                        Columns = new List<Column>
                        {
                            Col(
                                Bk("ECONOMY",
                                    L("\u2022 /shop opens the RP shop. /store does the same."),
                                    L("\u2022 RP is the player currency. It is ServerRewards points."),
                                    L("\u2022 Activity rewards pay RP. Economics is turned off."),
                                    L("\u2022 The Admin Shop tab trades items for Blood. It is not a second cash shop."),
                                    L("\u2022 There is no separate Black Market currency."),
                                    L("\u2022 Your RP on Home comes from ServerRewards. If it does not answer, it shows -.")),
                                Bk("LOOT PROTECTION",
                                    L("\u2022 Placed boxes, furnaces, fridges, lockers, and vending storage are shared with your Rust teammate. TC auth does not open them. Anyone else has to destroy the container. Raid protection stops that damage while it is on. /share can still open one container. A code lock still applies. The PvP weekend and Purge do not open these."),
                                    L("\u2022 Paid raid shields are tokens from /shop. Look at your TC and use /raidredeem 6h, /raidredeem 1d, or /raidredeem weekend. The timer runs only on the PvP weekend. Unused time carries over."),
                                    L("\u2022 Sleeping players stay unlootable all week, including PvP weekend and Purge. Teammates can still loot them."),
                                    L("\u2022 Event loot is open to anyone and is not locked."),
                                    L("\u2022 Hacked crates, supply drops, and heli or Bradley crates from events are public."),
                                    L("\u2022 Purge does not turn base storage or sleeper protection off. A PvP monument does not either."),
                                    L("\u2022 Domes only show over events, not monuments.", "muted"))),
                            Col(
                                Bk("PROGRESSION",
                                    L("\u2022 Skill Tree unlocks long-term bonuses. /skills, /skilltree, or /st.")),
                                Bk("VEHICLES",
                                    L("\u2022 Car chassis are buyable with RP from /shop."),
                                    L("\u2022 Build a purchased chassis at the car lift."),
                                    L("\u2022 4-module chassis are in the VIP shop."),
                                    L("\u2022 /tug or /tugboat is the tugboat license."),
                                    L("\u2022 ChestStacks: 3 stacks for non-VIP, 5 stacks for VIP.")))
                        }
                    }
                }
            };
        }

        private static Page EventsPage()
        {
            return new Page
            {
                Id = "events",
                Title = "Events",
                Commands = new List<string> { "events", "eventinfo", "help" },
                Tabs = new List<Tab>
                {
                    new Tab
                    {
                        Title = "Overview",
                        Commands = new List<string> { "events", "eventinfo", "help" },
                        Columns = new List<Column>
                        {
                            Col(
                                Bk("REGULAR EVENTS",
                                    L("\u2022 Hide and Seek runs on scheduled event days when announced."),
                                    L("\u2022 Purge is Tuesday of wipe week at 2:00 PM Eastern until the Thursday wipe. PvP, raiding, and base destruction are allowed serverwide."),
                                    L("\u2022 Monuments and events are always PvP.", "warn"),
                                    L("\u2022 The PvP weekend is Friday 8:00 PM to Monday 3:00 AM Eastern.")),
                                Bk("SIGNALS",
                                    L("\u2022 Heli and Bradley signals may have tiers, cooldowns, rewards, and team recommendations."),
                                    L("\u2022 Read the signal card before you call one. Solo/duo is the server cap."))),
                            Col(
                                Bk("RAID CONTENT",
                                    L("\u2022 Bradley and Heli signals are player-triggered combat events."),
                                    L("\u2022 Raidable Bases are event bases, not normal player bases."),
                                    L("\u2022 Read the difficulty before you start one.")),
                                Bk("HELP PAGES",
                                    L("\u2022 /hordehelp \u2014 Hordes rules"),
                                    L("\u2022 /rbinfo \u2014 raidable bases"),
                                    L("\u2022 /pvpinfo \u2014 where PvP is allowed")))
                        }
                    },
                    new Tab
                    {
                        Title = "Hordes",
                        Commands = new List<string> { "hordehelp", "hordeshelp" },
                        Columns = new List<Column>
                        {
                            Col(Bk("HORDES",
                                L("\u2022 Hordes are Defendable Homes style wave events. Build smart, check your foundations, then try not to become part of the furniture."),
                                L("\u2022 Your Defendable Home must be built on normal terrain using owned square or triangle foundations."),
                                L("\u2022 Foundations must belong to you or your team. Max team size is 2."),
                                L("\u2022 You must be inside the Tool Cupboard area of the house when checking."),
                                L("\u2022 Invalid areas include monuments, cliffs, mountains, clutter or decor terrain, and bad topology."),
                                L("\u2022 Do not build too close to another active Defendable Homes event."),
                                L("\u2022 Use /checkfoundations to check all foundations for the event."),
                                L("\u2022 \u2298 You are not the foundation owner.", "muted"),
                                L("\u2022 \u229D Foundation height or depth does not match.", "muted"),
                                L("\u2022 \u229B Terrain topology is invalid. Prohibited: Cliff, Cliffside, Decor, Building, Monument, Clutter, Mountain.", "muted"),
                                L("\u2022 \u25C9 Foundation is within 40m of a custom monument.", "muted"),
                                L("\u2022 Bring ammo, meds, armor, and room in your inventory."),
                                L("\u2022 Do not drag hordes into player bases, vendors, safe builds, or random bystanders."),
                                L("\u2022 Hordes are events, so they are PvP. The rest of the map follows the weekend window and Purge."),
                                L("\u2022 Event loot is public. Base storage and sleepers stay protected.")))
                        }
                    },
                    new Tab
                    {
                        Title = "Raidable Bases",
                        Commands = new List<string> { "rbinfo", "raidablebasesinfo" },
                        Columns = new List<Column>
                        {
                            Col(Bk("RAIDABLE BASES",
                                L("Unlock times below are from the existing server guide; check actual raid availability in game.", "muted"),
                                L("\u2022 Raidable Bases are event bases. They are not player bases."),
                                L("\u2022 Player bases stay protected outside the PvP weekend and Purge."),
                                L("\u2022 Easy: available right away for everyone."),
                                L("\u2022 Medium: 24h after wipe. VIP: 12h."),
                                L("\u2022 Hard: 72h after wipe. VIP: 48h."),
                                L("\u2022 Expert: 120h after wipe. VIP: 96h."),
                                L("\u2022 Nightmare: 168h after wipe. VIP: 144h."),
                                L("\u2022 Do not interfere with another player's PvE raid unless the event rules allow it."),
                                L("\u2022 PvP raid bases, the weekend window, and Purge are different. Read the card."),
                                L("\u2022 If you started it, finish it.")))
                        }
                    },
                    new Tab
                    {
                        Title = "PvP Zones",
                        Commands = new List<string> { "pvpinfo", "pvpzonesinfo" },
                        Columns = new List<Column>
                        {
                            Col(Bk("WHERE PVP IS ON",
                                L("\u2022 Monuments are always PvP.", "warn"),
                                L("\u2022 Events are always PvP. A dome only appears over an event.", "warn"),
                                L("\u2022 PvP weekend: Friday 8:00 PM to Monday 3:00 AM Eastern. Raiding is allowed."),
                                L("\u2022 Paid shield: look at your TC and use /raidredeem 6h, /raidredeem 1d, or /raidredeem weekend. Time counts down only on that weekend."),
                                L("\u2022 Purge: Tuesday of wipe week at 2:00 PM Eastern until the Thursday wipe. Raiding is allowed."),
                                L("\u2022 Outside those, do not attack players or raid bases."),
                                L("\u2022 Home shows which of PVE, PVP, or PURGE is on right now.")))
                        }
                    },
                    new Tab { Title = "World events", Columns = new List<Column> { Col(Bk("WORLD ENCOUNTERS", L("Convoy: moving road encounter; watch event notices and map markers."), L("Armored Train: train combat encounter; check announcement for location."), L("Bradley Drops and Heli Signals: player-triggered encounters; check signal tier before use."), L("Dungeon Events: dungeon combat encounters."), L("Island Storm: storm event; follow warnings."), L("Scrap Worm: event encounter; follow map and chat notices."), L("Survival Arena: arena event; follow event registration instructions."), L("Traffic Drivers: road encounters."), L("Hide and Seek: announced search event."), L("Exact timers, tiers and loot depend on current configuration."))) } }
                }
            };
        }

        private static Page VipPage()
        {
            return new Page
            {
                Id = "vip",
                Title = "VIP",
                Commands = new List<string> { "vip", "vipinfo" },
                Tabs = new List<Tab>
                {
                    new Tab
                    {
                        Title = "Perks",
                        Commands = new List<string> { "vip", "vipinfo" },
                        Columns = new List<Column>
                        {
                            Col(Bk("VIP",
                                L("Listed tier benefits are from the existing server guide; current permissions and settings determine access.", "muted"),
                                L("\u2022 Permanent \u2014 one donation", "accent"),
                                L("\u2022 Kept unless you break the rules."),
                                L("\u2022 4 /home slots instead of 3."),
                                L("\u2022 Reduced /home cooldown: 5 seconds, down from 10."),
                                L("\u2022 Home teleport has no RP cost."),
                                L("\u2022 Can set a home on your tugboat."),
                                L("\u2022 Queue skip and a 5-minute reconnect hold."),
                                L("\u2022 1.1\u00D7 RP activity multiplier."),
                                L("\u2022 HeliSignals reward multiplier: 1.25\u00D7."),
                                L("\u2022 Bradley signal cooldown: 50 min."),
                                L("\u2022 ChestStacks: 5 stacks instead of 3."),
                                L("\u2022 Hackable crates unlock in 2.5 minutes."),
                                L("\u2022 No decay on personal boats and tugboats."),
                                L("\u2022 4-module car chassis access in the RP shop."),
                                L("\u2022 Claim VIP kits from the shop Kits tab."),
                                L("\u2022 Medium raids: 12h after wipe (default 24h)."),
                                L("\u2022 Hard raids: 48h after wipe (default 72h)."),
                                L("\u2022 Expert raids: 96h after wipe (default 120h)."),
                                L("\u2022 Nightmare raids: 144h after wipe (default 168h)."))),
                            Col(Bk("VIPx",
                                L("\u2022 Monthly", "accent"),
                                L("\u2022 A monthly subscription."),
                                L("\u2022 5 /home slots instead of 3."),
                                L("\u2022 No /home cooldown."),
                                L("\u2022 Home teleport has no RP cost."),
                                L("\u2022 Can set a home on your tugboat."),
                                L("\u2022 Can use /tug. The license is free."),
                                L("\u2022 Queue skip and a 5-minute reconnect hold."),
                                L("\u2022 1.1\u00D7 RP activity multiplier."),
                                L("\u2022 HeliSignals reward multiplier: 1.5\u00D7."),
                                L("\u2022 Bradley signal cooldown: 30 min."),
                                L("\u2022 ChestStacks: 5 stacks instead of 3."),
                                L("\u2022 Hackable crates unlock in 60 seconds."),
                                L("\u2022 No decay on personal boats and tugboats."),
                                L("\u2022 4-module car chassis access in the RP shop."),
                                L("\u2022 VIPx shop tools. Claim kits from the shop Kits tab."),
                                L("\u2022 Same early raids as VIP: Medium 12h, Hard 48h, Expert 96h, Nightmare 144h.")))
                        }
                    },
                    new Tab
                    {
                        Title = "Donate",
                        Commands = new List<string> { "viphelp", "donationinfo", "donateinfo" },
                        Columns = new List<Column>
                        {
                            Col(Bk("HOW TO GET VIP",
                                L("\u2022 VIP is permanent after one donation, unless you break the rules.", "accent"),
                                L("\u2022 VIPx is monthly.", "accent"),
                                L("\u2022 It is donation-supported, and it is not fully automatic yet."),
                                L("\u2022 Donate through the server store link in Discord."),
                                L("\u2022 After donating, post in the donation channel."),
                                L("\u2022 Include your in-game name so an admin can apply the right group."),
                                L("\u2022 Discord: discord.gg/dFmeweQmsy"),
                                L("\u2022 /vip opens this page."),
                                L("\u2022 VIP is convenience. Core content stays playable for everyone.", "muted")))
                        }
                    }
                }
            };
        }

        private static Page DiscordPage()
        {
            return new Page { Id = "discord", Title = "Discord", Layout = "discord", Commands = new List<string> { "discord", "discordinfo" }, Tabs = new List<Tab> {
                new Tab { Title = "Discord", DiscordTitle = "JOIN NIGHTSHADE", DiscordInvite = "discord.gg/dFmeweQmsy", DiscordQr = "", DiscordLines = new List<Line> {
                    L("Wipe notices, events, giveaways, server support and donation information are posted in Discord."),
                    L("Use the invite in the right-hand card, or scan the QR image if configured."),
                    L("Rules and current event announcements override outdated screenshots.", "muted")
                } }
            } };
        }

        private static Block Bk(string heading, params Line[] lines)
        {
            return new Block { Heading = heading, Lines = new List<Line>(lines) };
        }

        private static Column Col(params Block[] blocks)
        {
            return new Column { Blocks = new List<Block>(blocks) };
        }

        private static Line L(string text, string tone = "body")
        {
            return new Line { Text = text, Tone = tone };
        }
    }
}
