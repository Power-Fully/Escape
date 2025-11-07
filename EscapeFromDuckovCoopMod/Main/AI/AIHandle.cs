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

using System;
using EscapeFromDuckovCoopMod.Performance; // 处理 SpawnManifest 后分阶段调度
using System.Reflection;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace EscapeFromDuckovCoopMod;

public class AIHandle
{
    private const byte AI_LOADOUT_VER = 6; // v6: flags + VarInt counts + optional model code
    private static readonly Dictionary<string, byte> _modelCodeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        {"scavmale",1}, {"scavfemale",2}, {"boss_killa",3}, {"boss_tagilla",4}, {"usec",5}, {"bear",6}, {"raider",7}, {"rogue",8}, {"cultist",9}, {"pmc",10}
    };
    private static readonly Dictionary<byte,string> _modelCodeRev = _modelCodeMap.ToDictionary(kv=>kv.Value, kv=>kv.Key);

    // 客户端：首次收到 AI Root 种子快照事件（用于后续稳定后触发一次“模拟手动重连”）
    public static event Action<int,int> OnInitialAiSeedsReceived; // (root映射条数, sceneSeed)
    private static bool _initialSeedsEventFired;


    // --- 反编译类的私有序列化字段直达句柄---
    private static readonly AccessTools.FieldRef<CharacterRandomPreset, bool>
        FR_UsePlayerPreset = AccessTools.FieldRefAccess<CharacterRandomPreset, bool>("usePlayerPreset");

    private static readonly AccessTools.FieldRef<CharacterRandomPreset, CustomFacePreset>
        FR_FacePreset = AccessTools.FieldRefAccess<CharacterRandomPreset, CustomFacePreset>("facePreset");

    private static readonly AccessTools.FieldRef<CharacterRandomPreset, CharacterModel>
        FR_CharacterModel = AccessTools.FieldRefAccess<CharacterRandomPreset, CharacterModel>("characterModel");

    // 反射字段（Health 反编译字段）研究了20年研究出来的
    private static readonly FieldInfo FI_defaultMax =
        typeof(Health).GetField("defaultMaxHealth", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo FI_lastMax =
        typeof(Health).GetField("lastMaxHealth", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo FI__current =
        typeof(Health).GetField("_currentHealth", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo FI_characterCached =
        typeof(Health).GetField("characterCached", BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo FI_hasCharacter =
        typeof(Health).GetField("hasCharacter", BindingFlags.NonPublic | BindingFlags.Instance);

    public readonly Dictionary<Health, float> _cliAiMaxOverride = new();

    // aiId -> 待应用的负载（若实体还未就绪）
    public readonly Dictionary<int, float> _cliPendingAiHealth = new();

    // 客户端：AI 血量 pending（cur 已有，这里补 max）
    public readonly Dictionary<int, float> _cliPendingAiMax = new();

    // 待绑定时的暂存（客户端）
    private readonly Dictionary<int, AiAnimState> _pendingAiAnims = new();
    public readonly Dictionary<int, int> aiRootSeeds = new(); // rootId -> seed

    public readonly Dictionary<int, (
        List<(int slot, int tid)> equips,
        List<(int slot, int tid)> weapons,
        string faceJson,
        string modelName,
        int iconType,
        bool showName,
        string displayName
        )> pendingAiLoadouts = new();

    public bool freezeAI = true; // 先冻结用来验证一致性
    public int sceneSeed;
    private NetService Service => NetService.Instance;

    private bool IsServer => Service != null && Service.IsServer;
    private NetManager NetManager => Service?.netManager;
    private NetDataWriter Writer => Service?.writer;
    private NetPeer ConnectedPeer => Service?.connectedPeer;
    private PlayerStatus LocalPlayerStatus => Service?.localPlayerStatus;
    private bool NetworkStarted => Service != null && Service.networkStarted;
    private Dictionary<NetPeer, GameObject> RemoteCharacters => Service?.remoteCharacters;
    private Dictionary<NetPeer, PlayerStatus> PlayerStatuses => Service?.playerStatuses;
    private Dictionary<string, GameObject> ClientRemoteCharacters => Service?.clientRemoteCharacters;

    // ==== 日志控制：AI 变换广播 ====
    // 默认关闭详细广播日志，避免每帧刷屏；若需要调试可在运行时置 true
    public static bool LogTransformBroadcast = false;
    // 采样间隔（帧），仅当 LogTransformBroadcast=true 时生效；例如 120≈2秒（60fps）
    public static int TransformBroadcastLogInterval = 120;
    private static int _nextTransformLogFrame = 0;

    // ---- 阶段计时结构 (任务6) ----
    private struct StageTimes
    {
        public float tRegister;       // RegisterAi 调用时刻
        public float tTagAttached;    // 注册中 Tag 附着完成
        public float tCmcReady;       // 模型就绪 (characterModel 非空)
        public float tHealthBarReady; // HealthBar 获取成功并刷新图标
        public float tFirstAction;    // 第一实际操作开始 (模型切换/第一件装备/第一把武器)
        public float tModelApplied;   // 模型实例化并 SetCharacterModel 完成
    }
    private static readonly Dictionary<int, StageTimes> _stageTimes = new();

    // ===== 加载耗时统计 (任务8) + 零装备原因标注 (任务12) =====
    private enum ZeroEquipReason
    {
        Unknown,
        EmptySnapshot,    // 主机快照里本身就是空（传入 equips/weapons 都为空）
        DelayedBatch,     // 后续又收到该 AI 的非空增量 -> 说明之前是分批推送
        ResourcePending   // 推测资源未就绪（模型未换且 iconType=0 且 showName=false 且阶段等待较长）
    }

    private static readonly Dictionary<int, ZeroEquipReason> _zeroEquipReasons = new();
    private static readonly Dictionary<int, float> _loadoutTimeByAiId = new(); // seconds
    private static readonly List<float> _loadoutDurations = new(256); // seconds
    private static float _lastLoadoutStatsEmit;      // 30s 间隔快照
    private static float _lastLoadoutStatsEmitFull;  // 60s 间隔完整

    private static ZeroEquipReason DetermineZeroEquipReason(int aiId, string modelName, int iconType, bool showName, int equipsCountInput, int weaponsCountInput, StageTimes st, float waitPhaseMs)
    {
        // 若之前已标注，直接返回（除 Unknown 可升级）
        if (_zeroEquipReasons.TryGetValue(aiId, out var prev) && prev != ZeroEquipReason.Unknown)
            return prev;

        // 1) 空快照：输入列表本身为空
        bool emptySnapshot = equipsCountInput == 0 && weaponsCountInput == 0;
        if (emptySnapshot)
        {
            // 若等待时间很短 (<= 500ms) 暂时标记 EmptySnapshot，后续可能升级为 DelayedBatch
            return ZeroEquipReason.EmptySnapshot;
        }

        // 2) 资源未就绪推测: 等待阶段 > 2s 且 iconType==0 且 不显示名字 且 模型未改变
        if (waitPhaseMs > 2000f && iconType == 0 && !showName && st.tModelApplied < 0f)
        {
            return ZeroEquipReason.ResourcePending;
        }

        return ZeroEquipReason.Unknown;
    }

    private static void UpgradeZeroEquipReasonIfLaterNonZero(int aiId, int newEquipCount, int newWeaponCount)
    {
        if (newEquipCount > 0 || newWeaponCount > 0)
        {
            if (_zeroEquipReasons.TryGetValue(aiId, out var prev) && prev == ZeroEquipReason.EmptySnapshot)
            {
                _zeroEquipReasons[aiId] = ZeroEquipReason.DelayedBatch;
                Debug.Log($"[PERF][AI-LOADOUT][ZERO-UPGRADE] aiId={aiId} EmptySnapshot -> DelayedBatch");
            }
        }
    }

    private static void MaybeEmitPeriodicLoadoutStats()
    {
        if (_loadoutDurations.Count == 0) return;
        var now = Time.realtimeSinceStartup;
        if (now - _lastLoadoutStatsEmit >= 30f)
        {
            EmitLoadoutStats(false);
            _lastLoadoutStatsEmit = now;
        }
        if (now - _lastLoadoutStatsEmitFull >= 60f)
        {
            EmitLoadoutStats(true);
            _lastLoadoutStatsEmitFull = now;
        }
    }

    private static void EmitLoadoutStats(bool full)
    {
        // 复制 & 排序用于中位数和分位
        var arr = _loadoutDurations.ToArray();
        Array.Sort(arr);
        int n = arr.Length;
        float sum = 0f; for (int i = 0; i < n; i++) sum += arr[i];
        float mean = n > 0 ? sum / n : 0f;
        float median = n > 0 ? (n % 2 == 1 ? arr[n/2] : (arr[n/2 - 1] + arr[n/2]) * 0.5f) : 0f;
        int p95Index = (int)Math.Floor((n - 1) * 0.95f);
        float p95 = n > 0 ? arr[p95Index] : 0f;

        int b_le5 = 0, b_5_10 = 0, b_10_15 = 0, b_15_20 = 0, b_20_30 = 0, b_gt30 = 0;
        foreach (var s in arr)
        {
            if (s <= 5f) b_le5++;
            else if (s <= 10f) b_5_10++;
            else if (s <= 15f) b_10_15++;
            else if (s <= 20f) b_15_20++;
            else if (s <= 30f) b_20_30++;
            else b_gt30++;
        }

        int zeroEmpty = 0, zeroDelayed = 0, zeroPending = 0;
        foreach (var kv in _zeroEquipReasons)
        {
            switch (kv.Value)
            {
                case ZeroEquipReason.EmptySnapshot: zeroEmpty++; break;
                case ZeroEquipReason.DelayedBatch: zeroDelayed++; break;
                case ZeroEquipReason.ResourcePending: zeroPending++; break;
            }
        }

        Debug.Log($"[PERF][AI-LOADOUT][DIST] n={n} mean={mean:F2}s median={median:F2}s p95={p95:F2}s <=5s={b_le5} 5-10s={b_5_10} 10-15s={b_10_15} 15-20s={b_15_20} 20-30s={b_20_30} >30s={b_gt30} zeroEmpty={zeroEmpty} zeroDelayed={zeroDelayed} zeroPending={zeroPending} full={full}");

        if (full)
        {
            // 输出前5最慢样本（若数量>=5）
            if (n >= 5)
            {
                // 构建 (aiId,time) 列表
                var slow = _loadoutTimeByAiId.OrderByDescending(x => x.Value).Take(5)
                    .Select(x => $"{x.Key}:{x.Value:F2}s").ToArray();
                Debug.Log("[PERF][AI-LOADOUT][DIST-TOP5] " + string.Join(",", slow));
            }
        }
    }


    public void Server_SendAiSeeds(NetPeer target = null)
    {
        if (!IsServer) return;

        aiRootSeeds.Clear();
        // 场景种子：时间戳 XOR Unity 随机
        sceneSeed = Environment.TickCount ^ Random.Range(int.MinValue, int.MaxValue);

        var roots = Object.FindObjectsOfType<CharacterSpawnerRoot>(true);

        // 先算出待发送的 (id,seed) 对；对每个 root 同时加入 “主ID(可能用guid)” 和 “兼容ID(强制忽略guid)”
        var pairs = new List<(int id, int seed)>(roots.Length * 2);
        foreach (var r in roots)
        {
            var idA = AITool.StableRootId(r); // 现有策略：SpawnerGuid!=0 就用 guid，否则哈希
            var idB = AITool.StableRootId_Alt(r); // 兼容策略：强制忽略 guid

            var seed = AITool.DeriveSeed(sceneSeed, idA);
            aiRootSeeds[idA] = seed; // 主机本地记录（可用于调试）

            pairs.Add((idA, seed));
            if (idB != idA) pairs.Add((idB, seed)); // 双映射，客户端无论算到哪条 id 都能命中
        }

    var w = Writer;
        if (w == null) return;
        w.Reset();
        w.Put((byte)Op.AI_SEED_SNAPSHOT);
        w.Put(sceneSeed);
        w.Put(pairs.Count); // 注意：这里是 “(id,seed) 对”的总数

        foreach (var pr in pairs)
        {
            w.Put(pr.id);
            w.Put(pr.seed);
        }

        if (target == null) CoopTool.BroadcastReliable(w);
        else target.Send(w, DeliveryMethod.ReliableOrdered);

        Debug.Log($"[AI-SEED] 已发送 {pairs.Count} 条 Root 映射（原 Root 数={roots.Length}）目标={(target == null ? "ALL" : target.EndPoint.ToString())}");
    }


    public void HandleAiSeedSnapshot(NetPacketReader r)
    {
        sceneSeed = r.GetInt();
        aiRootSeeds.Clear();
        var n = r.GetInt();
        for (var i = 0; i < n; i++)
        {
            var id = r.GetInt();
            var seed = r.GetInt();
            aiRootSeeds[id] = seed;
        }

        Debug.Log($"[AI-SEED] 收到 {n} 个 Root 的种子 (sceneSeed={sceneSeed})");

        // 仅首次快照触发事件（客户端使用；主机不需要）
        if (!_initialSeedsEventFired && !Service.IsServer)
        {
            _initialSeedsEventFired = true;
            try
            {
                OnInitialAiSeedsReceived?.Invoke(n, sceneSeed);
                Debug.Log($"[AI-SEED] 触发首次种子事件 (count={n})");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AI-SEED] OnInitialAiSeedsReceived 异常: {ex.Message}");
            }
        }
    }


    public void RegisterAi(int aiId, CharacterMainControl cmc)
    {
        if (!AITool.IsRealAI(cmc)) return;
        AITool.aiById[aiId] = cmc;
        if (IsServer)
        {
            Debug.Log($"[AI-REG] server registered aiId={aiId} name={cmc.name} total={AITool.aiById.Count}");
        }

        // 阶段: 注册开始
        var stInit = new StageTimes
        {
            tRegister = Time.realtimeSinceStartup,
            tTagAttached = -1f,
            tCmcReady = -1f,
            tHealthBarReady = -1f,
            tFirstAction = -1f,
            tModelApplied = -1f
        };
        _stageTimes[aiId] = stInit;

        float pendCur = -1f, pendMax = -1f;
        if (_cliPendingAiHealth.TryGetValue(aiId, out var pc))
        {
            pendCur = pc;
            _cliPendingAiHealth.Remove(aiId);
        }

        if (_cliPendingAiMax.TryGetValue(aiId, out var pm))
        {
            pendMax = pm;
            _cliPendingAiMax.Remove(aiId);
        }

        var h = cmc.Health;
        if (h)
        {
            if (pendMax > 0f)
            {
                _cliAiMaxOverride[h] = pendMax;
                try
                {
                    FI_defaultMax?.SetValue(h, Mathf.RoundToInt(pendMax));
                }
                catch
                {
                }

                try
                {
                    FI_lastMax?.SetValue(h, -12345f);
                }
                catch
                {
                }

                try
                {
                    h.OnMaxHealthChange?.Invoke(h);
                }
                catch
                {
                }
            }

            if (pendCur >= 0f || pendMax > 0f)
            {
                var applyMax = pendMax > 0f ? pendMax : h.MaxHealth;
                HealthM.Instance.ForceSetHealth(h, applyMax, Mathf.Max(0f, pendCur >= 0f ? pendCur : h.CurrentHealth));
            }
        }

        if (IsServer && cmc)
            Server_BroadcastAiLoadout(aiId, cmc);

        if (!IsServer && cmc)
        {
            var follower = cmc.GetComponent<NetAiFollower>();
            if (!follower) follower = cmc.gameObject.AddComponent<NetAiFollower>();

            // 客户端兴趣圈可见性
            if (!cmc.GetComponent<NetAiVisibilityGuard>())
                cmc.gameObject.AddComponent<NetAiVisibilityGuard>();

            try
            {
                var tag = cmc.GetComponent<NetAiTag>();
                if (tag == null) tag = cmc.gameObject.AddComponent<NetAiTag>();
                if (tag.aiId != aiId) tag.aiId = aiId;
                var stLocal = _stageTimes[aiId];
                if (stLocal.tTagAttached < 0f) { stLocal.tTagAttached = Time.realtimeSinceStartup; _stageTimes[aiId] = stLocal; }
            }
            catch
            {
            }

            if (!cmc.GetComponent<RemoteReplicaTag>()) cmc.gameObject.AddComponent<RemoteReplicaTag>();

            if (_pendingAiAnims.TryGetValue(aiId, out var st))
            {
                if (!follower) follower = cmc.gameObject.AddComponent<NetAiFollower>();
                follower.SetAnim(st.speed, st.dirX, st.dirY, st.hand, st.gunReady, st.dashing);
                _pendingAiAnims.Remove(aiId);
            }
        }

        // 消化 pending（装备/武器/脸/模型名/图标/是否显示名）
        if (pendingAiLoadouts.TryGetValue(aiId, out var data))
        {
            pendingAiLoadouts.Remove(aiId);
            Client_ApplyAiLoadout(aiId, data.equips, data.weapons, data.faceJson, data.modelName, data.iconType, data.showName, data.displayName).Forget();
        }

        // 补发待处理的 AI 图标/名字请求（客户端聚合阶段缓存）
        if (!IsServer && ModBehaviourF._pendingIconRequests.TryGetValue(aiId, out var req))
        {
            ModBehaviourF._pendingIconRequests.Remove(aiId);
            try
            {
                AIName.RefreshNameIconWithRetries(cmc, req.iconType, req.showName, req.displayName).Forget();
                Debug.Log($"[AI_icon_Name][DEFER-APPLY] aiId={aiId} icon={req.iconType} showName={req.showName} name='{req.displayName ?? ""}'");
            }
            catch { }
        }
    }


    public void Server_BroadcastAiLoadout(int aiId, CharacterMainControl cmc)
    {
        if (!IsServer || cmc == null) return;

        // ---- 装备（5 槽）----
        var eqList = AITool.GetLocalAIEquipment(cmc); // armor/helmat/faceMask/backpack/headset
        var listW = new List<(int slot, int tid)>();
        var gun = cmc.GetGun();
        var melee = cmc.GetMeleeWeapon();
        if (gun != null) listW.Add(((int)gun.handheldSocket, gun.Item ? gun.Item.TypeID : 0));
        if (melee != null) listW.Add(((int)melee.handheldSocket, melee.Item ? melee.Item.TypeID : 0));

        // 先获取模型名、图标、showName、displayName 再计算 flags
        var modelName = AIName.NormalizePrefabName(cmc.characterModel ? cmc.characterModel.name : null);
        var iconType = 0;
        var showName = false;
        try
        {
            var pr = cmc.characterPreset;
            if (pr)
            {
                var e = (CharacterIconTypes)iconType;
                if (e == CharacterIconTypes.none && pr.GetCharacterIcon() != null)
                    iconType = (int)AIName.FR_IconType(pr);
                e = (CharacterIconTypes)iconType;
                if (!showName && (e == CharacterIconTypes.boss || e == CharacterIconTypes.elete))
                    showName = true;
            }
        }
        catch { }

        string displayName = null;
        try { var preset = cmc.characterPreset; if (preset) displayName = preset.Name; } catch { }

        // face JSON（暂不发送，后续可启用）
        string faceJson = null;
        bool hasFaceJson = false;

        byte flags = 0; // bit0 equips, bit1 weapons, bit2 face, bit3 model, bit4 displayName, bit5 showName, bit6 modelCode
        if (eqList.Count > 0) flags |= 1 << 0;
        if (listW.Count > 0) flags |= 1 << 1;
        if (hasFaceJson) flags |= 1 << 2;
        byte modelCode = 0;
        if (!string.IsNullOrEmpty(modelName))
        {
            if (_modelCodeMap.TryGetValue(modelName, out modelCode))
            {
                flags |= (byte)(1 << 3);
                flags |= (byte)(1 << 6);
            }
            else
            {
                flags |= (byte)(1 << 3);
            }
        }
        if (showName) flags |= (byte)(1 << 5);
        if (!string.IsNullOrEmpty(displayName)) flags |= (byte)(1 << 4);

        // 开始写入
        Writer.Reset();
        Writer.Put((byte)Op.AI_LOADOUT_SNAPSHOT);
        Writer.Put(AI_LOADOUT_VER);
        NetEncoding.WriteVarInt(Writer, aiId);
        NetEncoding.WriteVarInt(Writer, flags);

    if ((flags & (1<<0)) != 0)
    {
        NetEncoding.WriteVarInt(Writer, eqList.Count);
        foreach (var eq in eqList)
        {
            Writer.Put((byte)Mathf.Clamp(eq.SlotHash,0,255)); // slot as byte

            // 线上的老协议依然是 int tid，这里从 string ItemId 安全转换
            var tid = 0;
            if (!string.IsNullOrEmpty(eq.ItemId))
                int.TryParse(eq.ItemId, out tid);
            NetEncoding.WriteVarInt(Writer, tid);
        }
    }

        if ((flags & (1<<1)) != 0)
        {
            NetEncoding.WriteVarInt(Writer, listW.Count);
            foreach (var p in listW)
            {
                Writer.Put((byte)Mathf.Clamp(p.slot,0,255));
                NetEncoding.WriteVarInt(Writer, p.tid);
            }
        }

        // ---- 脸 JSON（主机权威）(v6 默认关闭传输) ----
        // faceJson 已在上方声明（压缩逻辑预留）
        //try
        //{
        //    var preset = cmc.characterPreset;
        //    if (preset)
        //    {
        //        if (FR_UsePlayerPreset(preset))
        //        {
        //            var data = LevelManager.Instance.CustomFaceManager.LoadMainCharacterSetting();
        //            faceJson = JsonUtility.ToJson(data);
        //        }
        //        else
        //        {
        //            var fp = FR_FacePreset(preset);
        //            if (fp != null) faceJson = JsonUtility.ToJson(fp.settings);
        //        }
        //    }
        //}
        //catch { }
        if ((flags & (1<<2)) != 0)
        {
            Writer.Put(faceJson); // 未来可改 VarInt 长度或字典引用
        }


        // ---- 模型名 + 图标类型 + showName(主机裁决) ----
        // 模型名或 code
        if ((flags & (1<<3)) != 0)
        {
            if ((flags & (1<<6)) != 0)
                Writer.Put(modelCode);
            else
                Writer.Put(modelName);
        }
        NetEncoding.WriteVarInt(Writer, iconType);
        if ((flags & (1<<4)) != 0)
            Writer.Put(displayName);

        Debug.Log($"[AI-SEND] ver={AI_LOADOUT_VER} aiId={aiId} flags={Convert.ToString(flags,2)} model='{modelName}' icon={iconType} showName={showName}");

        CoopTool.BroadcastReliable(Writer);

        if (iconType == (int)CharacterIconTypes.none)
            AIRequest.Instance.Server_TryRebroadcastIconLater(aiId, cmc);
    }

    public UniTask Client_ApplyAiLoadout(
        int aiId,
        List<(int slot, int tid)> equips,
        List<(int slot, int tid)> weapons,
        string faceJson,
        string modelName,
        int iconType,
        bool showName)
    {
        return Client_ApplyAiLoadout(
            aiId, equips, weapons, faceJson, modelName, iconType, showName, null);
    }

    public async UniTask Client_ApplyAiLoadout(
        int aiId,
        List<(int slot, int tid)> equips,
        List<(int slot, int tid)> weapons,
        string faceJson,
        string modelName,
        int iconType,
        bool showName,
        string displayNameFromHost)
    {
        if (!AITool.aiById.TryGetValue(aiId, out var cmc) || !cmc) return;
        // === 性能计时初始化 ===
        var tTotalStart = Time.realtimeSinceStartup;
        float tFirstAction = -1f; // 用于拆分等待阶段
        float modelMs = 0f, equipMs = 0f, weaponMs = 0f;
        int equipCount = 0, weaponCount = 0;
        bool modelChanged = false;
        // 分阶段时间存储（任务6）
        StageTimes st;
        if (!_stageTimes.TryGetValue(aiId, out st))
        {
            st = new StageTimes { tRegister = -1f, tTagAttached = -1f, tCmcReady = -1f, tHealthBarReady = -1f, tFirstAction = -1f };
            _stageTimes[aiId] = st;
        }

        // 1) 必要时切换模型（保持你原来的逻辑）
        CharacterModel prefab = null;
        if (!string.IsNullOrEmpty(modelName))
            prefab = AIName.FindCharacterModelByName_Any(modelName);
        if (!prefab)
            try
            {
                var pr = cmc.characterPreset;
                if (pr) prefab = FR_CharacterModel(pr);
            }
            catch
            {
            }
        var tModelStart = Time.realtimeSinceStartup;
        try
        {
            var cur = cmc.characterModel;
            var curName = AIName.NormalizePrefabName(cur ? cur.name : null);
            var tgtName = AIName.NormalizePrefabName(prefab ? prefab.name : null);
            if (prefab && !string.Equals(curName, tgtName, StringComparison.OrdinalIgnoreCase))
            {
                var inst = Object.Instantiate(prefab);
                Debug.Log($"[AI-APPLY] aiId={aiId} SetCharacterModel -> '{tgtName}' (cur='{curName}')");
                cmc.SetCharacterModel(inst);
                modelChanged = true;
                if (tFirstAction < 0f) tFirstAction = Time.realtimeSinceStartup; // 第一真实操作开始时间
            }
        }
        catch { }
        modelMs = (Time.realtimeSinceStartup - tModelStart) * 1000f;

        // 等待模型就绪
        var model = cmc.characterModel;
        var guard = 0;
        while (!model && guard++ < 120)
        {
            await UniTask.Yield();
            model = cmc.characterModel;
        }

        if (!model) return;
        if (st.tCmcReady < 0f) { st.tCmcReady = Time.realtimeSinceStartup; _stageTimes[aiId] = st; }

        // 2) 名字 & 图标：以主机为主，客户端兜底 + 对特殊类型强制显示名字
        try
        {
            // 仅为了生态一致性，可选地把字段回写到 preset；但展示完全不用它
            var preset = cmc.characterPreset;
            if (preset)
            {
                try
                {
                    AIName.FR_IconType(preset) = (CharacterIconTypes)iconType;
                }
                catch
                {
                }

                try
                {
                    preset.showName = showName;
                }
                catch
                {
                }
            }

            // 1) 通过统一样式解析枚举 → Sprite（不从本地 preset 拿）
            var sprite = AIName.ResolveIconSprite(iconType);

            // UIStyle 可能尚未 ready；若是 null，延迟几帧重试兜底
            var tries = 0;
            while (sprite == null && tries++ < 5)
            {
                await UniTask.Yield();
                sprite = AIName.ResolveIconSprite(iconType);
            }

            // 2) 名字就是主机下发的文本；不做本地推导
            var displayName = showName ? displayNameFromHost : null;

            var nameIconResult = await AIName.RefreshNameIconWithRetries(cmc, iconType, showName, displayNameFromHost);
            if (nameIconResult && st.tHealthBarReady < 0f)
            {
                st.tHealthBarReady = Time.realtimeSinceStartup;
                _stageTimes[aiId] = st;
            }


            Debug.Log($"[AI-APPLY] aiId={aiId} icon={(CharacterIconTypes)iconType} showName={showName} name='{displayName ?? "(null)"}'");
            Debug.Log(
                $"[NOW AI] aiId={aiId} icon={Traverse.Create(cmc.characterPreset).Field<CharacterIconTypes>("characterIconType").Value} showName={showName} name='{Traverse.Create(cmc.characterPreset).Field<string>("nameKey").Value ?? "(null)"}'");
        }
        catch
        {
        }

        // 3) 服装（保持你原来的逻辑）
        foreach (var (slotHash, typeId) in equips)
        {
            if (typeId <= 0) continue;
            var tEquipOne = Time.realtimeSinceStartup;
            var item = await COOPManager.GetItemAsync(typeId);
            if (!item) continue;
            if (slotHash == CharacterEquipmentController.armorHash || slotHash == 100)
                COOPManager.ChangeArmorModel(model, item);
            else if (slotHash == CharacterEquipmentController.helmatHash || slotHash == 200)
                COOPManager.ChangeHelmatModel(model, item);
            else if (slotHash == CharacterEquipmentController.faceMaskHash || slotHash == 300)
                COOPManager.ChangeFaceMaskModel(model, item);
            else if (slotHash == CharacterEquipmentController.backpackHash || slotHash == 400)
                COOPManager.ChangeBackpackModel(model, item);
            else if (slotHash == CharacterEquipmentController.headsetHash || slotHash == 500)
                COOPManager.ChangeHeadsetModel(model, item);
            equipMs += (Time.realtimeSinceStartup - tEquipOne) * 1000f;
            equipCount++;
            if (tFirstAction < 0f) tFirstAction = Time.realtimeSinceStartup; // 若模型没换，第一件装备即为首操作
        }

        // 4)（如果你原来这里还有其它步骤，保持不动）

        // 5) 武器 —— ★ 修复“创建 pickup agent 失败，已有 agent”
        // 先清三处，再等一帧，让 Destroy 真正生效
        COOPManager.ChangeWeaponModel(model, null, HandheldSocketTypes.normalHandheld);
        COOPManager.ChangeWeaponModel(model, null, HandheldSocketTypes.meleeWeapon);
        COOPManager.ChangeWeaponModel(model, null, HandheldSocketTypes.leftHandSocket);
        await UniTask.NextFrame(); // 关键：等一帧等待销毁完成

        foreach (var (slotHash, typeId) in weapons)
        {
            if (typeId <= 0) continue;
            var tWeaponOne = Time.realtimeSinceStartup;
            var item = await COOPManager.GetItemAsync(typeId);
            if (!item) continue;

            // 解析插槽：未知值统一右手
            var socket = Enum.IsDefined(typeof(HandheldSocketTypes), slotHash)
                ? (HandheldSocketTypes)slotHash
                : HandheldSocketTypes.normalHandheld;

            // —— 在挂载前，确保 Item 自身没有残留 ActiveAgent —— 
            try
            {
                var ag = item.ActiveAgent;
                if (ag && ag.gameObject) Object.Destroy(ag.gameObject);
            }
            catch
            {
                /* ignore */
            }

            try
            {
                item.Detach();
            }
            catch
            {
                /* ignore */
            }

            // 保险：目标槽再清一次，并等到帧尾
            COOPManager.ChangeWeaponModel(model, null, socket);
            await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate);

            // 尝试挂载，若仍因“已有 agent”失败，则兜底重试一次
            try
            {
                COOPManager.ChangeWeaponModel(model, item, socket);
            }
            catch (Exception e)
            {
                var msg = e.Message ?? string.Empty;
                if (msg.Contains("已有agent") || msg.IndexOf("pickup agent", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // 再杀一次残留 + 再清 + 再等一帧，然后重试一次
                    try
                    {
                        var ag2 = item.ActiveAgent;
                        if (ag2 && ag2.gameObject) Object.Destroy(ag2.gameObject);
                    }
                    catch
                    {
                    }

                    try
                    {
                        item.Detach();
                    }
                    catch
                    {
                    }

                    COOPManager.ChangeWeaponModel(model, null, socket);
                    await UniTask.NextFrame();

                    COOPManager.ChangeWeaponModel(model, item, socket);
                }
                else
                {
                    throw; // 其它错误别吞
                }
            }
            weaponMs += (Time.realtimeSinceStartup - tWeaponOne) * 1000f;
            weaponCount++;
            if (tFirstAction < 0f) tFirstAction = Time.realtimeSinceStartup; // 若前面都没动作，第一把武器
        }

        AITool.EnsureMagicBlendBound(cmc);

        if (!string.IsNullOrEmpty(faceJson)) CustomFace.ApplyFaceJsonToModel(model, faceJson);

        var totalMs = (Time.realtimeSinceStartup - tTotalStart) * 1000f;
        if (tFirstAction < 0f) tFirstAction = Time.realtimeSinceStartup; // 没有任何主要操作（纯空数据）
        var waitPhaseMs = (tFirstAction - tTotalStart) * 1000f;
        var activePhaseMs = totalMs - waitPhaseMs;
        // 修复 active 负值（任务7）
        if (activePhaseMs < 0f)
        {
            Debug.LogWarning($"[PERF][AI-LOADOUT][CORR] aiId={aiId} activePhaseNeg rawActive={activePhaseMs:F2}ms wait={waitPhaseMs:F2}ms total={totalMs:F2}ms -> 强制归零");
            activePhaseMs = 0f;
        }
        // 若 changedModel 使用模型应用结束作为第一动作起点（任务7补充）
        if (modelChanged && st.tModelApplied > 0f && st.tFirstAction < 0f)
        {
            st.tFirstAction = st.tModelApplied;
            _stageTimes[aiId] = st;
        }
        if (st.tFirstAction < 0f) st.tFirstAction = tFirstAction;
        // 阶段详细输出（任务6）
        if (st.tRegister >= 0f)
        {
            float reg_tag = (st.tTagAttached >= 0f ? (st.tTagAttached - st.tRegister) * 1000f : -1f);
            float tag_cmc = (st.tTagAttached >= 0f && st.tCmcReady >= 0f ? (st.tCmcReady - st.tTagAttached) * 1000f : -1f);
            float cmc_hb = (st.tCmcReady >= 0f && st.tHealthBarReady >= 0f ? (st.tHealthBarReady - st.tCmcReady) * 1000f : -1f);
            float hb_first = (st.tHealthBarReady >= 0f && st.tFirstAction >= 0f ? (st.tFirstAction - st.tHealthBarReady) * 1000f : -1f);
            Debug.Log($"[PERF][AI-STAGES] aiId={aiId} reg->tag={(reg_tag>=0?reg_tag.ToString("F2"):"-")}ms tag->cmc={(tag_cmc>=0?tag_cmc.ToString("F2"):"-")}ms cmc->hb={(cmc_hb>=0?cmc_hb.ToString("F2"):"-")}ms hb->first={(hb_first>=0?hb_first.ToString("F2"):"-")}ms");
        }
        if (!Performance.PerformanceMetrics.IsStable || totalMs > 0f)
        {
            // 任务12：零装备原因判定（仅 eq=0 & weap=0）
            string zeroReasonStr = string.Empty;
            if (equipCount == 0 && weaponCount == 0 && !modelChanged)
            {
                var reason = DetermineZeroEquipReason(aiId, modelName, iconType, showName, equips.Count, weapons.Count, st, waitPhaseMs);
                _zeroEquipReasons[aiId] = reason; // 记录或覆盖
                if (reason != ZeroEquipReason.Unknown)
                {
                    zeroReasonStr = $" reason={reason}";
                }
            }
            else
            {
                // 若后续出现非零装备/武器，尝试升级之前的标注
                UpgradeZeroEquipReasonIfLaterNonZero(aiId, equipCount, weaponCount);
            }

            Debug.Log($"[PERF][AI-LOADOUT] aiId={aiId} wait={waitPhaseMs:F2}ms active={activePhaseMs:F2}ms model={modelMs:F2}ms equips={equipMs:F2}ms weapons={weaponMs:F2}ms total={totalMs:F2}ms eqCount={equipCount} weapCount={weaponCount} changedModel={modelChanged}{zeroReasonStr}{(totalMs>25f?" [SLOW]":"")}");
        }

        // 任务8：统计分布（以 totalMs 为准，转换为秒）
        var durationSec = totalMs / 1000f;
        _loadoutTimeByAiId[aiId] = durationSec;
        _loadoutDurations.Add(durationSec);
        MaybeEmitPeriodicLoadoutStats();
    }


    public void Server_BroadcastAiTransforms()
    {
        if (!IsServer || AITool.aiById.Count == 0) return;
        if (_lastTxState == null && AITool.aiById.Count > 0 && LogTransformBroadcast)
            Debug.Log($"[AI-TX] begin first broadcast cycle count={AITool.aiById.Count}");

        // 周期性统计输出检测（客户端 transform 广播时机较频繁，利用此处心跳补偿统计输出，主机侧也可）
        MaybeEmitPeriodicLoadoutStats();

        Vector3 center = CharacterMainControl.Main != null ? CharacterMainControl.Main.transform.position : Vector3.zero;

        var nearIds = ListPoolInt.Get();
        var midIds = ListPoolInt.Get();
        var farIds = ListPoolInt.Get();
        foreach (var kv in AITool.aiById)
        {
            var cmc = kv.Value;
            if (!cmc) continue;
            if (!AITool.IsRealAI(cmc)) continue;
            var d2 = (cmc.transform.position - center).sqrMagnitude;
            if (d2 < 50f*50f) nearIds.Add(kv.Key);
            else if (d2 < 120f*120f) midIds.Add(kv.Key);
            else farIds.Add(kv.Key);
        }

        int frame = Time.frameCount;
        const int BASE_NEAR_INTERVAL = 1;
        const int BASE_MID_INTERVAL  = 3;
        const int BASE_FAR_INTERVAL  = 10;
        const float POS_EPS_NEAR = 0.02f;
        const float POS_EPS_MID  = 0.05f;
        const float POS_EPS_FAR  = 0.10f;
        const float ROT_EPS_DEG  = 2.5f;

        if (_lastTxState == null) _lastTxState = new();

        bool ShouldSend(int id, CharacterMainControl c, int interval, float posEps)
        {
            if (interval <= 1) return true;
            var nowPos = c.transform.position;
            var fwd = c.characterModel.transform.rotation * Vector3.forward;
            if (!_lastTxState.TryGetValue(id, out var st))
            {
                _lastTxState[id] = new TxState { pos = nowPos, fwd = fwd, lastSentFrame = frame };
                return true;
            }
            bool due = (frame - st.lastSentFrame) >= interval;
            float posDelta = (nowPos - st.pos).magnitude;
            float rotDelta = Vector3.Angle(fwd, st.fwd);
            bool moved = posDelta >= posEps;
            bool rotated = rotDelta >= ROT_EPS_DEG;
            if (due || moved || rotated)
            {
                st.pos = nowPos; st.fwd = fwd; st.lastSentFrame = frame;
                _lastTxState[id] = st;
                return true;
            }
            return false;
        }

        var selected = ListPoolInt.Get();
        foreach (var id in nearIds)
            if (AITool.aiById.TryGetValue(id, out var c) && c && ShouldSend(id, c, BASE_NEAR_INTERVAL, POS_EPS_NEAR)) selected.Add(id);
        foreach (var id in midIds)
            if (AITool.aiById.TryGetValue(id, out var c) && c && ShouldSend(id, c, BASE_MID_INTERVAL, POS_EPS_MID)) selected.Add(id);
        foreach (var id in farIds)
            if (AITool.aiById.TryGetValue(id, out var c) && c && ShouldSend(id, c, BASE_FAR_INTERVAL, POS_EPS_FAR)) selected.Add(id);

        if (selected.Count == 0)
        {
            nearIds.Clear(); midIds.Clear(); farIds.Clear();
            ListPoolInt.Release(nearIds); ListPoolInt.Release(midIds); ListPoolInt.Release(farIds); ListPoolInt.Release(selected);
            return;
        }

        selected.Sort();
        Writer.Reset();
        Writer.Put((byte)Op.AI_TRANSFORM_SNAPSHOT);
        Writer.Put(-selected.Count);
        int lastId = 0;
        foreach (var id in selected)
        {
            if (!AITool.aiById.TryGetValue(id, out var cmc) || !cmc) continue;
            var t = cmc.transform;
            var deltaId = id - lastId;
            NetEncoding.WriteVarInt(Writer, deltaId);
            Writer.PutV3cm(t.position);
            var fwd = cmc.characterModel.transform.rotation * Vector3.forward;
            Writer.PutDir(fwd);
            lastId = id;
        }
        CoopTool.BroadcastReliable(Writer);
        if (LogTransformBroadcast)
        {
            // 仅在首包或到达采样帧输出；若本次选集比上一次多 50% 也强制输出（突发流量）
            bool due = Time.frameCount >= _nextTransformLogFrame || _nextTransformLogFrame == 0;
            int lastSel = _lastTxState != null ? _lastTxState.Count : 0; // 近似：上次跟踪数量 vs 本次选中数量
            bool surge = lastSel > 0 && selected.Count > lastSel * 1.5f;
            if (due || surge)
            {
                Debug.Log($"[AI-TX] sent transforms sel={selected.Count} near={nearIds.Count} mid={midIds.Count} far={farIds.Count} bytes={Writer.Length} due={due} surge={surge}");
                _nextTransformLogFrame = Time.frameCount + Math.Max(5, TransformBroadcastLogInterval);
            }
        }
        try { Performance.PerformanceMetrics.RecordTransformPacket(Writer.Length); } catch { }

        nearIds.Clear(); midIds.Clear(); farIds.Clear(); selected.Clear();
        ListPoolInt.Release(nearIds); ListPoolInt.Release(midIds); ListPoolInt.Release(farIds); ListPoolInt.Release(selected);
    }

    private struct TxState { public Vector3 pos; public Vector3 fwd; public int lastSentFrame; }
    private static Dictionary<int, TxState> _lastTxState;
    private static class ListPoolInt
    {
        private static readonly Stack<List<int>> _pool = new();
        public static List<int> Get() => _pool.Count > 0 ? _pool.Pop() : new List<int>(64);
        public static void Release(List<int> list)
        {
            if (list == null) return; if (list.Capacity > 4096) list.Capacity = 256; list.Clear(); _pool.Push(list);
        }
    }
    private static class ListPoolAnim
    {
        private static readonly Stack<List<(int id, AiAnimState st)>> _pool = new();
        public static List<(int id, AiAnimState st)> Get() => _pool.Count > 0 ? _pool.Pop() : new List<(int id, AiAnimState st)>(32);
        public static void Release(List<(int id, AiAnimState st)> list)
        {
            if (list == null) return; if (list.Capacity > 2048) list.Capacity = 64; list.Clear(); _pool.Push(list);
        }
    }

    public void Server_BroadcastAiAnimations()
    {
        if (!IsServer || AITool.aiById == null || AITool.aiById.Count == 0) return;

        var list = ListPoolAnim.Get();
        foreach (var kv in AITool.aiById)
        {
            var id = kv.Key;
            var cmc = kv.Value;
            if (!cmc) continue;
            if (!AITool.IsRealAI(cmc)) continue;
            if (!cmc.gameObject.activeInHierarchy || !cmc.enabled) continue;
            var magic = cmc.GetComponentInChildren<CharacterAnimationControl_MagicBlend>(true);
            var anim = magic ? magic.animator : cmc.GetComponentInChildren<Animator>(true);
            if (!anim || !anim.isActiveAndEnabled || !anim.gameObject.activeInHierarchy) continue;
            var st = new AiAnimState
            {
                speed = anim.GetFloat(Animator.StringToHash("MoveSpeed")),
                dirX = anim.GetFloat(Animator.StringToHash("MoveDirX")),
                dirY = anim.GetFloat(Animator.StringToHash("MoveDirY")),
                hand = anim.GetInteger(Animator.StringToHash("HandState")),
                gunReady = anim.GetBool(Animator.StringToHash("GunReady")),
                dashing = anim.GetBool(Animator.StringToHash("Dashing"))
            };
            list.Add((id, st));
        }
        if (list.Count == 0) { ListPoolAnim.Release(list); return; }

        const DeliveryMethod METHOD = DeliveryMethod.Unreliable;
        int maxSingle = 1200;
        Vector3 center = CharacterMainControl.Main != null ? CharacterMainControl.Main.transform.position : Vector3.zero;
        int frame = Time.frameCount;
        bool sendFar = frame % 40 == 0;
        bool sendMid = frame % 10 == 0;

        var filtered = ListPoolAnim.Get();
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (!AITool.aiById.TryGetValue(e.id, out var cmc) || !cmc) continue;
            float distSq = (cmc.transform.position - center).sqrMagnitude;
            if (distSq > 120f*120f && !sendFar) continue;
            if (distSq > 50f*50f && distSq <= 120f*120f && !sendMid) continue;
            filtered.Add(e);
        }
        if (filtered.Count == 0)
        {
            ListPoolAnim.Release(filtered); ListPoolAnim.Release(list); return;
        }

        if (ConnectedPeer != null) maxSingle = ConnectedPeer.GetMaxSinglePacketSize(METHOD);
        const int HEADER = 16;
        const int ENTRY = 24;
        int budget = Math.Max(256, maxSingle - HEADER);
        int perPacket = Math.Max(1, budget / ENTRY);
        for (int i = 0; i < filtered.Count; i += perPacket)
        {
            int n = Math.Min(perPacket, filtered.Count - i);
            Writer.Reset();
            Writer.Put((byte)Op.AI_ANIM_SNAPSHOT);
            Writer.Put(n);
            for (int j = 0; j < n; j++)
            {
                var e = filtered[i + j];
                Writer.Put(e.id);
                Writer.Put(e.st.speed);
                Writer.Put(e.st.dirX);
                Writer.Put(e.st.dirY);
                Writer.Put(e.st.hand);
                Writer.Put(e.st.gunReady);
                Writer.Put(e.st.dashing);
            }
            NetManager.SendToAll(Writer, METHOD);
            try { Performance.PerformanceMetrics.RecordAnimPacket(Writer.Length); } catch { }
        }
        ListPoolAnim.Release(filtered); ListPoolAnim.Release(list);
    }

    // 客户端：应用增量，不清空，直接补/改
    public void HandleAiSeedPatch(NetPacketReader r)
    {
        var n = r.GetInt();
        for (var i = 0; i < n; i++)
        {
            var id = r.GetInt();
            var seed = r.GetInt();
            aiRootSeeds[id] = seed;
        }

        Debug.Log("[AI-SEED] 应用增量 Root 种子数: " + n);
    }

    // 批量增量：与 Patch 语义一致，仅传输多个 (id,seed)
    public void HandleAiSeedBatch(NetPacketReader r)
    {
        var rawCount = r.GetInt();
        if (rawCount >= 0)
        {
            // 旧格式（未压缩）
            for (var i = 0; i < rawCount; i++)
            {
                var id = r.GetInt();
                var seed = r.GetInt();
                aiRootSeeds[id] = seed;
            }
            Debug.Log("[AI-SEED][BATCH] 应用未压缩 Root 种子数: " + rawCount);
            return;
        }

        var count = -rawCount; // 压缩格式：负值标识
        int lastId = 0; // 仅对 id 使用 delta；seed 直接读取绝对值（与写端一致）
        for (int i = 0; i < count; i++)
        {
            var deltaId = NetEncoding.ReadVarInt(r);
            var seedAbs = NetEncoding.ReadVarInt(r);
            var id = lastId + deltaId;
            var seed = seedAbs; // 绝对值
            aiRootSeeds[id] = seed;
            lastId = id;
        }
        Debug.Log("[AI-SEED][BATCH][C] 应用压缩 Root 种子数: " + count);
    }

    // 生成清单：客户端接收后按距离与优先级注册阶段任务（仅客户端调用）
    public void HandleAiSpawnManifest(NetPacketReader r)
    {
        var version = r.GetInt();
        _lastManifestVersion = version;
        var rawCount = r.GetInt();
        bool compressed = rawCount < 0;
        var count = compressed ? -rawCount : rawCount;
        if (count <= 0)
        {
            Debug.Log("[SPAWN][MANIFEST] 空清单 ver=" + version);
            return;
        }
        var manifest = new Performance.SpawnManifest();
        manifest.Infos.Capacity = count;
        int lastId = 0;
        for (var i = 0; i < count; i++)
        {
            int id;
            if (compressed)
            {
                var delta = NetEncoding.ReadVarInt(r);
                id = lastId + delta;
                lastId = id;
            }
            else
            {
                id = r.GetInt();
            }
            var pos = r.GetV3cm();
            var pri = r.GetByte();
            manifest.Infos.Add(new Performance.SpawnInfo
            {
                Id = id,
                Position = pos,
                Priority = pri,
                DistanceToPlayer = 0f,
                Cmc = null
            });
        }
        var playerPos = CharacterMainControl.Main != null ? CharacterMainControl.Main.transform.position : Vector3.zero;
        Performance.SpawnManifestProcessor.ProcessManifest(manifest, playerPos);
        Debug.Log($"[SPAWN][MANIFEST][CLIENT] ver={version} count={count}");
        try { Performance.PerformanceMetrics.MarkManifestReceived(); } catch { }
    }

    // 主机：扫描当前可延迟登记的 AI，构建最小清单并下发给所有客户端
    public void Server_SendSpawnManifest()
    {
        if (!IsServer) return;
        // 避免重复发送：只要曾经注册过 SpawnPhaseTask 就认为已经下发
        // 可扩展：添加独立标志
        if (_manifestSentOnce) return;

        AiIdRegistry.EnsureInitialScan();

        var all = Object.FindObjectsOfType<CharacterMainControl>(true);
        var list = new List<(int id, Vector3 pos, byte pri)>();
        var playerPos = CharacterMainControl.Main != null ? CharacterMainControl.Main.transform.position : Vector3.zero;
        foreach (var c in all)
        {
            if (!AITool.IsRealAI(c)) continue;
            var aiId = AiIdRegistry.RegisterIfAbsent(c);

            var pos = c.transform.position;
            var dist = Vector3.Distance(playerPos, pos);
            byte pri = dist < 50f ? (byte)0 : dist < 120f ? (byte)1 : (byte)2;
            list.Add((aiId, pos, pri));
        }
        if (list.Count == 0) return;

        var w = Writer;
        if (w == null) return;
        w.Reset();
        w.Put((byte)Op.AI_SPAWN_MANIFEST);
        w.Put(AiIdRegistry.SessionVersion); // 版本戳（客户端需匹配增量）
        _lastManifestVersion = AiIdRegistry.SessionVersion;
        // 压缩：按 id 升序 + VarInt delta，负 count 标记压缩
        list.Sort((a,b) => a.id.CompareTo(b.id));
        w.Put(-list.Count);
        int lastId = 0;
        foreach (var e in list)
        {
            int delta = e.id - lastId;
            NetEncoding.WriteVarInt(w, delta);
            w.PutV3cm(e.pos);
            w.Put(e.pri);
            lastId = e.id;
        }
        CoopTool.BroadcastReliable(w);
        try { Performance.PerformanceMetrics.RecordManifestPacket(w.Length); } catch { }
        _manifestSentOnce = true;
        try { Performance.PerformanceMetrics.MarkManifestSent(); } catch { }
        Debug.Log($"[SPAWN][MANIFEST][SEND] count={list.Count}");
    }
    private bool _manifestSentOnce;
    private int _lastManifestVersion;
    public void HandleAiSpawnManifestDelta(NetPacketReader r)
    {
        var version = r.GetInt();
        if (version != _lastManifestVersion)
        {
            Debug.LogWarning($"[SPAWN][MANIFEST-DELTA] 版本不匹配 (recv={version} local={_lastManifestVersion})，忽略此增量");
            var skipCount = r.GetInt(); // 仍要读取避免 reader 乱序
            for (int i = 0; i < skipCount; i++) { if (r.AvailableBytes < 9) break; r.GetInt(); r.GetV3cm(); r.GetByte(); }
            return;
        }
        var rawCount = r.GetInt();
        bool compressed = rawCount < 0;
        var count = compressed ? -rawCount : rawCount;
        var manifest = new Performance.SpawnManifest();
        manifest.Infos.Capacity = count;
        int lastId = 0;
        for (var i = 0; i < count; i++)
        {
            if (r.AvailableBytes < 9) break;
            int id;
            if (compressed)
            {
                var delta = NetEncoding.ReadVarInt(r);
                id = lastId + delta;
                lastId = id;
            }
            else
            {
                id = r.GetInt();
            }
            var pos = r.GetV3cm();
            var pri = r.GetByte();
            if (AITool.aiById.ContainsKey(id)) continue;
            manifest.Infos.Add(new Performance.SpawnInfo
            {
                Id = id,
                Position = pos,
                Priority = pri,
                DistanceToPlayer = 0f,
                Cmc = null
            });
        }
        if (manifest.Infos.Count == 0)
        {
            Debug.Log($"[SPAWN][MANIFEST-DELTA][CLIENT] ver={version} 空或全重复");
            return;
        }
        var playerPos = CharacterMainControl.Main != null ? CharacterMainControl.Main.transform.position : Vector3.zero;
        Performance.SpawnManifestProcessor.ProcessManifest(manifest, playerPos);
        Debug.Log($"[SPAWN][MANIFEST-DELTA][CLIENT] ver={version} add={manifest.Infos.Count}");
    }

    // 主机：发送晚生成 AI 的增量清单
    public void Server_SendSpawnManifestDelta()
    {
        if (!IsServer) return;
        if (!_manifestSentOnce) return; // 只有发过初始才发增量
        var late = AiIdRegistry.CollectLateSpawns();
        if (late.Count == 0) return;
        var playerPos = CharacterMainControl.Main != null ? CharacterMainControl.Main.transform.position : Vector3.zero;
        var w = Writer;
        if (w == null) return;
        w.Reset();
        w.Put((byte)Op.AI_SPAWN_MANIFEST_DELTA);
        w.Put(AiIdRegistry.SessionVersion);
        // 增量也压缩：排序 + delta
        late.Sort((a,b) => a.id.CompareTo(b.id));
        w.Put(-late.Count);
        int lastId2 = 0;
        foreach (var (id,pos) in late)
        {
            var dist = Vector3.Distance(playerPos, pos);
            byte pri = dist < 50f ? (byte)0 : dist < 120f ? (byte)1 : (byte)2;
            int delta = id - lastId2;
            NetEncoding.WriteVarInt(w, delta);
            w.PutV3cm(pos);
            w.Put(pri);
            lastId2 = id;
        }
        CoopTool.BroadcastReliable(w);
        try { Performance.PerformanceMetrics.RecordManifestDeltaPacket(w.Length); } catch { }
        Debug.Log($"[SPAWN][MANIFEST-DELTA][SEND] count={late.Count}");
    }
}