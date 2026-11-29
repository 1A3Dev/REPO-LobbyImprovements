using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json;
using Photon.Pun;
using Photon.Realtime;
using Platforms;
using Platforms.Steam;
using Steamworks;
using Steamworks.Data;
using UnityEngine;
using UnityEngine.Networking;

namespace LobbyImprovements.Patches
{
    public class RoleDisplay {
        public string prefix { get; set; } = "";
        public string suffix { get; set; } = "";
    }

    public class PlayerRolesResponse {
        public Dictionary<string, List<string>> userRoles { get; set; } = new();
        public Dictionary<string, Dictionary<string, RoleDisplay>> validRoles { get; set; } = new();
    }

    [HarmonyPatch]
    public class PlayerRoles {
        internal static string playerRolesProperty = "playerNamePrefix"; // Photon property name used for syncing the player's selected role
        #if DEBUG
        private static string playerRolesUrl = "http://1a3.localhost/api/games/repo/mods/lobbyimprovements/player-roles.json"; // API to fetch the player roles from
        #else
        private static string playerRolesUrl = "https://1a3.uk/api/games/repo/mods/lobbyimprovements/player-roles.json"; // API to fetch the player roles from
        #endif

        private static bool fetchedLocalPlayer;
        public static List<string> localRoles = new(); // Prefixes for Local Player
        public static Dictionary<string, List<string>> playerRoles = new(); // Prefixes for Other Players

        private static Callbacks callbacks;

        internal static string TagSelected {
            get {
                string _value = PluginLoader.playerRoleSelected?.Value;
                return string.IsNullOrEmpty(_value) || _value == "none" ? "" : _value;
            }
        }

        private static IEnumerator GetPlayerRoles(string[] steamIds, string logType){
            steamIds = steamIds.Where(x => Regex.IsMatch(x, "^76[0-9]{15}$")).OrderBy(x => x).ToArray();
            if(steamIds.Length == 0) yield break;

            string localSteamId = SteamClient.SteamId.ToString();
            bool includesLocalPlayer = steamIds.Contains(localSteamId);

            string url = $"{playerRolesUrl}?context={logType}&self={localSteamId}&{string.Join("&", steamIds.Select(id => $"id={id}"))}";
            UnityWebRequest www = UnityWebRequest.Get(url);
            www.SetRequestHeader("Cache-Control", "no-cache");

            yield return www.SendWebRequest();

            AcceptableValueList<string> acceptableValueList = null;
            if(www.result == UnityWebRequest.Result.Success){
                try {
                    PlayerRolesResponse apiData = JsonConvert.DeserializeObject<PlayerRolesResponse>(www.downloadHandler.text);

                    bool rolesDisplayChanged = false;

                    foreach(var kvp in apiData.validRoles){
                        if(!rolesDisplayChanged){
                            if(!PluginLoader.validRoles.TryGetValue(kvp.Key, out var existing)){
                                rolesDisplayChanged = true;
                            }else{
                                foreach(var ctx in kvp.Value){
                                    if(existing.TryGetValue(ctx.Key, out var existingDisplay) && existingDisplay.prefix == ctx.Value.prefix && existingDisplay.suffix == ctx.Value.suffix) continue;
                                    rolesDisplayChanged = true;
                                    break;
                                }
                            }
                        }
                        PluginLoader.validRoles[kvp.Key] = kvp.Value;
                    }

                    if(rolesDisplayChanged) PlayerDisplayName.Refresh();

                    foreach(string steamId in steamIds){
                        if(steamId == localSteamId){
                            if(apiData.userRoles.TryGetValue(steamId, out List<string> _roles)){
                                localRoles = _roles;
                                PluginLoader.StaticLogger.LogDebug($"[GetPlayerRoles | {logType}] {steamId} has {_roles.Count} roles: {string.Join(", ", _roles)}");
                            }else{
                                localRoles.Clear();
                                PluginLoader.StaticLogger.LogDebug($"[GetPlayerRoles | {logType}] {steamId} has 0 roles");
                            }
                        }else{
                            if(apiData.userRoles.TryGetValue(steamId, out List<string> _roles)){
                                playerRoles[steamId] = _roles;
                                PluginLoader.StaticLogger.LogDebug($"[GetPlayerRoles | {logType}] {steamId} has {_roles.Count} roles: {string.Join(", ", _roles)}");
                            }else{
                                playerRoles.Remove(steamId);
                                PluginLoader.StaticLogger.LogDebug($"[GetPlayerRoles | {logType}] {steamId} has 0 roles");
                            }
                        }
                    }

                    if(includesLocalPlayer){
                        acceptableValueList = new AcceptableValueList<string>(localRoles.Prepend("none").ToArray());
                    }
                }catch(JsonException e){
                    PluginLoader.StaticLogger.LogWarning($"[GetPlayerRoles | {logType}] Failed to parse roles: " + e.Message);
                }
            }else{
                PluginLoader.StaticLogger.LogWarning($"[GetPlayerRoles | {logType}] Failed to fetch roles: " + www.error);
            }

            www.Dispose();

            if(includesLocalPlayer){
                fetchedLocalPlayer = true;
                TagConfigBind(acceptableValueList);

                if(acceptableValueList != null && !string.IsNullOrEmpty(TagSelected) && !TagsAvailable().Contains(TagSelected)){
                    TagSelect("");
                }

                TagPropertySet();
                PlayerDisplayName.Refresh();
            }
        }

        // Fetch local player's name prefixes
        [HarmonyPatch(typeof(PlatformManager), "Awake")]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void SteamManager_Awake(PlatformManager __instance) {
            PlayerDisplayName.Register("LobbyImprovements.PlayerRoles", TagApply);
            CallbacksRegister();

            if(SteamClient.IsValid && !fetchedLocalPlayer){
                __instance.StartCoroutine(GetPlayerRoles([SteamClient.SteamId.ToString()], "self_init"));
            }
        }

        // Fetch other players name prefixes
        [HarmonyPatch(typeof(SteamLobbyManager), "OnLobbyEntered")]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void SteamManager_OnLobbyEntered(SteamLobbyManager __instance, Lobby _lobby){
            string[] steamIds = _lobby.Members.Select(x => x.Id.ToString()).Where(x => x != SteamClient.SteamId.ToString()).ToArray();
            if(steamIds.Length > 0) __instance.StartCoroutine(GetPlayerRoles(steamIds, "self_joined"));
        }

        // Fetch joining player's name prefixes
        [HarmonyPatch(typeof(SteamLobbyManager), "OnLobbyMemberJoined")]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void SteamManager_OnLobbyMemberJoined(SteamLobbyManager __instance, Lobby _lobby, Friend _friend){
            __instance.StartCoroutine(GetPlayerRoles([_friend.Id.ToString()], "member_joined"));
        }

        // Remove leaving player's name prefixes
        [HarmonyPatch(typeof(SteamLobbyManager), "OnLobbyMemberLeft")]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void SteamManager_OnLobbyMemberLeft(Lobby _lobby, Friend _friend){
            if(playerRoles.ContainsKey(_friend.Id.ToString())){
                PluginLoader.StaticLogger.LogDebug($"[playerRoles | SteamManager_OnLobbyMemberLeft] Removing 1 player ({_friend.Id})");
                playerRoles.Remove(_friend.Id.ToString());
            }
        }

        // Remove all name prefixes
        [HarmonyPatch(typeof(SteamLobbyManager), "LeaveLobby")]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void SteamManager_LeaveLobby(){
            if(playerRoles.Count > 0){
                PluginLoader.StaticLogger.LogDebug($"[playerRoles | SteamManager_LeaveLobby] Removing {playerRoles.Count} players");
                playerRoles.Clear();
            }
        }

        [HarmonyPatch(typeof(PlayerAvatar), "Awake")]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void PlayerAvatar_Awake(PlayerAvatar __instance){
            if(SemiFunc.IsMultiplayer() && __instance.isLocal) TagPropertySet();
        }

        internal static void TagConfigBind(AcceptableValueList<string> _acceptableValues = null){
            if(PluginLoader.playerRoleSelected != null) return;

            PluginLoader.playerRoleSelected = PluginLoader.StaticConfig.Bind("Name Prefix", "Selected", "none", new ConfigDescription("Which role would you like to use?", _acceptableValues));
            PluginLoader.playerRoleSelected.SettingChanged += (sender, args) => {
                TagPropertySet();
                PlayerDisplayName.Refresh();
            };
        }

        internal static void CallbacksRegister(){
            if(callbacks != null) return;

            callbacks = new Callbacks();
            PhotonNetwork.AddCallbackTarget(callbacks);
        }

        public static List<string> GetPrefixDataForSteamId(string steamId){
            if(steamId == SteamClient.SteamId.ToString()){
                return localRoles;
            }

            if(playerRoles.TryGetValue(steamId, out List<string> prefixes)){
                return prefixes;
            }

            return [];
        }

        internal static List<string> TagsAvailable(){
            if(!SteamClient.IsValid) return new List<string>();

            return GetPrefixDataForSteamId(SteamClient.SteamId.ToString()).Where(x => PluginLoader.validRoles.TryGetValue(x, out var _display) && _display != null).ToList();
        }

        internal static void TagSelect(string _tag){
            TagConfigBind();

            string _value = string.IsNullOrEmpty(_tag) ? "none" : _tag;
            if(PluginLoader.playerRoleSelected.Value == _value){
                TagPropertySet();
                PlayerDisplayName.Refresh();
                return;
            }

            PluginLoader.playerRoleSelected.Value = _value; // SettingChanged sets the property and refreshes
        }

        internal static void TagPropertySet(){
            if(PhotonNetwork.LocalPlayer == null) return;

            PhotonNetwork.LocalPlayer.SetCustomProperties(new ExitGames.Client.Photon.Hashtable{{playerRolesProperty, string.IsNullOrEmpty(TagSelected) ? null : TagSelected}});
        }

        static string TagSelectedGet(PlayerAvatar _player){
            if(_player.isLocal) return TagSelected;
            if(!_player.photonView || _player.photonView.Owner == null) return null;

            return _player.photonView.Owner.CustomProperties[playerRolesProperty] as string;
        }

        static string TagContextKey(PlayerDisplayName.Context _context){
            return _context switch {
                PlayerDisplayName.Context.Nametag => "avatar_nametag",
                PlayerDisplayName.Context.Lobby => "menu_page_lobby",
                PlayerDisplayName.Context.Spectate => "menu_spectate",
                PlayerDisplayName.Context.PauseMenu => "menu_page_esc",
                PlayerDisplayName.Context.ArenaWinner => "arena_winner",
                _ => "default",
            };
        }

        public static void TagApply(PlayerAvatar _player, PlayerDisplayName.Context _context, ref string _prefix, ref string _suffix){
            if(!_player) return;

            string _selected = TagSelectedGet(_player);
            if(string.IsNullOrEmpty(_selected) || !GetPrefixDataForSteamId(_player.steamID).Contains(_selected) || !PluginLoader.validRoles.TryGetValue(_selected, out var _tag) || _tag == null) return;

            if(!_tag.TryGetValue(TagContextKey(_context), out var _display) || !TagDisplayValid(_display)) _tag.TryGetValue("default", out _display);
            if(!TagDisplayValid(_display)) return;

            _prefix = _display.prefix ?? "";
            _suffix = _display.suffix ?? "";
        }

        static bool TagDisplayValid(RoleDisplay _display){
            return _display != null && (!string.IsNullOrEmpty(_display.prefix) || !string.IsNullOrEmpty(_display.suffix));
        }

        class Callbacks : IInRoomCallbacks {
            public void OnPlayerPropertiesUpdate(Player _targetPlayer, ExitGames.Client.Photon.Hashtable _changedProps){
                if(_changedProps.ContainsKey(playerRolesProperty)) PlayerDisplayName.Refresh();
            }

            public void OnPlayerEnteredRoom(Player _newPlayer){ }
            public void OnPlayerLeftRoom(Player _otherPlayer){ }
            public void OnRoomPropertiesUpdate(ExitGames.Client.Photon.Hashtable _propertiesThatChanged){ }
            public void OnMasterClientSwitched(Player _newMasterClient){ }
        }
    }
}
