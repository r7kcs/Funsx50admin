using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using UnityEngine;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Libraries.Covalence;
using Rust;

namespace Oxide.Plugins
{
    [Info("Funsx50admin", "r7kcs", "1.2.6")]
    [Description("Combined plugin: AdminInfoQuery, BuildingInfo, PlayerStats, CommandScheduler, and WelcomeNotice")]
    public class Funsx50admin : RustPlugin
    {
        #region Permissions
        private const string PermUse = "funsx50admin.use";
        private const string PermInfo = "funsx50admin.info"; // Отдельная привилегия для /in, /ino, /inb
        private const string PermScan = "funsx50admin.scan";
        private const string PermOwner = "funsx50admin.owner";
        private const string PermAuthed = "funsx50admin.authed";
        private const string PermBypass = "funsx50admin.bypass";
        #endregion

        #region Configuration
        private Configuration _config;

        private class ScheduledTask
        {
            [JsonProperty("Время выполнения (ЧЧ:ММ - МСК)")]
            public string Time { get; set; }

            [JsonProperty("Консольная команда")]
            public string Command { get; set; }
        }

        private class Configuration
        {
            [JsonProperty("Радиус поиска ближайших игроков по умолчанию (в метрах)")]
            public float NearPlayersRadius = 500f;

            [JsonProperty(PropertyName = "Command Scan")]
            public string CommandScan { get; set; } = "scan";

            [JsonProperty(PropertyName = "Command Scan Owner")]
            public string CommandOwner { get; set; } = "owner";

            [JsonProperty(PropertyName = "Command Scan Authorized Players")]
            public string CommandAuthed { get; set; } = "authed";

            [JsonProperty("Включить приветственное сообщение при пробуждении")]
            public bool EnableWelcomeMessage { get; set; } = true;

            [JsonProperty("Название сервера в приветствии")]
            public string ServerWelcomeTitle { get; set; } = "RustFun x50";

            [JsonProperty("Расписание команд")]
            public List<ScheduledTask> ScheduledTasks { get; set; } = new List<ScheduledTask>();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) LoadDefaultConfig();
            }
            catch
            {
                LoadDefaultConfig();
            }
            SaveConfig();
        }

        protected override void LoadDefaultConfig()
        {
            _config = new Configuration
            {
                ScheduledTasks = new List<ScheduledTask>
                {
                    new ScheduledTask { Time = "07:30", Command = "say Плановый рестарт сервера в 08:00 по Мск." },
                    new ScheduledTask { Time = "07:40", Command = "restart 1200" }
                }
            };
        }

        protected override void SaveConfig()
        {
            Config.WriteObject(_config);
        }
        #endregion

        #region PlayerStats Data
        private Dictionary<ulong, PlayerData> _playerData = new Dictionary<ulong, PlayerData>();

        class PlayerData
        {
            public string Name;
            public string IP;
            public double TotalHours; 
            [JsonIgnore] public DateTime LoginTime;
        }

        private void LoadData()
        {
            _playerData = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, PlayerData>>("PlayerStats") ?? new Dictionary<ulong, PlayerData>();
            foreach (var player in BasePlayer.activePlayerList)
            {
                OnPlayerConnected(player);
            }
        }

        private void SaveData()
        {
            Interface.Oxide.DataFileSystem.WriteObject("PlayerStats", _playerData);
        }
        #endregion

        #region Scheduler State
        private string lastExecutedMinute = string.Empty;
        #endregion

        #region Initialization & Hooks
        private void Init()
        {
            permission.RegisterPermission(PermUse, this);
            permission.RegisterPermission(PermInfo, this);
            permission.RegisterPermission(PermScan, this);
            permission.RegisterPermission(PermOwner, this);
            permission.RegisterPermission(PermAuthed, this);
            permission.RegisterPermission(PermBypass, this);

            cmd.AddChatCommand(_config.CommandScan, this, CommandChatScan);
            cmd.AddChatCommand(_config.CommandOwner, this, CommandChatOwner);
            cmd.AddChatCommand(_config.CommandAuthed, this, CommandChatAuthed);
            cmd.AddChatCommand("st", this, CmdServerStats);

            LoadData();
        }

        private void OnServerInitialized()
        {
            timer.Every(10f, CheckSchedule);
            Puts("Планировщик команд запущен. Используется Московское время (UTC+3).");
        }

        private void OnServerSave()
        {
            UpdateAllActivePlayers();
            SaveData();
        }

        private void Unload()
        {
            UpdateAllActivePlayers();
            SaveData();
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            if (player == null) return;
            
            string ip = player.net?.connection?.ipaddress;
            if (ip != null && ip.Contains(":"))
                ip = ip.Split(':')[0];

            if (!_playerData.ContainsKey(player.userID))
            {
                _playerData[player.userID] = new PlayerData();
            }

            string cleanName = player.displayName.Replace("\t", " ").Replace("\n", " ");

            _playerData[player.userID].Name = cleanName;
            _playerData[player.userID].IP = ip ?? "Unknown";
            _playerData[player.userID].LoginTime = DateTime.UtcNow;
        }

        private void OnPlayerSleepEnded(BasePlayer player)
        {
            if (!_config.EnableWelcomeMessage || player == null) return;

            timer.Once(2.5f, () =>
            {
                if (player != null && player.IsConnected)
                {
                    SendStatsMessage(player);
                }
            });
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            UpdatePlayerTime(player.userID);
        }
        #endregion

        #region Universal Helpers
        private string[] GetConsoleArgs(ConsoleSystem.Arg arg)
        {
            if (arg?.Args == null) return new string[0];
            return arg.Args.Select(x => x.ToString()).ToArray();
        }

        private string StripTags(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            return Regex.Replace(input, "<.*?>", string.Empty);
        }

        private void ReplyUniversal(BasePlayer player, ConsoleSystem.Arg arg, string message)
        {
            if (player != null)
            {
                SendReply(player, message);
            }
            if (arg != null)
            {
                arg.ReplyWith(StripTags(message));
            }
        }
        #endregion

        #region Welcome & Stats Logic
        private void CmdServerStats(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            SendStatsMessage(player);
        }

        [ConsoleCommand("st")]
        private void ConsoleCmdServerStats(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null)
            {
                SendStatsMessage(player);
                return;
            }

            int realOnline = BasePlayer.activePlayerList.Count;
            int realSleeping = BasePlayer.sleepingPlayerList.Count;
            int realCupboards = BaseNetworkable.serverEntities.OfType<BuildingPrivlidge>().Count();

            arg.ReplyWith($"Статистика сервера:\nОнлайн (реал): {realOnline} | Спящих (реал): {realSleeping} | Шкафов (реал): {realCupboards}");
        }

        private void SendStatsMessage(BasePlayer player)
        {
            int realOnline = BasePlayer.activePlayerList.Count;
            int dynamicOnline = GetDynamicOnline(realOnline);

            int realSleeping = BasePlayer.sleepingPlayerList.Count;
            int dynamicSleeping = realSleeping + 6;

            int realCupboards = BaseNetworkable.serverEntities.OfType<BuildingPrivlidge>().Count();
            int dynamicCupboards = realCupboards + 5;

            string title = !string.IsNullOrEmpty(_config.ServerWelcomeTitle) ? _config.ServerWelcomeTitle : "RustFun";

            string statsText = $"<color=#f39c12><b>Добро пожаловать на наш сервер {title}</b></color>\n" +
                               $"<color=#bdc3c7>Онлайн  -</color> <color=#2ecc71>{dynamicOnline}</color> <color=#bdc3c7>игроков</color>\n" +
                               $"<color=#bdc3c7>Спящих -</color> <color=#3498db>{dynamicSleeping}</color> <color=#bdc3c7>игроков</color>\n" +
                               $"<color=#bdc3c7>Шкафов  -</color> <color=#e67e22>{dynamicCupboards}</color> <color=#bdc3c7>штук</color>";

            rust.SendChatMessage(player, null, statsText);
        }

        private int GetDynamicOnline(int currentOnline)
        {
            if (currentOnline == 0) return 0;
            if (currentOnline == 1) return currentOnline + 1;
            if (currentOnline >= 2 && currentOnline <= 7) return currentOnline + 2;
            if (currentOnline >= 8 && currentOnline <= 12) return currentOnline + 4;
            if (currentOnline >= 13 && currentOnline <= 40) return currentOnline + 5;
            return currentOnline + 5;
        }
        #endregion

        #region Scheduler Logic
        private void CheckSchedule()
        {
            if (_config?.ScheduledTasks == null || _config.ScheduledTasks.Count == 0) return;

            DateTime mskTime = DateTime.UtcNow.AddHours(3);
            string currentMinute = mskTime.ToString("HH:mm");

            if (currentMinute == lastExecutedMinute) return;

            foreach (var task in _config.ScheduledTasks)
            {
                if (task.Time == currentMinute)
                {
                    Puts($"[Планировщик] Выполнение команды: {task.Command}");
                    rust.RunServerCommand(task.Command);
                }
            }

            lastExecutedMinute = currentMinute;
        }
        #endregion

        #region Localization
        protected override void LoadDefaultMessages()
        {
            lang.RegisterMessages(new Dictionary<string, string>
            {
                { "No Permissions", "У вас нет прав для использования этой команды." },
                { "Scan Title", "Scan result:" },
                { "Scan Info", "\n{name} x{amount}" },
                { "Scan Unavailable", "Sorry, there was an error. You cannot scan this building." },
                { "Owner Info", "Owner: {name} ({id})" },
                { "Owner Unavailable", "Sorry, there was an error. You cannot get an owner of this building." },
                { "Authed Title", "Authed Players:" },
                { "Authed Info", "\n#{number} - {name} ({id})" },
                { "Authed Unavailable", "" },
                { "Authed Zero", "Nobody is authed here." },
                { "Cannot Find", "Excuse me, where is the building you are looking for?" },
                { "Cannot Find Owner", "Sorry, I don't know who owns this building." },
                { "Cannot Find Authed", "I don't know who is authed there." }
            }, this);
        }

        private string GetMsg(string key, string userId = null) => lang.GetMessage(key, this, userId);
        #endregion

        #region PlayerStats Logic
        private void UpdatePlayerTime(ulong userId)
        {
            if (_playerData.TryGetValue(userId, out var data))
            {
                if (data.LoginTime != default(DateTime))
                {
                    double secondsSinceLastUpdate = (DateTime.UtcNow - data.LoginTime).TotalSeconds;
                    data.TotalHours += secondsSinceLastUpdate / 3600.0; 
                    data.LoginTime = DateTime.UtcNow;
                }
            }
        }

        private void UpdateAllActivePlayers()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                UpdatePlayerTime(player.userID);
            }
        }

        [ConsoleCommand("export.stats")]
        private void CmdExportStats(ConsoleSystem.Arg arg)
        {
            var player = arg.Connection?.player as BasePlayer;
            if (player != null && !player.IsAdmin) return;
            
            UpdateAllActivePlayers();
            SaveData();
            ExportForExcel();
            
            string msg = "Статистика успешно выгружена в файл: oxide/logs/Funsx50admin/PlayerStats_ExcelExport.txt";
            Puts(msg);
            arg.ReplyWith(msg);
        }

        private void ExportForExcel()
        {
            var lines = new List<string>();
            lines.Add("Имя\tSteamID\tIP-адрес\tЧасов на сервере"); 

            foreach (var kvp in _playerData)
            {
                double hoursRounded = Math.Round(kvp.Value.TotalHours, 2);
                lines.Add($"{kvp.Value.Name}\t{kvp.Key}\t{kvp.Value.IP}\t{hoursRounded}");
            }

            LogToFile("PlayerStats_ExcelExport", string.Join("\n", lines), this);
        }
        #endregion

        #region AdminInfoQuery Logic
        private bool HasAdminPermission(BasePlayer player)
        {
            if (player == null) return true;
            if (player.IsAdmin) return true;
            return permission.UserHasPermission(player.UserIDString, PermUse);
        }

        private bool HasInfoPermission(BasePlayer player)
        {
            if (player == null) return true;
            if (player.IsAdmin) return true;
            string id = player.UserIDString;
            return permission.UserHasPermission(id, PermInfo) || permission.UserHasPermission(id, PermUse);
        }

        private bool TryFindTargetPlayer(string query, out ulong userId, out string displayName, out BasePlayer basePlayer)
        {
            userId = 0;
            displayName = null;
            basePlayer = null;

            if (string.IsNullOrWhiteSpace(query)) return false;
            query = query.Trim();

            if (ulong.TryParse(query, out ulong parsedId) && parsedId > 76560000000000000UL)
            {
                userId = parsedId;
                basePlayer = BasePlayer.FindByID(parsedId) ?? BasePlayer.FindSleeping(parsedId);
                displayName = basePlayer != null ? basePlayer.displayName : GetPlayerName(parsedId);
                return true;
            }

            string lowerQuery = query.ToLower();

            var activeExact = BasePlayer.activePlayerList.FirstOrDefault(p => p.displayName.Equals(query, StringComparison.OrdinalIgnoreCase));
            if (activeExact != null)
            {
                userId = activeExact.userID;
                displayName = activeExact.displayName;
                basePlayer = activeExact;
                return true;
            }

            var activePartial = BasePlayer.activePlayerList.FirstOrDefault(p => p.displayName.ToLower().Contains(lowerQuery));
            if (activePartial != null)
            {
                userId = activePartial.userID;
                displayName = activePartial.displayName;
                basePlayer = activePartial;
                return true;
            }

            var sleepingExact = BasePlayer.sleepingPlayerList.FirstOrDefault(p => p.displayName.Equals(query, StringComparison.OrdinalIgnoreCase));
            if (sleepingExact != null)
            {
                userId = sleepingExact.userID;
                displayName = sleepingExact.displayName;
                basePlayer = sleepingExact;
                return true;
            }

            var sleepingPartial = BasePlayer.sleepingPlayerList.FirstOrDefault(p => p.displayName.ToLower().Contains(lowerQuery));
            if (sleepingPartial != null)
            {
                userId = sleepingPartial.userID;
                displayName = sleepingPartial.displayName;
                basePlayer = sleepingPartial;
                return true;
            }

            var iPlayer = covalence.Players.FindPlayer(query);
            if (iPlayer != null && ulong.TryParse(iPlayer.Id, out ulong covId))
            {
                userId = covId;
                displayName = iPlayer.Name;
                basePlayer = BasePlayer.FindByID(covId) ?? BasePlayer.FindSleeping(covId);
                return true;
            }

            var statMatch = _playerData.FirstOrDefault(kvp => !string.IsNullOrEmpty(kvp.Value.Name) && kvp.Value.Name.ToLower().Contains(lowerQuery));
            if (statMatch.Key != 0)
            {
                userId = statMatch.Key;
                displayName = statMatch.Value.Name;
                basePlayer = BasePlayer.FindByID(userId) ?? BasePlayer.FindSleeping(userId);
                return true;
            }

            return false;
        }

        private string GetGrid(Vector3 pos)
        {
            if (TerrainMeta.Size == null) return "Unknown";
            
            float mapSize = TerrainMeta.Size.x;
            float gridWidth = 150f;
            float offset = mapSize / 2f;
            
            int x = (int)((pos.x + offset) / gridWidth);
            int z = (int)((mapSize - (pos.z + offset)) / gridWidth);
            
            string letters = "";
            int dividend = x;
            while (dividend >= 0)
            {
                letters = (char)('A' + (dividend % 26)) + letters;
                dividend = (dividend / 26) - 1;
            }
            return $"{letters}{z}";
        }

        private string GetPlayerName(ulong userId)
        {
            BasePlayer active = BasePlayer.FindByID(userId);
            if (active != null) return active.displayName;
            
            BasePlayer sleeping = BasePlayer.FindSleeping(userId);
            if (sleeping != null) return sleeping.displayName;

            if (_playerData.TryGetValue(userId, out var data) && !string.IsNullOrEmpty(data.Name))
                return data.Name;

            return covalence.Players.FindPlayerById(userId.ToString())?.Name ?? userId.ToString();
        }

        // --- /in ---
        [ChatCommand("in")]
        private void CmdInfo(BasePlayer player, string command, string[] args) => ExecuteInfo(player, null);

        [ConsoleCommand("in")]
        private void ConsoleCmdInfo(ConsoleSystem.Arg arg) => ExecuteInfo(arg.Player(), arg);

        private void ExecuteInfo(BasePlayer player, ConsoleSystem.Arg arg)
        {
            if (!HasInfoPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            int online = BasePlayer.activePlayerList.Count;
            int sleepers = BasePlayer.sleepingPlayerList.Count;
            int tcs = BaseNetworkable.serverEntities.OfType<BuildingPrivlidge>().Count();
            int fps = Performance.report.frameRate;

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<color=#faec84>Информация о сервере:</color>");
            sb.AppendLine($"Онлайн: {online}");
            sb.AppendLine($"Слиперы: {sleepers}");
            sb.AppendLine($"Шкафы: {tcs}");
            sb.AppendLine($"ФПС сервера: {fps}");

            ReplyUniversal(player, arg, sb.ToString());
        }

        // --- /ino ---
        [ChatCommand("ino")]
        private void CmdInfoOnline(BasePlayer player, string command, string[] args) => ExecuteInfoOnline(player, null);

        [ConsoleCommand("ino")]
        private void ConsoleCmdInfoOnline(ConsoleSystem.Arg arg) => ExecuteInfoOnline(arg.Player(), arg);

        private void ExecuteInfoOnline(BasePlayer player, ConsoleSystem.Arg arg)
        {
            if (!HasInfoPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            if (BasePlayer.activePlayerList.Count == 0)
            {
                ReplyUniversal(player, arg, "На сервере нет игроков.");
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("<color=#faec84>Игроки онлайн:</color>");
            foreach (var p in BasePlayer.activePlayerList)
            {
                sb.AppendLine($"{p.displayName} [{p.UserIDString}] - {GetGrid(p.transform.position)}");
            }

            ReplyUniversal(player, arg, sb.ToString());
        }

        // --- /inp ---
        [ChatCommand("inp")]
        private void CmdInfoPlayerPos(BasePlayer player, string command, string[] args) => ExecuteInfoPlayerPos(player, null, args);

        [ConsoleCommand("inp")]
        private void ConsoleCmdInfoPlayerPos(ConsoleSystem.Arg arg) => ExecuteInfoPlayerPos(arg.Player(), arg, GetConsoleArgs(arg));

        private void ExecuteInfoPlayerPos(BasePlayer player, ConsoleSystem.Arg arg, string[] args)
        {
            if (!HasAdminPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            if (args.Length == 0)
            {
                ReplyUniversal(player, arg, "Использование: inp {ник или SteamID}");
                return;
            }

            string query = string.Join(" ", args);
            if (!TryFindTargetPlayer(query, out ulong targetId, out string targetName, out BasePlayer targetPlayer))
            {
                ReplyUniversal(player, arg, $"Игрок '{query}' не найден.");
                return;
            }

            if (targetPlayer == null)
            {
                ReplyUniversal(player, arg, $"Игрок <color=#faec84>{targetName}</color> ({targetId}) найден в базе, но его тела сейчас нет на карте.");
                return;
            }

            Vector3 pos = targetPlayer.transform.position;
            string status = targetPlayer.IsConnected ? "<color=#2ecc71>Онлайн</color>" : "<color=#e74c3c>Спит (Офлайн)</color>";
            ReplyUniversal(player, arg, $"<color=#faec84>Позиция игрока {targetName}</color> ({status}):\nКвадрат: <color=#faec84>{GetGrid(pos)}</color>\nКоординаты: {pos.x:F1}, {pos.y:F1}, {pos.z:F1}");
        }

        // --- /int ---
        [ChatCommand("int")]
        private void CmdInfoTcPos(BasePlayer player, string command, string[] args) => ExecuteInfoTcPos(player, null, args);

        [ConsoleCommand("int")]
        private void ConsoleCmdInfoTcPos(ConsoleSystem.Arg arg) => ExecuteInfoTcPos(arg.Player(), arg, GetConsoleArgs(arg));

        private void ExecuteInfoTcPos(BasePlayer player, ConsoleSystem.Arg arg, string[] args)
        {
            if (!HasAdminPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            if (args.Length == 0)
            {
                ReplyUniversal(player, arg, "Использование: int {ник или SteamID}");
                return;
            }

            string query = string.Join(" ", args);
            if (!TryFindTargetPlayer(query, out ulong targetId, out string targetName, out _))
            {
                ReplyUniversal(player, arg, $"Игрок '{query}' не найден.");
                return;
            }

            var allCupboards = BaseNetworkable.serverEntities.OfType<BuildingPrivlidge>().ToList();
            var playerCupboards = allCupboards
                .Where(tc => tc != null && (tc.OwnerID == targetId || tc.authorizedPlayers.Contains(targetId)))
                .ToList();

            if (playerCupboards.Count == 0)
            {
                ReplyUniversal(player, arg, $"У игрока <color=#faec84>{targetName}</color> ({targetId}) не найдено ни одного шкафа.");
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"<color=#faec84>Шкафы игрока {targetName} (найдено: {playerCupboards.Count}):</color>");

            int idx = 1;
            foreach (var tc in playerCupboards)
            {
                Vector3 pos = tc.transform.position;
                string role = tc.OwnerID == targetId ? "Владелец" : "Авторизован";
                sb.AppendLine($"{idx}. Квадрат: <color=#faec84>{GetGrid(pos)}</color> ({role}) — Коорд: {pos.x:F0}, {pos.y:F0}, {pos.z:F0}");
                idx++;
            }

            ReplyUniversal(player, arg, sb.ToString());
        }

        // --- /intim и /intimglobal ---
        [ChatCommand("intim")]
        private void CmdInfoTeam(BasePlayer player, string command, string[] args) => ExecuteInfoTeam(player, null, args);

        [ConsoleCommand("intim")]
        private void ConsoleCmdInfoTeam(ConsoleSystem.Arg arg) => ExecuteInfoTeam(arg.Player(), arg, GetConsoleArgs(arg));

        [ChatCommand("intimglobal")]
        private void CmdInfoTeamGlobal(BasePlayer player, string command, string[] args) => ExecuteInfoTeamGlobal(player, null);

        [ConsoleCommand("intimglobal")]
        private void ConsoleCmdInfoTeamGlobal(ConsoleSystem.Arg arg) => ExecuteInfoTeamGlobal(arg.Player(), arg);

        private void ExecuteInfoTeam(BasePlayer player, ConsoleSystem.Arg arg, string[] args)
        {
            if (!HasAdminPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            if (args.Length > 0 && args[0].Equals("global", StringComparison.OrdinalIgnoreCase))
            {
                ShowAllTeams(player, arg);
                return;
            }

            if (player == null && args.Length == 0)
            {
                ReplyUniversal(player, arg, "Из консоли укажите ник/SteamID игрока или напишите: intim global");
                return;
            }

            ulong targetId = player != null ? player.userID : 0;
            string targetName = player != null ? player.displayName : "";

            if (args.Length > 0)
            {
                string query = string.Join(" ", args);
                if (!TryFindTargetPlayer(query, out targetId, out targetName, out _))
                {
                    ReplyUniversal(player, arg, $"Игрок '{query}' не найден.");
                    return;
                }
            }

            RelationshipManager.PlayerTeam team = RelationshipManager.ServerInstance.teams.Values
                .FirstOrDefault(t => t != null && t.members != null && t.members.Contains(targetId));

            if (team == null || team.members.Count == 0)
            {
                ReplyUniversal(player, arg, $"Игрок <color=#faec84>{targetName}</color> не состоит ни в одной команде.");
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"<color=#faec84>Команда игрока {targetName} (участников: {team.members.Count}):</color>");
            foreach (var memberId in team.members)
            {
                string memberName = GetPlayerName(memberId);
                BasePlayer onlineMember = BasePlayer.FindByID(memberId);
                BasePlayer sleepingMember = onlineMember == null ? BasePlayer.FindSleeping(memberId) : null;

                string status;
                string gridInfo = "";

                if (onlineMember != null)
                {
                    status = "<color=#2ecc71>Онлайн</color>";
                    gridInfo = $" [{GetGrid(onlineMember.transform.position)}]";
                }
                else if (sleepingMember != null)
                {
                    status = "<color=#e74c3c>Офлайн</color>";
                    gridInfo = $" [{GetGrid(sleepingMember.transform.position)}]";
                }
                else
                {
                    status = "<color=#95a5a6>Нет на карте</color>";
                }

                string leaderTag = team.teamLeader == memberId ? " <color=#f39c12>[Лидер]</color>" : "";
                sb.AppendLine($"- {memberName}{leaderTag} ({status}){gridInfo}");
            }

            ReplyUniversal(player, arg, sb.ToString());
        }

        private void ExecuteInfoTeamGlobal(BasePlayer player, ConsoleSystem.Arg arg)
        {
            if (!HasAdminPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            ShowAllTeams(player, arg);
        }

        private void ShowAllTeams(BasePlayer player, ConsoleSystem.Arg arg)
        {
            var allTeams = RelationshipManager.ServerInstance.teams.Values
                .Where(t => t != null && t.members != null && t.members.Count > 0)
                .ToList();

            if (allTeams.Count == 0)
            {
                ReplyUniversal(player, arg, "На сервере нет ни одной созданной команды.");
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"<color=#faec84>Все команды на сервере (всего: {allTeams.Count}):</color>");

            int teamIndex = 1;
            foreach (var team in allTeams)
            {
                string leaderName = GetPlayerName(team.teamLeader);
                var memberInfos = new List<string>();

                foreach (var memberId in team.members)
                {
                    string mName = GetPlayerName(memberId);
                    BasePlayer onlineP = BasePlayer.FindByID(memberId);
                    if (onlineP != null)
                    {
                        memberInfos.Add($"<color=#2ecc71>{mName}</color> [{GetGrid(onlineP.transform.position)}]");
                    }
                    else
                    {
                        memberInfos.Add($"<color=#95a5a6>{mName}</color>");
                    }
                }

                sb.AppendLine($"<color=#f39c12>#{teamIndex}</color> (Лидер: {leaderName}, {team.members.Count} чел.): {string.Join(", ", memberInfos)}");
                teamIndex++;
            }

            ReplyUniversal(player, arg, sb.ToString());
        }

        // --- /inst ---
        [ChatCommand("inst")]
        private void CmdInfoStashes(BasePlayer player, string command, string[] args) => ExecuteInfoStashes(player, null);

        [ConsoleCommand("inst")]
        private void ConsoleCmdInfoStashes(ConsoleSystem.Arg arg) => ExecuteInfoStashes(arg.Player(), arg);

        private void ExecuteInfoStashes(BasePlayer player, ConsoleSystem.Arg arg)
        {
            if (!HasAdminPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            var stashes = BaseNetworkable.serverEntities.OfType<StashContainer>().ToList();

            if (stashes.Count == 0)
            {
                ReplyUniversal(player, arg, "На сервере нет стэшей.");
                return;
            }

            var stashesByGrid = new Dictionary<string, int>();
            foreach (var stash in stashes)
            {
                string grid = GetGrid(stash.transform.position);
                if (!stashesByGrid.ContainsKey(grid))
                {
                    stashesByGrid[grid] = 0;
                }
                stashesByGrid[grid]++;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"<color=#faec84>Стэшей на сервере (всего: {stashes.Count}):</color>");
            sb.AppendLine("Квадрат - кол-во стэшей");

            foreach (var kvp in stashesByGrid.OrderByDescending(x => x.Value))
            {
                string word = "стэшей";
                int rem10 = kvp.Value % 10;
                int rem100 = kvp.Value % 100;
                
                if (rem100 < 11 || rem100 > 19)
                {
                    if (rem10 == 1) word = "стэш";
                    else if (rem10 >= 2 && rem10 <= 4) word = "стэша";
                }

                sb.AppendLine($"{kvp.Key} - {kvp.Value} {word}");
            }

            ReplyUniversal(player, arg, sb.ToString());
        }

        // --- /inb ---
        [ChatCommand("inb")]
        private void CmdInfoNearPlayers(BasePlayer player, string command, string[] args) => ExecuteInfoNearPlayers(player, null, args);

        [ConsoleCommand("inb")]
        private void ConsoleCmdInfoNearPlayers(ConsoleSystem.Arg arg) => ExecuteInfoNearPlayers(arg.Player(), arg, GetConsoleArgs(arg));

        private void ExecuteInfoNearPlayers(BasePlayer player, ConsoleSystem.Arg arg, string[] args)
        {
            if (!HasInfoPermission(player))
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            if (player == null)
            {
                ReplyUniversal(player, arg, "Команда inb работает только от лица игрока в игре (нужны ваши координаты). Для серверной консоли используйте ino.");
                return;
            }

            float radius = _config.NearPlayersRadius;
            if (args.Length > 0 && float.TryParse(args[0], out float customRadius) && customRadius > 0)
            {
                radius = customRadius;
            }

            Vector3 adminPos = player.transform.position;
            StringBuilder sb = new StringBuilder();
            
            var nearPlayers = BasePlayer.activePlayerList
                .Where(p => p != player && p != null && Vector3.Distance(adminPos, p.transform.position) <= radius)
                .Select(p => new {
                    Player = p,
                    Distance = Math.Round(Vector3.Distance(adminPos, p.transform.position)),
                    Grid = GetGrid(p.transform.position)
                })
                .OrderBy(p => p.Distance) 
                .ToList();

            if (nearPlayers.Count == 0)
            {
                ReplyUniversal(player, arg, $"В радиусе <color=#faec84>{radius}</color> метров игроков не обнаружено.");
                return;
            }

            sb.AppendLine($"<color=#faec84>Игроки в радиусе {radius}м:</color>");
            sb.AppendLine("Имя игрока - Дальность - Квадрат");

            foreach (var target in nearPlayers)
            {
                sb.AppendLine($"{target.Player.displayName} - <color=#faec84>{target.Distance}м</color> - [{target.Grid}]");
            }

            ReplyUniversal(player, arg, sb.ToString());
        }

        // --- /addstat ---
        [ChatCommand("addstat")]
        private void CmdAddFakeStat(BasePlayer player, string command, string[] args) => ExecuteAddFakeStat(player, null, args);

        [ConsoleCommand("addstat")]
        private void ConsoleCmdAddFakeStat(ConsoleSystem.Arg arg) => ExecuteAddFakeStat(arg.Player(), arg, GetConsoleArgs(arg));

        private void ExecuteAddFakeStat(BasePlayer player, ConsoleSystem.Arg arg, string[] args)
        {
            if (player != null && !player.IsAdmin)
            {
                ReplyUniversal(player, arg, "У вас нет прав для использования этой команды.");
                return;
            }

            ulong targetUserId = player != null ? player.userID : 0;
            string type;
            string amountStr;

            if (args.Length >= 3 && ulong.TryParse(args[0], out ulong parsedTargetId))
            {
                targetUserId = parsedTargetId;
                type = args[1].ToLower();
                amountStr = args[2];
            }
            else if (args.Length >= 2 && player != null)
            {
                type = args[0].ToLower();
                amountStr = args[1];
            }
            else
            {
                ReplyUniversal(player, arg, player != null 
                    ? "Использование: /addstat {npc/kill/animal/death/crate/barrel} {кол-во}" 
                    : "Использование в консоли: addstat {SteamID} {npc/kill/animal/death/crate/barrel} {кол-во}");
                return;
            }

            if (!int.TryParse(amountStr, out int amount) || amount <= 0)
            {
                ReplyUniversal(player, arg, "Укажите корректное положительное число.");
                return;
            }

            var xdStats = plugins.Find("XDStatistics");
            if (xdStats == null)
            {
                ReplyUniversal(player, arg, "Плагин XDStatistics не найден на сервере!");
                return;
            }

            var xdAssembly = xdStats.GetType().Assembly;
            var playerInfoType = xdAssembly.GetType("Oxide.Plugins.XDStatistics+PlayerInfo");
            
            if (playerInfoType == null)
            {
                ReplyUniversal(player, arg, "Не удалось найти внутренний класс данных PlayerInfo!");
                return;
            }

            var getOrCreateMethod = playerInfoType.GetMethod("GetOrCreate", 
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null, new Type[] { typeof(ulong) }, null);

            if (getOrCreateMethod == null)
            {
                ReplyUniversal(player, arg, "Критическая ошибка: В XDStatistics изменен метод получения данных!");
                return;
            }

            object playerInfoInstance = getOrCreateMethod.Invoke(null, new object[] { targetUserId });

            if (playerInfoInstance == null)
            {
                ReplyUniversal(player, arg, "Не удалось принудительно инициализировать профиль в памяти.");
                return;
            }

            var isChangedField = playerInfoType.GetField("IsChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

            switch (type)
            {
                case "npc":
                    var pvpStatsProp = playerInfoType.GetProperty("PlayerPvpStats");
                    if (pvpStatsProp != null)
                    {
                        object pvpStats = pvpStatsProp.GetValue(playerInfoInstance);
                        var npcKillsProp = pvpStats.GetType().GetProperty("KillsNpc");
                        int current = (int)npcKillsProp.GetValue(pvpStats);
                        npcKillsProp.SetValue(pvpStats, current + amount);
                        ReplyUniversal(player, arg, $"[Успех] Добавлено {amount} убийств NPC (ID: {targetUserId}). Текущее значение: {current + amount}");
                    }
                    break;

                case "kill":
                    var pvpStatsProp2 = playerInfoType.GetProperty("PlayerPvpStats");
                    if (pvpStatsProp2 != null)
                    {
                        object pvpStats = pvpStatsProp2.GetValue(playerInfoInstance);
                        var killsProp = pvpStats.GetType().GetProperty("Kills");
                        int current = (int)killsProp.GetValue(pvpStats);
                        killsProp.SetValue(pvpStats, current + amount);
                        ReplyUniversal(player, arg, $"[Успех] Добавлено {amount} убийств игроков (ID: {targetUserId}). Текущее значение: {current + amount}");
                    }
                    break;

                case "animal":
                    var pvpStatsProp3 = playerInfoType.GetProperty("PlayerPvpStats");
                    if (pvpStatsProp3 != null)
                    {
                        object pvpStats = pvpStatsProp3.GetValue(playerInfoInstance);
                        var animalProp = pvpStats.GetType().GetProperty("KillsAnimal");
                        int current = (int)animalProp.GetValue(pvpStats);
                        animalProp.SetValue(pvpStats, current + amount);
                        ReplyUniversal(player, arg, $"[Успех] Добавлено {amount} убийств животных (ID: {targetUserId}). Текущее значение: {current + amount}");
                    }
                    break;

                case "death":
                    var pvpStatsProp4 = playerInfoType.GetProperty("PlayerPvpStats");
                    if (pvpStatsProp4 != null)
                    {
                        object pvpStats = pvpStatsProp4.GetValue(playerInfoInstance);
                        var deathsProp = pvpStats.GetType().GetProperty("Deaths");
                        int current = (int)deathsProp.GetValue(pvpStats);
                        deathsProp.SetValue(pvpStats, current + amount);
                        ReplyUniversal(player, arg, $"[Успех] Добавлено {amount} смертей (ID: {targetUserId}). Текущее значение: {current + amount}");
                    }
                    break;

                case "crate":
                    var miscStatsProp = playerInfoType.GetProperty("MiscStats");
                    if (miscStatsProp != null)
                    {
                        object miscStats = miscStatsProp.GetValue(playerInfoInstance);
                        var crateProp = miscStats.GetType().GetProperty("CrateOpen");
                        int current = (int)crateProp.GetValue(miscStats);
                        crateProp.SetValue(miscStats, current + amount);
                        ReplyUniversal(player, arg, $"[Успех] Добавлено {amount} открытых ящиков (ID: {targetUserId}). Текущее значение: {current + amount}");
                    }
                    break;

                case "barrel":
                    var miscStatsProp2 = playerInfoType.GetProperty("MiscStats");
                    if (miscStatsProp2 != null)
                    {
                        object miscStats = miscStatsProp2.GetValue(playerInfoInstance);
                        var barrelProp = miscStats.GetType().GetProperty("BarrelsDestroyed");
                        int current = (int)barrelProp.GetValue(miscStats);
                        barrelProp.SetValue(miscStats, current + amount);
                        ReplyUniversal(player, arg, $"[Успех] Добавлено {amount} разбитых бочек (ID: {targetUserId}). Текущее значение: {current + amount}");
                    }
                    break;

                default:
                    ReplyUniversal(player, arg, "Неверный тип! Доступно: npc, kill, animal, death, crate, barrel");
                    return;
            }

            if (isChangedField != null)
            {
                isChangedField.SetValue(playerInfoInstance, true);
            }
        }
        #endregion

        #region BuildingInfo Logic
        private static BaseEntity GetBuilding(BasePlayer player)
        {
            if (!Physics.Raycast(
                    player.eyes.HeadRay(),
                    out var info,
                    float.PositiveInfinity,
                    Layers.Construction | Layers.Deployed
                ))
            {
                return null;
            }

            return info.GetEntity();
        }

        private void CommandChatScan(BasePlayer player, string command, string[] args)
        {
            var id = player.UserIDString;
            if (!permission.UserHasPermission(id, PermScan))
            {
                player.ChatMessage(GetMsg("No Permissions", id));
                return;
            }

            var entity = GetBuilding(player);
            if (entity == null)
            {
                player.ChatMessage(GetMsg("Cannot Find", id));
                return;
            }

            var owner = BasePlayer.FindByID(entity.OwnerID);
            if (owner != null && permission.UserHasPermission(owner.UserIDString, PermBypass))
            {
                player.ChatMessage(GetMsg("Scan Unavailable", id));
                return;
            }

            var entities = entity.GetBuildingPrivilege()?.GetBuilding()?.buildingBlocks;
            if (entities == null || entities.Count == 0)
            {
                player.ChatMessage(GetMsg("Cannot Find", id));
                return;
            }

            var dict = new Dictionary<string, int>();
            var entitiesCount = entities.Count;
            for (var i = 0; i < entitiesCount; i++)
            {
                var ent = entities[i];
                if (permission.UserHasPermission(ent.OwnerID.ToString(), PermBypass))
                    continue;

                var shortname = ent.ShortPrefabName + $" ({ent.currentGrade.gradeBase.type})";
                dict[shortname] = dict.GetValueOrDefault(shortname) + 1;
            }

            var ex = GetMsg("Scan Info", id);
            var builder = new StringBuilder(GetMsg("Scan Title", id));
            foreach (var el in dict)
            {
                builder.Append(ex);
                builder = builder.Replace("{name}", el.Key).Replace("{amount}", el.Value.ToString());
            }

            player.ChatMessage(builder.ToString());
        }

        private void CommandChatOwner(BasePlayer player, string command, string[] args)
        {
            var id = player.UserIDString;
            if (!permission.UserHasPermission(id, PermOwner))
            {
                player.ChatMessage(GetMsg("No Permissions", id));
                return;
            }

            var entity = GetBuilding(player);
            if (entity == null)
            {
                player.ChatMessage(GetMsg("Cannot Find", id));
                return;
            }

            var owner = covalence.Players.FindPlayerById(entity.OwnerID.ToString());
            if (owner == null)
            {
                player.ChatMessage(GetMsg("Cannot Find Owner", id));
                return;
            }

            if (permission.UserHasPermission(owner.Id, PermBypass))
            {
                player.ChatMessage(GetMsg("Owner Unavailable", id));
                return;
            }

            player.ChatMessage(GetMsg("Owner Info", id).Replace("{name}", owner.Name)
                .Replace("{id}", owner.Id));
        }

        private void CommandChatAuthed(BasePlayer player, string command, string[] args)
        {
            var id = player.UserIDString;
            if (!permission.UserHasPermission(id, PermAuthed))
            {
                player.ChatMessage(GetMsg("No Permissions", id));
                return;
            }

            var entity = GetBuilding(player);
            if (entity == null)
            {
                player.ChatMessage(GetMsg("Cannot Find", id));
                return;
            }

            var privilege = entity.GetBuildingPrivilege();
            if (privilege == null)
            {
                player.ChatMessage(GetMsg("Cannot Find Authed", id));
                return;
            }

            if (!privilege.AnyAuthed())
            {
                player.ChatMessage(GetMsg("Authed Zero", id));
                return;
            }

            var ex = GetMsg("Authed Info", id);
            var builder = new StringBuilder(GetMsg("Authed Title", id));
            var i = 0;
            foreach (var authorizedId in privilege.authorizedPlayers)
            {
                var authorizedName = ServerMgr.Instance.persistance.GetPlayerName(authorizedId);

                builder.Append(ex);
                builder = builder
                    .Replace("{number}", $"{++i}")
                    .Replace("{name}", authorizedName)
                    .Replace("{id}", authorizedId.ToString());
            }

            player.ChatMessage(builder.ToString());
        }
        #endregion
    }
}