using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Oxide.Plugins
{
    [Info("Nightshade Purge Status", "Nightshade", "1.1.4")]
    [Description("Wipe-week purge window plus a manual toggle: status API, join notice, and an AdvancedStatus bar while a manual purge is on.")]
    public class NightshadePurgeStatus : RustPlugin
    {
        [PluginReference] private Plugin AdvancedStatus;
        [PluginReference] private Plugin TruePVE;
        [PluginReference] private Plugin NightshadePVPWeekend;

        private const string PermAdmin = "nightshadepurgestatus.admin";
        private const string BarId = "NightshadePurge";
        private const string DataPath = "Nightshade/NightshadePurgeStatus";

        private PurgeData _data;
        private Timer _endTimer;
        private Timer _scheduleTimer;
        private bool _announcedEffective;
        // "purge" after this plugin has applied the purge profile, "off" after it has restored, null until the first decision.
        private string _truePveDrive;
        private bool _scheduleReady;
        private DateTime _rulesetCheckedUtc = DateTime.MinValue;
        private bool _rulesetIsPurge;
        private Dictionary<string, object> _stateCache;
        private DateTime _stateCachedUtc = DateTime.MinValue;

        #region Data

        private class PurgeData
        {
            public bool Active;
            public double StartTime;
            public double EndTime;
            public string PreviousTruePveRuleset;
            // True after this plugin writes the purge profile, so a restart mid-window can restore the right profile later.
            public bool TruePveOwned;
        }

        private void SaveData() => Interface.Oxide.DataFileSystem.WriteObject(DataPath, _data);

        private void LoadData()
        {
            _data = Interface.Oxide.DataFileSystem.ReadObject<PurgeData>(DataPath) ?? new PurgeData();
        }

        #endregion

        #region Config

        private PluginConfig _config;

        private class PluginConfig
        {
            [JsonProperty("Chat/console command")]
            public string Command = "purge";

            [JsonProperty("Join message (use {time} for remaining time)")]
            public string JoinMessage = "<color=#FF2D75>[Purge]</color> The purge is <color=#FF3B3B>ACTIVE</color> until end of wipe! <color=#FFAA00>{time}</color> remaining \u2014 no mercy.";

            [JsonProperty("Broadcast message on start (use {time} for remaining time)")]
            public string StartBroadcast = "<color=#FF2D75>[Purge]</color> The purge has begun! Chaos reigns for the next <color=#FFAA00>{time}</color>.";

            [JsonProperty("Broadcast message on end")]
            public string StopBroadcast = "<color=#FF2D75>[Purge]</color> The purge has ended.";

            [JsonProperty("Bar text")]
            public string BarText = "PURGE";

            [JsonProperty("Bar order (position among other AdvancedStatus bars)")]
            public int BarOrder = 50;

            [JsonProperty("Bar background color")]
            public string BarMainColor = "#000000";

            [JsonProperty("Bar progress fill color")]
            public string BarProgressColor = "#8B0000";

            [JsonProperty("Bar text color")]
            public string BarTextColor = "#FF0000";

            [JsonProperty("Bar subtext (countdown) color")]
            public string BarSubTextColor = "#FF0000";

            [JsonProperty("Bar local image name (blank = use AdvancedStatus default)")]
            public string BarImage = "";

            [JsonProperty("Use filling progress bar (false = plain countdown text)")]
            public bool UseProgress = false;

            [JsonProperty("Sync TruePVE default ruleset with purge state")]
            public bool SyncTruePve = true;

            [JsonProperty("TruePVE ruleset name to switch to when purge starts")]
            public string TruePvePurgeRuleset = "purge";

            [JsonProperty("TruePVE config file path (blank = auto-detect oxide/config/TruePVE.json)")]
            public string TruePveConfigPath = "";

            // The window NightshadeInfo already shows: Tuesday of wipe week (2 days
            // before the first Thursday) at 14:00 America/New_York, until that wipe.
            [JsonProperty("Automatic purge enabled")]
            public bool AutomaticPurge = true;

            [JsonProperty("Automatic purge time zone id")]
            public string AutomaticTimeZoneId = "America/New_York";

            [JsonProperty("Wipe weekday")]
            public string WipeWeekday = "Thursday";

            [JsonProperty("Wipe ordinal in month (0 = every week, 1 = first)")]
            public int WipeOrdinal = 1;

            [JsonProperty("Wipe hour")]
            public int WipeHour = 14;

            [JsonProperty("Wipe minute")]
            public int WipeMinute = 0;

            [JsonProperty("Days before wipe")]
            public int DaysBeforeWipe = 2;

            [JsonProperty("Automatic purge start hour")]
            public int AutomaticStartHour = 14;

            [JsonProperty("Automatic purge start minute")]
            public int AutomaticStartMinute = 0;

            // Manual /purge start still follows "Sync TruePVE default ruleset with purge state".
            [JsonProperty("Switch TruePVE to the purge ruleset during the automatic window")]
            public bool AutoSwitchTruePve = true;
        }

        protected override void LoadDefaultConfig() => _config = new PluginConfig();

        protected override void LoadConfig()
        {
            base.LoadConfig();
            JObject raw = null;
            try { raw = Config.ReadObject<JObject>(); }
            catch { raw = null; }
            try
            {
                _config = Config.ReadObject<PluginConfig>();
                if (_config == null) throw new Exception();
            }
            catch
            {
                PrintWarning("Config file is corrupt, creating a new one.");
                LoadDefaultConfig();
            }
            FillScheduleDefaults(raw, _config);
            SaveConfig();
        }

        // Missing keys keep the wipe-week window. An explicit 0 stays 0 (every week).
        private static void FillScheduleDefaults(JObject raw, PluginConfig config)
        {
            if (config == null) return;
            if (raw == null || raw["Automatic purge enabled"] == null) config.AutomaticPurge = true;
            if (raw == null || raw["Automatic purge time zone id"] == null || string.IsNullOrEmpty(config.AutomaticTimeZoneId))
                config.AutomaticTimeZoneId = "America/New_York";
            if (raw == null || raw["Wipe weekday"] == null || string.IsNullOrEmpty(config.WipeWeekday))
                config.WipeWeekday = "Thursday";
            if (raw == null || raw["Wipe ordinal in month (0 = every week, 1 = first)"] == null)
                config.WipeOrdinal = 1;
            if (raw == null || raw["Wipe hour"] == null) config.WipeHour = 14;
            if (raw == null || raw["Wipe minute"] == null) config.WipeMinute = 0;
            if (raw == null || raw["Days before wipe"] == null) config.DaysBeforeWipe = 2;
            if (raw == null || raw["Automatic purge start hour"] == null) config.AutomaticStartHour = 14;
            if (raw == null || raw["Automatic purge start minute"] == null) config.AutomaticStartMinute = 0;
            if (raw == null || raw["Switch TruePVE to the purge ruleset during the automatic window"] == null)
                config.AutoSwitchTruePve = true;
            if (config.WipeOrdinal < 0) config.WipeOrdinal = 0;
            if (config.WipeOrdinal > 5) config.WipeOrdinal = 5;
            if (config.DaysBeforeWipe < 0) config.DaysBeforeWipe = 0;
            config.WipeHour = ClampInt(config.WipeHour, 0, 23);
            config.WipeMinute = ClampInt(config.WipeMinute, 0, 59);
            config.AutomaticStartHour = ClampInt(config.AutomaticStartHour, 0, 23);
            config.AutomaticStartMinute = ClampInt(config.AutomaticStartMinute, 0, 59);
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        protected override void SaveConfig() => Config.WriteObject(_config);

        #endregion

        #region Hooks

        private void Init()
        {
            permission.RegisterPermission(PermAdmin, this);
            LoadData();
            cmd.AddChatCommand(_config.Command, this, nameof(CmdPurgeChat));
            cmd.AddConsoleCommand(_config.Command, this, nameof(CmdPurgeConsole));
        }

        private void OnServerInitialized()
        {
            if (_data.Active)
            {
                double remaining = _data.EndTime - Network.TimeEx.currentTimestamp;
                if (remaining <= 0)
                    EndPurge(false);
                else
                {
                    ScheduleEndTimer(remaining);
                    ApplyBarToAll();
                }
            }

            // Hooks stay quiet on this pass. Other plugins poll the API for a purge
            // that was already open when this plugin loaded.
            RefreshSchedule(false);
            _scheduleTimer = timer.Every(15f, () => RefreshSchedule(true));
        }

        private void Unload()
        {
            _endTimer?.Destroy();
            _scheduleTimer?.Destroy();
            RemoveBar();
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            if (!_data.Active) return;
            timer.Once(2f, () =>
            {
                if (player == null || !player.IsConnected) return;
                SendPurgeJoinMessage(player);
                ApplyBar(player);
            });
        }

        // Reapply bars if AdvancedStatus reloads/loads after we're already running
        private void OnAdvancedStatusLoaded()
        {
            if (_data.Active) ApplyBarToAll();
        }

        // CUI can get wiped on respawn - make sure the bar comes back so it's always visible
        private void OnPlayerRespawned(BasePlayer player)
        {
            if (!_data.Active || player == null) return;
            timer.Once(1f, () =>
            {
                if (player == null || !player.IsConnected) return;
                ApplyBar(player);
            });
        }

        #endregion

        #region Commands

        private void CmdPurgeChat(BasePlayer player, string command, string[] args)
        {
            if (!IsAdmin(player))
            {
                SendReply(player, "You don't have permission to use this command.");
                return;
            }
            HandleCommand(args, msg => SendReply(player, msg));
        }

        private void CmdPurgeConsole(ConsoleSystem.Arg arg)
        {
            BasePlayer caller = arg.Connection != null ? arg.Connection.player as BasePlayer : null;
            if (caller != null && !IsAdmin(caller))
            {
                arg.ReplyWith("No permission.");
                return;
            }
            string[] args = arg.Args != null ? arg.Args.Select(a => a.ToString()).ToArray() : Array.Empty<string>();
            HandleCommand(args, arg.ReplyWith);
        }

        private bool IsAdmin(BasePlayer player)
        {
            if (player == null) return true; // server console
            return player.IsAdmin || permission.UserHasPermission(player.UserIDString, PermAdmin);
        }

        private void HandleCommand(string[] args, Action<string> reply)
        {
            if (args == null || args.Length == 0)
            {
                reply(UsageText());
                return;
            }

            switch (args[0].ToLower())
            {
                case "start":
                {
                    double endTimestamp;
                    bool hasManualArg = args.Length >= 2
                        && !string.Equals(args[1], "auto", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(args[1], "thursday", StringComparison.OrdinalIgnoreCase);

                    if (hasManualArg)
                    {
                        double manualSeconds = ParseDuration(args[1]);
                        if (manualSeconds <= 0) { reply("Couldn't parse that duration. Try 5d, 12h, 2d6h, 30m, or omit for auto (next Thursday 2pm ET)."); return; }
                        endTimestamp = Network.TimeEx.currentTimestamp + manualSeconds;
                    }
                    else
                    {
                        endTimestamp = GetNextThursday2pmEasternUnix(DateTime.UtcNow);
                    }

                    StartPurge(endTimestamp);
                    double remaining = endTimestamp - Network.TimeEx.currentTimestamp;
                    reply($"Purge started. Ends {FormatAbsoluteEastern(endTimestamp)} ({FormatTimeSpan(remaining)} remaining).");
                    break;
                }

                case "extend":
                    if (!_data.Active) { reply("Purge isn't active."); return; }
                    if (args.Length < 2) { reply($"Usage: /{_config.Command} extend <duration>"); return; }
                    double extra = ParseDuration(args[1]);
                    if (extra <= 0) { reply("Couldn't parse that duration."); return; }
                    ExtendPurge(extra);
                    reply($"Purge extended by {FormatTimeSpan(extra)}. New remaining time: {FormatTimeSpan(_data.EndTime - Network.TimeEx.currentTimestamp)}.");
                    break;

                case "stop":
                    if (!_data.Active) { reply("Purge isn't active."); return; }
                    EndPurge(true);
                    reply("Purge ended.");
                    break;

                case "status":
                    reply(StatusText());
                    break;

                default:
                    reply(UsageText());
                    break;
            }
        }

        private string UsageText() => $"Usage: /{_config.Command} start [duration] | extend <duration> | stop | status  (start with no duration = auto, ends next Thursday 2pm ET)";

        #endregion

        #region Purge Logic

        private void StartPurge(double endTimestamp)
        {
            _endTimer?.Destroy();
            double now = Network.TimeEx.currentTimestamp;
            _data.Active = true;
            _data.StartTime = now;
            _data.EndTime = endTimestamp;

            SaveData();
            // One write and one TruePVE reload when this start is what turns purge ownership on.
            SyncTruePveDrive();
            SaveData();
            _stateCachedUtc = DateTime.MinValue;

            double remaining = endTimestamp - now;
            ScheduleEndTimer(remaining);
            ApplyBarToAll();
            Broadcast(_config.StartBroadcast.Replace("{time}", FormatTimeSpan(remaining)));
            _announcedEffective = true;
            Interface.CallHook("OnPurgeStarted", endTimestamp);
        }

        private void ExtendPurge(double extraSeconds)
        {
            _data.EndTime += extraSeconds;
            SaveData();
            double remaining = _data.EndTime - Network.TimeEx.currentTimestamp;
            ScheduleEndTimer(remaining);
            ApplyBarToAll();
        }

        private void EndPurge(bool announce)
        {
            _endTimer?.Destroy();
            _data.Active = false;

            SaveData();
            // Keeps the purge profile when the wipe-week window is still open. Restores once when it is not.
            SyncTruePveDrive();
            SaveData();
            _stateCachedUtc = DateTime.MinValue;

            RemoveBar();

            if (announce)
                Broadcast(_config.StopBroadcast);
            // A manual stop does not cancel the wipe-week window. Remember the
            // combined state so the schedule timer does not immediately start it again.
            _announcedEffective = IsEffectiveActive();
            Interface.CallHook("OnPurgeEnded");
        }


        #region API
        // API_IsPurgeActive() -> bool
        //     Manual /purge only.
        // API_IsPurgePeriod() -> bool
        //     True when the manual purge, the wipe-week window, or the TruePVE purge ruleset is on.
        // API_GetPurgeState() -> Dictionary
        //     active, manual, scheduled, ruleset (bool), source (string),
        //     startUnix, endUnix, wipeUnix (double, unix seconds; 0 when unknown)
        // API_GetPurgeEndTimestamp() -> double unix seconds of the manual purge, or 0 when that toggle is off
        // API_GetActiveRulesetOverride() -> string
        //     Purge ruleset name while this plugin owns TruePVE (manual sync, or the automatic
        //     window when that switch is on). Null otherwise. NightshadePVPWeekend yields on this
        //     and does not write its own profile until it becomes null.
        // Hooks: OnPurgeStarted(double endUnixTimestamp), OnPurgeEnded()
        // Hooks fire when a manual purge starts or ends, and when the combined period
        // opens or closes on the schedule timer. They do not fire for a period that
        // was already open when this plugin loaded. Poll the API for that.

        [HookMethod("API_IsPurgeActive")]
        public bool API_IsPurgeActive() => _data != null && _data.Active;

        [HookMethod("API_IsPurgePeriod")]
        public bool API_IsPurgePeriod() => IsEffectiveActive();

        [HookMethod("API_GetPurgeState")]
        public Dictionary<string, object> API_GetPurgeState() => new Dictionary<string, object>(BuildState(false));

        [HookMethod("API_GetPurgeEndTimestamp")]
        public double API_GetPurgeEndTimestamp() => _data != null && _data.Active ? _data.EndTime : 0d;

        [HookMethod("API_GetActiveRulesetOverride")]
        public string API_GetActiveRulesetOverride()
        {
            if (!WantsPurgeRuleset()) return null;
            return _config.TruePvePurgeRuleset;
        }

        #endregion

        private void ScheduleEndTimer(double seconds)
        {
            _endTimer?.Destroy();
            _endTimer = timer.Once((float)Math.Max(1, seconds), () => EndPurge(true));
        }

        private void Broadcast(string message)
        {
            foreach (var player in BasePlayer.activePlayerList)
                SendReply(player, message);
        }

        private void SendPurgeJoinMessage(BasePlayer player)
        {
            double remaining = _data.EndTime - Network.TimeEx.currentTimestamp;
            SendReply(player, _config.JoinMessage.Replace("{time}", FormatTimeSpan(remaining)));
        }

        #endregion

        #region AdvancedStatus Bar

        private void ApplyBarToAll()
        {
            if (AdvancedStatus == null) return;
            foreach (var player in BasePlayer.activePlayerList)
                ApplyBar(player);
        }

        private void RemoveBar()
        {
            if (AdvancedStatus == null)
            {
                PrintWarning("AdvancedStatus isn't loaded - can't remove the purge bar.");
                return;
            }

            foreach (var player in BasePlayer.activePlayerList)
                AdvancedStatus.Call("DeleteBar", player.userID.Get(), BarId, Name);

            // Safety net in case a bar exists for someone not currently in activePlayerList
            AdvancedStatus.Call("DeleteAllBars", Name);
        }

        private void ApplyBar(BasePlayer player)
        {
            if (AdvancedStatus == null || player == null || !player.IsConnected) return;
            if ((bool?)AdvancedStatus.Call("IsReady") != true) return;

            var parameters = new Dictionary<string, object>
            {
                { "Id", BarId },
                { "BarType", _config.UseProgress ? "TimeProgressCounter" : "TimeCounter" },
                { "Plugin", Name },
                { "Category", "Purge" },
                { "Order", _config.BarOrder },
                { "Text", _config.BarText },
                { "Text_Color", _config.BarTextColor },
                { "SubText_Color", _config.BarSubTextColor },
                { "Main_Color", _config.BarMainColor },
                { "Progress_Color", _config.BarProgressColor },
                { "TimeStampStart", _data.StartTime },
                { "TimeStamp", _data.EndTime },
            };

            if (!string.IsNullOrEmpty(_config.BarImage))
                parameters["Image_Local"] = _config.BarImage;

            AdvancedStatus.Call("CreateBar", player.userID.Get(), parameters);
        }

        #endregion

        #region TruePVE Sync

        private string GetTruePveConfigPath()
        {
            if (!string.IsNullOrEmpty(_config.TruePveConfigPath))
                return _config.TruePveConfigPath;

            return Path.Combine(Interface.Oxide.ConfigDirectory, "TruePVE.json");
        }

        // Manual /purge with sync, or the wipe-week window when the automatic switch is on.
        // A ruleset that merely happens to be named purge does not count, or this would never turn off.
        private bool WantsPurgeRuleset()
        {
            if (_config == null || string.IsNullOrEmpty(_config.TruePvePurgeRuleset)) return false;
            if (_data != null && _data.Active && _config.SyncTruePve) return true;
            if (!_config.AutomaticPurge || !_config.AutoSwitchTruePve) return false;
            DateTime now = DateTime.UtcNow;
            DateTime startUtc;
            DateTime wipeUtc;
            return TryWindow(now, out startUtc, out wipeUtc) && now >= startUtc && now < wipeUtc;
        }

        // Called from the 15s schedule tick and from /purge start and stop.
        // Returns immediately when ownership did not change, so TruePVE is not reloaded on a steady tick.
        private void SyncTruePveDrive()
        {
            bool want = WantsPurgeRuleset();
            if (want)
            {
                if (_truePveDrive == "purge") return;
                if (!ApplyPurgeRuleset()) return;
                _truePveDrive = "purge";
                return;
            }
            bool owned = _truePveDrive == "purge" || (_truePveDrive == null && _data != null && _data.TruePveOwned);
            if (!owned)
            {
                _truePveDrive = "off";
                return;
            }
            if (!RestoreNonPurgeRuleset()) return;
            _truePveDrive = "off";
        }

        private bool ApplyPurgeRuleset()
        {
            if (_data == null) _data = new PurgeData();
            string purgeName = _config.TruePvePurgeRuleset;
            // Remember the profile we are leaving before the reload, so a crash mid-write can still restore it.
            string current = ReadDefaultRuleset();
            bool ownedBefore = _data.TruePveOwned;
            string previousBefore = _data.PreviousTruePveRuleset;
            if (!string.IsNullOrEmpty(current) && !string.Equals(current, purgeName, StringComparison.OrdinalIgnoreCase))
                _data.PreviousTruePveRuleset = current;
            _data.TruePveOwned = true;
            if (ownedBefore != _data.TruePveOwned || previousBefore != _data.PreviousTruePveRuleset)
                SaveData();
            bool changed;
            if (!TryWriteTruePve(purgeName, true, out _, out changed)) return false;
            string path = GetTruePveConfigPath();
            if (changed)
                Puts("TruePVE Default RuleSet -> " + purgeName + " (" + path + ") and reloaded TruePVE.");
            else
                Puts("TruePVE already on " + purgeName + " (" + path + "). No reload.");
            return true;
        }

        private bool RestoreNonPurgeRuleset()
        {
            string target = RestoreRulesetName();
            bool changed;
            if (!TryWriteTruePve(target, false, out _, out changed)) return false;
            if (_data != null)
            {
                _data.TruePveOwned = false;
                _data.PreviousTruePveRuleset = null;
                SaveData();
            }
            string path = GetTruePveConfigPath();
            if (changed)
                Puts("TruePVE Default RuleSet restored to " + target + " (" + path + ") and reloaded TruePVE.");
            else
                Puts("TruePVE already on " + target + " (" + path + "). No reload.");
            return true;
        }

        // NightshadePVPWeekend's effective ruleset includes the full-weekend force.
        // That is the profile to put back: weekend name while that mode is on, otherwise its weekday profile.
        private string RestoreRulesetName()
        {
            string purgeName = _config == null ? "" : _config.TruePvePurgeRuleset;
            Plugin weekend = WeekendPlugin();
            if (weekend != null)
            {
                try
                {
                    object raw = weekend.Call("API_GetWeekend");
                    var dict = raw as System.Collections.IDictionary;
                    if (dict != null && dict.Contains("ruleset") && dict["ruleset"] != null)
                    {
                        string name = dict["ruleset"] as string;
                        if (string.IsNullOrEmpty(name)) name = dict["ruleset"].ToString();
                        if (!string.IsNullOrEmpty(name) && !string.Equals(name, purgeName, StringComparison.OrdinalIgnoreCase))
                            return name;
                    }
                }
                catch (Exception ex)
                {
                    PrintWarning("Could not read NightshadePVPWeekend's ruleset: " + ex.Message);
                }
            }
            if (_data != null && !string.IsNullOrEmpty(_data.PreviousTruePveRuleset)
                && !string.Equals(_data.PreviousTruePveRuleset, purgeName, StringComparison.OrdinalIgnoreCase))
                return _data.PreviousTruePveRuleset;
            return "default";
        }

        private Plugin WeekendPlugin()
        {
            if (NightshadePVPWeekend != null && NightshadePVPWeekend.IsLoaded) return NightshadePVPWeekend;
            Plugin found = plugins.Find("NightshadePVPWeekend");
            if (found != null && found.IsLoaded) return found;
            found = plugins.Find("NightshadeRaidProtection");
            if (found != null && found.IsLoaded) return found;
            return null;
        }

        private string TruePveStatusSentence()
        {
            string purgeName = _config == null || string.IsNullOrEmpty(_config.TruePvePurgeRuleset) ? "purge" : _config.TruePvePurgeRuleset;
            string path = GetTruePveConfigPath();
            string fileName = ReadDefaultRuleset();
            string file = fileName == null ? "unreadable" : (fileName.Length == 0 ? "(blank)" : fileName);
            string drive = WantsPurgeRuleset() ? "driving " + purgeName : "not driving";
            return "TruePVE " + drive + ". File Default RuleSet " + file + " (" + path + ").";
        }

        private string ReadDefaultRuleset()
        {
            try
            {
                string path = GetTruePveConfigPath();
                if (!File.Exists(path)) return null;
                JObject json = JObject.Parse(File.ReadAllText(path));
                JToken token = json["Default RuleSet"];
                if (token == null || token.Type == JTokenType.Null) return "";
                return token.Type == JTokenType.String ? (string)token : token.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Writes Default RuleSet in configs/TruePVE.json (or the configured path) and reloads TruePVE
        // only when the file changed. installBody adds the purge profile when that name is missing.
        private bool TryWriteTruePve(string newRuleset, bool installBody, out string previousRuleset, out bool changed)
        {
            previousRuleset = null;
            changed = false;
            if (string.IsNullOrEmpty(newRuleset)) return false;
            string path = GetTruePveConfigPath();
            if (TruePVE == null || !TruePVE.IsLoaded)
                PrintWarning("TruePVE doesn't appear to be loaded - updating its config anyway, but the reload may not take effect.");
            try
            {
                if (!File.Exists(path))
                {
                    PrintWarning("TruePVE config not found at " + path + " - skipping ruleset sync. Set 'TruePVE config file path' in config if it lives somewhere else.");
                    return false;
                }
                JObject json = JObject.Parse(File.ReadAllText(path));
                JToken token = json["Default RuleSet"];
                if (token == null)
                {
                    PrintWarning("Couldn't find 'Default RuleSet' in TruePVE's config - skipping ruleset sync.");
                    return false;
                }
                previousRuleset = token.Type == JTokenType.String ? (string)token : token.ToString();
                bool bodyAdded = installBody && EnsurePurgeProfile(json, newRuleset);
                bool defaultChanged = !string.Equals(previousRuleset, newRuleset, StringComparison.Ordinal);
                if (!bodyAdded && !defaultChanged) return true;
                json["Default RuleSet"] = newRuleset;
                File.WriteAllText(path, json.ToString(Formatting.Indented));
                changed = true;
                ReloadTruePve();
                return true;
            }
            catch (Exception ex)
            {
                PrintWarning("Failed to update TruePVE config: " + ex.Message);
                return false;
            }
        }

        // Same profile the manual path selects by name. Installed only when RuleSets has no entry with that name.
        private static bool EnsurePurgeProfile(JObject json, string rulesetName)
        {
            bool changed = false;
            JArray sets = json["RuleSets"] as JArray;
            if (sets == null)
            {
                sets = new JArray();
                json["RuleSets"] = sets;
                changed = true;
            }
            bool found = false;
            for (int i = 0; i < sets.Count; i++)
            {
                JObject entry = sets[i] as JObject;
                if (entry == null) continue;
                JToken name = entry["name"];
                if (name != null && name.Type == JTokenType.String && string.Equals((string)name, rulesetName, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                var body = new JObject();
                body["name"] = rulesetName;
                body["enabled"] = true;
                body["defaultAllowDamage"] = true;
                body["flags"] = "";
                body["rules"] = new JArray(
                    "players can hurt players",
                    "players can hurt buildings",
                    "players can hurt deployables",
                    "players can hurt doors",
                    "players can hurt traps",
                    "players cannot hurt storages");
                sets.Add(body);
                changed = true;
            }
            JObject mappings = json["Mappings"] as JObject;
            if (mappings != null && mappings[rulesetName] == null)
            {
                mappings[rulesetName] = rulesetName;
                changed = true;
            }
            return changed;
        }

        private void ReloadTruePve()
        {
            Server.Command("c.reload TruePVE");
        }

        #endregion

        #region Schedule

        private void RefreshSchedule(bool announce)
        {
            // File and reload work happens only when purge ownership changes, including the first look after a restart.
            SyncTruePveDrive();
            Dictionary<string, object> state = BuildState(true);
            bool active = state["active"] is bool flag && flag;
            if (!_scheduleReady || !announce)
            {
                _announcedEffective = active;
                _scheduleReady = true;
                Puts("Purge status: " + state["source"] + (active ? " (active)." : " (not active)."));
                return;
            }
            if (active == _announcedEffective) return;
            _announcedEffective = active;
            double end = state["endUnix"] is double stamp ? stamp : 0d;
            if (active) Interface.CallHook("OnPurgeStarted", end);
            else Interface.CallHook("OnPurgeEnded");
        }

        private bool IsEffectiveActive()
        {
            object value = BuildState(true)["active"];
            return value is bool flag && flag;
        }

        private string StatusText()
        {
            Dictionary<string, object> state = BuildState(true);
            bool active = state["active"] is bool flag && flag;
            bool manual = state["manual"] is bool manualFlag && manualFlag;
            bool scheduled = state["scheduled"] is bool scheduledFlag && scheduledFlag;
            bool ruleset = state["ruleset"] is bool rulesetFlag && rulesetFlag;
            string source = state["source"] as string ?? "off";
            double start = StateDouble(state, "startUnix");
            double end = StateDouble(state, "endUnix");
            double wipe = StateDouble(state, "wipeUnix");
            string manualText = manual
                ? "Manual purge is on (" + FormatTimeSpan(_data.EndTime - Network.TimeEx.currentTimestamp) + " left)."
                : "Manual purge is off.";
            string truePve = TruePveStatusSentence();
            if (!active)
            {
                string next = _config != null && _config.AutomaticPurge && start > 0d ? " Next automatic purge " + FormatWall(start) + "." : "";
                string wipeText = wipe > 0d ? " Wipe " + FormatWall(wipe) + "." : "";
                return "Purge is not active. " + manualText + " Schedule " + (scheduled ? "open" : "waiting") + ", ruleset " + (ruleset ? "purge" : "other") + "." + next + wipeText + " " + truePve;
            }
            string until = wipe > 0d ? " Server wipe " + FormatWall(wipe) + "." : "";
            if (end > 0d) until += " Period ends " + FormatWall(end) + " (" + FormatTimeSpan(end - UnixNow()) + ").";
            return "Purge is active via " + source + "." + until + " " + manualText + " " + truePve;
        }

        private static double StateDouble(Dictionary<string, object> state, string key)
        {
            if (state == null || !state.ContainsKey(key) || state[key] == null) return 0d;
            object value = state[key];
            if (value is double number) return number;
            if (value is float floating) return floating;
            if (value is int integer) return integer;
            if (value is long longer) return longer;
            double parsed;
            return double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : 0d;
        }

        private Dictionary<string, object> BuildState(bool fresh)
        {
            DateTime now = DateTime.UtcNow;
            if (!fresh && _stateCache != null && (now - _stateCachedUtc).TotalSeconds < 2d)
                return _stateCache;

            bool manual = _data != null && _data.Active;
            DateTime startUtc = now;
            DateTime wipeUtc = now;
            bool haveWindow = TryWindow(now, out startUtc, out wipeUtc);
            bool haveWipe = haveWindow || TryWipeUtc(now, out wipeUtc);
            bool inWindow = haveWindow && _config != null && _config.AutomaticPurge && now >= startUtc && now < wipeUtc;
            bool ruleset = RulesetIsPurge(fresh);
            bool active = manual || inWindow || ruleset;
            double wipeUnix = haveWipe ? Unix(wipeUtc) : 0d;
            double startUnix = haveWipe ? Unix(startUtc) : 0d;
            double manualEnd = manual ? _data.EndTime : 0d;
            double endUnix = 0d;
            if (manual && inWindow) endUnix = Math.Max(manualEnd, wipeUnix);
            else if (manual) endUnix = manualEnd;
            else if (inWindow || ruleset) endUnix = wipeUnix;

            var state = new Dictionary<string, object>
            {
                ["active"] = active,
                ["manual"] = manual,
                ["scheduled"] = inWindow,
                ["ruleset"] = ruleset,
                ["source"] = SourceOf(manual, inWindow, ruleset),
                ["startUnix"] = startUnix,
                ["endUnix"] = endUnix,
                ["wipeUnix"] = wipeUnix
            };
            _stateCache = state;
            _stateCachedUtc = now;
            return state;
        }

        private static string SourceOf(bool manual, bool scheduled, bool ruleset)
        {
            if (!manual && !scheduled && !ruleset) return "off";
            var parts = new List<string>();
            if (manual) parts.Add("manual");
            if (scheduled) parts.Add("scheduled");
            if (ruleset) parts.Add("ruleset");
            return string.Join("+", parts);
        }

        private bool RulesetIsPurge(bool fresh)
        {
            DateTime now = DateTime.UtcNow;
            if (!fresh && (now - _rulesetCheckedUtc).TotalSeconds < 5d) return _rulesetIsPurge;
            _rulesetCheckedUtc = now;
            _rulesetIsPurge = false;
            if (_config == null || string.IsNullOrEmpty(_config.TruePvePurgeRuleset)) return false;
            try
            {
                string path = GetTruePveConfigPath();
                if (!File.Exists(path)) return false;
                JObject obj = JObject.Parse(File.ReadAllText(path));
                JToken token = obj["Default RuleSet"];
                string name = token == null || token.Type == JTokenType.Null ? string.Empty : token.ToString().Trim();
                _rulesetIsPurge = string.Equals(name, _config.TruePvePurgeRuleset, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                _rulesetIsPurge = false;
            }
            return _rulesetIsPurge;
        }

        // Wipe instant in UTC. Ordinal 0 is the next weekday. Ordinal 1 is the first of that weekday this month.
        private bool TryWipeUtc(DateTime utcNow, out DateTime wipeUtc)
        {
            wipeUtc = utcNow;
            if (_config == null) return false;
            TimeZoneInfo zone = ResolveZone(_config.AutomaticTimeZoneId);
            DateTime localNow;
            try { localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), zone); }
            catch { return false; }
            DateTime wipeLocal = NextWipeLocal(localNow);
            try { wipeUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(wipeLocal, DateTimeKind.Unspecified), zone); }
            catch { return false; }
            return true;
        }

        private bool TryWindow(DateTime utcNow, out DateTime startUtc, out DateTime wipeUtc)
        {
            startUtc = utcNow;
            if (!TryWipeUtc(utcNow, out wipeUtc) || _config == null) return false;
            TimeZoneInfo zone = ResolveZone(_config.AutomaticTimeZoneId);
            DateTime wipeLocal;
            try { wipeLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(wipeUtc, DateTimeKind.Utc), zone); }
            catch { return false; }
            int days = _config.DaysBeforeWipe < 0 ? 0 : _config.DaysBeforeWipe;
            DateTime startLocal = wipeLocal.Date.AddDays(-days).AddHours(_config.AutomaticStartHour).AddMinutes(_config.AutomaticStartMinute);
            try { startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(startLocal, DateTimeKind.Unspecified), zone); }
            catch { return false; }
            return startUtc < wipeUtc;
        }

        private DateTime NextWipeLocal(DateTime localNow)
        {
            int hour = ClampInt(_config.WipeHour, 0, 23);
            int minute = ClampInt(_config.WipeMinute, 0, 59);
            DayOfWeek day = ParseWeekday(_config.WipeWeekday);
            if (_config.WipeOrdinal <= 0)
            {
                int daysUntil = ((int)day - (int)localNow.DayOfWeek + 7) % 7;
                DateTime weekly = localNow.Date.AddDays(daysUntil).AddHours(hour).AddMinutes(minute);
                if (localNow >= weekly) weekly = weekly.AddDays(7);
                return weekly;
            }
            int year = localNow.Year;
            int month = localNow.Month;
            DateTime candidate = NthWeekday(year, month, day, _config.WipeOrdinal, hour, minute);
            if (localNow >= candidate)
            {
                month++;
                if (month > 12)
                {
                    month = 1;
                    year++;
                }
                candidate = NthWeekday(year, month, day, _config.WipeOrdinal, hour, minute);
            }
            return candidate;
        }

        private static DateTime NthWeekday(int year, int month, DayOfWeek day, int ordinal, int hour, int minute)
        {
            if (ordinal < 1) ordinal = 1;
            if (ordinal > 5) ordinal = 5;
            var first = new DateTime(year, month, 1, hour, minute, 0, DateTimeKind.Unspecified);
            int delta = ((int)day - (int)first.DayOfWeek + 7) % 7;
            DateTime result = first.AddDays(delta + (7 * (ordinal - 1)));
            if (result.Month != month) result = result.AddDays(-7);
            return result;
        }

        private static DayOfWeek ParseWeekday(string name)
        {
            if (string.IsNullOrEmpty(name)) return DayOfWeek.Thursday;
            switch (name.Trim().ToLowerInvariant())
            {
                case "sunday": return DayOfWeek.Sunday;
                case "monday": return DayOfWeek.Monday;
                case "tuesday": return DayOfWeek.Tuesday;
                case "wednesday": return DayOfWeek.Wednesday;
                case "thursday": return DayOfWeek.Thursday;
                case "friday": return DayOfWeek.Friday;
                case "saturday": return DayOfWeek.Saturday;
                default: return DayOfWeek.Thursday;
            }
        }

        private static double Unix(DateTime utc)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        }

        private static double UnixNow()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        private string FormatWall(double unixTimestamp)
        {
            TimeZoneInfo zone = ResolveZone(_config == null ? null : _config.AutomaticTimeZoneId);
            DateTime utc = DateTimeOffset.FromUnixTimeSeconds((long)unixTimestamp).UtcDateTime;
            DateTime local;
            try { local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone); }
            catch { local = utc; }
            return local.ToString("ddd MMM d, h:mm tt", CultureInfo.InvariantCulture) + " " + zone.Id;
        }

        private static TimeZoneInfo ResolveZone(string id)
        {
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
            try
            {
                var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
                var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
                var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2007, 1, 1), new DateTime(9999, 12, 31), TimeSpan.FromHours(1), start, end);
                return TimeZoneInfo.CreateCustomTimeZone("Nightshade-Eastern", TimeSpan.FromHours(-5), "Eastern Time (fallback)", "Eastern Standard Time", "Eastern Daylight Time", new[] { rule });
            }
            catch
            {
                return TimeZoneInfo.CreateCustomTimeZone("Nightshade-Eastern-EST", TimeSpan.FromHours(-5), "Eastern Time (fixed EST)", "EST");
            }
        }

        #endregion

        #region Helpers

        // Parses combined duration strings like "5d", "12h", "2d6h", "90m"
        private static double ParseDuration(string input)
        {
            if (string.IsNullOrEmpty(input)) return 0;
            input = input.Trim().ToLowerInvariant();
            double total = 0;
            var sb = new StringBuilder();

            foreach (char c in input)
            {
                if (char.IsDigit(c) || c == '.')
                {
                    sb.Append(c);
                    continue;
                }

                if (sb.Length == 0) continue;
                double.TryParse(sb.ToString(), out double value);
                sb.Clear();

                switch (c)
                {
                    case 'd': total += value * 86400; break;
                    case 'h': total += value * 3600; break;
                    case 'm': total += value * 60; break;
                    case 's': total += value; break;
                }
            }

            return total;
        }

        private static string FormatTimeSpan(double seconds)
        {
            if (seconds < 0) seconds = 0;
            var ts = TimeSpan.FromSeconds(seconds);
            var parts = new List<string>();
            if (ts.Days > 0) parts.Add($"{ts.Days}d");
            if (ts.Hours > 0) parts.Add($"{ts.Hours}h");
            if (ts.Days == 0 && ts.Minutes > 0) parts.Add($"{ts.Minutes}m");
            if (parts.Count == 0) parts.Add($"{ts.Seconds}s");
            return string.Join(" ", parts);
        }

        // IANA first, then the Windows id, then the same built-in US Eastern zone the HUD uses.
        private static TimeZoneInfo GetEasternTimeZone() => ResolveZone("America/New_York");

        // Returns the unix timestamp for 2:00 PM Eastern on the Thursday of the current
        // Eastern-time week. If that moment has already passed (e.g. starting the purge
        // on a Thursday after 2pm), it rolls forward to the following Thursday.
        private static double GetNextThursday2pmEasternUnix(DateTime utcNow)
        {
            var est = GetEasternTimeZone();
            DateTime nowEastern = TimeZoneInfo.ConvertTimeFromUtc(utcNow, est);

            int daysUntilThursday = ((int)DayOfWeek.Thursday - (int)nowEastern.DayOfWeek + 7) % 7;
            DateTime targetWall = nowEastern.Date.AddDays(daysUntilThursday).AddHours(14);

            if (daysUntilThursday == 0 && nowEastern >= targetWall)
                targetWall = targetWall.AddDays(7);

            DateTime targetUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(targetWall, DateTimeKind.Unspecified), est);
            return new DateTimeOffset(targetUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        }

        private static string FormatAbsoluteEastern(double unixTimestamp)
        {
            var est = GetEasternTimeZone();
            DateTime utc = DateTimeOffset.FromUnixTimeSeconds((long)unixTimestamp).UtcDateTime;
            DateTime eastern = TimeZoneInfo.ConvertTimeFromUtc(utc, est);
            return eastern.ToString("ddd MMM d, h:mm tt") + " ET";
        }

        #endregion
    }
}