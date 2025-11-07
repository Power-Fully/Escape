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

using System.Linq;
using Duckov.UI;
using Steamworks;

namespace EscapeFromDuckovCoopMod;

public class SceneNet : MonoBehaviour
{
    public static SceneNet Instance;
    public string _sceneReadySidSent;
    public bool sceneVoteActive;
    public string sceneTargetId; // 统一的目标 SceneID
    public string sceneCurtainGuid; // 过场 GUID，可为空
    public bool sceneNotifyEvac;
    public bool sceneSaveToFile = true;

    public bool allowLocalSceneLoad;

    public bool sceneUseLocation;
    public string sceneLocationName;

    public bool localReady;

    //Scene Gate 等待进入地图系统 Wait join Map
    public volatile bool _cliSceneGateReleased;
    public string _cliGateSid;
    public string _srvGateSid;
    public bool IsMapSelectionEntry;

    // 诊断字段：记录收到主机放行的时间戳（用于测量 release->本地加载 延迟）
    public float _cliReleaseTime = -1f;

    // 调试开关：强制绕过 SceneGate 等待（仅用于快速诊断）
    public bool forceLocalLoadBypass = false;
    
    // 可调客户端场景门控最大等待秒数（默认 100，可在后续引入设置界面时暴露）
    public float clientGateTimeout = 100f;
    // 新增：是否禁用客户端 SceneGate 等待（直接进入，不等待 RELEASE）
    public bool clientDisableSceneGate = true; // 用户反馈需要跳过等待
    // 新增：服务器 gate 保留时间（0=立即放行）
    public float serverGateHoldSeconds = 0f;

    public readonly Dictionary<string, string> _cliLastSceneIdByPlayer = new();

    // 记录已经“举手”的客户端（用 EndPoint 字符串，与现有 PlayerStatus 保持一致）
    public readonly HashSet<string> _srvGateReadyPids = new();

    // 所有端都使用主机广播的这份参与者 pid 列表（关键：统一 pid）
    public readonly List<string> sceneParticipantIds = new();

    // 就绪表（key = 上面那个 pid）
    public readonly Dictionary<string, bool> sceneReady = new();
    private float _cliGateDeadline;
    private float _cliGateSeverDeadline;

    private bool _srvSceneGateOpen;
    // 对外只读访问：检查主机的 SceneGate 是否已打开（用于判断迟到 READY 是否需要立即放行）
    public bool IsSrvSceneGateOpen() => _srvSceneGateOpen;
    private NetService Service => NetService.Instance;

    private bool IsServer => Service != null && Service.IsServer;
    private NetManager NetManager => Service?.netManager;
    private NetDataWriter Writer => Service?.writer;
    private NetPeer ConnectedPeer => Service?.connectedPeer;
    private PlayerStatus LocalPlayerStatus => Service?.localPlayerStatus;
    private bool NetworkStarted => Service != null && Service.networkStarted;
    private int Port => Service?.port ?? 0;
    private Dictionary<NetPeer, GameObject> RemoteCharacters => Service?.remoteCharacters;
    private Dictionary<NetPeer, PlayerStatus> PlayerStatuses => Service?.playerStatuses;
    private Dictionary<string, GameObject> ClientRemoteCharacters => Service?.clientRemoteCharacters;

    public void Init()
    {
        Instance = this;
    }

    public void TrySendSceneReadyOnce()
    {
    if (!NetworkStarted) return;

        // 只有真正进入地图（拿到 SceneId）才上报
        if (!LocalPlayerManager.Instance.ComputeIsInGame(out var sid) || string.IsNullOrEmpty(sid)) return;
        if (_sceneReadySidSent == sid) return; // 去抖：本场景只发一次

        var lm = LevelManager.Instance;
        var pos = lm && lm.MainCharacter ? lm.MainCharacter.transform.position : Vector3.zero;
        var rot = lm && lm.MainCharacter ? lm.MainCharacter.modelRoot.transform.rotation : Quaternion.identity;
        var faceJson = CustomFace.LoadLocalCustomFaceJson() ?? string.Empty;

    Writer.Reset();
    Writer.Put((byte)Op.SCENE_READY); // 你的枚举里已有 23 = SCENE_READY
    Writer.Put(LocalPlayerStatus?.EndPoint ?? (IsServer ? $"Host:{Port}" : "Client:Unknown"));
    Writer.Put(sid);
    Writer.PutVector3(pos);
    Writer.PutQuaternion(rot);
    Writer.Put(faceJson);


        if (IsServer)
            // 主机广播（本机也等同已就绪，方便让新进来的客户端看到主机）
            NetManager?.SendToAll(Writer, DeliveryMethod.ReliableOrdered);
        else
            ConnectedPeer?.Send(Writer, DeliveryMethod.ReliableOrdered);

        _sceneReadySidSent = sid;
    }

    private void Server_BroadcastBeginSceneLoad()
    {
        if (Spectator.Instance._spectatorActive && Spectator.Instance._spectatorEndOnVotePending)
        {
            Spectator.Instance._spectatorEndOnVotePending = false;
            Spectator.Instance.EndSpectatorAndShowClosure();
        }

        var voteRPC = VoteSystemRPC.Instance;
        if (voteRPC != null && voteRPC.UseRPCMode)
        {
            voteRPC.Server_BroadcastBeginLoad();
            Debug.Log($"[SERVER-LOAD] 开始加载通过RPC广播");
        }
        else
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.SCENE_BEGIN_LOAD);
            w.Put((byte)1); // ver=1
            w.Put(sceneTargetId ?? "");

            var hasCurtain = !string.IsNullOrEmpty(sceneCurtainGuid);
            var flags = PackFlag.PackFlags(hasCurtain, sceneUseLocation, sceneNotifyEvac, sceneSaveToFile);
            w.Put(flags);

            if (hasCurtain) w.Put(sceneCurtainGuid);
            w.Put(sceneLocationName ?? "");

            // ★ 群发给所有客户端（客户端会根据是否正在投票/是否在名单自行处理）
            NetManager.SendToAll(w, DeliveryMethod.ReliableOrdered);
            Debug.Log($"[SERVER-LOAD] 开始加载通过传统方式广播");
        }

        // 主机本地执行加载
        allowLocalSceneLoad = true;
        var map = CoopTool.GetMapSelectionEntrylist(sceneTargetId);
        if (map != null && IsMapSelectionEntry)
        {
            IsMapSelectionEntry = false;
            allowLocalSceneLoad = false;
            SceneM.Call_NotifyEntryClicked_ByInvoke(MapSelectionView.Instance, map, null);
        }
        else
        {
            // Perform the local scene load deferred to next frame to avoid blocking network/main flow
            try
            {
                StartCoroutine(DeferredPerformSceneLoad(sceneTargetId, sceneCurtainGuid, sceneNotifyEvac, sceneSaveToFile, sceneUseLocation, sceneLocationName));
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[SERVER-LOAD] Failed to start deferred scene load coroutine: {ex}");
                // fallback to direct call if coroutine start failed
                try
                {
                    TryPerformSceneLoad_Local(sceneTargetId, sceneCurtainGuid, sceneNotifyEvac, sceneSaveToFile, sceneUseLocation, sceneLocationName);
                }
                catch (System.Exception ex2)
                {
                    Debug.LogWarning($"[SERVER-LOAD] Deferred and direct scene load both failed: {ex2}");
                }
            }
        }

        // 收尾与清理
        sceneVoteActive = false;
        sceneParticipantIds.Clear();
        sceneReady.Clear();
        localReady = false;
    }

    private System.Collections.IEnumerator DeferredPerformSceneLoad(string targetSceneId, string curtainGuid, bool notifyEvac, bool saveToFile, bool useLocation, string locationName)
    {
    // wait a few frames to let network messages settle and avoid heavy work inside the broadcast call
    yield return null;
    yield return null;
    yield return null;

            try
            {
                Debug.Log($"[SERVER-LOAD] DeferredPerformSceneLoad starting for target={targetSceneId} time={Time.realtimeSinceStartup}");
                TryPerformSceneLoad_Local(targetSceneId, curtainGuid, notifyEvac, saveToFile, useLocation, locationName);
                Debug.Log($"[SERVER-LOAD] DeferredPerformSceneLoad completed for target={targetSceneId} time={Time.realtimeSinceStartup}");

                // 短期缓解：在服务器端本地加载完成后主动向所有已举手（ready）的客户端广播一次 RELEASE。
                // 这样可以避免客户端因为主机本地卸载/加载耗时而长时间等待超时退回。
                try
                {
                    if (_srvGateReadyPids.Count > 0 && PlayerStatuses != null)
                    {
                        Debug.Log($"[SERVER-LOAD] Broadcasting RELEASE to {_srvGateReadyPids.Count} ready pids at time={Time.realtimeSinceStartup}");
                        foreach (var kv in PlayerStatuses)
                        {
                            var peer = kv.Key;
                            var st = kv.Value;
                            if (peer == null || st == null) continue;
                            if (_srvGateReadyPids.Contains(st.EndPoint))
                            {
                                Server_SendGateRelease(peer, _srvGateSid);
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Debug.LogWarning($"[SERVER-LOAD] Failed to broadcast immediate RELEASE: {ex}");
                }

                // Hotfix v2: 如果上面的按-ready广播没有真正发出（例如 playerStatuses 没有匹配的 EndPoint），
                // 则无条件向所有已连接的 peer 再次广播一次 RELEASE，确保客户端能收到放行信号。
                try
                {
                    if (NetManager?.ConnectedPeerList != null)
                    {
                        Debug.Log($"[SERVER-LOAD] Hotfix-v2: unconditional broadcast to ConnectedPeerList count={NetManager.ConnectedPeerList.Count} time={Time.realtimeSinceStartup}");
                        foreach (var p in NetManager.ConnectedPeerList)
                        {
                            try
                            {
                                Debug.Log($"[GATE] Hotfix-v2 broadcasting release -> peer={p?.EndPoint}");
                                Server_SendGateRelease(p, _srvGateSid);
                            }
                            catch (System.Exception ex)
                            {
                                Debug.LogWarning($"[GATE] Hotfix-v2 failed to send release to {p?.EndPoint}: {ex}");
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Debug.LogWarning($"[SERVER-LOAD] Hotfix-v2 unconditional broadcast failed: {ex}");
                }
            }
        catch (System.Exception ex)
        {
            Debug.LogWarning($"[SERVER-LOAD] Exception during deferred scene load for {targetSceneId}: {ex}");
        }
    }

    // ===== 主机：有人（或主机自己）切换准备 =====
    public void Server_OnSceneReadySet(NetPeer fromPeer, bool ready)
    {
        if (!IsServer) return;

        if (!sceneVoteActive) return;
        
        // 获取pid（在直连模式下使用EndPoint作为标识符）
        string pid = null;
        if (fromPeer != null)
        {
            // 客户端玩家，使用EndPoint作为pid（旧直连或 v2 协议）
            pid = fromPeer.EndPoint.ToString();
            Debug.Log($"[SERVER-READY] 收到客户端准备: EndPoint={pid}, ready={ready}");
        }
        else
        {
            // 主机自己：需要根据当前参与者标识模式选择 pid（Steam v3 使用 steam_xxx，直连使用 Host:port）
            string steamPid = null;
            if (SteamManager.Initialized)
            {
                try { steamPid = $"steam_{SteamUser.GetSteamID().m_SteamID}"; } catch { steamPid = null; }
            }
            if (!string.IsNullOrEmpty(steamPid) && sceneParticipantIds.Contains(steamPid))
            {
                pid = steamPid; // v3 模式
                Debug.Log($"[SERVER-READY] 主机准备(steam模式): pid={pid}, ready={ready}");
            }
            else
            {
                pid = $"Host:{Port}"; // 旧直连模式
                Debug.Log($"[SERVER-READY] 主机准备(直连模式): pid={pid}, ready={ready}");
            }
        }
        
        // 确保pid有效且在参与者列表中
        if (string.IsNullOrEmpty(pid))
        {
            Debug.LogWarning($"[SERVER-READY] 无法确定玩家标识");
            return;
        }

        // 如果该玩家不在准备状态字典中，但应该在参与者列表中
        if (!sceneReady.ContainsKey(pid))
        {
            Debug.LogWarning($"[SERVER-READY] 玩家{pid}不在准备状态字典中，尝试添加");
            
            // 检查是否在参与者列表中
            if (sceneParticipantIds.Contains(pid))
            {
                sceneReady[pid] = ready;

                // Hotfix: 无条件向所有已连接客户端广播 gate RELEASE，避免因网络/时序未覆盖到的客户端卡住
                try
                {
                    var sidToSend = TryGuessActiveSceneId();
                    Debug.Log($"[SERVER-LOAD] Hotfix: broadcasting unconditional RELEASE for sid={sidToSend}, participants={sceneParticipantIds.Count}");
                    if (NetManager?.ConnectedPeerList != null)
                    {
                        foreach (var p in NetManager.ConnectedPeerList)
                        {
                            try
                            {
                                Debug.Log($"[GATE] hotfix broadcast release -> peer={p?.EndPoint}");
                                Server_SendGateRelease(p, sidToSend);
                            }
                            catch (Exception ex)
                            {
                                Debug.LogWarning($"[GATE] hotfix failed to send release to peer {p?.EndPoint}: {ex}");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[SERVER-LOAD] Hotfix gate broadcast failed: {ex}");
                }
                Debug.Log($"[SERVER-READY] 添加玩家{pid}到准备状态字典，状态={ready}");
            }
            else
            {
                Debug.LogWarning($"[SERVER-READY] 玩家{pid}不在参与者列表中，当前参与者: {string.Join(", ", sceneParticipantIds)}");
                return;
            }
        }
        else
        {
            sceneReady[pid] = ready;
            Debug.Log($"[SERVER-READY] 更新玩家{pid}准备状态为{ready}");
        }

        // 群发给所有客户端
        var voteRPC = VoteSystemRPC.Instance;
        if (voteRPC != null && voteRPC.UseRPCMode)
        {
            voteRPC.Server_BroadcastReadySet(pid, ready);
            Debug.Log($"[SERVER-READY] 通过RPC广播准备状态: pid={pid}, ready={ready}");
        }
        else
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.SCENE_READY_SET);
            w.Put(pid);
            w.Put(ready);
            NetManager.SendToAll(w, DeliveryMethod.ReliableOrdered);
            Debug.Log($"[SERVER-READY] 通过传统方式广播准备状态: pid={pid}, ready={ready}");
        }

        // 检查是否全员准备
        bool allReady = true;
        foreach (var id in sceneParticipantIds)
        {
            if (!sceneReady.TryGetValue(id, out var r) || !r)
            {
                Debug.Log($"[SERVER-READY] 玩家{id}未准备 (状态: {r})");
                allReady = false;
                break;
            }
        }
        
        if (allReady)
        {
            Debug.Log($"[SERVER-READY] 所有玩家准备就绪，开始加载场景");
            Server_BroadcastBeginSceneLoad();
        }
    }

    // ===== 客户端：收到“投票开始”（带参与者 pid 列表）=====
    public void Client_OnSceneVoteStart(NetPacketReader r)
    {
        Debug.Log($"[CLIENT-VOTE-PARSE] 开始解析投票消息, availableBytes={r.AvailableBytes}");
        
        // ——读包：严格按顺序——
        if (!EnsureAvailable(r, 2))
        {
            Debug.LogWarning("[CLIENT-VOTE-PARSE] vote: header too short");
            return;
        }

        var ver = r.GetByte(); // switch 里已经吃掉了 op，这里是 ver
        Debug.Log($"[CLIENT-VOTE-PARSE] 投票版本: {ver}");
        if (ver < 1 || ver > 3)
        {
            Debug.LogWarning($"[CLIENT-VOTE-PARSE] vote: unsupported ver={ver}");
            return;
        }

        if (!TryGetString(r, out sceneTargetId))
        {
            Debug.LogWarning("[SCENE] vote: bad sceneId");
            return;
        }

        if (!EnsureAvailable(r, 1))
        {
            Debug.LogWarning("[SCENE] vote: no flags");
            return;
        }

        var flags = r.GetByte();
        bool hasCurtain, useLoc, notifyEvac, saveToFile;
        PackFlag.UnpackFlags(flags, out hasCurtain, out useLoc, out notifyEvac, out saveToFile);

        string curtainGuid = null;
        if (hasCurtain)
            if (!TryGetString(r, out curtainGuid))
            {
                Debug.LogWarning("[SCENE] vote: bad curtain");
                return;
            }

        string locName = null;
        if (!TryGetString(r, out locName))
        {
            Debug.LogWarning("[SCENE] vote: bad location");
            return;
        }


        var hostSceneId = string.Empty;
        if (ver >= 2)
        {
            if (!TryGetString(r, out hostSceneId))
            {
                Debug.LogWarning("[SCENE] vote: bad hostSceneId");
                return;
            }

            hostSceneId = hostSceneId ?? string.Empty;
        }

        if (!EnsureAvailable(r, 4))
        {
            Debug.LogWarning("[SCENE] vote: no count");
            return;
        }

        var cnt = r.GetInt();
        if (cnt < 0 || cnt > 256)
        {
            Debug.LogWarning("[SCENE] vote: weird count");
            return;
        }

        sceneParticipantIds.Clear();
        
        if (ver >= 3)
        {
            // 版本3：接收SteamID列表
            for (var i = 0; i < cnt; i++)
            {
                if (!EnsureAvailable(r, 8))
                {
                    Debug.LogWarning($"[SCENE] vote: bad steamId[{i}]");
                    return;
                }
                
                var steamId = r.GetULong();
                var pid = $"steam_{steamId}";
                sceneParticipantIds.Add(pid);
                Debug.Log($"[CLIENT-VOTE-PARSE] 接收参与者SteamID: {steamId}");
            }
        }
        else
        {
            // 版本1/2：接收EndPoint字符串列表（旧版本）
            for (var i = 0; i < cnt; i++)
            {
                if (!TryGetString(r, out var pid))
                {
                    Debug.LogWarning($"[SCENE] vote: bad pid[{i}]");
                    return;
                }

                sceneParticipantIds.Add(pid ?? "");
            }
        }

        // ===== 过滤：不同图 & 不在白名单，直接忽略 =====
        string mySceneId = null;
        LocalPlayerManager.Instance.ComputeIsInGame(out mySceneId);
        mySceneId = mySceneId ?? string.Empty;

        // A) 同图过滤（仅 v2 有 hostSceneId；v1 无法判断同图，用 B 兜底）
        if (!string.IsNullOrEmpty(hostSceneId) && !string.IsNullOrEmpty(mySceneId))
            if (!string.Equals(hostSceneId, mySceneId, StringComparison.Ordinal))
            {
                Debug.Log($"[SCENE] vote: ignore (diff scene) host='{hostSceneId}' me='{mySceneId}'");
                return;
            }

        // B) 白名单过滤：不在参与名单，就不显示
        if (sceneParticipantIds.Count > 0)
        {
            bool found = false;
            string myIdentifier = null;
            
            // 版本3：使用SteamID匹配
            if (ver >= 3)
            {
                if (SteamManager.Initialized)
                {
                    var mySteamId = SteamUser.GetSteamID().m_SteamID;
                    myIdentifier = $"steam_{mySteamId}";
                    found = sceneParticipantIds.Contains(myIdentifier);
                    Debug.Log($"[CLIENT-VOTE-PARSE] v3-SteamID匹配: mySteamId={mySteamId}, found={found}");
                }
            }
            // 版本1/2：使用EndPoint匹配（旧逻辑）
            else
            {
                if (!IsServer)
                {
                    // 1. 先尝试connectedPeer的EndPoint
                    if (ConnectedPeer != null)
                    {
                        myIdentifier = ConnectedPeer.EndPoint?.ToString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(myIdentifier) && sceneParticipantIds.Contains(myIdentifier))
                        {
                            found = true;
                            Debug.Log($"[CLIENT-VOTE-PARSE] 通过connectedPeer.EndPoint匹配: {myIdentifier}");
                        }
                    }
                    
                    // 2. 如果没找到，尝试通过SteamID查找对应的所有IP
                    if (!found && SteamManager.Initialized && SteamEndPointMapper.Instance != null)
                    {
                        var mySteamId = SteamUser.GetSteamID();
                        
                        foreach (var pid in sceneParticipantIds)
                        {
                            if (pid.StartsWith("Host:"))
                            {
                                continue;
                            }
                            
                            var parts = pid.Split(':');
                            if (parts.Length == 2 && System.Net.IPAddress.TryParse(parts[0], out var ipAddr) && int.TryParse(parts[1], out var port))
                            {
                                var ipEndPoint = new System.Net.IPEndPoint(ipAddr, port);
                                
                                if (SteamEndPointMapper.Instance.TryGetSteamID(ipEndPoint, out var steamId))
                                {
                                    if (steamId == mySteamId)
                                    {
                                        myIdentifier = pid;
                                        found = true;
                                        Debug.Log($"[CLIENT-VOTE-PARSE] 通过SteamID映射匹配: {pid} → {steamId.m_SteamID}");
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                // 服务器：使用localPlayerStatus.EndPoint（Host:xxxx格式）
                else if (IsServer && LocalPlayerStatus != null)
                {
                    myIdentifier = LocalPlayerStatus.EndPoint ?? string.Empty;
                    if (!string.IsNullOrEmpty(myIdentifier))
                    {
                        found = sceneParticipantIds.Contains(myIdentifier);
                    }
                }
            }
            
            Debug.Log($"[CLIENT-VOTE-PARSE] 检查白名单: me='{myIdentifier}', found={found}, participants={sceneParticipantIds.Count}, ver={ver}");
            foreach (var p in sceneParticipantIds)
            {
                Debug.Log($"[CLIENT-VOTE-PARSE] 参与者: {p}");
            }
            
            if (!found)
            {
                if (!IsServer)
                {
                    Debug.Log($"[CLIENT-VOTE-PARSE] 客户端白名单未匹配，但服务器发来投票，允许参与");
                }
                else
                {
                    Debug.LogWarning($"[CLIENT-VOTE-PARSE] vote: ignore (not in participants) me='{myIdentifier}'");
                    return;
                }
            }
        }

        // ——赋值到状态 & 初始化就绪表——
        sceneCurtainGuid = curtainGuid;
        sceneUseLocation = useLoc;
        sceneNotifyEvac = notifyEvac;
        sceneSaveToFile = saveToFile;
        sceneLocationName = locName ?? "";

        sceneVoteActive = true;
        localReady = false;
        sceneReady.Clear();
        foreach (var pid in sceneParticipantIds) sceneReady[pid] = false;

        // ===== 单人自动通过：如果当前只有主机自己一个参与者，直接标记准备并开始加载 =====
        if (sceneParticipantIds.Count == 1)
        {
            var only = sceneParticipantIds[0];
            sceneReady[only] = true;
            localReady = true;
            Debug.Log($"[SERVER-VOTE-AUTO] 单人模式自动通过: pid={only} target='{sceneTargetId}' scene='{hostSceneId}'");
            // 直接启动场景加载，不进入投票等待界面
            Server_BroadcastBeginSceneLoad();
            return; // 跳过后续广播投票消息
        }

        Debug.Log($"[CLIENT-VOTE-PARSE] ✅ 投票接收成功 v{ver}: target='{sceneTargetId}', hostScene='{hostSceneId}', myScene='{mySceneId}', players={cnt}, voteActive={sceneVoteActive}");

        // TODO：在这里弹出你的投票 UI（如果之前就是这里弹的，维持不变）
        // ShowSceneVoteUI(sceneTargetId, sceneLocationName, sceneParticipantIds) 等
    }


    // ===== 客户端：收到“某人准备状态变更”（pid + ready）=====
    private void Client_OnSomeoneReadyChanged(NetPacketReader r)
    {
        var pid = r.GetString();
        var rd = r.GetBool();
        if (sceneReady.ContainsKey(pid)) sceneReady[pid] = rd;
    }

    public void Client_OnBeginSceneLoad(NetPacketReader r)
    {
        if (!EnsureAvailable(r, 2))
        {
            Debug.LogWarning("[SCENE] begin: header too short");
            return;
        }

        var ver = r.GetByte();
        if (ver != 1)
        {
            Debug.LogWarning($"[SCENE] begin: unsupported ver={ver}");
            return;
        }

        if (!TryGetString(r, out var id))
        {
            Debug.LogWarning("[SCENE] begin: bad sceneId");
            return;
        }

        if (!EnsureAvailable(r, 1))
        {
            Debug.LogWarning("[SCENE] begin: no flags");
            return;
        }

        var flags = r.GetByte();
        bool hasCurtain, useLoc, notifyEvac, saveToFile;
        PackFlag.UnpackFlags(flags, out hasCurtain, out useLoc, out notifyEvac, out saveToFile);

        string curtainGuid = null;
        if (hasCurtain)
            if (!TryGetString(r, out curtainGuid))
            {
                Debug.LogWarning("[SCENE] begin: bad curtain");
                return;
            }

        if (!TryGetString(r, out var locName))
        {
            Debug.LogWarning("[SCENE] begin: bad locName");
            return;
        }

        allowLocalSceneLoad = true;
        var map = CoopTool.GetMapSelectionEntrylist(sceneTargetId);
        if (map != null && sceneLocationName == "OnPointerClick")
        {
            IsMapSelectionEntry = false;
            allowLocalSceneLoad = false;
            SceneM.Call_NotifyEntryClicked_ByInvoke(MapSelectionView.Instance, map, null);
        }
        else
        {
            // 诊断日志：记录本地加载何时开始（以及如果已收到 release，则记录 delta）
            var startTs = Time.realtimeSinceStartup;
            var rel = _cliReleaseTime;
            Debug.Log($"[SCENE-LOAD] Client will start TryPerformSceneLoad_Local at time={startTs}, cliReleaseTime={rel}, delta={(rel>0? (startTs - rel) : -1)} target={sceneTargetId}");

            TryPerformSceneLoad_Local(sceneTargetId, sceneCurtainGuid, sceneNotifyEvac, sceneSaveToFile, sceneUseLocation, sceneLocationName);

            var endTs = Time.realtimeSinceStartup;
            Debug.Log($"[SCENE-LOAD] Client TryPerformSceneLoad_Local returned at time={endTs}, duration={(endTs - startTs)} target={sceneTargetId}");
        }

        sceneVoteActive = false;
        sceneParticipantIds.Clear();
        sceneReady.Clear();
        localReady = false;
    }

    public void Client_SendReadySet(bool ready)
    {
    if (IsServer || ConnectedPeer == null) return;

        var voteRPC = VoteSystemRPC.Instance;
        if (voteRPC != null && voteRPC.UseRPCMode)
        {
            voteRPC.Client_SendReady(ready);
            
            // 本地乐观更新：使用SteamID格式
            if (sceneVoteActive && SteamManager.Initialized)
            {
                var mySteamId = SteamUser.GetSteamID().m_SteamID;
                var me = $"steam_{mySteamId}";
                if (sceneReady.ContainsKey(me))
                {
                    sceneReady[me] = ready;
                    Debug.Log($"[CLIENT-READY] 本地更新准备状态(RPC): SteamID={mySteamId}, ready={ready}");
                }
            }
            return;
        }

        var w = new NetDataWriter();
        w.Put((byte)Op.SCENE_READY_SET);
        w.Put(ready);
    ConnectedPeer.Send(w, DeliveryMethod.ReliableOrdered);

        // 在直连模式下更新本地状态
        if (sceneVoteActive && sceneReady.Count > 0)
        {
            string myPid = null;
            
            // 在直连模式下查找自己的EndPoint
            if (ConnectedPeer != null)
            {
                myPid = ConnectedPeer.EndPoint.ToString();
            }
            
            // 如果找不到连接的EndPoint，则尝试从参与者列表中查找非主机的EndPoint
            if (string.IsNullOrEmpty(myPid))
            {
                foreach (var pid in sceneParticipantIds)
                {
                    if (pid.StartsWith("Host:")) continue;
                    myPid = pid;
                    break;
                }
            }
            
            if (!string.IsNullOrEmpty(myPid) && sceneReady.ContainsKey(myPid))
            {
                sceneReady[myPid] = ready;
                localReady = ready;
                Debug.Log($"[CLIENT-READY] 本地更新准备状态: pid={myPid}, ready={ready}");
            }
            else
            {
                // 最后的后备方案：更新第一个非主机参与者的状态
                foreach (var kvp in sceneReady)
                {
                    if (!kvp.Key.StartsWith("Host:"))
                    {
                        sceneReady[kvp.Key] = ready;
                        localReady = ready;
                        Debug.Log($"[CLIENT-READY] 本地更新准备状态(后备): key={kvp.Key}, ready={ready}");
                        break;
                    }
                }
                
                if (!localReady != ready) // 如果仍未更新
                {
                    Debug.LogWarning($"[CLIENT-READY] 本地更新失败: myPid={myPid}, sceneReady有{sceneReady.Count}项");
                }
            }
        }
    }

    /// <summary>
    /// 取消当前投票（房主或投票发起者可调用）
    /// </summary>
    public void CancelVote()
    {
        if (!sceneVoteActive)
        {
            Debug.LogWarning("[SCENE] 没有正在进行的投票");
            return;
        }

        Debug.Log("[SCENE] 取消投票，重置场景触发器");

        // 如果是服务器，广播取消投票消息给所有客户端
    if (IsServer && NetworkStarted && NetManager != null)
        {
            var w = new NetDataWriter();
            w.Put((byte)Op.SCENE_CANCEL);
            NetManager.SendToAll(w, DeliveryMethod.ReliableOrdered);
            Debug.Log("[SCENE] 服务器已广播取消投票消息");
        }

        // 清除投票状态
        sceneVoteActive = false;
        sceneParticipantIds.Clear();
        sceneReady.Clear();
        localReady = false;

        // 重置场景触发器，允许重新触发投票
        EscapeFromDuckovCoopMod.Utils.SceneTriggerResetter.ResetAllSceneTriggers();
    }

    /// <summary>
    /// 客户端接收到服务器的取消投票消息
    /// </summary>
    public void Client_OnVoteCancelled()
    {
        if (IsServer)
        {
            Debug.LogWarning("[SCENE] 服务器不应该接收客户端的取消投票消息");
            return;
        }

        Debug.Log("[SCENE] 收到服务器取消投票通知，重置本地状态");

        // 清除投票状态
        sceneVoteActive = false;
        sceneParticipantIds.Clear();
        sceneReady.Clear();
        localReady = false;

        // 重置场景触发器，允许重新触发投票
        EscapeFromDuckovCoopMod.Utils.SceneTriggerResetter.ResetAllSceneTriggers();
    }

    private void TryPerformSceneLoad_Local(string targetSceneId, string curtainGuid,
        bool notifyEvac, bool save,
        bool useLocation, string locationName)
    {
        try
        {
            var loader = SceneLoader.Instance;
            var launched = false; // 是否已触发加载

            // （如果后面你把 loader.LoadScene 恢复了，这里可以先试 loader 路径并把 launched=true）

            // 无论 loader 是否存在，都尝试 SceneLoaderProxy 兜底
            foreach (var ii in FindObjectsOfType<SceneLoaderProxy>())
                try
                {
                    if (Traverse.Create(ii).Field<string>("sceneID").Value == targetSceneId)
                    {
                        ii.LoadScene();
                        launched = true;
                        Debug.Log($"[SCENE] Fallback via SceneLoaderProxy -> {targetSceneId}");
                        break;
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[SCENE] proxy check failed: " + e);
                }

            if (!launched) Debug.LogWarning($"[SCENE] Local load fallback failed: no proxy for '{targetSceneId}'");
        }
        catch (Exception e)
        {
            Debug.LogWarning("[SCENE] Local load failed: " + e);
        }
        finally
        {
            allowLocalSceneLoad = false;
            if (NetworkStarted)
            {
                if (IsServer) SendLocalPlayerStatus.Instance.SendPlayerStatusUpdate();
                else Send_ClientStatus.Instance.SendClientStatusUpdate();
            }
        }
    }

    public void Server_HandleSceneReady(NetPeer fromPeer, string playerId, string sceneId, Vector3 pos, Quaternion rot, string faceJson)
    {
        if (fromPeer != null) SceneM._srvPeerScene[fromPeer] = sceneId;

        // 1) 回给 fromPeer：同图的所有已知玩家
        foreach (var kv in SceneM._srvPeerScene)
        {
            var other = kv.Key;
            if (other == fromPeer) continue;
            if (kv.Value == sceneId)
            {
                // 取 other 的快照（尽量从 playerStatuses 或远端对象抓取）
                var opos = Vector3.zero;
                var orot = Quaternion.identity;
                var oface = "";
                if (PlayerStatuses.TryGetValue(other, out var s) && s != null)
                {
                    opos = s.Position;
                    orot = s.Rotation;
                    oface = s.CustomFaceJson ?? "";
                }

                var w = new NetDataWriter();
                w.Put((byte)Op.REMOTE_CREATE);
                w.Put(PlayerStatuses[other].EndPoint); // other 的 id
                w.Put(sceneId);
                w.PutVector3(opos);
                w.PutQuaternion(orot);
                w.Put(oface);
                fromPeer?.Send(w, DeliveryMethod.ReliableOrdered);
            }
        }

        // 2) 广播给同图的其他人：创建 fromPeer
        foreach (var kv in SceneM._srvPeerScene)
        {
            var other = kv.Key;
            if (other == fromPeer) continue;
            if (kv.Value == sceneId)
            {
                var w = new NetDataWriter();
                w.Put((byte)Op.REMOTE_CREATE);
                w.Put(playerId);
                w.Put(sceneId);
                w.PutVector3(pos);
                w.PutQuaternion(rot);
                var useFace = !string.IsNullOrEmpty(faceJson) ? faceJson :
                    PlayerStatuses.TryGetValue(fromPeer, out var ss) && !string.IsNullOrEmpty(ss.CustomFaceJson) ? ss.CustomFaceJson : "";
                w.Put(useFace);
                other.Send(w, DeliveryMethod.ReliableOrdered);
            }
        }

        // 3) 对不同图的人，互相 DESPAWN
        foreach (var kv in SceneM._srvPeerScene)
        {
            var other = kv.Key;
            if (other == fromPeer) continue;
            if (kv.Value != sceneId)
            {
                var w1 = new NetDataWriter();
                w1.Put((byte)Op.REMOTE_DESPAWN);
                w1.Put(playerId);
                other.Send(w1, DeliveryMethod.ReliableOrdered);

                var w2 = new NetDataWriter();
                w2.Put((byte)Op.REMOTE_DESPAWN);
                w2.Put(PlayerStatuses[other].EndPoint);
                fromPeer?.Send(w2, DeliveryMethod.ReliableOrdered);
            }
        }

        // 4) （可选）主机本地也显示客户端：在主机场景创建“该客户端”的远端克隆
    if (!RemoteCharacters.TryGetValue(fromPeer, out var exists) || exists == null)
            CreateRemoteCharacter.CreateRemoteCharacterAsync(fromPeer, pos, rot, faceJson).Forget();
    }

    public void Host_BeginSceneVote_Simple(string targetSceneId, string curtainGuid,
        bool notifyEvac, bool saveToFile,
        bool useLocation, string locationName)
    {
        sceneTargetId = targetSceneId ?? "";
        sceneCurtainGuid = string.IsNullOrEmpty(curtainGuid) ? null : curtainGuid;
        sceneNotifyEvac = notifyEvac;
        sceneSaveToFile = saveToFile;
        sceneUseLocation = useLocation;
        sceneLocationName = locationName ?? "";

        sceneParticipantIds.Clear();
        var participantSteamIds = new List<ulong>();
        
        var voteRPC = VoteSystemRPC.Instance;
        if (voteRPC != null && voteRPC.UseRPCMode)
        {
            Debug.Log("[SceneNet] Using RPC mode for vote system");
        }
        
        bool useSteamIds = false;
        if (SteamManager.Initialized && SteamEndPointMapper.Instance != null)
        {
            if (PlayerStatuses != null && PlayerStatuses.Count > 0)
            {
                var firstPeer = PlayerStatuses.Keys.FirstOrDefault();
                if (firstPeer != null)
                {
                    var ep = firstPeer.EndPoint as System.Net.IPEndPoint;
                    useSteamIds = ep != null && SteamEndPointMapper.Instance.TryGetSteamID(ep, out _);
                }
            }
            else
            {
                useSteamIds = true;
            }
        }
        
        if (useSteamIds)
        {
            if (SteamManager.Initialized)
            {
                var hostSteamId = SteamUser.GetSteamID().m_SteamID;
                var hostPid = $"steam_{hostSteamId}";
                sceneParticipantIds.Add(hostPid);
                participantSteamIds.Add(hostSteamId);
                Debug.Log($"[SERVER-VOTE-BUILD] Steam模式 - 添加主机: SteamID={hostSteamId}");
            }
            
            if (PlayerStatuses != null && SteamEndPointMapper.Instance != null)
            {
                foreach (var kv in PlayerStatuses)
                {
                    var peer = kv.Key;
                    if (peer == null) continue;
                    
                    var endPoint = peer.EndPoint as System.Net.IPEndPoint;
                    if (endPoint != null && SteamEndPointMapper.Instance.TryGetSteamID(endPoint, out var steamId))
                    {
                        var pid = $"steam_{steamId.m_SteamID}";
                        if (!sceneParticipantIds.Contains(pid))
                        {
                            sceneParticipantIds.Add(pid);
                            participantSteamIds.Add(steamId.m_SteamID);
                            Debug.Log($"[SERVER-VOTE-BUILD] Steam模式 - 添加客户端: SteamID={steamId.m_SteamID}, EndPoint={endPoint}");
                        }
                    }
                }
            }
        }
        else
        {
            if (LocalPlayerStatus != null)
            {
                var hostPid = LocalPlayerStatus.EndPoint;
                sceneParticipantIds.Add(hostPid);
                Debug.Log($"[SERVER-VOTE-BUILD] LAN模式 - 添加主机: EndPoint={hostPid}");
            }
            
            if (PlayerStatuses != null)
            {
                foreach (var kv in PlayerStatuses)
                {
                    var peer = kv.Key;
                    if (peer == null) continue;
                    
                    var pid = peer.EndPoint.ToString();
                    if (!sceneParticipantIds.Contains(pid))
                    {
                        sceneParticipantIds.Add(pid);
                        Debug.Log($"[SERVER-VOTE-BUILD] LAN模式 - 添加客户端: EndPoint={pid}");
                    }
                }
            }
        }

        sceneVoteActive = true;
        localReady = false;
        sceneReady.Clear();
        foreach (var pid in sceneParticipantIds) sceneReady[pid] = false;

        // 计算主机当前 SceneId
        string hostSceneId = null;
        LocalPlayerManager.Instance.ComputeIsInGame(out hostSceneId);
        hostSceneId = hostSceneId ?? string.Empty;

        var w = new NetDataWriter();
        w.Put((byte)Op.SCENE_VOTE_START);
        
        if (useSteamIds)
        {
            w.Put((byte)3);
            w.Put(sceneTargetId);

            var hasCurtain = !string.IsNullOrEmpty(sceneCurtainGuid);
            var flags = PackFlag.PackFlags(hasCurtain, sceneUseLocation, sceneNotifyEvac, sceneSaveToFile);
            w.Put(flags);

            if (hasCurtain) w.Put(sceneCurtainGuid);
            w.Put(sceneLocationName);
            w.Put(hostSceneId);

            w.Put(participantSteamIds.Count);
            foreach (var steamId in participantSteamIds)
            {
                w.Put(steamId);
            }

            Debug.Log($"[SERVER-VOTE-SEND] Steam模式发送投票(v3): target='{sceneTargetId}', participants={participantSteamIds.Count}");
            foreach (var steamId in participantSteamIds)
            {
                Debug.Log($"[SERVER-VOTE-SEND] 参与者SteamID: {steamId}");
            }
        }
        else
        {
            w.Put((byte)2);
            w.Put(sceneTargetId);

            var hasCurtain = !string.IsNullOrEmpty(sceneCurtainGuid);
            var flags = PackFlag.PackFlags(hasCurtain, sceneUseLocation, sceneNotifyEvac, sceneSaveToFile);
            w.Put(flags);

            if (hasCurtain) w.Put(sceneCurtainGuid);
            w.Put(sceneLocationName);
            w.Put(hostSceneId);

            w.Put(sceneParticipantIds.Count);
            foreach (var pid in sceneParticipantIds)
            {
                w.Put(pid);
            }

            Debug.Log($"[SERVER-VOTE-SEND] LAN模式发送投票(v2): target='{sceneTargetId}', participants={sceneParticipantIds.Count}");
            foreach (var pid in sceneParticipantIds)
            {
                Debug.Log($"[SERVER-VOTE-SEND] 参与者EndPoint: {pid}");
            }
        }
        
    Debug.Log($"[SERVER-VOTE-SEND] ConnectedPeerList count: {NetManager.ConnectedPeerList?.Count ?? 0}");
    if (NetManager.ConnectedPeerList != null)
        {
            foreach (var peer in NetManager.ConnectedPeerList)
            {
                Debug.Log($"[SERVER-VOTE-SEND] 已连接peer: {peer?.EndPoint}");
            }
        }
        
        // 使用RPC模式发送（如果启用）
        if (voteRPC != null && voteRPC.UseRPCMode)
        {
            voteRPC.Server_StartVote(sceneTargetId, sceneCurtainGuid, sceneNotifyEvac, sceneSaveToFile, sceneUseLocation, sceneLocationName, participantSteamIds);
            Debug.Log($"[SERVER-VOTE-SEND] 投票消息已通过RPC发送");
        }
        else
        {
            // 使用传统方式发送
            NetManager.SendToAll(w, DeliveryMethod.ReliableOrdered);
            Debug.Log($"[SERVER-VOTE-SEND] 投票消息已发送完成 (SendToAll called - Legacy mode)");
        }

        // 如需"只发同图"，可以替换为下面这段（二选一）：
        /*
        foreach (var p in netManager.ConnectedPeerList)
        {
            if (p == null) continue;

            string peerScene = null;
            if (!_srvPeerScene.TryGetValue(p, out peerScene) && playerStatuses.TryGetValue(p, out var st))
                peerScene = st?.SceneId;

            if (!string.IsNullOrEmpty(peerScene) && peerScene == hostSceneId)
            {
                var ww = new NetDataWriter();
                ww.Put((byte)Op.SCENE_VOTE_START);
                ww.Put((byte)2);
                ww.Put(sceneTargetId);
                ww.Put(flags);
                if (hasCurtain) ww.Put(sceneCurtainGuid);
                ww.Put(sceneLocationName);
                ww.Put(hostSceneId);
                ww.Put(sceneParticipantIds.Count);
                foreach (var pid in sceneParticipantIds) ww.Put(pid);

                p.Send(ww, DeliveryMethod.ReliableOrdered);
            }
        }
        */
    }

    public void Client_RequestBeginSceneVote(
        string targetId, string curtainGuid,
        bool notifyEvac, bool saveToFile,
        bool useLocation, string locationName)
    {
    if (!NetworkStarted || IsServer || ConnectedPeer == null) return;

        Debug.Log($"[CLIENT-VOTE-REQ] 客户端发起投票请求: target='{targetId}', useLoc={useLocation}, locName='{locationName}'");

        var voteRPC = VoteSystemRPC.Instance;
        if (voteRPC != null && voteRPC.UseRPCMode)
        {
            voteRPC.Client_RequestVote(targetId, curtainGuid, notifyEvac, saveToFile, useLocation, locationName);
            Debug.Log($"[CLIENT-VOTE-REQ] 投票请求已通过RPC发送");
            return;
        }

        var w = new NetDataWriter();
        w.Put((byte)Op.SCENE_VOTE_REQ);
        w.Put(targetId);
        w.Put(PackFlag.PackFlags(!string.IsNullOrEmpty(curtainGuid), useLocation, notifyEvac, saveToFile));
        if (!string.IsNullOrEmpty(curtainGuid)) w.Put(curtainGuid);
        w.Put(locationName ?? string.Empty);

    ConnectedPeer.Send(w, DeliveryMethod.ReliableOrdered);
        Debug.Log($"[CLIENT-VOTE-REQ] 投票请求已发送到服务器 (Legacy mode)");
    }

    public UniTask AppendSceneGate(UniTask original)
    {
        return Internal();

        async UniTask Internal()
        {
            // 先等待原本的其他初始化
            await original;

            try
            {
                if (!NetworkStarted) return;

                // 只在“关卡场景”里做门控；LevelManager 在关卡中才存在
                // （这里不去使用 waitForInitializationList / LoadScene）

                await Client_SceneGateAsync();
            }
            catch (Exception e)
            {
                Debug.LogError("[SCENE-GATE] " + e);
            }
        }
    }

    public async UniTask Client_SceneGateAsync()
    {
    if (!NetworkStarted || IsServer) return;

        // 1) 等到握手建立（高性能机器上 StartInit 可能早于握手）
        var connectDeadline = Time.realtimeSinceStartup + 8f;
    while (ConnectedPeer == null && Time.realtimeSinceStartup < connectDeadline)
            await UniTask.Delay(100);

        // 2) 若禁用 SceneGate 则直接放行
        if (clientDisableSceneGate)
        {
            _cliSceneGateReleased = true;
            Debug.Log("[SCENE-GATE] clientDisableSceneGate=true -> 直接放行，不等待主机 RELEASE");
            try { SceneLoader.LoadingComment = CoopLocalization.Get("scene.hostReady"); } catch { }
            return; // 跳过后续 READY/等待逻辑
        }

        _cliSceneGateReleased = false;

        var sid = _cliGateSid;
        if (string.IsNullOrEmpty(sid))
            sid = TryGuessActiveSceneId();
        _cliGateSid = sid;

        // 4) 尝试上报 READY（握手稍晚的情况，后面会重试一次）
    if (ConnectedPeer != null)
        {
            Writer.Reset();
            Writer.Put((byte)Op.SCENE_GATE_READY);
            Writer.Put(LocalPlayerStatus != null ? LocalPlayerStatus.EndPoint : "");
            Writer.Put(sid ?? "");
            Debug.Log($"[SCENE-GATE] Sent READY to {ConnectedPeer?.EndPoint} time={Time.realtimeSinceStartup} endpoint={LocalPlayerStatus?.EndPoint} sid={sid}");
            ConnectedPeer.Send(Writer, DeliveryMethod.ReliableOrdered);
        }

        // 5) 若此时仍未连上，后台短暂轮询直到拿到 peer 后补发 READY（最多再等 5s）
        var retryDeadline = Time.realtimeSinceStartup + 5f;
    while (ConnectedPeer == null && Time.realtimeSinceStartup < retryDeadline)
        {
            await UniTask.Delay(200);
            if (ConnectedPeer != null)
            {
                Writer.Reset();
                Writer.Put((byte)Op.SCENE_GATE_READY);
                Writer.Put(LocalPlayerStatus != null ? LocalPlayerStatus.EndPoint : "");
                Writer.Put(sid ?? "");
                Debug.Log($"[SCENE-GATE] Retry Sent READY to {ConnectedPeer?.EndPoint} time={Time.realtimeSinceStartup} endpoint={LocalPlayerStatus?.EndPoint} sid={sid}");
                ConnectedPeer.Send(Writer, DeliveryMethod.ReliableOrdered);
                break;
            }
        }

    _cliGateDeadline = Time.realtimeSinceStartup + clientGateTimeout; // 超时保底

        while (!_cliSceneGateReleased && Time.realtimeSinceStartup < _cliGateDeadline)
        {
            try
            {
                SceneLoader.LoadingComment = CoopLocalization.Get("scene.waitingForHost");
            }
            catch
            {
            }
            await UniTask.Delay(100);
        }

        // 记录退出等待的原因和时间：是收到 release 还是超时
        if (_cliSceneGateReleased)
        {
            Debug.Log($"[SCENE-GATE] Exited wait due to RELEASE at time={Time.realtimeSinceStartup}, releaseTime={_cliReleaseTime}, waitDuration={( _cliReleaseTime>0 ? (Time.realtimeSinceStartup - _cliReleaseTime) : -1)}");
        }
        else
        {
            Debug.LogWarning($"[SCENE-GATE] Exited wait due to TIMEOUT at time={Time.realtimeSinceStartup}, deadline={_cliGateDeadline}");
        }

        //Client_ReportSelfHealth_IfReadyOnce();
        try
        {
            SceneLoader.LoadingComment = CoopLocalization.Get("scene.hostReady");
        }
        catch
        {
        }

        // ===== 场景切换重连功能 =====
        // 在 Client_SceneGateAsync 完成后触发重连，此时服务端已经准备好接受新连接
        // 这是重连的最佳时机，避免在服务端未准备好时连接失败
        if (!IsServer && Service != null)
        {
            Debug.Log("[COOP] Client_SceneGateAsync 完成，开始重连以确保同步");
            Service.ReconnectAfterSceneLoad().Forget();
        }
    }

    // 主机：自身初始化完成 → 开门；已举手的立即放行；之后若有迟到的 READY，也会单放行
    public async UniTask Server_SceneGateAsync()
    {
    if (!IsServer || !NetworkStarted) return;

        _srvGateSid = TryGuessActiveSceneId();
        _srvSceneGateOpen = false;
        var holdUntil = Time.realtimeSinceStartup + Mathf.Max(0f, serverGateHoldSeconds);
        while (Time.realtimeSinceStartup < holdUntil) await UniTask.Delay(50);
        _srvSceneGateOpen = true;
        Debug.Log($"[SCENE-GATE] Server gate open (holdSeconds={serverGateHoldSeconds:F2}) sid={_srvGateSid}");

        // 广播 RELEASE 给所有已连接 peer（不再只发给已举手的）
        try
        {
            if (NetManager?.ConnectedPeerList != null)
            {
                foreach (var p in NetManager.ConnectedPeerList)
                {
                    if (p == null) continue;
                    Server_SendGateRelease(p, _srvGateSid);
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[SCENE-GATE] Broadcast RELEASE failed: {e.Message}");
        }
    }

    public void Server_SendGateRelease(NetPeer peer, string sid)
    {
        if (peer == null) return;
        var w = new NetDataWriter();
        w.Put((byte)Op.SCENE_GATE_RELEASE);
        w.Put(sid ?? "");
        Debug.Log($"[SCENE-GATE] Server sending RELEASE to {peer?.EndPoint} time={Time.realtimeSinceStartup} sid={sid}");
        peer.Send(w, DeliveryMethod.ReliableOrdered);
    }


    private string TryGuessActiveSceneId()
    {
        return sceneTargetId;
    }

    // ——安全读取（调试期防止崩溃）——
    public static bool TryGetString(NetPacketReader r, out string s)
    {
        try
        {
            s = r.GetString();
            return true;
        }
        catch
        {
            s = null;
            return false;
        }
    }

    public static bool EnsureAvailable(NetPacketReader r, int need)
    {
        return r.AvailableBytes >= need;
    }

    // Overloads for LiteNetLib.Utils.NetDataReader used by some RPC paths
    public static bool TryGetString(LiteNetLib.Utils.NetDataReader r, out string s)
    {
        try
        {
            s = r.GetString();
            return true;
        }
        catch
        {
            s = null;
            return false;
        }
    }

    public static bool EnsureAvailable(LiteNetLib.Utils.NetDataReader r, int need)
    {
        return r.AvailableBytes >= need;
    }
}