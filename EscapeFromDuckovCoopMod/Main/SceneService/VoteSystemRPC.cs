using LiteNetLib;
using LiteNetLib.Utils;
using System.Collections.Generic;
using UnityEngine;
using Duckov.UI;
using Steamworks;

namespace EscapeFromDuckovCoopMod
{
    public class VoteSystemRPC : MonoBehaviour
    {
        public static VoteSystemRPC Instance { get; private set; }

        private SceneNet _sceneNet;
        private bool _rpcRegistered = false;

        public bool UseRPCMode { get; set; } = false;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void Start()
        {
            _sceneNet = SceneNet.Instance;
            if (_sceneNet == null)
            {
                Debug.LogError("[VoteSystemRPC] SceneNet.Instance is null");
                return;
            }

            RegisterRPCs();
        }

        private void RegisterRPCs()
        {
            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null)
            {
                Debug.LogWarning("[VoteSystemRPC] HybridRPCManager not found, RPC mode disabled");
                return;
            }

            rpcManager.RegisterRPC("VoteStart", OnRPC_VoteStart);
            rpcManager.RegisterRPC("VoteRequest", OnRPC_VoteRequest);
            rpcManager.RegisterRPC("VoteCast", OnRPC_VoteCast);
            rpcManager.RegisterRPC("VoteReadySet", OnRPC_VoteReadySet);
            rpcManager.RegisterRPC("VoteBeginLoad", OnRPC_VoteBeginLoad);
            rpcManager.RegisterRPC("VoteCancel", OnRPC_VoteCancel);

            _rpcRegistered = true;
            Debug.Log("[VoteSystemRPC] All RPCs registered");
        }

        #region Server -> Client RPCs

        public void Server_StartVote(string targetSceneId, string curtainGuid, bool notifyEvac, bool saveToFile, bool useLocation, string locationName, List<ulong> participantSteamIds)
        {
            if (!UseRPCMode || !_rpcRegistered)
            {
                Debug.Log("[VoteSystemRPC] RPC mode disabled, using legacy method");
                return;
            }

            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null || !rpcManager.IsServer)
                return;

            string hostSceneId = "";
            LocalPlayerManager.Instance.ComputeIsInGame(out hostSceneId);
            hostSceneId = hostSceneId ?? string.Empty;

            rpcManager.CallRPC("VoteStart", Net.HybridP2P.RPCTarget.AllClients, 0, (writer) =>
            {
                writer.Put(targetSceneId ?? "");
                writer.Put(curtainGuid ?? "");
                writer.Put(notifyEvac);
                writer.Put(saveToFile);
                writer.Put(useLocation);
                writer.Put(locationName ?? "");
                writer.Put(hostSceneId);

                writer.Put(participantSteamIds.Count);
                foreach (var steamId in participantSteamIds)
                {
                    writer.Put(steamId);
                }
            }, DeliveryMethod.ReliableOrdered);

            Debug.Log($"[VoteSystemRPC] Server sent vote start: target={targetSceneId}, participants={participantSteamIds.Count}");
        }

        public void Server_BroadcastReadySet(string pid, bool ready)
        {
            if (!UseRPCMode || !_rpcRegistered)
                return;

            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null || !rpcManager.IsServer)
                return;

            rpcManager.CallRPC("VoteReadySet", Net.HybridP2P.RPCTarget.AllClients, 0, (writer) =>
            {
                writer.Put(pid);
                writer.Put(ready);
            }, DeliveryMethod.ReliableOrdered);

            Debug.Log($"[VoteSystemRPC] Server broadcast ready: pid={pid}, ready={ready}");
        }

        public void Server_BroadcastBeginLoad()
        {
            if (!UseRPCMode || !_rpcRegistered)
                return;

            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null || !rpcManager.IsServer)
                return;

            rpcManager.CallRPC("VoteBeginLoad", Net.HybridP2P.RPCTarget.AllClients, 0, (writer) =>
            {
                writer.Put(_sceneNet.sceneTargetId ?? "");
                writer.Put(_sceneNet.sceneCurtainGuid ?? "");
                writer.Put(_sceneNet.sceneNotifyEvac);
                writer.Put(_sceneNet.sceneSaveToFile);
                writer.Put(_sceneNet.sceneUseLocation);
                writer.Put(_sceneNet.sceneLocationName ?? "");
            }, DeliveryMethod.ReliableOrdered);

            Debug.Log($"[VoteSystemRPC] Server broadcast begin load: target={_sceneNet.sceneTargetId}");
        }

        public void Server_BroadcastCancelVote()
        {
            if (!UseRPCMode || !_rpcRegistered)
                return;

            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null || !rpcManager.IsServer)
                return;

            rpcManager.CallRPC("VoteCancel", Net.HybridP2P.RPCTarget.AllClients, 0, (writer) => { }, DeliveryMethod.ReliableOrdered);

            Debug.Log($"[VoteSystemRPC] Server broadcast cancel vote");
        }

        #endregion

        #region Client -> Server RPCs

        public void Client_RequestVote(string targetId, string curtainGuid, bool notifyEvac, bool saveToFile, bool useLocation, string locationName)
        {
            if (!UseRPCMode || !_rpcRegistered)
                return;

            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null || rpcManager.IsServer)
                return;

            rpcManager.CallRPC("VoteRequest", Net.HybridP2P.RPCTarget.Server, 0, (writer) =>
            {
                writer.Put(targetId ?? "");
                writer.Put(curtainGuid ?? "");
                writer.Put(notifyEvac);
                writer.Put(saveToFile);
                writer.Put(useLocation);
                writer.Put(locationName ?? "");
            }, DeliveryMethod.ReliableOrdered);

            Debug.Log($"[VoteSystemRPC] Client sent vote request: target={targetId}");
        }

        public void Client_SendReady(bool ready)
        {
            if (!UseRPCMode || !_rpcRegistered)
                return;

            var rpcManager = Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager == null || rpcManager.IsServer)
                return;

            rpcManager.CallRPC("VoteCast", Net.HybridP2P.RPCTarget.Server, 0, (writer) =>
            {
                writer.Put(ready);
            }, DeliveryMethod.ReliableOrdered);

            Debug.Log($"[VoteSystemRPC] Client cast vote: ready={ready}");
        }

        #endregion

        #region RPC Handlers

        private void OnRPC_VoteStart(long senderConnectionId, NetDataReader reader)
        {
            if (_sceneNet == null) return;

            try
            {
                if (!SceneNet.TryGetString(reader, out var targetSceneId))
                {
                    Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: failed to read targetSceneId");
                    return;
                }

                if (!SceneNet.TryGetString(reader, out var curtainGuid))
                {
                    Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: failed to read curtainGuid");
                    return;
                }

                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: payload too short for notifyEvac"); return; }
                bool notifyEvac = reader.GetBool();

                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: payload too short for saveToFile"); return; }
                bool saveToFile = reader.GetBool();

                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: payload too short for useLocation"); return; }
                bool useLocation = reader.GetBool();

                if (!SceneNet.TryGetString(reader, out var locationName)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: failed to read locationName"); return; }

                if (!SceneNet.TryGetString(reader, out var hostSceneId)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: failed to read hostSceneId"); return; }

                if (!SceneNet.EnsureAvailable(reader, 4)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: payload too short for participantCount"); return; }
                int participantCount = reader.GetInt();

                var participantSteamIds = new List<ulong>();
                if (participantCount < 0)
                {
                    Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteStart: invalid participantCount={participantCount}");
                    return;
                }

                if (!SceneNet.EnsureAvailable(reader, participantCount * 8)) { Debug.LogWarning("[VoteSystemRPC] OnRPC_VoteStart: payload too short for participantSteamIds"); return; }

                for (int i = 0; i < participantCount; i++) participantSteamIds.Add(reader.GetULong());

                Debug.Log($"[VoteSystemRPC] Received vote start: target={targetSceneId}, participants={participantCount}");

                _sceneNet.sceneTargetId = targetSceneId;
                _sceneNet.sceneCurtainGuid = string.IsNullOrEmpty(curtainGuid) ? null : curtainGuid;
                _sceneNet.sceneNotifyEvac = notifyEvac;
                _sceneNet.sceneSaveToFile = saveToFile;
                _sceneNet.sceneUseLocation = useLocation;
                _sceneNet.sceneLocationName = locationName;

                _sceneNet.sceneParticipantIds.Clear();
                foreach (var steamId in participantSteamIds) _sceneNet.sceneParticipantIds.Add($"steam_{steamId}");

                var mySteamId = SteamUser.GetSteamID().m_SteamID;
                var myPid = $"steam_{mySteamId}";

                if (!string.IsNullOrEmpty(hostSceneId))
                {
                    string mySceneId = null;
                    LocalPlayerManager.Instance.ComputeIsInGame(out mySceneId);
                    mySceneId = mySceneId ?? string.Empty;

                    if (!string.Equals(hostSceneId, mySceneId, System.StringComparison.Ordinal))
                    {
                        Debug.Log($"[VoteSystemRPC] Different scene: host={hostSceneId}, me={mySceneId}");
                        return;
                    }
                }

                if (_sceneNet.sceneParticipantIds.Count > 0 && !_sceneNet.sceneParticipantIds.Contains(myPid))
                {
                    Debug.LogWarning($"[VoteSystemRPC] Not in participants: me={myPid}");
                    return;
                }

                _sceneNet.sceneVoteActive = true;
                _sceneNet.localReady = false;
                _sceneNet.sceneReady.Clear();
                foreach (var pid in _sceneNet.sceneParticipantIds) _sceneNet.sceneReady[pid] = false;

                Debug.Log($"[VoteSystemRPC] Vote started successfully: participants={_sceneNet.sceneParticipantIds.Count}");
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteStart: exception while parsing RPC payload: {ex}");
            }
        }

        private void OnRPC_VoteRequest(long senderConnectionId, NetDataReader reader)
        {
            if (_sceneNet == null || !NetService.Instance.IsServer) return;

            try
            {
                if (!SceneNet.TryGetString(reader, out var targetId))
                {
                    Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteRequest: failed to read targetId from {senderConnectionId}");
                    return;
                }

                // Server handles request (legacy flow)
                Debug.Log($"[VoteSystemRPC] Received VoteRequest from {senderConnectionId} for target={targetId}");
                // Implementation left to server-side vote manager
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteRequest: exception while parsing RPC payload from {senderConnectionId}: {ex}");
            }
        }

        private void OnRPC_VoteCast(long senderConnectionId, NetDataReader reader)
        {
            if (_sceneNet == null || !NetService.Instance.IsServer) return;

            try
            {
                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteCast: payload too short from {senderConnectionId}"); return; }
                bool ready = reader.GetBool();

                Debug.Log($"[VoteSystemRPC] Received VoteCast from {senderConnectionId}: ready={ready}");
                // Server should update vote state
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteCast: exception while parsing RPC payload from {senderConnectionId}: {ex}");
            }
        }

        private void OnRPC_VoteReadySet(long senderConnectionId, NetDataReader reader)
        {
            if (_sceneNet == null) return;

            try
            {
                if (!SceneNet.TryGetString(reader, out var pid)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteReadySet: failed to read pid from {senderConnectionId}"); return; }
                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteReadySet: payload too short from {senderConnectionId}"); return; }
                bool ready = reader.GetBool();

                Debug.Log($"[VoteSystemRPC] Received ReadySet for pid={pid}: ready={ready}");
                if (_sceneNet.sceneReady.ContainsKey(pid)) _sceneNet.sceneReady[pid] = ready;
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteReadySet: exception while parsing RPC payload from {senderConnectionId}: {ex}");
            }
        }

        private void OnRPC_VoteBeginLoad(long senderConnectionId, NetDataReader reader)
        {
            if (_sceneNet == null) return;

            try
            {
                if (!SceneNet.TryGetString(reader, out var targetSceneId)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: failed to read targetSceneId from {senderConnectionId}"); return; }
                if (!SceneNet.TryGetString(reader, out var curtainGuid)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: failed to read curtainGuid from {senderConnectionId}"); return; }

                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: payload too short for notifyEvac from {senderConnectionId}"); return; }
                bool notifyEvac = reader.GetBool();

                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: payload too short for saveToFile from {senderConnectionId}"); return; }
                bool saveToFile = reader.GetBool();

                if (!SceneNet.EnsureAvailable(reader, 1)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: payload too short for useLocation from {senderConnectionId}"); return; }
                bool useLocation = reader.GetBool();

                if (!SceneNet.TryGetString(reader, out var locationName)) { Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: failed to read locationName from {senderConnectionId}"); return; }

                Debug.Log($"[VoteSystemRPC] Received begin load: target={targetSceneId}");
                Debug.Log($"[VoteSystemRPC] BeginLoad details: curtain='{curtainGuid}', notifyEvac={notifyEvac}, saveToFile={saveToFile}, useLocation={useLocation}, locationName='{locationName}'");

                _sceneNet.sceneVoteActive = false;
                _sceneNet.sceneTargetId = targetSceneId;
                _sceneNet.sceneCurtainGuid = string.IsNullOrEmpty(curtainGuid) ? null : curtainGuid;
                _sceneNet.sceneNotifyEvac = notifyEvac;
                _sceneNet.sceneSaveToFile = saveToFile;
                _sceneNet.sceneUseLocation = useLocation;
                _sceneNet.sceneLocationName = locationName;

                bool invoked = false;
                try
                {
                    var map = CoopTool.GetMapSelectionEntrylist(targetSceneId);
                    if (map != null && string.Equals(_sceneNet.sceneLocationName, "OnPointerClick", System.StringComparison.Ordinal))
                    {
                        Debug.Log($"[VoteSystemRPC] Found MapSelectionEntry for target={targetSceneId}, attempting UI-path invoke");
                        try
                        {
                            _sceneNet.allowLocalSceneLoad = false;
                            SceneM.Call_NotifyEntryClicked_ByInvoke(MapSelectionView.Instance, map, null);
                            invoked = true;
                            Debug.Log($"[VoteSystemRPC] UI-path invoke succeeded for target={targetSceneId}");
                        }
                        catch (System.Exception ex)
                        {
                            Debug.LogWarning($"[VoteSystemRPC] MapSelectionEntry invoke failed: {ex.Message} -- falling back to local loader");
                        }
                    }
                }
                catch (System.Exception)
                {
                    // ignore and fall back
                }

                if (!invoked)
                {
                    Debug.Log($"[VoteSystemRPC] Falling back to TryPerformSceneLoad_Local for target={targetSceneId}");
                    var loadMethod = typeof(SceneNet).GetMethod("TryPerformSceneLoad_Local", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (loadMethod != null)
                    {
                        _sceneNet.allowLocalSceneLoad = true;
                        loadMethod.Invoke(_sceneNet, new object[] { targetSceneId, curtainGuid, notifyEvac, saveToFile, useLocation, locationName });
                    }
                }

                _sceneNet.sceneReady.Clear();
                _sceneNet.localReady = false;
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[VoteSystemRPC] OnRPC_VoteBeginLoad: exception while parsing RPC payload from {senderConnectionId}: {ex}");
            }
        }

        private void OnRPC_VoteCancel(long senderConnectionId, NetDataReader reader)
        {
            if (_sceneNet == null) return;

            Debug.Log($"[VoteSystemRPC] Received cancel vote");

            _sceneNet.sceneVoteActive = false;
            _sceneNet.localReady = false;
            _sceneNet.sceneReady.Clear();
        }

        #endregion

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }
    }
}

