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

using Duckov.UI;
using EscapeFromDuckovCoopMod.Performance; // 性能调度与调参
using EscapeFromDuckovCoopMod.Framework.Simulation; // 固定步长 + 快照
using EscapeFromDuckovCoopMod.Framework.Streaming;   // 渐进加载流水线
using EscapeFromDuckovCoopMod.Framework.Interest;    // Interest/可见性管理
using EscapeFromDuckovCoopMod.Framework.Presentation; // 表现层绑定
using ItemStatsSystem;
using ItemStatsSystem.Items;
using UnityEngine.SceneManagement;
using static EscapeFromDuckovCoopMod.LootNet;

namespace EscapeFromDuckovCoopMod;

internal static class ServerTuning
{
    // 远端近战伤害倍率（按需调整）
    public const float RemoteMeleeCharScale = 1.00f; // 打角色：保持原汁原味
    public const float RemoteMeleeEnvScale = 1.5f; // 打环境：稍微抬一点

    // 打环境/建筑时，用 null 作为“攻击者”，避免基于攻击者的二次系数让伤害被稀释
    public const bool UseNullAttackerForEnv = true;
}

// ===== 本人无意在此堆，只是开始想要管理好的，后来懒的开新的类了导致这个类不堪重负维护有一点点小复杂 2025/10/27 =====
public class ModBehaviourF : MonoBehaviour
{
    private const float SELF_ACCEPT_WINDOW = 0.30f;
    private const float ENSURE_REMOTE_INTERVAL = 1.0f; // 每秒兜底一次，够用又不吵 (命名规范: 全大写)
    private const float ENV_SYNC_INTERVAL = 1.0f; // 每 1 秒广播一次；可按需 0.5~2 调
    private const float AI_TF_INTERVAL = 0.05f;
    private const float AI_ANIM_INTERVAL = 0.10f; // 10Hz 动画参数广播
    private const float AI_NAMEICON_INTERVAL = 10f;

    private const float SELF_MUTE_SEC = 0.10f;
    public static ModBehaviourF Instance; //一切的开始 Hello World!

    public static CustomFaceSettingData localPlayerCustomFace;

    public static bool LogAiHpDebug = false; // 需要时改为 true，打印 [AI-HP] 日志

    public static bool LogAiLoadoutDebug = true;

    // ===== 新架构骨架实例 =====
    private FixedTickScheduler _logicScheduler;          // 固定步长调度器（逻辑层）
    private LegacyAiAdapter _legacyAdapter;              // 旧 AI 适配（生成 SimulationSnapshot）
    private ProxySpawnPipeline _spawnPipeline;           // AI 渐进加载流水线
    private InterestManager _interestManager;            // Interest / 可见性 gating
    private PresentationBinder _presentationBinder;      // 表现层快照/阶段日志记录器

    private bool _archDemoSpawnsEnqueued = false;        // 仅一次性演示 Enqueue（后续接入真实点位/刷怪系统）
    private const int ARCH_DEMO_SPAWN_COUNT = 6;         // 演示数量（骨架）
    private const bool ARCH_DEMO_ENABLED = true;         // 可临时关闭演示

    // --- 反编译类的私有序列化字段直达句柄---
    private static readonly AccessTools.FieldRef<CharacterRandomPreset, bool>
        FR_UsePlayerPreset = AccessTools.FieldRefAccess<CharacterRandomPreset, bool>("usePlayerPreset");

    private static readonly AccessTools.FieldRef<CharacterRandomPreset, CustomFacePreset>
        FR_FacePreset = AccessTools.FieldRefAccess<CharacterRandomPreset, CustomFacePreset>("facePreset");

    private static readonly AccessTools.FieldRef<CharacterRandomPreset, CharacterModel>
        FR_CharacterModel = AccessTools.FieldRefAccess<CharacterRandomPreset, CharacterModel>("characterModel");

    private static readonly AccessTools.FieldRef<CharacterRandomPreset, CharacterIconTypes>
        FR_IconType = AccessTools.FieldRefAccess<CharacterRandomPreset, CharacterIconTypes>("characterIconType");

    public static readonly Dictionary<int, Pending> map = new();

    private static Transform _fallbackMuzzleAnchor;
    public float broadcastTimer;
    public float syncTimer;

    public bool Pausebool;
    public int _clientLootSetupDepth;

    public GameObject aiTelegraphFx;
    public DamageInfo _lastDeathInfo;


    // 客户端：是否把远端 AI 全部常显（默认 true）
    public bool Client_ForceShowAllRemoteAI = true;

    // 客户端：世界生成容器是否跳过主机同步（实验开关）
    public bool Client_StandaloneWorldLoot = true;


    // 客户端：远端玩家待应用的外观缓存
    private readonly Dictionary<string, string> _cliPendingFace = new();

    // 发送去抖：只有发生明显改动才发，避免带宽爆炸
    private readonly Dictionary<int, (Vector3 pos, Vector3 dir)> _lastAiSent = new();

    // 待绑定时的暂存（客户端）
    private readonly Dictionary<int, AiAnimState> _pendingAiAnims = new();

    private readonly Queue<(int id, Vector3 p, Vector3 f)> _pendingAiTrans = new();

    private readonly Dictionary<int, (int capacity, List<(int pos, ItemSnapshot snap)>)> _pendingLootStates = new();

    private readonly KeyCode readyKey = KeyCode.J;

    // 主机端的节流定时器
    private float _aiAnimTimer;

    private float _aiNameIconTimer;

    private float _aiTfTimer;

    private float _ensureRemoteTick = 0f;
    private bool _envReqOnce = false;
    private string _envReqSid;
    
    private int _positionRecvCount = 0;
    private float _lastPosRecvLogTime = 0;

    private float _envSyncTimer;


    private int _spectateIdx = -1;

    // ==== 聚合：AI_NAME_ICON 收到但 cmc 尚未注册的空引用日志 ====
    private static class AggregatedAiIconNullLog
    {
        private static readonly HashSet<int> _aiIds = new();
        private static int _count = 0;
        private static float _lastFlush = -999f;
        private const float FLUSH_INTERVAL = 10f; // 原来每 10s 打一条，现在每 10s 汇总一次

        public static void Record(int aiId)
        {
            _count++;
            if (aiId > 0) _aiIds.Add(aiId);
            TryFlush(false);
        }

        public static void ForceFlush()
        {
            TryFlush(true);
        }

        private static void TryFlush(bool force)
        {
            if (!force && Time.realtimeSinceStartup - _lastFlush < FLUSH_INTERVAL) return;
            if (_count <= 0)
            {
                if (force) _lastFlush = Time.realtimeSinceStartup; // 防止频繁 force
                return;
            }
            _lastFlush = Time.realtimeSinceStartup;
            var sample = string.Join(",", _aiIds.Take(8));
            Debug.LogWarning($"[AI_icon_Name][AGG] missingCmc count={_count} uniqueAi={_aiIds.Count} sample=[{sample}] interval={FLUSH_INTERVAL}s");
            _count = 0;
            _aiIds.Clear();
        }
    }

    // 等待 cmc 注册后再补发的 AI 图标/名字请求（客户端侧）
    public static readonly Dictionary<int, (int iconType, bool showName, string displayName)> _pendingIconRequests = new();
    private float _spectateNextSwitchTime;


    private bool isinit; // 判断玩家装备slot监听初始哈的

    private bool isinit2;
    private NetService Service => NetService.Instance;
    public bool IsServer => Service != null && Service.IsServer;
    public NetManager NetManager => Service?.netManager;
    public NetDataWriter Writer => Service?.writer;
    public NetPeer ConnectedPeer => Service?.connectedPeer;
    public PlayerStatus LocalPlayerStatus => Service?.localPlayerStatus;
    public bool NetworkStarted => Service != null && Service.networkStarted;
    public string ManualIP => Service?.manualIP;
    public List<string> HostList => Service?.hostList;
    public HashSet<string> HostSet => Service?.hostSet;
    public bool IsConnecting => Service != null && Service.isConnecting;
    public string ManualPort => Service?.manualPort;
    public string Status => Service?.status;
    public int Port => Service?.port ?? 0;
    public float BroadcastInterval => Service?.broadcastInterval ?? 5f;
    public float SyncInterval => Service?.syncInterval ?? 0.015f; // =========== Mod开发者注意现在是TI版本也就是满血版无同步延迟，0.03 ~33ms ===================

    public Dictionary<NetPeer, GameObject> RemoteCharacters => Service?.remoteCharacters;
    public Dictionary<NetPeer, PlayerStatus> PlayerStatuses => Service?.playerStatuses;
    public Dictionary<string, GameObject> ClientRemoteCharacters => Service?.clientRemoteCharacters;
    public Dictionary<string, PlayerStatus> ClientPlayerStatuses => Service?.clientPlayerStatuses;
    public bool ClientLootSetupActive => NetworkStarted && !IsServer && _clientLootSetupDepth > 0;

    // —— 工具：对外暴露两个只读状态 —— //
    public bool IsClient => NetworkStarted && !IsServer;

    //全局变量地狱的结束



    private void Awake()
    {
        Debug.Log("ModBehaviour Awake");
        // 版本戳输出，方便核对 DLL 是否更新
        try
        {
            Debug.Log($"[COOP][BUILD] {BuildInfo.Name} v{BuildInfo.ModVersion} commit={BuildInfo.GitCommit}");
        }
        catch { }
        Instance = this;

        // ====== 架构骨架初始化 ======
        try
        {
            _logicScheduler = new FixedTickScheduler(30); // 默认 30Hz，可后续调参 (40/50)
            _legacyAdapter = new LegacyAiAdapter();
            _spawnPipeline = new ProxySpawnPipeline();
            _interestManager = new InterestManager(() =>
            {
                // 玩家位置提供器：若本地玩家存在则用其根节点，否则原点
                var main = CharacterMainControl.Main;
                var tr = main ? main.transform : null;
                var p = tr ? tr.position : Vector3.zero;
                return (p.x, p.y, p.z);
            });
            _presentationBinder = new PresentationBinder();

            // 订阅流水线阶段变更 -> 写入表现层日志 + 打性能标记
            _spawnPipeline.OnStageChanged += ctx =>
            {
                _presentationBinder.OnPipelineStageChanged(ctx);
                if (!PerformanceMetrics.IsStable || LogAiLoadoutDebug)
                {
                    Debug.Log($"[PERF][PIPE][STAGE] id={ctx.Id} stage={ctx.Stage} vis={ctx.Visible} downgraded={ctx.Downgraded}");
                }
            };

            // 订阅逻辑 Tick：构建快照 + Interest 更新 + 推进流水线 + 应用表现
            _logicScheduler.OnLogicTick += (tick, logicTime, fixedDelta) =>
            {
                // 一次性演示：首次 Tick 时排入若干假 AI 请求（不影响真实 AI 系统）
                if (ARCH_DEMO_ENABLED && !_archDemoSpawnsEnqueued)
                {
                    _archDemoSpawnsEnqueued = true;
                    for (int i = 0; i < ARCH_DEMO_SPAWN_COUNT; i++)
                    {
                        _spawnPipeline.Enqueue(new AiSpawnRequest
                        {
                            Id = 50000 + i, // 高位段避免与真实 AI 冲突（待接入真实 ID 时移除）
                            ModelKey = "demo_scav",
                            IsBoss = false,
                            InitialPriority = i
                        });
                    }
                    Debug.Log($"[ARCH][BOOT] Demo spawn requests enqueued count={ARCH_DEMO_SPAWN_COUNT}");
                }

                // 构建逻辑快照（目前为占位数据，后续接入真实 AIHandle 状态）
                var snapshot = _legacyAdapter.BuildSnapshot(tick, logicTime);

                // Interest / 可见性刷新（暂停不在兴趣范围的昂贵阶段推进）
                _interestManager.UpdateVisibility(_spawnPipeline.Active);

                // 推进渐进加载流水线（使用当前逻辑时间）
                _spawnPipeline.Pump(logicTime);

                // 应用快照到表现层（后续做差异更新 + 远端广播）
                _presentationBinder.ApplySnapshot(snapshot);
            };

            Debug.Log("[ARCH][BOOT] Layered skeleton initialized (scheduler + pipeline + interest + presentation)");
        }
        catch (System.Exception ex)
        {
            Debug.LogWarning($"[ARCH][BOOT] initialization failed: {ex}");
        }

        // 确保 HealthM 单例存在并初始化（之前无 Awake/Start 可能导致未创建）
        if (HealthM.Instance == null)
        {
            var hpGo = new GameObject("__HealthM");
            DontDestroyOnLoad(hpGo);
            var hm = hpGo.AddComponent<HealthM>();
            hm.Init();
            Debug.Log("[HP][BOOT] HealthM component instantiated");
        }
    }

    private void Update()
    {
        // === 统一帧预算调度入口（优先于后续大量即时逻辑）===
        FrameBudgetScheduler.UpdateFrame(Time.deltaTime);
        // 性能指标滑窗更新（用于稳定帧判定）
        PerformanceMetrics.UpdateFrameWindow(Time.deltaTime);

        // ===== 固定步长逻辑调度器 Pump (与渲染帧解耦) =====
        _logicScheduler?.Pump(Time.deltaTime);

    // 每帧尝试在稳定时间点刷新聚合的 AI 图标空引用日志（避免长时间未 flush 导致最后一次不足间隔无法输出）
    AggregatedAiIconNullLog.ForceFlush();

        if (CharacterMainControl.Main != null && !isinit)
        {
            isinit = true;
            Traverse.Create(CharacterMainControl.Main.EquipmentController).Field<Slot>("armorSlot").Value.onSlotContentChanged +=
                LocalPlayerManager.Instance.ModBehaviour_onSlotContentChanged;
            Traverse.Create(CharacterMainControl.Main.EquipmentController).Field<Slot>("helmatSlot").Value.onSlotContentChanged +=
                LocalPlayerManager.Instance.ModBehaviour_onSlotContentChanged;
            Traverse.Create(CharacterMainControl.Main.EquipmentController).Field<Slot>("faceMaskSlot").Value.onSlotContentChanged +=
                LocalPlayerManager.Instance.ModBehaviour_onSlotContentChanged;
            Traverse.Create(CharacterMainControl.Main.EquipmentController).Field<Slot>("backpackSlot").Value.onSlotContentChanged +=
                LocalPlayerManager.Instance.ModBehaviour_onSlotContentChanged;
            Traverse.Create(CharacterMainControl.Main.EquipmentController).Field<Slot>("headsetSlot").Value.onSlotContentChanged +=
                LocalPlayerManager.Instance.ModBehaviour_onSlotContentChanged;

            CharacterMainControl.Main.OnHoldAgentChanged += LocalPlayerManager.Instance.Main_OnHoldAgentChanged;

            // 仅首次角色就绪时挂健康追踪器（帮助定位 40 锁来源）
            try
            {
                var go = CharacterMainControl.Main.gameObject;
                if (go.GetComponent<HealthDebugTracker>() == null)
                {
                    go.AddComponent<HealthDebugTracker>();
                    Debug.Log("[HP][TRACKER][ATTACH] HealthDebugTracker added to local player");
                }
            }
            catch { }
        }


        //暂停显示出鼠标
        if (Pausebool)
        {
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
        }

        if (CharacterMainControl.Main == null) isinit = false;

        //if (ModUI.Instance != null && Input.GetKeyDown(KeyCode.Home)) ModUI.Instance.showUI = !ModUI.Instance.showUI;

    if (NetworkStarted)
        {
            NetManager.PollEvents();
            SceneNet.Instance.TrySendSceneReadyOnce();
            if (!isinit2)
            {
                isinit2 = true;
                if (!IsServer) HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce();
            }

            // if (IsServer) Server_EnsureAllHealthHooks();

            if (!IsServer && !IsConnecting)
            {
                broadcastTimer += Time.deltaTime;
                if (broadcastTimer >= BroadcastInterval)
                {
                    CoopTool.SendBroadcastDiscovery();
                    broadcastTimer = 0f;
                }
            }

            syncTimer += Time.deltaTime;
            if (syncTimer >= SyncInterval)
            {
                SendLocalPlayerStatus.Instance.SendPositionUpdate();
                SendLocalPlayerStatus.Instance.SendAnimationStatus();
                syncTimer = 0f;

                //if (!IsServer)
                //{
                //    if (MultiSceneCore.Instance != null && MultiSceneCore.MainSceneID != "Base")
                //    {
                //        if (LevelManager.Instance.MainCharacter != null && LevelManager.Instance.MainCharacter.Health.MaxHealth > 0f)
                //        {
                //            // Debug.Log(LevelManager.Instance.MainCharacter.Health.CurrentHealth);
                //            if (LevelManager.Instance.MainCharacter.Health.CurrentHealth <= 0f && Client_IsSpawnProtected())
                //            {
                //                // Debug.Log(LevelManager.Instance.MainCharacter.Health.CurrentHealth);
                //                Client_EnsureSelfDeathEvent(LevelManager.Instance.MainCharacter.Health, LevelManager.Instance.MainCharacter);
                //            }
                //        }
                //    }
                //}
            }

            if (!IsServer && !string.IsNullOrEmpty(SceneNet.Instance._sceneReadySidSent) && _envReqSid != SceneNet.Instance._sceneReadySidSent)
            {
                _envReqSid = SceneNet.Instance._sceneReadySidSent; // 本场景只请求一次
                COOPManager.Weather.Client_RequestEnvSync(); // 向主机要时间/天气快照
            }

            if (IsServer)
            {
                _aiNameIconTimer += Time.deltaTime;
                if (_aiNameIconTimer >= AI_NAMEICON_INTERVAL)
                {
                    _aiNameIconTimer = 0f;

                    foreach (var kv in AITool.aiById)
                    {
                        var id = kv.Key;
                        var cmc = kv.Value;
                        if (!cmc) continue;

                        var pr = cmc.characterPreset;
                        if (!pr) continue;

                        var iconType = 0;
                        var showName = false;
                        try
                        {
                            iconType = (int)FR_IconType(pr);
                            showName = pr.showName;
                            // 运行期可能刚补上了图标，兜底再查一次
                            if (iconType == 0 && pr.GetCharacterIcon() != null)
                                iconType = (int)FR_IconType(pr);
                        }
                        catch
                        {
                        }

                        // 只给“有图标 or 需要显示名字”的 AI 发
                        if (iconType != 0 || showName)
                            AIName.Server_BroadcastAiNameIcon(id, cmc);
                    }
                }
            }

            // 主机：周期广播环境快照（不重）
            if (IsServer)
            {
                _envSyncTimer += Time.deltaTime;
                if (_envSyncTimer >= ENV_SYNC_INTERVAL)
                {
                    _envSyncTimer = 0f;
                    COOPManager.Weather.Server_BroadcastEnvSync();
                }

                _aiAnimTimer += Time.deltaTime;
                if (_aiAnimTimer >= AI_ANIM_INTERVAL)
                {
                    _aiAnimTimer = 0f;
                    COOPManager.AIHandle.Server_BroadcastAiAnimations();
                }
            }

            var burst = 64; // 每帧最多处理这么多条，稳扎稳打
            while (AITool._aiSceneReady && _pendingAiTrans.Count > 0 && burst-- > 0)
            {
                var (id, p, f) = _pendingAiTrans.Dequeue();
                AITool.ApplyAiTransform(id, p, f);
            }

            if (NetService.Instance.netManager != null)
            {
                if (!SteamP2PLoader.Instance._isOptimized && SteamP2PLoader.Instance.UseSteamP2P)
                {
                    NetService.Instance.netManager.UpdateTime = 1;
                    SteamP2PLoader.Instance._isOptimized = true;
                    Debug.Log("[SteamP2P扩展] ✓ LiteNetLib网络线程已优化 (1ms 更新周期)");
                }
            }
        }

    if (NetworkStarted && IsServer)
        {
            _aiTfTimer += Time.deltaTime;
            if (_aiTfTimer >= AI_TF_INTERVAL)
            {
                _aiTfTimer = 0f;
                COOPManager.AIHandle.Server_BroadcastAiTransforms();
            }
            // 自适应调参：若上一帧超预算则收缩生成额度
            PerformanceTuner.AdaptiveTune(FrameBudgetScheduler.LastFrameOverBudgetMs);

            // 作为示例：根据帧超预算动态调节流水线配额（后续可更精细）
            if (_spawnPipeline != null)
            {
                var overMs = FrameBudgetScheduler.LastFrameOverBudgetMs;
                if (overMs > 2.5f)
                {
                    // 收缩昂贵阶段额度（下限）
                    _spawnPipeline.QuotaInstantiate = Math.Max(1, _spawnPipeline.QuotaInstantiate - 1);
                    _spawnPipeline.QuotaAnimatorInit = Math.Max(1, _spawnPipeline.QuotaAnimatorInit - 1);
                    _spawnPipeline.QuotaEquipBatch = Math.Max(1, _spawnPipeline.QuotaEquipBatch - 1);
                }
                else if (overMs < 0.5f)
                {
                    // 温和恢复（上限可后续配置）
                    _spawnPipeline.QuotaInstantiate = Math.Min(6, _spawnPipeline.QuotaInstantiate + 1);
                    _spawnPipeline.QuotaAnimatorInit = Math.Min(4, _spawnPipeline.QuotaAnimatorInit + 1);
                    _spawnPipeline.QuotaEquipBatch = Math.Min(8, _spawnPipeline.QuotaEquipBatch + 1);
                }
            }
        }

        // —— 性能阶段标记 ——
        // 标记 NetworkReady: LiteNetLib 网络启动且尚未记录
        if (NetworkStarted) PerformanceMetrics.MarkNetworkReady();
        // 标记 LocalPlayerReady：本地玩家主控存在且装备监听初始化完成
        if (CharacterMainControl.Main != null && isinit) PerformanceMetrics.MarkLocalPlayerReady();
        // 每帧判断是否需要重置（换图）；使用本地玩家状态的 SceneId 作为简易依据
        if (LocalPlayerStatus != null && !string.IsNullOrEmpty(LocalPlayerStatus.SceneId))
        {
            PerformanceMetrics.ResetIfSceneChanged(LocalPlayerStatus.SceneId);
        }

        // 关卡切换后清理门状态缓存（防止不同关卡 key 重复导致跳过广播）
        if (!LevelManager.LevelInited)
        {
            // 在未初始化阶段允许多次调用 Clear，代价极低
            DoorStateCache.Reset();
        }
        else if (IsServer && NetworkStarted && !Door.BaselineApplied)
        {
            // 关卡初始化完成后首帧：发送门状态基线（仅一次）
            try
            {
                COOPManager.Door.Server_SendDoorBaseline();
                Door.BaselineApplied = true; // 服务端用此避免重复发送
            }
            catch { }
        }

        LocalPlayerManager.Instance.UpdatePlayerStatuses();
        LocalPlayerManager.Instance.UpdateRemoteCharacters();

        //if (Input.GetKeyDown(ModUI.Instance.toggleWindowKey)) ModUI.Instance.showPlayerStatusWindow = !ModUI.Instance.showPlayerStatusWindow;

        COOPManager.GrenadeM.ProcessPendingGrenades();

        if (!IsServer)
            if (CoopTool._cliSelfHpPending && CharacterMainControl.Main != null)
            {
                HealthM.Instance.ApplyHealthAndEnsureBar(CharacterMainControl.Main.gameObject, CoopTool._cliSelfHpMax, CoopTool._cliSelfHpCur);
                CoopTool._cliSelfHpPending = false;
            }


        if (IsServer) HealthM.Instance.Server_EnsureAllHealthHooks();
        if (!IsServer) CoopTool.Client_ApplyPendingSelfIfReady();
        if (!IsServer) HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce();

        // 投票期间按 J 切换准备
        if (SceneNet.Instance.sceneVoteActive && Input.GetKeyDown(readyKey))
        {
            SceneNet.Instance.localReady = !SceneNet.Instance.localReady;
            if (IsServer) SceneNet.Instance.Server_OnSceneReadySet(null, SceneNet.Instance.localReady); // 主机自己也走同一套
            else SceneNet.Instance.Client_SendReadySet(SceneNet.Instance.localReady); // 客户端上报主机
        }

    if (NetworkStarted)
        {
            SceneNet.Instance.TrySendSceneReadyOnce();
            if (_envReqSid != SceneNet.Instance._sceneReadySidSent)
            {
                _envReqSid = SceneNet.Instance._sceneReadySidSent;
                COOPManager.Weather.Client_RequestEnvSync();
            }

            // 主机：每帧确保给所有 Health 打钩（含新生成/换图后新克隆）
            if (IsServer) HealthM.Instance.Server_EnsureAllHealthHooks();

            // 客户端：本场景里若还没成功上报，就每帧重试直到成功
            if (!IsServer && !HealthTool._cliInitHpReported) HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce();

            // 客户端：给自己的 Health 持续打钩，变化就上报
            if (!IsServer) HealthTool.Client_HookSelfHealth();
        }

        if (Spectator.Instance._spectatorActive)
        {
            ClosureView.Instance.gameObject.SetActive(false);
            // 动态剔除“已死/被销毁/不在本地图”的目标
            Spectator.Instance._spectateList = Spectator.Instance._spectateList.Where(c =>
            {
                if (!LocalPlayerManager.Instance.IsAlive(c)) return false;

                var mySceneId = LocalPlayerStatus != null ? LocalPlayerStatus.SceneId : null;
                if (string.IsNullOrEmpty(mySceneId))
                    LocalPlayerManager.Instance.ComputeIsInGame(out mySceneId);

                // 反查该 CMC 对应的 peer 的 SceneId
                string peerScene = null;
                if (IsServer)
                {
                    foreach (var kv in RemoteCharacters)
                        if (kv.Value != null && kv.Value.GetComponent<CharacterMainControl>() == c)
                        {
                            if (!SceneM._srvPeerScene.TryGetValue(kv.Key, out peerScene) && PlayerStatuses.TryGetValue(kv.Key, out var st))
                                peerScene = st?.SceneId;
                            break;
                        }
                }
                else
                {
                    foreach (var kv in ClientRemoteCharacters)
                        if (kv.Value != null && kv.Value.GetComponent<CharacterMainControl>() == c)
                        {
                            if (ClientPlayerStatuses.TryGetValue(kv.Key, out var st)) peerScene = st?.SceneId;
                            break;
                        }
                }

                return Spectator.AreSameMap(mySceneId, peerScene);
            }).ToList();


            // 全员阵亡 → 退出观战并弹出结算
            if (Spectator.Instance._spectateList.Count == 0 || SceneM.AllPlayersDead())
            {
                Spectator.Instance.EndSpectatorAndShowClosure();
                return;
            }

            if (_spectateIdx < 0 || _spectateIdx >= Spectator.Instance._spectateList.Count)
                _spectateIdx = 0;

            // 当前目标若死亡，自动跳到下一个
            if (!LocalPlayerManager.Instance.IsAlive(Spectator.Instance._spectateList[_spectateIdx]))
                Spectator.Instance.SpectateNext();

            // 鼠标左/右键切换（加个轻微节流）
            if (Time.unscaledTime >= _spectateNextSwitchTime)
            {
                if (Input.GetMouseButtonDown(0))
                {
                    Spectator.Instance.SpectateNext();
                    _spectateNextSwitchTime = Time.unscaledTime + 0.15f;
                }

                if (Input.GetMouseButtonDown(1))
                {
                    Spectator.Instance.SpectatePrev();
                    _spectateNextSwitchTime = Time.unscaledTime + 0.15f;
                }
            }
        }
    }


    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded_IndexDestructibles;
        LevelManager.OnAfterLevelInitialized += LevelManager_OnAfterLevelInitialized;
        LevelManager.OnLevelInitialized += OnLevelInitialized_IndexDestructibles;


        SceneManager.sceneLoaded += SceneManager_sceneLoaded;
        LevelManager.OnLevelInitialized += LevelManager_OnLevelInitialized;
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded_IndexDestructibles;
        LevelManager.OnLevelInitialized -= OnLevelInitialized_IndexDestructibles;
        //   LevelManager.OnAfterLevelInitialized -= _OnAfterLevelInitialized_ServerGate;

        SceneManager.sceneLoaded -= SceneManager_sceneLoaded;
        LevelManager.OnLevelInitialized -= LevelManager_OnLevelInitialized;
    }

    private void OnDestroy()
    {
        NetService.Instance.StopNetwork();
    }

    private void LevelManager_OnAfterLevelInitialized()
    {
    if (IsServer && NetworkStarted)
            SceneNet.Instance.Server_SceneGateAsync().Forget();
    }

    private void LevelManager_OnLevelInitialized()
    {
        AITool.ResetAiSerials();
        AiIdRegistry.Reset(); // 重置稳定ID注册表与会话版本戳
        if (!IsServer) HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce();
        SceneNet.Instance.TrySendSceneReadyOnce();
        if (!IsServer) COOPManager.Weather.Client_RequestEnvSync();

        if (IsServer) COOPManager.AIHandle.Server_SendAiSeeds();
        AIName.Client_ResetNameIconSeal_OnLevelInit();
        // 关卡初始化完成后尝试刷新所有挂起的门状态，避免早期 SetClosed 堆栈报错
        Door.TryFlushPending();
    }

    //arg!!!!!!!!!!!
    private void SceneManager_sceneLoaded(Scene arg0, LoadSceneMode arg1)
    {
        SceneNet.Instance.TrySendSceneReadyOnce();
        if (!IsServer) COOPManager.Weather.Client_RequestEnvSync();
    }


    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
    {
        // 统一：读取 1 字节的操作码（Op）
        if (reader.AvailableBytes <= 0)
        {
            reader.Recycle();
            return;
        }

        // 先查看是否为RPC消息（不消耗reader）
        byte firstByte = reader.PeekByte();
        if (firstByte == 255) // RPC_MESSAGE_TYPE
        {
            // 处理RPC消息
            var rpcManager = EscapeFromDuckovCoopMod.Net.HybridP2P.HybridRPCManager.Instance;
            if (rpcManager != null)
            {
                // 使用peer的ID作为senderConnectionId（LAN模式）
                long connectionId = peer != null ? peer.Id : 0;
                rpcManager.ProcessLANMessage(connectionId, reader);
            }
            reader.Recycle();
            return;
        }

        var op = (Op)reader.GetByte();
        
        if ((byte)op == 19)
        {
            Debug.Log($"[VOTE-RECV-ENTRY] 收到投票消息 op=19 (SCENE_VOTE_START), IsServer={IsServer}, peer={peer?.EndPoint}, availableBytes={reader.AvailableBytes}");
        }
        
        if (IsServer && peer != null)
        {
            var relay = EscapeFromDuckovCoopMod.Net.HybridP2P.HybridP2PRelay.Instance;
            if (relay != null)
            {
                var endPoint = peer.EndPoint.ToString();
                if (!relay.ValidateAndRelayPacket(endPoint, reader, (byte)op))
                {
                    Debug.LogWarning($"[ModBehaviourF] Packet validation failed from {endPoint}, op={op}");
                    reader.Recycle();
                    return;
                }
                
                var latency = relay.GetLatency(endPoint);
                if (Service.playerStatuses.TryGetValue(peer, out var status))
                {
                    status.Latency = (int)latency;
                    status.NATType = relay.GetConnectionNATType(endPoint);
                    status.UseRelay = relay.IsUsingRelay(endPoint);
                }
            }
        }
        else if (!IsServer && peer != null)
        {
            var relay = EscapeFromDuckovCoopMod.Net.HybridP2P.HybridP2PRelay.Instance;
            if (relay != null)
            {
                var endPoint = peer.EndPoint.ToString();
                var latency = relay.GetLatency(endPoint);
                if (Service.playerStatuses.TryGetValue(peer, out var status))
                {
                    status.Latency = (int)latency;
                    status.NATType = relay.GetConnectionNATType(endPoint);
                    status.UseRelay = relay.IsUsingRelay(endPoint);
                }
            }
        }
        //  Debug.Log($"[RECV OP] {(byte)op}, avail={reader.AvailableBytes}");

        switch (op)
        {
            // ===== 主机 -> 客户端：下发全量玩家状态 =====
            case Op.PLAYER_STATUS_UPDATE:
                if (!IsServer)
                {
                    var playerCount = reader.GetInt();
                    ClientPlayerStatuses.Clear();

                    for (var i = 0; i < playerCount; i++)
                    {
                        var endPoint = reader.GetString();
                        var playerName = reader.GetString();
                        var latency = reader.GetInt();
                        var isInGame = reader.GetBool();
                        var position = reader.GetVector3();
                        var rotation = reader.GetQuaternion();

                        var sceneId = reader.GetString();
                        var customFaceJson = reader.GetString();

                        var equipmentCount = reader.GetInt();
                        var equipmentList = new List<EquipmentSyncData>();
                        for (var j = 0; j < equipmentCount; j++)
                            equipmentList.Add(EquipmentSyncData.Deserialize(reader));

                        var weaponCount = reader.GetInt();
                        var weaponList = new List<WeaponSyncData>();
                        for (var j = 0; j < weaponCount; j++)
                            weaponList.Add(WeaponSyncData.Deserialize(reader));
                        
                        var natType = EscapeFromDuckovCoopMod.Net.HybridP2P.NATType.Unknown;
                        var useRelay = false;
                        if (reader.AvailableBytes >= 2)
                        {
                            natType = (EscapeFromDuckovCoopMod.Net.HybridP2P.NATType)reader.GetByte();
                            useRelay = reader.GetBool();
                        }

                        if (NetService.Instance.IsSelfId(endPoint)) continue;

                        if (!ClientPlayerStatuses.TryGetValue(endPoint, out var st))
                            st = ClientPlayerStatuses[endPoint] = new PlayerStatus();

                        st.EndPoint = endPoint;
                        st.PlayerName = playerName;
                        st.Latency = latency;
                        st.IsInGame = isInGame;
                        st.LastIsInGame = isInGame;
                        st.Position = position;
                        st.NATType = natType;
                        st.UseRelay = useRelay;
                        st.Rotation = rotation;
                        if (!string.IsNullOrEmpty(customFaceJson))
                            st.CustomFaceJson = customFaceJson;
                        st.EquipmentList = equipmentList;
                        st.WeaponList = weaponList;

                        if (!string.IsNullOrEmpty(sceneId))
                        {
                            st.SceneId = sceneId;
                            SceneNet.Instance._cliLastSceneIdByPlayer[endPoint] = sceneId; // 给 A 的兜底也喂一份
                        }

                        if (ClientRemoteCharacters.TryGetValue(st.EndPoint, out var existing) && existing != null)
                            CustomFace.Client_ApplyFaceIfAvailable(st.EndPoint, existing, st.CustomFaceJson);

                        if (isInGame)
                        {
                            if (!ClientRemoteCharacters.ContainsKey(endPoint) || ClientRemoteCharacters[endPoint] == null)
                            {
                                CreateRemoteCharacter.CreateRemoteCharacterForClient(endPoint, position, rotation, customFaceJson).Forget();
                            }
                            else
                            {
                                var go = ClientRemoteCharacters[endPoint];
                                var ni = NetInterpUtil.Attach(go);
                                ni?.Push(st.Position, st.Rotation);
                            }

                            foreach (var e in equipmentList) COOPManager.ClientPlayer_Apply.ApplyEquipmentUpdate_Client(endPoint, e.SlotHash, e.ItemId).Forget();
                            foreach (var w in weaponList) COOPManager.ClientPlayer_Apply.ApplyWeaponUpdate_Client(endPoint, w.SlotHash, w.ItemId).Forget();
                        }
                    }
                }

                break;

            // ===== 客户端 -> 主机：上报自身状态 =====
            case Op.CLIENT_STATUS_UPDATE:
                if (IsServer) COOPManager.ClientHandle.HandleClientStatusUpdate(peer, reader);
                break;

            // ===== 位置信息（量化版本）=====
            case Op.POSITION_UPDATE:
                if (IsServer)
                {
                    var endPointC = reader.GetString();
                    var posS = reader.GetV3cm(); // ← 原来是 GetVector3()
                    var dirS = reader.GetDir();
                    var rotS = Quaternion.LookRotation(dirS, Vector3.up);

                    COOPManager.PublicHandleUpdate.HandlePositionUpdate_Q(peer, endPointC, posS, rotS);
                }
                else
                {
                    var endPointS = reader.GetString();
                    var posS = reader.GetV3cm(); // ← 原来是 GetVector3()
                    var dirS = reader.GetDir();
                    var rotS = Quaternion.LookRotation(dirS, Vector3.up);

                    if (NetService.Instance.IsSelfId(endPointS)) break;

                    // 防御性：若包损坏，不推进插值也不拉起角色
                    if (float.IsNaN(posS.x) || float.IsNaN(posS.y) || float.IsNaN(posS.z) ||
                        float.IsInfinity(posS.x) || float.IsInfinity(posS.y) || float.IsInfinity(posS.z))
                    {
                        Debug.LogWarning($"[POSITION-RECV] 收到损坏的位置数据: endPoint={endPointS}, pos={posS}");
                        break;
                    }

                    if (!ClientPlayerStatuses.TryGetValue(endPointS, out var st))
                        st = ClientPlayerStatuses[endPointS] = new PlayerStatus { EndPoint = endPointS, IsInGame = true };

                    var compensatedPos = posS;
                    var relay = EscapeFromDuckovCoopMod.Net.HybridP2P.HybridP2PRelay.Instance;
                    if (relay != null)
                    {
                        compensatedPos = relay.CompensatePosition(endPointS, posS);
                        
                        if (Vector3.Distance(compensatedPos, posS) > 0.1f)
                        {
                            Debug.Log($"[LATENCY-COMP] 位置补偿: {endPointS}, 原始={posS}, 补偿后={compensatedPos}, 差距={Vector3.Distance(compensatedPos, posS):F2}m, 延迟={relay.GetLatency(endPointS):F0}ms");
                        }
                    }

                    st.Position = compensatedPos;
                    st.Rotation = rotS;
                    
                    _positionRecvCount++;
                    if (Time.realtimeSinceStartup - _lastPosRecvLogTime > 5f)
                    {
                        Debug.Log($"[POSITION-RECV] 客户端位置接收频率: {_positionRecvCount / 5f} updates/sec");
                        _positionRecvCount = 0;
                        _lastPosRecvLogTime = Time.realtimeSinceStartup;
                    }

                    if (ClientRemoteCharacters.TryGetValue(endPointS, out var go) && go != null)
                    {
                        var ni = NetInterpUtil.Attach(go);
                        ni?.Push(st.Position, st.Rotation); // 原有：位置与根旋转插值

                        var cmc = go.GetComponentInChildren<CharacterMainControl>(true);
                        if (cmc && cmc.modelRoot)
                        {
                            var e = st.Rotation.eulerAngles;
                            cmc.modelRoot.transform.rotation = Quaternion.Euler(0f, e.y, 0f);
                        }
                    }
                    else
                    {
                        CreateRemoteCharacter.CreateRemoteCharacterForClient(endPointS, posS, rotS, st.CustomFaceJson).Forget();
                    }
                }

                break;

            //动画
            case Op.ANIM_SYNC:
                if (IsServer)
                {
                    // 保持客户端 -> 主机
                    COOPManager.PublicHandleUpdate.HandleClientAnimationStatus(peer, reader);
                }
                else
                {
                    // 保持主机 -> 客户端（playerId）
                    var playerId = reader.GetString();
                    if (NetService.Instance.IsSelfId(playerId)) break;

                    var moveSpeed = reader.GetFloat();
                    var moveDirX = reader.GetFloat();
                    var moveDirY = reader.GetFloat();
                    var isDashing = reader.GetBool();
                    var isAttacking = reader.GetBool();
                    var handState = reader.GetInt();
                    var gunReady = reader.GetBool();
                    var stateHash = reader.GetInt();
                    var normTime = reader.GetFloat();

                    if (ClientRemoteCharacters.TryGetValue(playerId, out var obj) && obj != null)
                    {
                        var ai = AnimInterpUtil.Attach(obj);
                        ai?.Push(new AnimSample
                        {
                            speed = moveSpeed,
                            dirX = moveDirX,
                            dirY = moveDirY,
                            dashing = isDashing,
                            attack = isAttacking,
                            hand = handState,
                            gunReady = gunReady,
                            stateHash = stateHash,
                            normTime = normTime
                        });
                    }
                }

                break;

            // ===== 装备更新 =====
            case Op.EQUIPMENT_UPDATE:
                if (IsServer)
                {
                    COOPManager.PublicHandleUpdate.HandleEquipmentUpdate(peer, reader);
                }
                else
                {
                    var endPoint = reader.GetString();
                    if (NetService.Instance.IsSelfId(endPoint)) break;
                    var slotHash = reader.GetInt();
                    var itemId = reader.GetString();
                    COOPManager.ClientPlayer_Apply.ApplyEquipmentUpdate_Client(endPoint, slotHash, itemId).Forget();
                }

                break;

            // ===== 武器更新 =====
            case Op.PLAYERWEAPON_UPDATE:
                if (IsServer)
                {
                    COOPManager.PublicHandleUpdate.HandleWeaponUpdate(peer, reader);
                }
                else
                {
                    var endPoint = reader.GetString();
                    if (NetService.Instance.IsSelfId(endPoint)) break;
                    var slotHash = reader.GetInt();
                    var itemId = reader.GetString();
                    COOPManager.ClientPlayer_Apply.ApplyWeaponUpdate_Client(endPoint, slotHash, itemId).Forget();
                }

                break;

            case Op.FIRE_REQUEST:
                if (IsServer) COOPManager.WeaponHandle.HandleFireRequest(peer, reader);
                break;

            case Op.FIRE_EVENT:
                if (!IsServer)
                    //Debug.Log("[RECV FIRE_EVENT] opcode path");
                    COOPManager.WeaponHandle.HandleFireEvent(reader);
                break;

            default:
                if ((byte)op == 200)
                {
                    var latencyCalc = EscapeFromDuckovCoopMod.Net.HybridP2P.LatencyCalculator.Instance;
                    if (latencyCalc != null && peer != null)
                    {
                        var endPoint = peer.EndPoint.ToString();
                        latencyCalc.HandlePingPacket(endPoint, reader);
                    }
                }
                else if ((byte)op == 201)
                {
                    var latencyCalc = EscapeFromDuckovCoopMod.Net.HybridP2P.LatencyCalculator.Instance;
                    if (latencyCalc != null && peer != null)
                    {
                        var endPoint = peer.EndPoint.ToString();
                        latencyCalc.HandlePongPacket(endPoint, reader);
                    }
                }
                else
                {
                    Debug.LogWarning($"Unknown opcode: {(byte)op}");
                }
                break;

            case Op.GRENADE_THROW_REQUEST:
                if (IsServer) COOPManager.GrenadeM.HandleGrenadeThrowRequest(peer, reader);
                break;
            case Op.GRENADE_SPAWN:
                if (!IsServer) COOPManager.GrenadeM.HandleGrenadeSpawn(reader);
                break;
            case Op.GRENADE_EXPLODE:
                if (!IsServer) COOPManager.GrenadeM.HandleGrenadeExplode(reader);
                break;

            //case Op.DISCOVER_REQUEST:
            //    if (IsServer) HandleDiscoverRequest(peer, reader);
            //    break;
            //case Op.DISCOVER_RESPONSE:
            //    if (!IsServer) HandleDiscoverResponse(peer, reader);
            //    break;
            case Op.ITEM_DROP_REQUEST:
                if (IsServer) COOPManager.ItemHandle.HandleItemDropRequest(peer, reader);
                break;

            case Op.ITEM_SPAWN:
                if (!IsServer) COOPManager.ItemHandle.HandleItemSpawn(reader);
                break;
            case Op.ITEM_PICKUP_REQUEST:
                if (IsServer) COOPManager.ItemHandle.HandleItemPickupRequest(peer, reader);
                break;
            case Op.ITEM_DESPAWN:
                if (!IsServer) COOPManager.ItemHandle.HandleItemDespawn(reader);
                break;

            case Op.MELEE_ATTACK_REQUEST:
                if (IsServer) COOPManager.WeaponHandle.HandleMeleeAttackRequest(peer, reader);
                break;
            case Op.MELEE_ATTACK_SWING:
                {
                    if (!IsServer)
                    {
                        var shooter = reader.GetString();
                        var delay = reader.GetFloat();

                        //先找玩家远端
                        if (!NetService.Instance.IsSelfId(shooter) && ClientRemoteCharacters.TryGetValue(shooter, out var who) && who)
                        {
                            var anim = who.GetComponentInChildren<CharacterAnimationControl_MagicBlend>(true);
                            if (anim != null) anim.OnAttack();

                            var cmc = who.GetComponent<CharacterMainControl>();
                            var model = cmc ? cmc.characterModel : null;
                            if (model) MeleeFx.SpawnSlashFx(model);
                        }
                        //兼容 AI:xxx
                        else if (shooter.StartsWith("AI:"))
                        {
                            if (int.TryParse(shooter.Substring(3), out var aiId) && AITool.aiById.TryGetValue(aiId, out var cmc) && cmc)
                            {
                                var anim = cmc.GetComponentInChildren<CharacterAnimationControl_MagicBlend>(true);
                                if (anim != null) anim.OnAttack();

                                var model = cmc.characterModel;
                                if (model) MeleeFx.SpawnSlashFx(model);
                            }
                        }
                    }

                    break;
                }

            case Op.MELEE_HIT_REPORT:
                if (IsServer) COOPManager.WeaponHandle.HandleMeleeHitReport(peer, reader);
                break;

            case Op.ENV_HURT_REQUEST:
                if (IsServer) COOPManager.HurtM.Server_HandleEnvHurtRequest(peer, reader);
                break;
            case Op.ENV_HURT_EVENT:
                if (!IsServer) COOPManager.destructible.Client_ApplyDestructibleHurt(reader);
                break;
            case Op.ENV_DEAD_EVENT:
                if (!IsServer) COOPManager.destructible.Client_ApplyDestructibleDead(reader);
                break;

            case Op.PLAYER_HEALTH_REPORT:
                {
                    if (IsServer)
                    {
                        var max = reader.GetFloat();
                        var cur = reader.GetFloat();
                        if (max <= 0f)
                        {
                            HealthTool._srvPendingHp[peer] = (max, cur);
                            break;
                        }

                        if (RemoteCharacters != null && RemoteCharacters.TryGetValue(peer, out var go) && go)
                        {
                            // 主机本地先写实自己能立刻看到
                            HealthM.Instance.ApplyHealthAndEnsureBar(go, max, cur);

                            // 再用统一广播流程，发给本人 + 其他客户端
                            var h = go.GetComponentInChildren<Health>(true);
                            if (h) HealthM.Instance.Server_OnHealthChanged(peer, h);
                        }
                        else
                        {
                            //远端克隆还没创建缓存起来，等钩到 Health 后应用
                            HealthTool._srvPendingHp[peer] = (max, cur);
                        }
                    }

                    break;
                }


            case Op.AUTH_HEALTH_SELF:
                {
                    var max = reader.GetFloat();
                    var cur = reader.GetFloat();

                    if (max <= 0f)
                    {
                        CoopTool._cliSelfHpMax = max;
                        CoopTool._cliSelfHpCur = cur;
                        CoopTool._cliSelfHpPending = true;
                        break;
                    }

                    // --- 防回弹：受击窗口内不接受“比本地更高”的回显 ---
                    var shouldApply = true;
                    try
                    {
                        var main = CharacterMainControl.Main;
                        var selfH = main ? main.Health : null;
                        if (selfH)
                        {
                            var localCur = selfH.CurrentHealth;
                            // 仅在“刚受击的短时间窗”里做保护；平时允许正常回显（例如治疗）
                            if (Time.time - HealthTool._cliLastSelfHurtAt <= SELF_ACCEPT_WINDOW)
                                // 如果回显值会让血量“变多”（典型回弹），判定为陈旧 echo 丢弃
                                if (cur > localCur + 0.0001f)
                                {
                                    Debug.Log($"[HP][SelfEcho] drop stale echo in window: local={localCur:F3} srv={cur:F3}");

                                    shouldApply = false;
                                }
                        }
                    }
                    catch
                    {
                    }

                    HealthM.Instance._cliApplyingSelfSnap = true;
                    HealthM.Instance._cliEchoMuteUntil = Time.time + SELF_MUTE_SEC;
                    try
                    {
                        if (shouldApply)
                        {
                            if (CoopTool._cliSelfHpPending)
                            {
                                CoopTool._cliSelfHpMax = max;
                                CoopTool._cliSelfHpCur = cur;
                                CoopTool.Client_ApplyPendingSelfIfReady();
                            }
                            else
                            {
                                var main = CharacterMainControl.Main;
                                var go = main ? main.gameObject : null;
                                if (go)
                                {
                                    var h = main.Health;
                                    var cmc = main;
                                    if (h)
                                    {
                                        try
                                        {
                                            h.autoInit = false;
                                        }
                                        catch
                                        {
                                        }

                                        HealthTool.BindHealthToCharacter(h, cmc);
                                        HealthM.Instance.ForceSetHealth(h, max, cur);
                                    }
                                }

                                CoopTool._cliSelfHpPending = false;
                            }
                        }
                        // 丢弃这帧自回显，不改本地血量
                    }
                    finally
                    {
                        HealthM.Instance._cliApplyingSelfSnap = false;
                    }

                    break;
                }

            case Op.AUTH_HEALTH_REMOTE:
                {
                    if (!IsServer)
                    {
                        var playerId = reader.GetString();
                        var max = reader.GetFloat();
                        var cur = reader.GetFloat();

                        // 无效快照直接挂起，避免把 0/0 覆盖到血条
                        if (max <= 0f)
                        {
                            CoopTool._cliPendingRemoteHp[playerId] = (max, cur);
                            break;
                        }

                        if (ClientRemoteCharacters != null && ClientRemoteCharacters.TryGetValue(playerId, out var go) && go)
                            HealthM.Instance.ApplyHealthAndEnsureBar(go, max, cur);
                        else
                            CoopTool._cliPendingRemoteHp[playerId] = (max, cur);
                    }

                    break;
                }

            case Op.PLAYER_BUFF_SELF_APPLY:
                if (!IsServer) COOPManager.Buff.HandlePlayerBuffSelfApply(reader);
                break;
            case Op.HOST_BUFF_PROXY_APPLY:
                if (!IsServer) COOPManager.Buff.HandleBuffProxyApply(reader);
                break;


            case Op.SCENE_VOTE_START:
                {
                    Debug.Log($"[CLIENT-VOTE-RECV] 客户端收到投票消息 SCENE_VOTE_START, IsServer={IsServer}, peer={peer?.EndPoint}");
                    if (!IsServer)
                    {
                        Debug.Log($"[CLIENT-VOTE-RECV] 开始处理投票消息");
                        SceneNet.Instance.Client_OnSceneVoteStart(reader);
                        Debug.Log($"[CLIENT-VOTE-RECV] 投票消息处理完成");
                        // 观战中收到"开始投票"，记一个"投票结束就结算"的意图
                        if (Spectator.Instance._spectatorActive) Spectator.Instance._spectatorEndOnVotePending = true;
                    }
                    else
                    {
                        Debug.LogWarning($"[CLIENT-VOTE-RECV] 服务端收到了SCENE_VOTE_START消息，这不应该发生！");
                    }

                    break;
                }

            case Op.SCENE_VOTE_REQ:
                {
                    if (IsServer)
                    {
                        Debug.Log($"[SERVER-VOTE-REQ] 服务器收到投票请求 from={peer?.EndPoint}");
                        
                        var targetId = reader.GetString();
                        var flags = reader.GetByte();
                        bool hasCurtain, useLoc, notifyEvac, saveToFile;
                        PackFlag.UnpackFlags(flags, out hasCurtain, out useLoc, out notifyEvac, out saveToFile);

                        string curtainGuid = null;
                        if (hasCurtain) SceneNet.TryGetString(reader, out curtainGuid);
                        if (!SceneNet.TryGetString(reader, out var locName)) locName = string.Empty;

                        Debug.Log($"[SERVER-VOTE-REQ] 解析完成: target='{targetId}', useLoc={useLoc}, locName='{locName}'");

                        // ★ 主机若正处于观战，记下"投票结束就结算"的意图
                        if (Spectator.Instance._spectatorActive) Spectator.Instance._spectatorEndOnVotePending = true;

                        Debug.Log($"[SERVER-VOTE-REQ] 调用Host_BeginSceneVote_Simple");
                        SceneNet.Instance.Host_BeginSceneVote_Simple(targetId, curtainGuid, notifyEvac, saveToFile, useLoc, locName);
                        Debug.Log($"[SERVER-VOTE-REQ] Host_BeginSceneVote_Simple完成");
                    }

                    break;
                }


            case Op.SCENE_READY_SET:
                {
                    if (IsServer)
                    {
                        var ready = reader.GetBool();
                        SceneNet.Instance.Server_OnSceneReadySet(peer, ready);
                    }
                    else
                    {
                        var pid = reader.GetString();
                        var rdy = reader.GetBool();

                        if (!SceneNet.Instance.sceneReady.ContainsKey(pid) && SceneNet.Instance.sceneParticipantIds.Contains(pid))
                            SceneNet.Instance.sceneReady[pid] = false;

                        if (SceneNet.Instance.sceneReady.ContainsKey(pid))
                        {
                            SceneNet.Instance.sceneReady[pid] = rdy;
                            Debug.Log($"[SCENE] READY_SET -> {pid} = {rdy}");
                        }
                        else
                        {
                            Debug.LogWarning($"[SCENE] READY_SET for unknown pid '{pid}'. participants=[{string.Join(",", SceneNet.Instance.sceneParticipantIds)}]");
                        }
                    }

                    break;
                }

            case Op.SCENE_BEGIN_LOAD:
                {
                    if (!IsServer)
                    {
                        // 观战玩家：投票结束时直接弹死亡结算，不参与接下来的本地切图
                        if (Spectator.Instance._spectatorActive && Spectator.Instance._spectatorEndOnVotePending)
                        {
                            Spectator.Instance._spectatorEndOnVotePending = false;
                            SceneNet.Instance.sceneVoteActive = false;
                            SceneNet.Instance.sceneReady.Clear();
                            SceneNet.Instance.localReady = false;

                            Spectator.Instance.EndSpectatorAndShowClosure(); // 直接用你现成的方法弹结算
                            break; // 不再调用 Client_OnBeginSceneLoad(reader)
                        }

                        // 普通玩家照常走
                        SceneNet.Instance.Client_OnBeginSceneLoad(reader);
                    }

                    break;
                }

            case Op.SCENE_CANCEL:
                {
                    // 调用统一的取消投票处理方法（包含触发器重置）
                    if (!IsServer)
                    {
                        SceneNet.Instance.Client_OnVoteCancelled();
                        Debug.Log("[COOP] 收到服务器取消投票通知");
                    }
                    else
                    {
                        // 服务器端直接清除状态（不应该收到这个消息，但保险起见）
                        SceneNet.Instance.sceneVoteActive = false;
                        SceneNet.Instance.sceneReady.Clear();
                        SceneNet.Instance.localReady = false;
                        EscapeFromDuckovCoopMod.Utils.SceneTriggerResetter.ResetAllSceneTriggers();
                    }

                    // 处理观战玩家
                    if (Spectator.Instance._spectatorActive && Spectator.Instance._spectatorEndOnVotePending)
                    {
                        Spectator.Instance._spectatorEndOnVotePending = false;
                        Spectator.Instance.EndSpectatorAndShowClosure();
                    }

                    break;
                }


            case Op.SCENE_READY:
                {
                    var id = reader.GetString(); // 发送者 id（EndPoint）
                    var sid = reader.GetString(); // SceneId（string）
                    var pos = reader.GetVector3(); // 初始位置
                    var rot = reader.GetQuaternion();
                    var face = reader.GetString();

                    if (IsServer) SceneNet.Instance.Server_HandleSceneReady(peer, id, sid, pos, rot, face);
                    // 客户端若收到这条（主机广播），实际创建工作由 REMOTE_CREATE 完成，这里不处理
                    break;
                }

            case Op.ENV_SYNC_REQUEST:
                if (IsServer) COOPManager.Weather.Server_BroadcastEnvSync(peer);
                break;

            case Op.ENV_SYNC_STATE:
                {
                    // 客户端应用
                    if (!IsServer)
                    {
                        var day = reader.GetLong();
                        var sec = reader.GetDouble();
                        var scale = reader.GetFloat();
                        var seed = reader.GetInt();
                        var forceW = reader.GetBool();
                        var forceWVal = reader.GetInt();
                        var curWeather = reader.GetInt();
                        var stormLv = reader.GetByte();

                        var lootCount = 0;
                        try
                        {
                            lootCount = reader.GetInt();
                        }
                        catch
                        {
                            lootCount = 0;
                        }

                        var vis = new Dictionary<int, bool>(lootCount);
                        for (var i = 0; i < lootCount; ++i)
                        {
                            var k = 0;
                            var on = false;
                            try
                            {
                                k = reader.GetInt();
                            }
                            catch
                            {
                            }

                            try
                            {
                                on = reader.GetBool();
                            }
                            catch
                            {
                            }

                            vis[k] = on;
                        }

                        Client_ApplyLootVisibility(vis);

                        // 再读门快照（如果主机这次没带就是 0）
                        var doorCount = 0;
                        try
                        {
                            doorCount = reader.GetInt();
                        }
                        catch
                        {
                            doorCount = 0;
                        }

                        for (var i = 0; i < doorCount; ++i)
                        {
                            var dk = 0;
                            var cl = false;
                            try
                            {
                                dk = reader.GetInt();
                            }
                            catch
                            {
                            }

                            try
                            {
                                cl = reader.GetBool();
                            }
                            catch
                            {
                            }

                            COOPManager.Door.Client_ApplyDoorState(dk, cl);
                        }

                        var deadCount = 0;
                        try
                        {
                            deadCount = reader.GetInt();
                        }
                        catch
                        {
                            deadCount = 0;
                        }

                        for (var i = 0; i < deadCount; ++i)
                        {
                            uint did = 0;
                            try
                            {
                                did = reader.GetUInt();
                            }
                            catch
                            {
                            }

                            if (did != 0) COOPManager.destructible.Client_ApplyDestructibleDead_Snapshot(did);
                        }

                        COOPManager.Weather.Client_ApplyEnvSync(day, sec, scale, seed, forceW, forceWVal, curWeather, stormLv);
                    }

                    break;
                }


            case Op.LOOT_REQ_OPEN:
                {
                    if (IsServer) LootManager.Instance.Server_HandleLootOpenRequest(peer, reader);
                    break;
                }


            case Op.LOOT_STATE:
                {
                    if (IsServer) break;
                    COOPManager.LootNet.Client_ApplyLootboxState(reader);

                    break;
                }
            case Op.LOOT_REQ_PUT:
                {
                    if (!IsServer) break;
                    COOPManager.LootNet.Server_HandleLootPutRequest(peer, reader);
                    break;
                }
            case Op.LOOT_REQ_TAKE:
                {
                    if (!IsServer) break;
                    COOPManager.LootNet.Server_HandleLootTakeRequest(peer, reader);
                    break;
                }
            case Op.LOOT_PUT_OK:
                {
                    if (IsServer) break;
                    COOPManager.LootNet.Client_OnLootPutOk(reader);
                    break;
                }
            case Op.LOOT_TAKE_OK:
                {
                    if (IsServer) break;
                    COOPManager.LootNet.Client_OnLootTakeOk(reader);
                    break;
                }

            case Op.LOOT_DENY:
                {
                    if (IsServer) break;
                    var reason = reader.GetString();
                    Debug.LogWarning($"[LOOT] 请求被拒绝：{reason}");

                    // no_inv 不要立刻重试，避免请求风暴
                    if (reason == "no_inv")
                        break;

                    // 其它可恢复类错误（如 rm_fail/bad_snapshot）再温和地刷新一次
                    var lv = LootView.Instance;
                    var inv = lv ? lv.TargetInventory : null;
                    if (inv) COOPManager.LootNet.Client_RequestLootState(inv);
                    break;
                }


            case Op.AI_SEED_SNAPSHOT:
                {
                    if (!IsServer)
                    {
                        var t0 = Time.realtimeSinceStartup;
                        COOPManager.AIHandle.HandleAiSeedSnapshot(reader);
                        var dt = (Time.realtimeSinceStartup - t0) * 1000f;
                        // 仅在初始化阶段或调试标志下打印，避免后期刷屏
                        if (!PerformanceMetrics.IsStable || LogAiLoadoutDebug)
                            Debug.Log($"[PERF][AI-SEED][SNAPSHOT] dt={dt:F2}ms");
                    }
                    break;
                }
            case Op.AI_LOADOUT_SNAPSHOT:
                {
                    var ver = reader.GetByte();
                    int aiId;
                    List<(int slot,int tid)> equips = new();
                    List<(int slot,int tid)> weapons = new();
                    string faceJson = null;
                    string modelName = null;
                    int iconType = 0;
                    bool showName = false;
                    string displayName = null;

                    if (ver >= 6)
                    {
                        aiId = NetEncoding.ReadVarInt(reader);
                        var flags = NetEncoding.ReadVarInt(reader);
                        if ((flags & (1<<0)) != 0)
                        {
                            var ne = NetEncoding.ReadVarInt(reader);
                            for (int i=0;i<ne;i++)
                            {
                                var slot = reader.GetByte();
                                var tid = NetEncoding.ReadVarInt(reader);
                                equips.Add((slot, tid));
                            }
                        }
                        if ((flags & (1<<1)) != 0)
                        {
                            var nw = NetEncoding.ReadVarInt(reader);
                            for (int i=0;i<nw;i++)
                            {
                                var slot = reader.GetByte();
                                var tid = NetEncoding.ReadVarInt(reader);
                                weapons.Add((slot, tid));
                            }
                        }
                        if ((flags & (1<<2)) != 0)
                        {
                            faceJson = reader.GetString();
                        }
                        if ((flags & (1<<3)) != 0)
                        {
                            if ((flags & (1<<6)) != 0)
                            {
                                var code = reader.GetByte();
                                if (COOPManager.AIHandle != null && COOPManager.AIHandle.GetType() != null)
                                {
                                    // 访问 AIHandle 的反向字典需要反射（保持低耦合）；简单起见可本地映射常见 code
                                    modelName = code switch
                                    {
                                        1=>"scavmale",2=>"scavfemale",3=>"boss_killa",4=>"boss_tagilla",5=>"usec",6=>"bear",7=>"raider",8=>"rogue",9=>"cultist",10=>"pmc", _=>null
                                    };
                                }
                            }
                            else
                            {
                                modelName = reader.GetString();
                            }
                        }
                        iconType = NetEncoding.ReadVarInt(reader);
                        showName = (flags & (1<<5)) != 0;
                        if ((flags & (1<<4)) != 0)
                            displayName = reader.GetString();
                    }
                    else
                    {
                        aiId = reader.GetInt();
                        var ne = reader.GetInt();
                        for (var i = 0; i < ne; ++i)
                        {
                            var sh = reader.GetInt();
                            var tid = reader.GetInt();
                            equips.Add((sh, tid));
                        }
                        var nw = reader.GetInt();
                        for (var i = 0; i < nw; ++i)
                        {
                            var sh = reader.GetInt();
                            var tid = reader.GetInt();
                            weapons.Add((sh, tid));
                        }
                        var hasFace = reader.GetBool();
                        faceJson = hasFace ? reader.GetString() : null;
                        var hasModelName = reader.GetBool();
                        modelName = hasModelName ? reader.GetString() : null;
                        iconType = reader.GetInt();
                        if (ver >= 4) showName = reader.GetBool();
                        if (ver >= 5)
                        {
                            var hasName = reader.GetBool();
                            if (hasName) displayName = reader.GetString();
                        }
                    }

                    if (IsServer) break;

                    if (LogAiLoadoutDebug)
                        Debug.Log(
                            $"[AI-RECV] ver={ver} aiId={aiId} model='{modelName}' icon={iconType} showName={showName} faceLen={(faceJson != null ? faceJson.Length : 0)} eq={equips.Count} weap={weapons.Count}");

                    if (AITool.aiById.TryGetValue(aiId, out var cmc) && cmc)
                        COOPManager.AIHandle.Client_ApplyAiLoadout(aiId, equips, weapons, faceJson, modelName, iconType, showName, displayName).Forget();
                    else
                        COOPManager.AIHandle.pendingAiLoadouts[aiId] = (equips, weapons, faceJson, modelName, iconType, showName, displayName);

                    break;
                }

            case Op.AI_TRANSFORM_SNAPSHOT:
                {
                    if (IsServer) break;
                    var rawCount = reader.GetInt();
                    bool compressed = rawCount < 0;
                    int count = compressed ? -rawCount : rawCount;
                    int lastId = 0;

                    if (!AITool._aiSceneReady)
                    {
                        for (var i = 0; i < count; ++i)
                        {
                            int aiId;
                            if (compressed)
                            {
                                var delta = NetEncoding.ReadVarInt(reader);
                                aiId = lastId + delta;
                                lastId = aiId;
                            }
                            else
                            {
                                aiId = reader.GetInt();
                            }
                            var p = reader.GetV3cm();
                            var f = reader.GetDir();
                            if (_pendingAiTrans.Count < 512) _pendingAiTrans.Enqueue((aiId, p, f));
                        }
                        break;
                    }

                    for (var i = 0; i < count; i++)
                    {
                        int aiId;
                        if (compressed)
                        {
                            var delta = NetEncoding.ReadVarInt(reader);
                            aiId = lastId + delta;
                            lastId = aiId;
                        }
                        else
                        {
                            aiId = reader.GetInt();
                        }
                        var p = reader.GetV3cm();
                        var f = reader.GetDir();
                        AITool.ApplyAiTransform(aiId, p, f);
                    }

                    break;
                }

            case Op.AI_ANIM_SNAPSHOT:
                {
                    if (!IsServer)
                    {
                        var n = reader.GetInt();
                        for (var i = 0; i < n; ++i)
                        {
                            var id = reader.GetInt();
                            var st = new AiAnimState
                            {
                                speed = reader.GetFloat(),
                                dirX = reader.GetFloat(),
                                dirY = reader.GetFloat(),
                                hand = reader.GetInt(),
                                gunReady = reader.GetBool(),
                                dashing = reader.GetBool()
                            };
                            if (!AITool.Client_ApplyAiAnim(id, st))
                                _pendingAiAnims[id] = st;
                        }
                    }

                    break;
                }

            case Op.AI_ATTACK_SWING:
                {
                    if (!IsServer)
                    {
                        var id = reader.GetInt();
                        if (AITool.aiById.TryGetValue(id, out var cmc) && cmc)
                        {
                            var anim = cmc.GetComponent<CharacterAnimationControl_MagicBlend>();
                            if (anim != null) anim.OnAttack();
                            var model = cmc.characterModel;
                            if (model) MeleeFx.SpawnSlashFx(model);
                        }
                    }

                    break;
                }

            case Op.AI_HEALTH_SYNC:
                {
                    var id = reader.GetInt();

                    float max = 0f, cur = 0f;
                    if (reader.AvailableBytes >= 8)
                    {
                        max = reader.GetFloat();
                        cur = reader.GetFloat();
                    }
                    else
                    {
                        cur = reader.GetFloat();
                    }

                    COOPManager.AIHealth.Client_ApplyAiHealth(id, max, cur);
                    break;
                }

            case Op.AI_HEALTH_REPORT:
                {
                    if (IsServer)
                        COOPManager.AIHealth.HandleAiHealthReport(peer, reader);
                    break;
                }



            // --- 客户端：读取 aiId，并把它传下去 ---
            case Op.DEAD_LOOT_SPAWN:
                {
                    var scene = reader.GetInt();
                    var aiId = reader.GetInt();
                    var lootUid = reader.GetInt();
                    var pos = reader.GetV3cm();
                    var rot = reader.GetQuaternion();
                    if (SceneManager.GetActiveScene().buildIndex != scene) break;
                    Debug.Log($"[LOOT][RECV] DEAD_LOOT_SPAWN scene={scene} aiId={aiId} lootUid={lootUid} pos={pos.x:F2},{pos.y:F2},{pos.z:F2}");
                    DeadLootBox.Instance.SpawnDeadLootboxAt(aiId, lootUid, pos, rot);
                    break;
                }


            case Op.AI_NAME_ICON:
                {
                    if (IsServer) break;

                    var aiId = reader.GetInt();
                    var iconType = reader.GetInt();
                    var showName = reader.GetBool();
                    string displayName = null;
                    var hasName = reader.GetBool();
                    if (hasName) displayName = reader.GetString();

                    if (AITool.aiById.TryGetValue(aiId, out var cmc) && cmc)
                        AIName.RefreshNameIconWithRetries(cmc, iconType, showName, displayName).Forget();
                    else
                    {
                        // 聚合空引用日志：避免每次都刷屏
                        AggregatedAiIconNullLog.Record(aiId);
                        // 记录待应用请求（覆盖旧的，保留最新主机裁决）
                        _pendingIconRequests[aiId] = (iconType, showName, displayName);
                    }
                    // 若当前还没绑定上 cmc，就先忽略；每 10s 会兜底播一遍
                    break;
                }

            case Op.PLAYER_DEAD_TREE:
                {
                    if (!IsServer) break;
                    var pos = reader.GetV3cm();
                    var rot = reader.GetQuaternion();

                    var snap = ItemTool.ReadItemSnapshot(reader);
                    var tmpRoot = ItemTool.BuildItemFromSnapshot(snap);
                    if (!tmpRoot)
                    {
                        Debug.LogWarning("[LOOT] PLAYER_DEAD_TREE BuildItemFromSnapshot failed.");
                        break;
                    }

                    var deadPfb = LootManager.Instance.ResolveDeadLootPrefabOnServer();
                    var box = InteractableLootbox.CreateFromItem(tmpRoot, pos + Vector3.up * 0.10f, rot, true, deadPfb);
                    if (box) DeadLootBox.Instance.Server_OnDeadLootboxSpawned(box, null); // 用新版重载：会发 lootUid + aiId + 随后 LOOT_STATE

                    if (RemoteCharacters.TryGetValue(peer, out var proxy) && proxy)
                    {
                        Destroy(proxy);
                        RemoteCharacters.Remove(peer);
                    }

                    // B) 广播给所有客户端：这个玩家的远程代理需要销毁
                    if (PlayerStatuses.TryGetValue(peer, out var st) && !string.IsNullOrEmpty(st.EndPoint))
                    {
                        var w2 = Writer;
                        w2.Reset();
                        w2.Put((byte)Op.REMOTE_DESPAWN);
                        w2.Put(st.EndPoint); // 客户端用 EndPoint 当 key
                        NetManager.SendToAll(w2, DeliveryMethod.ReliableOrdered);
                    }


                    if (tmpRoot && tmpRoot.gameObject) Destroy(tmpRoot.gameObject);
                    break;
                }

            case Op.LOOT_REQ_SPLIT:
                {
                    if (!IsServer) break;
                    COOPManager.LootNet.Server_HandleLootSplitRequest(peer, reader);
                    break;
                }

            case Op.REMOTE_DESPAWN:
                {
                    if (IsServer) break; // 只客户端处理
                    var id = reader.GetString();
                    if (ClientRemoteCharacters.TryGetValue(id, out var go) && go)
                        Destroy(go);
                    ClientRemoteCharacters.Remove(id);
                    break;
                }

            case Op.AI_SEED_PATCH:
                if (!IsServer)
                {
                    var t0 = Time.realtimeSinceStartup;
                    COOPManager.AIHandle.HandleAiSeedPatch(reader);
                    var dt = (Time.realtimeSinceStartup - t0) * 1000f;
                    if (!PerformanceMetrics.IsStable || LogAiLoadoutDebug)
                        Debug.Log($"[PERF][AI-SEED][PATCH] dt={dt:F2}ms");
                }
                break;

            case Op.AI_SEED_BATCH:
                // 与单条增量语义一致，只是批量承载，客户端统一处理
                if (!IsServer)
                {
                    var t0 = Time.realtimeSinceStartup;
                    COOPManager.AIHandle.HandleAiSeedBatch(reader);
                    var dt = (Time.realtimeSinceStartup - t0) * 1000f;
                    if (!PerformanceMetrics.IsStable || LogAiLoadoutDebug)
                        Debug.Log($"[PERF][AI-SEED][BATCH] dt={dt:F2}ms");
                }
                break;

            case Op.AI_SPAWN_MANIFEST:
                // 仅客户端处理：主机不会收到自己的清单
                if (!IsServer)
                {
                    var t0 = Time.realtimeSinceStartup;
                    COOPManager.AIHandle.HandleAiSpawnManifest(reader);
                    var dt = (Time.realtimeSinceStartup - t0) * 1000f;
                    Debug.Log($"[PERF][AI-MANIFEST][FULL] dt={dt:F2}ms");
                }
                break;

            case Op.AI_SPAWN_MANIFEST_DELTA:
                if (!IsServer)
                {
                    var t0 = Time.realtimeSinceStartup;
                    COOPManager.AIHandle.HandleAiSpawnManifestDelta(reader);
                    var dt = (Time.realtimeSinceStartup - t0) * 1000f;
                    if (!PerformanceMetrics.IsStable || LogAiLoadoutDebug)
                        Debug.Log($"[PERF][AI-MANIFEST][DELTA] dt={dt:F2}ms");
                }
                break;

            case Op.DOOR_REQ_SET:
                {
                    if (IsServer) COOPManager.Door.Server_HandleDoorSetRequest(peer, reader);
                    break;
                }
            case Op.DOOR_STATE:
                {
                    if (!IsServer)
                    {
                        var k = reader.GetInt();
                        var cl = reader.GetBool();
                        COOPManager.Door.Client_ApplyDoorState(k, cl);
                    }

                    break;
                }
            case Op.DOOR_BASELINE:
                {
                    if (!IsServer)
                    {
                        COOPManager.Door.Client_ApplyDoorBaseline(reader);
                        DoorStateCache.MarkBaselineReceived();
                    }
                    break;
                }

            case Op.LOOT_REQ_SLOT_UNPLUG:
                {
                    if (IsServer) COOPManager.LootNet.Server_HandleLootSlotUnplugRequest(peer, reader);
                    break;
                }
            case Op.LOOT_REQ_SLOT_PLUG:
                {
                    if (IsServer) COOPManager.LootNet.Server_HandleLootSlotPlugRequest(peer, reader);
                    break;
                }


            case Op.SCENE_GATE_READY:
                {
                    if (IsServer)
                    {
                        var pid = reader.GetString();
                        var sid = reader.GetString();

                        Debug.Log($"[GATE] Received READY from peer={peer?.EndPoint} pid={pid} sid={sid} time={Time.realtimeSinceStartup}");

                        // 若主机还没确定 gate 的 sid，就用第一次 READY 的 sid
                        if (string.IsNullOrEmpty(SceneNet.Instance._srvGateSid))
                        {
                            SceneNet.Instance._srvGateSid = sid;
                            Debug.Log($"[GATE] Server _srvGateSid set to {sid} (from first READY)");
                        }

                        if (sid == SceneNet.Instance._srvGateSid)
                        {
                            SceneNet.Instance._srvGateReadyPids.Add(pid);
                            Debug.Log($"[GATE] Added pid to ready set: {pid}");
                            // 如果门已经打开（主机已完成初次放行），则对迟到的 READY 立即单独放行
                            try
                            {
                                if (SceneNet.Instance.IsSrvSceneGateOpen())
                                {
                                    SceneNet.Instance.Server_SendGateRelease(peer, SceneNet.Instance._srvGateSid);
                                    Debug.Log($"[GATE] Immediately sent RELEASE to late-ready peer={peer?.EndPoint} pid={pid}");
                                }
                            }
                            catch (System.Exception ex)
                            {
                                Debug.LogWarning($"[GATE] Failed to immediately send RELEASE to late-ready peer: {ex}");
                            }
                        }
                    }

                    break;
                }

            case Op.SCENE_GATE_RELEASE:
                {
                    if (!IsServer)
                    {
                        var sid = reader.GetString();
                        Debug.Log($"[GATE] Received RELEASE from server sid={sid} time={Time.realtimeSinceStartup} cliSidBefore={SceneNet.Instance._cliGateSid}");
                        // 诊断：记录收到 release 的时间，便于后续测量 release -> 本地加载 的延迟
                        try
                        {
                            SceneNet.Instance._cliReleaseTime = Time.realtimeSinceStartup;
                            Debug.Log($"[GATE] Recorded client release time={SceneNet.Instance._cliReleaseTime}");
                        }
                        catch (System.Exception ex)
                        {
                            Debug.LogWarning($"[GATE] Failed to record client release time: {ex}");
                        }
                        // 允许首次对齐或服务端/客户端估算不一致的情况
                        if (string.IsNullOrEmpty(SceneNet.Instance._cliGateSid) || sid == SceneNet.Instance._cliGateSid)
                        {
                            SceneNet.Instance._cliGateSid = sid;
                            SceneNet.Instance._cliSceneGateReleased = true;
                            HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce();
                            Debug.Log($"[GATE] Client gate released for sid={sid}");
                        }
                        else
                        {
                            Debug.LogWarning($"[GATE] release sid mismatch: srv={sid}, cli={SceneNet.Instance._cliGateSid} — accepting");
                            SceneNet.Instance._cliGateSid = sid; // 对齐后仍放行
                            SceneNet.Instance._cliSceneGateReleased = true;
                            HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce();
                            Debug.Log($"[GATE] Client gate released after mismatch for sid={sid}");
                        }
                    }

                    break;
                }


            case Op.PLAYER_HURT_EVENT:
                if (!IsServer) HealthM.Instance.Client_ApplySelfHurtFromServer(reader);
                break;
        }

        reader.Recycle();
    }

    private void OnSceneLoaded_IndexDestructibles(Scene s, LoadSceneMode m)
    {
    if (!NetworkStarted) return;
        COOPManager.destructible.BuildDestructibleIndex();

        HealthTool._cliHookedSelf = false;

        if (!IsServer)
        {
            HealthTool._cliInitHpReported = false; // 允许再次上报
            HealthM.Instance.Client_ReportSelfHealth_IfReadyOnce(); // 你已有的方法（只上报一次）
        }

        try
        {
            if (!NetworkStarted || LocalPlayerStatus == null) return;

            var ok = LocalPlayerManager.Instance.ComputeIsInGame(out var sid);
            LocalPlayerStatus.SceneId = sid;
            LocalPlayerStatus.IsInGame = ok;

            if (!IsServer) Send_ClientStatus.Instance.SendClientStatusUpdate();
            else SendLocalPlayerStatus.Instance.SendPlayerStatusUpdate();
        }
        catch
        {
        }
    }

    private void OnLevelInitialized_IndexDestructibles()
    {
    if (!NetworkStarted) return;
        COOPManager.destructible.BuildDestructibleIndex();
    }

    public struct Pending
    {
        public Inventory inv;
        public int srcPos;
        public int count;
    }
}