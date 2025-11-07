// Escape-From-Duckov-Coop-Mod-Preview
// Copyright (C) 2025  Mr.sans and InitLoader's team
//
// This program is not a free software.
// It's distributed under a license based on AGPL-3.0,
// with strict additional restrictions:
//  YOU MUST NOT use this software for commercial purposes.
//  YOU MUST NOT use this software to run a headless game server.
//  YOU MUST include a conspicuous notice of attribution to
//  Mr-sans-and-InitLoader-s-team/Escape-From-Duckov-Coop-Mod-Preview as the original author.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.

using Steamworks;
using System.Net;
using System.Net.Sockets;
using System.Collections;
using UnityEngine.SceneManagement;

namespace EscapeFromDuckovCoopMod;

public enum NetworkTransportMode
{
    Direct,
    SteamP2P
}

public class NetService : MonoBehaviour, INetEventListener
{
    // ==== 配置开关：是否启用自动“模拟手动重连”相关逻辑 (任务13) ====
    public static bool AUTO_MANUAL_RECONNECT_ENABLED = false; // 默认关闭，可在运行时或配置文件开启
    public static NetService Instance;
    public int port = 9050;
    public List<string> hostList = new();
    public bool isConnecting;
    public string status = "";
    public string manualIP = "127.0.0.1";
    public string manualPort = "9050"; // GTX 5090 我也想要
    public bool networkStarted;
    public float broadcastTimer;
    public float broadcastInterval = 5f;
    public float syncTimer;
    public float syncInterval = 0.015f; // =========== Mod开发者注意现在是TI版本也就是满血版无同步延迟，0.03 ~33ms ===================

    public readonly HashSet<int> _dedupeShotFrame = new(); // 本帧已发过的标记

    // ===== 场景切换重连功能 =====
    // 缓存成功连接的IP和端口，用于场景切换后自动重连
    public string cachedConnectedIP = "";
    public int cachedConnectedPort = 0;
    public bool hasSuccessfulConnection = false;
    
    // 重连防抖机制 - 防止重连触发过于频繁
    private float lastReconnectTime = 0f;
    private const float RECONNECT_COOLDOWN = 10f; // 10秒冷却时间
    
    // 连接类型标记 - 区分手动连接和自动重连
    private bool isManualConnection = false; // true: 手动连接(UI点击), false: 自动重连

    // ===== 首次 AI 加载稳定后 5 秒模拟一次“手动重连” =====
    private bool _postAiManualReconnectScheduled; // 已经安排等待稳定
    private bool _postAiManualReconnectDone;      // 已执行
    private Coroutine _postAiManualReconnectCoro; // 运行中的协程

    // ===== 地堡(无AI场景)返回后自动重连（可重复，每次进入都触发） =====
    private bool _bunkerReconnectScheduled; // 当前场景是否已调度
    private Coroutine _bunkerReconnectCoro;

    // ===== 通用：场景变化 + 玩家发生移动 后 5 秒重连（用户需求） =====
    private bool _sceneMoveReconnectScheduled; // 已开始监听移动
    private bool _sceneMoveReconnectDone;      // 已完成本场景移动重连
    private Coroutine _sceneMoveReconnectCoro; // 协程引用

    // ==== UI 弹窗控制 ====
    public bool disableDisconnectDialog = true; // 默认关闭断开弹窗（可改为设置）

    // 客户端：按 endPoint(玩家ID) 管理
    public readonly Dictionary<string, PlayerStatus> clientPlayerStatuses = new();
    public readonly Dictionary<string, GameObject> clientRemoteCharacters = new();

    //服务器主机玩家管理
    public readonly Dictionary<NetPeer, PlayerStatus> playerStatuses = new();
    public readonly Dictionary<NetPeer, GameObject> remoteCharacters = new();
    public NetPeer connectedPeer;
    public HashSet<string> hostSet = new();

    //本地玩家状态
    public PlayerStatus localPlayerStatus;

    public NetManager netManager;
    public NetDataWriter writer;
    public bool IsServer { get; private set; }
    public NetworkTransportMode TransportMode { get; private set; } = NetworkTransportMode.Direct;
    public SteamLobbyOptions LobbyOptions { get; private set; } = SteamLobbyOptions.CreateDefault();

    public void OnEnable()
    {
        Instance = this;
        if (SteamP2PLoader.Instance != null)
        {
            SteamP2PLoader.Instance.UseSteamP2P = TransportMode == NetworkTransportMode.SteamP2P;
        }

        // 订阅首次 AI Root 种子事件（客户端）
        try
        {
            AIHandle.OnInitialAiSeedsReceived -= HandleInitialAiSeedsEvent; // 防重复
            AIHandle.OnInitialAiSeedsReceived += HandleInitialAiSeedsEvent;
        }
        catch { }

        // 订阅场景加载（用于地堡/Hideout/无AI场景）
        try { SceneManager.sceneLoaded -= OnSceneLoaded; SceneManager.sceneLoaded += OnSceneLoaded; } catch { }
    }

    public void OnDisable()
    {
        try { AIHandle.OnInitialAiSeedsReceived -= HandleInitialAiSeedsEvent; } catch { }
        try { SceneManager.sceneLoaded -= OnSceneLoaded; } catch { }
    }

    public void SetTransportMode(NetworkTransportMode mode)
    {
        if (TransportMode == mode)
            return;

        TransportMode = mode;

        if (SteamP2PLoader.Instance != null)
        {
            SteamP2PLoader.Instance.UseSteamP2P = mode == NetworkTransportMode.SteamP2P;
        }

        if (mode != NetworkTransportMode.SteamP2P && SteamLobbyManager.Instance != null)
        {
            SteamLobbyManager.Instance.LeaveLobby();
        }

        if (networkStarted)
        {
            StopNetwork();
        }
    }

    public void ConfigureLobbyOptions(SteamLobbyOptions options)
    {
        LobbyOptions = options != null ? options : SteamLobbyOptions.CreateDefault();

        if (SteamLobbyManager.Instance != null)
        {
            SteamLobbyManager.Instance.UpdateLobbySettings(LobbyOptions);
        }
    }

    public void OnPeerConnected(NetPeer peer)
    {
        Debug.Log(CoopLocalization.Get("net.connectionSuccess", peer.EndPoint.ToString()));
        connectedPeer = peer;

        if (!IsServer)
        {
            status = CoopLocalization.Get("net.connectedTo", peer.EndPoint.ToString());
            isConnecting = false;
            // 只有手动连接成功才更新缓存
            if (isManualConnection)
            {
                cachedConnectedIP = peer.EndPoint.Address.ToString();
                cachedConnectedPort = peer.EndPoint.Port;
                hasSuccessfulConnection = true;
                Debug.Log($"[COOP] 手动连接成功，缓存连接信息: {cachedConnectedIP}:{cachedConnectedPort}");
                isManualConnection = false; // 重置标记
            }
            else
            {
                Debug.Log($"[COOP] 自动重连成功，不更新缓存: {peer.EndPoint.Address}:{peer.EndPoint.Port}");
            }
            Send_ClientStatus.Instance.SendClientStatusUpdate();
        }

        if (!playerStatuses.ContainsKey(peer))
            playerStatuses[peer] = new PlayerStatus
            {
                EndPoint = peer.EndPoint.ToString(),
                PlayerName = IsServer ? $"Player_{peer.Id}" : "Host",
                Latency = peer.Ping,
                IsInGame = false,
                LastIsInGame = false,
                Position = Vector3.zero,
                Rotation = Quaternion.identity,
                CustomFaceJson = null
            };
        
            var relay = EscapeFromDuckovCoopMod.Net.HybridP2P.HybridP2PRelay.Instance;
            if (relay != null)
            {
                var endPoint = peer.EndPoint as System.Net.IPEndPoint;
                Debug.Log($"[NetService] OnPeerConnected - relay={relay != null}, endPoint={endPoint}, mapper={SteamEndPointMapper.Instance != null}");
                
                if (endPoint != null && SteamEndPointMapper.Instance != null)
                {
                    if (SteamEndPointMapper.Instance.TryGetSteamID(endPoint, out Steamworks.CSteamID steamID))
                    {
                        var natType = EscapeFromDuckovCoopMod.Net.HybridP2P.NATType.Moderate;
                        relay.RegisterConnection(peer.EndPoint.ToString(), steamID, natType);
                        Debug.Log($"[NetService] Registered connection to HybridP2PRelay: {peer.EndPoint} -> {steamID}, NAT: {natType}");
                        
                        if (!IsServer)
                        {
                            var hostStatus = playerStatuses[peer];
                            hostStatus.NATType = natType;
                            hostStatus.UseRelay = false;
                        }
                    }
                    else
                    {
                        Debug.LogWarning($"[NetService] TryGetSteamID failed for {endPoint}");
                    }
                }
                else
                {
                    Debug.LogWarning($"[NetService] Cannot register: endPoint={endPoint}, mapper={SteamEndPointMapper.Instance != null}");
                }
            }
            else
            {
                Debug.LogWarning($"[NetService] HybridP2PRelay.Instance is null");
            }

        if (IsServer) SendLocalPlayerStatus.Instance.SendPlayerStatusUpdate();

        if (IsServer)
        {
            // 1) 主机自己
            var hostMain = CharacterMainControl.Main;
            var hostH = hostMain ? hostMain.GetComponentInChildren<Health>(true) : null;
            if (hostH)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.AUTH_HEALTH_REMOTE);
                w.Put(GetPlayerId(null)); // Host 的 playerId
                try
                {
                    w.Put(hostH.MaxHealth);
                }
                catch
                {
                    w.Put(0f);
                }

                try
                {
                    w.Put(hostH.CurrentHealth);
                }
                catch
                {
                    w.Put(0f);
                }

                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }

            if (remoteCharacters != null)
                foreach (var kv in remoteCharacters)
                {
                    var owner = kv.Key;
                    var go = kv.Value;

                    if (owner == null || go == null) continue;

                    var h = go.GetComponentInChildren<Health>(true);
                    if (!h) continue;

                    var w = new NetDataWriter();
                    w.Put((byte)Op.AUTH_HEALTH_REMOTE);
                    w.Put(GetPlayerId(owner)); // 原主的 playerId
                    try
                    {
                        w.Put(h.MaxHealth);
                    }
                    catch
                    {
                        w.Put(0f);
                    }

                    try
                    {
                        w.Put(h.CurrentHealth);
                    }
                    catch
                    {
                        w.Put(0f);
                    }

                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
        }
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        Debug.Log(CoopLocalization.Get("net.disconnected", peer.EndPoint.ToString(), disconnectInfo.Reason.ToString()));
        if (!IsServer)
        {
            status = CoopLocalization.Get("net.connectionLost");
            isConnecting = false;
            
            // 只有在手动断开连接时才清除缓存，自动重连失败时保留缓存
            if (isManualConnection && (disconnectInfo.Reason == DisconnectReason.DisconnectPeerCalled || 
                disconnectInfo.Reason == DisconnectReason.RemoteConnectionClose))
            {
                hasSuccessfulConnection = false;
                cachedConnectedIP = "";
                cachedConnectedPort = 0;
                Debug.Log("[COOP] 手动断开连接，清除缓存的连接信息");
            }
            else
            {
                Debug.Log($"[COOP] 连接断开 ({disconnectInfo.Reason})，保留缓存的连接信息用于重连");
            }

            // 重置手动连接标记
            isManualConnection = false;
            if (!disableDisconnectDialog)
            {
                var ui = MModUI.Instance;
                if (ui != null)
                {
                    string reason = $"{CoopLocalization.Get("net.disconnected", peer.EndPoint.ToString(), disconnectInfo.Reason.ToString())}";
                    ui.ShowDisconnectDialog(reason);
                }
            }
        }

        if (connectedPeer == peer) connectedPeer = null;

        if (playerStatuses.ContainsKey(peer))
        {
            var _st = playerStatuses[peer];
            if (_st != null && !string.IsNullOrEmpty(_st.EndPoint))
                SceneNet.Instance._cliLastSceneIdByPlayer.Remove(_st.EndPoint);
            playerStatuses.Remove(peer);
        }

        if (remoteCharacters.ContainsKey(peer) && remoteCharacters[peer] != null)
        {
            Destroy(remoteCharacters[peer]);
            remoteCharacters.Remove(peer);
        }
        
        var relay = EscapeFromDuckovCoopMod.Net.HybridP2P.HybridP2PRelay.Instance;
        if (relay != null)
        {
            relay.UnregisterConnection(peer.EndPoint.ToString());
            Debug.Log($"[NetService] Unregistered connection from HybridP2PRelay: {peer.EndPoint}");
        }

        if (!SteamP2PLoader.Instance.UseSteamP2P || SteamP2PManager.Instance == null)
            return;
        try
        {
            Debug.Log($"[Patch_OnPeerDisconnected] LiteNetLib断开: {peer.EndPoint}, 原因: {disconnectInfo.Reason}");
            if (SteamEndPointMapper.Instance != null &&
                SteamEndPointMapper.Instance.TryGetSteamID(peer.EndPoint, out CSteamID remoteSteamID))
            {
                Debug.Log($"[Patch_OnPeerDisconnected] 关闭Steam P2P会话: {remoteSteamID}");
                if (SteamNetworking.CloseP2PSessionWithUser(remoteSteamID))
                {
                    Debug.Log($"[Patch_OnPeerDisconnected] ✓ 成功关闭P2P会话");
                }
                SteamEndPointMapper.Instance.UnregisterSteamID(remoteSteamID);
                Debug.Log($"[Patch_OnPeerDisconnected] ✓ 已清理映射");
                if (SteamP2PManager.Instance != null)
                {
                    SteamP2PManager.Instance.ClearAcceptedSession(remoteSteamID);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Patch_OnPeerDisconnected] 异常: {ex}");
        }



    }

    public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
    {
        string endPointStr = endPoint != null ? endPoint.ToString() : "null";
        Debug.LogError(CoopLocalization.Get("net.networkError", socketError, endPointStr));
    }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
    {
        ModBehaviourF.Instance.OnNetworkReceive(peer, reader, channelNumber, deliveryMethod);
    }

    public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
    {
        var msg = reader.GetString();

        if (IsServer && msg == "DISCOVER_REQUEST")
        {
            writer.Reset();
            writer.Put("DISCOVER_RESPONSE");
            netManager.SendUnconnectedMessage(writer, remoteEndPoint);
        }
        else if (!IsServer && msg == "DISCOVER_RESPONSE")
        {
            var hostInfo = remoteEndPoint.Address + ":" + port;
            if (!hostSet.Contains(hostInfo))
            {
                hostSet.Add(hostInfo);
                hostList.Add(hostInfo);
                Debug.Log(CoopLocalization.Get("net.hostDiscovered", hostInfo));
            }
        }
    }

    public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
    {
        if (playerStatuses.ContainsKey(peer))
            playerStatuses[peer].Latency = latency;
    }

    public void OnConnectionRequest(ConnectionRequest request)
    {
        if (IsServer)
        {
            if (request.Data != null && request.Data.GetString() == "gameKey") request.Accept();
            else request.Reject();
        }
        else
        {
            request.Reject();
        }
    }

    public void StartNetwork(bool isServer, bool keepSteamLobby = false)
    {
        StopNetwork(!keepSteamLobby);
        COOPManager.AIHandle.freezeAI = !isServer;
        IsServer = isServer;
        writer = new NetDataWriter();
        netManager = new NetManager(this)
        {
            BroadcastReceiveEnabled = true
        };


        if (IsServer)
        {
            var started = netManager.Start(port);
            if (started)
            {
                Debug.Log(CoopLocalization.Get("net.serverStarted", port));
            }
            else
            {
                Debug.LogError(CoopLocalization.Get("net.serverStartFailed"));
            }
        }
        else
        {
            var started = netManager.Start();
            if (started)
            {
                Debug.Log(CoopLocalization.Get("net.clientStarted"));
                if (TransportMode == NetworkTransportMode.Direct)
                {
                    CoopTool.SendBroadcastDiscovery();
                }
            }
            else
            {
                Debug.LogError(CoopLocalization.Get("net.clientStartFailed"));
            }
        }

        networkStarted = true;
        status = CoopLocalization.Get("net.networkStarted");
        hostList.Clear();
        hostSet.Clear();
        isConnecting = false;
        connectedPeer = null;

        // 清理旧远端对象（避免残留幽灵）
        if (remoteCharacters != null && remoteCharacters.Count > 0)
        {
            foreach (var kv in remoteCharacters)
            {
                if (kv.Value)
                {
                    Debug.Log($"[NET-INIT] Destroy stale server-side remote clone for peer={kv.Key?.EndPoint}");
                    Destroy(kv.Value);
                }
            }
        }
        if (clientRemoteCharacters != null && clientRemoteCharacters.Count > 0)
        {
            foreach (var kv in clientRemoteCharacters)
            {
                if (kv.Value)
                {
                    Debug.Log($"[NET-INIT] Destroy stale client-side remote clone id={kv.Key}");
                    Destroy(kv.Value);
                }
            }
        }
        playerStatuses.Clear();
        remoteCharacters.Clear();
        clientPlayerStatuses.Clear();
        clientRemoteCharacters.Clear();

        LocalPlayerManager.Instance.InitializeLocalPlayer();
        if (IsServer)
        {
            ItemAgent_Gun.OnMainCharacterShootEvent -= COOPManager.WeaponHandle.Host_OnMainCharacterShoot;
            ItemAgent_Gun.OnMainCharacterShootEvent += COOPManager.WeaponHandle.Host_OnMainCharacterShoot;
        }


        // ===== 正确的 Steam P2P 初始化路径：在 P2P 可用时执行 =====
        bool wantsP2P = TransportMode == NetworkTransportMode.SteamP2P;
        bool p2pAvailable =
            wantsP2P &&
            SteamP2PLoader.Instance != null &&
            SteamManager.Initialized &&
            SteamP2PManager.Instance != null &&   // Loader.Init 正常时会挂上
            SteamP2PLoader.Instance.UseSteamP2P;

        Debug.Log($"[StartNetwork] WantsP2P={wantsP2P}, P2P可用={p2pAvailable}, UseSteamP2P={SteamP2PLoader.Instance?.UseSteamP2P}, " +
                  $"SteamInit={SteamManager.Initialized}, IsServer={IsServer}, NetRunning={netManager?.IsRunning}");

        if (p2pAvailable)
        {
            Debug.Log("[StartNetwork] 联机Mod已启动，初始化Steam P2P组件"); // ← 现在会正常打印

            if (netManager != null)
            {
                // 使用 Steam P2P 时让 LiteNetLib 不去占 UDP socket
                netManager.UseNativeSockets = false;
                Debug.Log("[StartNetwork] ✓ UseNativeSockets=false（P2P 模式）");
            }

            // 保险：确保必要组件存在（Loader.Init 一般已创建）
            if (SteamEndPointMapper.Instance == null)
                DontDestroyOnLoad(new GameObject("SteamEndPointMapper").AddComponent<SteamEndPointMapper>());
            if (SteamLobbyManager.Instance == null)
                DontDestroyOnLoad(new GameObject("SteamLobbyManager").AddComponent<SteamLobbyManager>());

            // 【可选】是否在这里创建 Lobby：建议不要，这会与 OnLobbyCreated 的二次 Start 冲突（见下文）
            if (!keepSteamLobby && IsServer && SteamLobbyManager.Instance != null && !SteamLobbyManager.Instance.IsInLobby)
            {
                SteamLobbyManager.Instance.CreateLobby(LobbyOptions);
            }
        }
        else
        {
            // 回退到纯 UDP
            if (netManager != null)
            {
                netManager.UseNativeSockets = true;
                if (wantsP2P)
                {
                    Debug.LogWarning("[StartNetwork] Steam P2P 不可用，回退 UDP（UseNativeSockets=true）");
                }
                else
                {
                    Debug.Log("[StartNetwork] 使用直连模式（UseNativeSockets=true）");
                }
            }
        }



    }

    public void StopNetwork(bool leaveSteamLobby = true)
    {
        if (netManager != null && netManager.IsRunning)
        {
            netManager.Stop();
            Debug.Log(CoopLocalization.Get("net.networkStopped"));
        }

        IsServer = false;
        networkStarted = false;
        connectedPeer = null;

        // 停止网络时清除缓存的连接信息
        ClearConnectionCache();

        if (leaveSteamLobby && TransportMode == NetworkTransportMode.SteamP2P && SteamLobbyManager.Instance != null && SteamLobbyManager.Instance.IsInLobby)
        {
            SteamLobbyManager.Instance.LeaveLobby();
        }

        playerStatuses.Clear();
        clientPlayerStatuses.Clear();

        localPlayerStatus = null;

        foreach (var kvp in remoteCharacters)
            if (kvp.Value != null)
                Destroy(kvp.Value);
        remoteCharacters.Clear();

        foreach (var kvp in clientRemoteCharacters)
            if (kvp.Value != null)
                Destroy(kvp.Value);
        clientRemoteCharacters.Clear();

        ItemAgent_Gun.OnMainCharacterShootEvent -= COOPManager.WeaponHandle.Host_OnMainCharacterShoot;

        // 停止网络时中止协程
        if (_postAiManualReconnectCoro != null)
        {
            try { StopCoroutine(_postAiManualReconnectCoro); } catch { }
            _postAiManualReconnectCoro = null;
        }
        if (_bunkerReconnectCoro != null)
        {
            try { StopCoroutine(_bunkerReconnectCoro); } catch { }
            _bunkerReconnectCoro = null;
        }
        _bunkerReconnectScheduled = false;
    }

    // 统一清理所有远端克隆（玩家手动重连时 networkStarted 仍为 true 会跳过 StartNetwork 的首次清理逻辑，导致幽灵叠加）
    private void PurgeAllRemoteClones(string reason)
    {
        int serverCount = 0;
        if (remoteCharacters != null && remoteCharacters.Count > 0)
        {
            foreach (var kv in remoteCharacters)
            {
                if (kv.Value)
                {
                    Destroy(kv.Value);
                    serverCount++;
                }
            }
            remoteCharacters.Clear();
        }

        int clientCount = 0;
        if (clientRemoteCharacters != null && clientRemoteCharacters.Count > 0)
        {
            foreach (var kv in clientRemoteCharacters)
            {
                if (kv.Value)
                {
                    Destroy(kv.Value);
                    clientCount++;
                }
            }
            clientRemoteCharacters.Clear();
        }

        if (serverCount > 0 || clientCount > 0)
        {
            Debug.Log($"[NET-RECONNECT] Purged {serverCount} server-side + {clientCount} client-side remote clones (reason={reason})");
        }
    }

    // ====== 首次 AI 种子事件回调（客户端）======
    private void HandleInitialAiSeedsEvent(int count, int sceneSeed)
    {
        if (IsServer) return; // 仅客户端需要
        if (_postAiManualReconnectDone) return; // 已执行过
        if (_postAiManualReconnectScheduled) return; // 已安排
        if (!AUTO_MANUAL_RECONNECT_ENABLED)
        {
            Debug.Log("[NET-RECONNECT] Auto manual reconnect disabled (AFTER-AI)");
            return;
        }

        _postAiManualReconnectScheduled = true;
        Debug.Log($"[NET-RECONNECT][AFTER-AI] 收到首次AI种子事件 count={count} sceneSeed={sceneSeed}，开始等待AI稳定...");
        try
        {
            if (_postAiManualReconnectCoro != null) { try { StopCoroutine(_postAiManualReconnectCoro); } catch { } }
            _postAiManualReconnectCoro = StartCoroutine(_DoManualReconnectAfterAi());
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NET-RECONNECT][AFTER-AI] 启动协程异常: {ex.Message}");
        }
    }

    private IEnumerator _DoManualReconnectAfterAi()
    {
        const float stableWindow = 2f;      // AI数量保持不变的时间窗口
        const float pollInterval = 0.5f;    // 轮询间隔
        const float extraDelay = 5f;        // 稳定后附加等待
        const float timeout = 30f;          // 最大等待

        int lastCount = -1;
        float lastChangeTime = Time.realtimeSinceStartup;
        float startTime = Time.realtimeSinceStartup;

        while (true)
        {
            int cur = AITool.aiById.Count; // 当前已注册AI数量
            if (cur != lastCount)
            {
                lastCount = cur;
                lastChangeTime = Time.realtimeSinceStartup;
                Debug.Log($"[NET-RECONNECT][AFTER-AI] AI数量变化 -> {cur}");
            }

            if (Time.realtimeSinceStartup - startTime > timeout)
            {
                Debug.LogWarning("[NET-RECONNECT][AFTER-AI] 等待AI稳定超时，放弃模拟重连");
                _postAiManualReconnectScheduled = false; // 允许以后再尝试（若有后续机制）
                yield break;
            }

            if (Time.realtimeSinceStartup - lastChangeTime >= stableWindow)
            {
                Debug.Log($"[NET-RECONNECT][AFTER-AI] AI数量已稳定 {lastCount} 个，准备额外等待 {extraDelay:F1}s 后执行模拟手动重连");
                break;
            }
            yield return new WaitForSeconds(pollInterval);
        }

        // 附加等待
        yield return new WaitForSeconds(extraDelay);

        // 获取 IP/端口：优先使用缓存；若无则用当前连接对端
        string ip = cachedConnectedIP;
        int portVal = cachedConnectedPort;
        if (string.IsNullOrEmpty(ip) || portVal <= 0)
        {
            if (connectedPeer != null)
            {
                ip = connectedPeer.EndPoint.Address.ToString();
                portVal = connectedPeer.EndPoint.Port;
                Debug.Log($"[NET-RECONNECT][AFTER-AI] 缓存为空，使用当前连接端点 {ip}:{portVal}");
            }
        }

        if (string.IsNullOrEmpty(ip) || portVal <= 0)
        {
            Debug.LogWarning("[NET-RECONNECT][AFTER-AI] 没有有效的IP/端口，取消模拟重连");
            _postAiManualReconnectScheduled = false;
            yield break;
        }

        // 设为“手动连接”以复用手动路径（缓存、日志等）
        isManualConnection = true;
        _postAiManualReconnectDone = true;
        Debug.Log($"[NET-RECONNECT][AFTER-AI] 开始执行模拟手动重连 -> {ip}:{portVal}");

        // 清理潜在幽灵
        PurgeAllRemoteClones("post-ai");

        // 执行连接（ConnectToHost 内部会处理 networkStarted 切换及缓存）
        try
        {
            ConnectToHost(ip, portVal);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NET-RECONNECT][AFTER-AI] 模拟手动重连异常: {ex.Message}");
        }

        _postAiManualReconnectCoro = null;
    }

    // ============== 场景加载（地堡/Hideout 场景） ==============
    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        var name = scene.name ?? string.Empty;
        Debug.Log($"[SCENE-LOADED] name='{name}' mode={mode}");
        if (IsServer) return;
        if (!AUTO_MANUAL_RECONNECT_ENABLED)
        {
            Debug.Log("[NET-RECONNECT] Auto manual reconnect disabled (SCENE-LOADED)");
            return;
        }

        // 地堡/藏身处识别关键字（可扩展）
        bool isBunker =
            name.IndexOf("bunker", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("hideout", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("base", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.Contains("地堡");

        if (!isBunker) return; // 非地堡不处理

        if (_bunkerReconnectScheduled)
        {
            Debug.Log($"[NET-RECONNECT][BUNKER] 已有调度未完成，跳过 name='{name}'");
            return;
        }

        // 只要有可用的 host 信息（缓存 或 仍保持的 connectedPeer）就允许调度
        string probeIp = cachedConnectedIP;
        int probePort = cachedConnectedPort;
        if ((string.IsNullOrEmpty(probeIp) || probePort <= 0) && connectedPeer != null)
        {
            try
            {
                probeIp = connectedPeer.EndPoint.Address.ToString();
                probePort = connectedPeer.EndPoint.Port;
                Debug.Log($"[NET-RECONNECT][BUNKER] 用 connectedPeer 端点填充缺失缓存 {probeIp}:{probePort}");
            }
            catch { }
        }

        if (string.IsNullOrEmpty(probeIp) || probePort <= 0)
        {
            Debug.Log($"[NET-RECONNECT][BUNKER] 跳过：无可用连接信息 (hasSuccessfulConnection={hasSuccessfulConnection}, cached='{cachedConnectedIP}:{cachedConnectedPort}', cp={(connectedPeer!=null ? connectedPeer.EndPoint.ToString():"null")})");
            return;
        }

        _bunkerReconnectScheduled = true;
        Debug.Log($"[NET-RECONNECT][BUNKER] 识别地堡场景 name='{name}'，10s后自动重连 (allowWithoutManualCache, hasSuccessfulConnection={hasSuccessfulConnection})");
        try
        {
            if (_bunkerReconnectCoro != null) { try { StopCoroutine(_bunkerReconnectCoro); } catch { } }
            _bunkerReconnectCoro = StartCoroutine(_DoManualReconnectAfterBunker(name));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NET-RECONNECT][BUNKER] 启动协程失败: {ex.Message}");
        }

        // —— 通用“场景变化并移动后 5 秒重连”逻辑：排除 LoadingScreen 类场景，避免重复 ——
        if (!_sceneMoveReconnectDone && !_sceneMoveReconnectScheduled)
        {
            if (!name.Contains("LoadingScreen"))
            {
                // 若已经因为 AI 稳定执行过一次手动重连，本场景就不再重复（可按需去掉）
                if (_postAiManualReconnectDone)
                {
                    Debug.Log("[NET-RECONNECT][MOVE-SCENE] 已执行过 AI 稳定重连，本场景跳过移动重连");
                }
                else
                {
                    _sceneMoveReconnectScheduled = true;
                    Debug.Log($"[NET-RECONNECT][MOVE-SCENE] 场景 '{name}' 加载完成，开始监听玩家移动以触发延迟重连");
                    try
                    {
                        if (_sceneMoveReconnectCoro != null) { try { StopCoroutine(_sceneMoveReconnectCoro); } catch { } }
                        _sceneMoveReconnectCoro = StartCoroutine(_DoReconnectAfterSceneMove(name));
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"[NET-RECONNECT][MOVE-SCENE] 启动协程失败: {ex.Message}");
                        _sceneMoveReconnectScheduled = false;
                    }
                }
            }
        }
    }

    private IEnumerator _DoManualReconnectAfterBunker(string sceneName)
    {
        const float wait = 10f; // 用户要求：加载完成后 10 秒自动重连
        if (!AUTO_MANUAL_RECONNECT_ENABLED) yield break;
        yield return new WaitForSeconds(wait);

        string ip = cachedConnectedIP;
        int portVal = cachedConnectedPort;
        if (string.IsNullOrEmpty(ip) || portVal <= 0)
        {
            if (connectedPeer != null)
            {
                ip = connectedPeer.EndPoint.Address.ToString();
                portVal = connectedPeer.EndPoint.Port;
                Debug.Log($"[NET-RECONNECT][BUNKER] 使用当前连接端点 {ip}:{portVal}");
            }
        }

        if (string.IsNullOrEmpty(ip) || portVal <= 0)
        {
            Debug.LogWarning("[NET-RECONNECT][BUNKER] 无有效IP/端口，取消地堡重连");
            _bunkerReconnectScheduled = false;
            _bunkerReconnectCoro = null;
            yield break;
        }

        isManualConnection = true; // 走手动路径
        Debug.Log($"[NET-RECONNECT][BUNKER] 延迟 {wait:F1}s 后执行模拟手动重连 -> {ip}:{portVal} (scene={sceneName})");
        PurgeAllRemoteClones("bunker");
        try { ConnectToHost(ip, portVal); } catch (Exception ex) { Debug.LogWarning($"[NET-RECONNECT][BUNKER] 重连异常: {ex.Message}"); }
        _bunkerReconnectCoro = null;
        _bunkerReconnectScheduled = false; // 允许下次进入再次调度
    }

    // ===== 场景移动后 5 秒重连 =====
    private IEnumerator _DoReconnectAfterSceneMove(string sceneName)
    {
        const float moveThreshold = 0.5f; // 认为“玩家已移动”的距离阈值
        const float waitAfterMove = 5f;    // 移动检测到后再等待 5 秒重连
        const float maxWatch = 40f;        // 最长监听时间，超过则放弃
        float startTime = Time.realtimeSinceStartup;
        if (!AUTO_MANUAL_RECONNECT_ENABLED) yield break;

        // 等待玩家主控对象出现
        CharacterMainControl cmc = null;
        int guard = 0;
        while (cmc == null && guard++ < 200)
        {
            cmc = CharacterMainControl.Main;
            if (cmc != null) break;
            yield return new WaitForSeconds(0.1f);
        }

        if (cmc == null)
        {
            Debug.LogWarning("[NET-RECONNECT][MOVE-SCENE] 获取主角色失败，放弃本次移动重连");
            _sceneMoveReconnectScheduled = false;
            _sceneMoveReconnectCoro = null;
            yield break;
        }

        var t = cmc.transform;
        var origin = t.position;
        Debug.Log($"[NET-RECONNECT][MOVE-SCENE] 开始监听移动 scene='{sceneName}' origin={origin}");

        // 监听位置变化
        while (Time.realtimeSinceStartup - startTime < maxWatch)
        {
            var cur = t.position;
            var dist = Vector3.Distance(cur, origin);
            if (dist >= moveThreshold)
            {
                Debug.Log($"[NET-RECONNECT][MOVE-SCENE] 检测到位移 dist={dist:F2} >= {moveThreshold}, 将在 {waitAfterMove:F1}s 后执行手动重连");
                break;
            }
            yield return new WaitForSeconds(0.25f);
        }

        if (Time.realtimeSinceStartup - startTime >= maxWatch)
        {
            Debug.Log("[NET-RECONNECT][MOVE-SCENE] 移动监听超时未检测到移动，取消重连");
            _sceneMoveReconnectScheduled = false;
            _sceneMoveReconnectCoro = null;
            yield break;
        }

        yield return new WaitForSeconds(waitAfterMove);

        // 获取连接信息
        string ip = cachedConnectedIP;
        int portVal = cachedConnectedPort;
        if ((string.IsNullOrEmpty(ip) || portVal <= 0) && connectedPeer != null)
        {
            try
            {
                ip = connectedPeer.EndPoint.Address.ToString();
                portVal = connectedPeer.EndPoint.Port;
                Debug.Log($"[NET-RECONNECT][MOVE-SCENE] 用 connectedPeer 端点填充缺失缓存 {ip}:{portVal}");
            }
            catch { }
        }

        if (string.IsNullOrEmpty(ip) || portVal <= 0)
        {
            Debug.Log("[NET-RECONNECT][MOVE-SCENE] 无有效连接信息，取消执行");
            _sceneMoveReconnectScheduled = false;
            _sceneMoveReconnectCoro = null;
            yield break;
        }

        if (_postAiManualReconnectDone)
        {
            Debug.Log("[NET-RECONNECT][MOVE-SCENE] 已执行过 AI 稳定重连，本次移动重连跳过");
            _sceneMoveReconnectScheduled = false;
            _sceneMoveReconnectCoro = null;
            yield break;
        }

        isManualConnection = true;
        _sceneMoveReconnectDone = true;
        Debug.Log($"[NET-RECONNECT][MOVE-SCENE] 执行手动重连 -> {ip}:{portVal} (scene={sceneName})");
        PurgeAllRemoteClones("move-scene");
        try { ConnectToHost(ip, portVal); } catch (Exception ex) { Debug.LogWarning($"[NET-RECONNECT][MOVE-SCENE] 重连异常: {ex.Message}"); }
        _sceneMoveReconnectScheduled = false;
        _sceneMoveReconnectCoro = null;
    }

    public void ConnectToHost(string ip, int port)
    {
        // 标记为手动连接（从UI调用）
        isManualConnection = true;
        
        // 基础校验
        if (string.IsNullOrWhiteSpace(ip))
        {
            status = CoopLocalization.Get("net.ipEmpty");
            isConnecting = false;
            return;
        }

        if (port <= 0 || port > 65535)
        {
            status = CoopLocalization.Get("net.invalidPort");
            isConnecting = false;
            return;
        }

        if (IsServer)
        {
            Debug.LogWarning(CoopLocalization.Get("net.serverModeCannotConnect"));
            return;
        }

        if (isConnecting)
        {
            Debug.LogWarning(CoopLocalization.Get("net.alreadyConnecting"));
            return;
        }

        //如未启动或仍在主机模式，则切到"客户端网络"
        if (netManager == null || !netManager.IsRunning || IsServer || !networkStarted)
            try
            {
                StartNetwork(false); // 启动/切换到客户端模式
            }
            catch (Exception e)
            {
                Debug.LogError(CoopLocalization.Get("net.clientNetworkStartFailed", e));
                status = CoopLocalization.Get("net.clientNetworkStartFailedStatus");
                isConnecting = false;
                return;
            }

        // 二次确认
        if (netManager == null || !netManager.IsRunning)
        {
            status = CoopLocalization.Get("net.clientNotStarted");
            isConnecting = false;
            return;
        }

        try
        {
            status = CoopLocalization.Get("net.connectingTo", ip, port);
            isConnecting = true;

            // 即使 networkStarted 已经是 true，也要主动清理旧的远端克隆，防止手动重连产生满血幽灵
            PurgeAllRemoteClones("connect");

            // 若已有连接，先断开（以免残留状态）
            try
            {
                connectedPeer?.Disconnect();
            }
            catch
            {
            }

            connectedPeer = null;

            if (writer == null) writer = new NetDataWriter();

            writer.Reset();
            writer.Put("gameKey");
            netManager.Connect(ip, port, writer);
        }
        catch (Exception ex)
        {
            Debug.LogError(CoopLocalization.Get("net.connectionFailedLog", ex));
            status = CoopLocalization.Get("net.connectionFailed");
            isConnecting = false;
            connectedPeer = null;
            isManualConnection = false; // 重置手动连接标记（失败不缓存）
        }
    }


    public bool IsSelfId(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;

        // 主机形式：Host:PORT
        if (IsServer && id.StartsWith($"Host:{port}")) return true;

        // 已知的本地状态端点（主机或客户端初始化时可能已填）
        var mine = localPlayerStatus?.EndPoint;
        if (!string.IsNullOrEmpty(mine) && id == mine) return true;

        // 连接的对端（客户端这里是主机；不等于自己）
        var cp = connectedPeer?.EndPoint?.ToString();
        if (!IsServer && !string.IsNullOrEmpty(cp) && id == cp)
        {
            // 客户端收到与 host 相同的 id，不视为 self
            return false;
        }

        // === 额外自识别：根据本机所有 IPv4 地址匹配（用于客户端无法提前获知自身 EndPoint 的场景）===
        try
        {
            // 缓存本机 IP 集合，避免每次枚举
            if (_cachedLocalIps == null)
            {
                _cachedLocalIps = new HashSet<string>();
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    var ipProps = ni.GetIPProperties();
                    foreach (var ua in ipProps.UnicastAddresses)
                    {
                        try
                        {
                            if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                                _cachedLocalIps.Add(ua.Address.ToString());
                        }
                        catch { }
                    }
                }
            }

            // id 形如 IP:PORT，拆出 IP 做匹配
            var ipPart = id;
            var colonIdx = id.IndexOf(':');
            if (colonIdx > 0) ipPart = id.Substring(0, colonIdx);
            if (_cachedLocalIps.Contains(ipPart))
            {
                // 如果本机 IP 集合里包含该 IP，则认为这是自己（仅客户端适用）
                if (!IsServer)
                {
                    Debug.Log($"[NET][SELF-ID] Heuristic matched local IP for id={id}");
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[NET][SELF-ID] Heuristic exception: {ex.Message}");
        }

        return false;
    }

    // 缓存本机所有 IPv4 地址
    private static HashSet<string> _cachedLocalIps;

    public string GetPlayerId(NetPeer peer)
    {
        if (peer == null)
        {
            if (localPlayerStatus != null && !string.IsNullOrEmpty(localPlayerStatus.EndPoint))
                return localPlayerStatus.EndPoint; // 例如 "Host:9050"
            return $"Host:{port}";
        }

        if (playerStatuses != null && playerStatuses.TryGetValue(peer, out var st) && !string.IsNullOrEmpty(st.EndPoint))
            return st.EndPoint;
        return peer.EndPoint.ToString();
    }

    /// <summary>
    /// 清除缓存的连接信息
    /// </summary>
    public void ClearConnectionCache()
    {
        hasSuccessfulConnection = false;
        cachedConnectedIP = "";
        cachedConnectedPort = 0;
        Debug.Log("[COOP] 手动清除缓存的连接信息");
    }

    /// <summary>
    /// 自动重连方法，不会更新缓存的连接信息
    /// </summary>
    private void AutoReconnectToHost(string ip, int port)
    {
        // 不标记为手动连接，这样连接成功后不会更新缓存
        isManualConnection = false;
        
        // 基础校验
        if (string.IsNullOrWhiteSpace(ip))
        {
            Debug.LogWarning("[COOP] 自动重连失败：IP为空");
            return;
        }

        if (port <= 0 || port > 65535)
        {
            Debug.LogWarning("[COOP] 自动重连失败：端口无效");
            return;
        }

        if (IsServer)
        {
            Debug.LogWarning("[COOP] 服务器模式无法自动重连");
            return;
        }

        if (isConnecting)
        {
            Debug.LogWarning("[COOP] 正在连接中，跳过自动重连");
            return;
        }

        //如未启动或仍在主机模式，则切到"客户端网络"
        if (netManager == null || !netManager.IsRunning || IsServer || !networkStarted)
            try
            {
                StartNetwork(false); // 启动/切换到客户端模式
            }
            catch (Exception e)
            {
                Debug.LogError($"[COOP] 自动重连启动客户端网络失败: {e}");
                return;
            }

        // 二次确认
        if (netManager == null || !netManager.IsRunning)
        {
            Debug.LogWarning("[COOP] 自动重连失败：客户端网络未启动");
            return;
        }

        try
        {
            Debug.Log($"[COOP] 开始自动重连到: {ip}:{port}");
            isConnecting = true;

            // 若已有连接，先断开（以免残留状态）
            try
            {
                connectedPeer?.Disconnect();
            }
            catch { }

            connectedPeer = null;

            if (writer == null) writer = new NetDataWriter();

            writer.Reset();
            writer.Put("gameKey");
            netManager.Connect(ip, port, writer);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[COOP] 自动重连失败: {ex}");
            isConnecting = false;
            connectedPeer = null;
        }
    }

    /// <summary>
    /// 场景加载完成后重新连接到缓存的主机，用于场景切换后完全同步
    /// </summary>
    public async Cysharp.Threading.Tasks.UniTask ReconnectAfterSceneLoad()
    {
        Debug.Log($"[COOP] ReconnectAfterSceneLoad 被调用 - IsServer: {IsServer}, hasSuccessfulConnection: {hasSuccessfulConnection}");
        
        // 只有客户端且有缓存的连接信息才执行重连
        if (IsServer)
        {
            Debug.Log("[COOP] 服务器模式，跳过重连");
            return;
        }

        if (!hasSuccessfulConnection)
        {
            Debug.Log("[COOP] 没有成功连接的缓存，跳过重连");
            return;
        }

        if (string.IsNullOrEmpty(cachedConnectedIP) || cachedConnectedPort <= 0)
        {
            Debug.Log($"[COOP] 缓存的连接信息无效 - IP: '{cachedConnectedIP}', Port: {cachedConnectedPort}");
            return;
        }

        // 防抖：检查冷却
        float currentTime = Time.realtimeSinceStartup;
        if (currentTime - lastReconnectTime < RECONNECT_COOLDOWN)
        {
            float remainingTime = RECONNECT_COOLDOWN - (currentTime - lastReconnectTime);
            Debug.Log($"[COOP] 重连冷却中，剩余 {remainingTime:F1} 秒");
            return;
        }
        lastReconnectTime = currentTime;

        Debug.Log($"[COOP] 检查当前连接状态 - connectedPeer: {connectedPeer != null}");

        // 强制重连（即便看起来已连上）
        if (connectedPeer != null &&
            connectedPeer.EndPoint.Address.ToString() == cachedConnectedIP &&
            connectedPeer.EndPoint.Port == cachedConnectedPort)
        {
            Debug.Log($"[COOP] 已连接到 {cachedConnectedIP}:{cachedConnectedPort}，仍执行重连确保同步");
            try
            {
                Debug.Log("[COOP] 断开当前连接以准备重连");
                connectedPeer.Disconnect();
                connectedPeer = null;
                await Cysharp.Threading.Tasks.UniTask.Delay(500);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[COOP] 断开连接异常: {ex}");
            }
        }

        Debug.Log($"[COOP] 场景加载完成，开始重连到缓存的主机: {cachedConnectedIP}:{cachedConnectedPort}");

        await Cysharp.Threading.Tasks.UniTask.Delay(1000); // 等场景稳定

        try
        {
            AutoReconnectToHost(cachedConnectedIP, cachedConnectedPort);
            
            // 等待连接结果
            var timeout = Time.realtimeSinceStartup + 15f;
            var startTime = Time.realtimeSinceStartup;
            while (isConnecting && Time.realtimeSinceStartup < timeout)
            {
                await Cysharp.Threading.Tasks.UniTask.Delay(100);
                if ((int)(Time.realtimeSinceStartup - startTime) % 1 == 0)
                {
                    Debug.Log($"[COOP] 等待连接中... 已等待 {(int)(Time.realtimeSinceStartup - startTime)} 秒");
                }
            }

            if (connectedPeer != null)
            {
                Debug.Log($"[COOP] 重连成功: {cachedConnectedIP}:{cachedConnectedPort}");
                await Cysharp.Threading.Tasks.UniTask.Delay(1000);
                try
                {
                    if (Send_ClientStatus.Instance != null)
                    {
                        Debug.Log("[COOP] 重连成功，发送客户端状态更新");
                        Send_ClientStatus.Instance.SendClientStatusUpdate();
                    }
                    if (SceneNet.Instance != null)
                    {
                        Debug.Log("[COOP] 重连成功，发送场景就绪信息");
                        SceneNet.Instance.TrySendSceneReadyOnce();
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[COOP] 重连后发送状态更新异常: {ex}");
                }
            }
            else
            {
                Debug.LogWarning($"[COOP] 重连失败: {cachedConnectedIP}:{cachedConnectedPort}");
                Debug.LogWarning($"[COOP] isConnecting: {isConnecting}, 超时: {Time.realtimeSinceStartup >= timeout}");
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[COOP] 重连异常: {ex}");
        }
    }
}