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

using System.Reflection;
﻿using Duckov.UI;
using UnityEngine;

namespace EscapeFromDuckovCoopMod;

public class AIHealth
{
    // 日志开关：默认关闭客户端 AI 血量冗余输出
    public static bool VerboseClientRecv = false; // 普通同步日志
    public static bool VerboseClientCache = false; // 未注册时缓存日志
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

    private readonly Dictionary<int, float> _cliLastAiHp = new();
    private readonly Dictionary<int, float> _cliLastReportedHp = new();
    private readonly Dictionary<int, float> _cliNextReportAt = new();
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
    // 服务端：记录该 aiId 死亡事件是否已执行主路径，防重复触发导致多次尸体箱生成
    private readonly HashSet<int> _srvDeathHandled = new();
    [ThreadStatic] private static bool _srvInClientReportBroadcast; // 标记当前广播是否来自客户端报告处理，避免重复在广播内再次跑死亡管线

    /// <summary>
    ///     /////////////AI血量同步//////////////AI血量同步//////////////AI血量同步//////////////AI血量同步//////////////AI血量同步////////
    /// </summary>
    public void Server_BroadcastAiHealth(int aiId, float maxHealth, float currentHealth)
    {
    if (!NetworkStarted || !IsServer) return;
        
        bool isDead = currentHealth <= 0f;
    var connectedCount = NetManager?.ConnectedPeerList?.Count ?? 0;
        
        if (ModBehaviourF.LogAiHpDebug || isDead)
        {
            Debug.Log($"[AI-HP][SERVER-BROADCAST] aiId={aiId} hp={currentHealth:F1}/{maxHealth:F1} dead={isDead} 广播给{connectedCount}个客户端");
            if (NetManager?.ConnectedPeerList != null)
            {
                foreach (var peer in NetManager.ConnectedPeerList)
                {
                    Debug.Log($"[AI-HP][SERVER-BROADCAST]   -> {peer.EndPoint}");
                }
            }
        }
        
        var w = new NetDataWriter();
        w.Put((byte)Op.AI_HEALTH_SYNC);
        w.Put(aiId);
        w.Put(maxHealth);
        w.Put(currentHealth);
    NetManager.SendToAll(w, DeliveryMethod.ReliableOrdered);

    // 仅在：1) 这是一次死亡广播 2) 不是由 HandleAiHealthReport 调用 3) 该 aiId 尚未执行死亡管线 时，补跑主机本地击杀死亡流程
    if (isDead && !_srvInClientReportBroadcast)
    {
        if (_srvDeathHandled.Contains(aiId)) return; // 已由其它路径处理
        if (!AITool.aiById.TryGetValue(aiId, out var cmc) || !cmc)
        {
            Debug.LogWarning($"[AI-HP][SERVER-DEATH][HOST-KILL] 找不到AI实体 aiId={aiId}, 跳过死亡管线");
            return;
        }
        var h = cmc.Health;
        bool added = _srvDeathHandled.Add(aiId);
        if (!added)
        {
            return; // 极端竞态下已被其它线程添加
        }
        Debug.Log($"[AI-HP][SERVER-DEATH][HOST-KILL] 触发死亡管线 aiId={aiId}");
        try { COOPManager.RegisterAIDead(aiId); } catch { }
        Debug.Log($"[AI-THROW-GUARD] 标记AI死亡 aiId={aiId} (host-kill)");

        var di = new DamageInfo();
        try { di.damageValue = Mathf.Max(1f, maxHealth > 0f ? maxHealth : 1f); di.finalDamage = di.damageValue; } catch { }
        try { di.damagePoint = cmc.transform.position; di.damageNormal = Vector3.up; } catch { }
        try { di.toDamageReceiver = cmc.mainDamageReceiver; } catch { }

        try
        {
            DeadLootSpawnContext.InOnDead = cmc;
            // 已简化：不再进行早期空占位尸体箱生成，避免双重生成与合并逻辑
            // try { TryEarlyCorpseSetup(aiId, cmc); } catch { }
            Debug.Log($"[AI-HP][SERVER-DEATH][HOST-KILL] Invoke OnDeadEvent BEGIN aiId={aiId}");
            cmc.Health.OnDeadEvent?.Invoke(di);
            Debug.Log($"[AI-HP][SERVER-DEATH][HOST-KILL] Invoke OnDeadEvent DONE aiId={aiId}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[AI-HP][SERVER-DEATH][HOST-KILL] OnDeadEvent异常 aiId={aiId}: {e.Message}");
        }
        finally { DeadLootSpawnContext.InOnDead = null; }

        try
        {
            Debug.Log($"[AI-HP][SERVER-DEATH][HOST-KILL] TryFireOnDead BEGIN aiId={aiId}");
            AITool.TryFireOnDead(h, di);
            Debug.Log($"[AI-HP][SERVER-DEATH][HOST-KILL] TryFireOnDead DONE aiId={aiId}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[AI-HP][SERVER-DEATH][HOST-KILL] TryFireOnDead异常 aiId={aiId}: {e.Message}");
        }

    // 已禁用 EnsureServerCorpseLoot 补偿协程（避免双箱）。仅依赖原生 OnDead 一次性生成；不做兜底强制生成。
    // 若出现极少数未生成尸体箱的情况，后续可通过“客机补枪”方案触发重新上报，而不引入第二箱。
    try { if (cmc) ModBehaviourF.Instance.StartCoroutine(Server_HideDeadModelAfterCorpse(aiId, cmc)); } catch { }
    }
    }


    public void Client_ReportAiHealth(int aiId, float max, float cur)
    {
    if (!NetworkStarted || IsServer || ConnectedPeer == null || aiId == 0) return;

        var now = Time.time;
        if (_cliNextReportAt.TryGetValue(aiId, out var next) && now < next)
        {
            if (_cliLastReportedHp.TryGetValue(aiId, out var last) && Mathf.Abs(last - cur) < 0.01f)
                return;
        }

        var w = new NetDataWriter();
        w.Put((byte)Op.AI_HEALTH_REPORT);
        w.Put(aiId);
        w.Put(max);
        w.Put(cur);
    ConnectedPeer.Send(w, DeliveryMethod.ReliableOrdered);

        _cliNextReportAt[aiId] = now + 0.05f;
        _cliLastReportedHp[aiId] = cur;

        bool isDead = cur <= 0f;
        if (ModBehaviourF.LogAiHpDebug || isDead)
            Debug.Log($"[AI-HP][CLIENT-REPORT] aiId={aiId} max={max:F1} cur={cur:F1} isDead={isDead}");
    }

    public void HandleAiHealthReport(NetPeer sender, NetPacketReader r)
    {
    if (!NetworkStarted || !IsServer) return;

        if (r.AvailableBytes < 12) return;

        var aiId = r.GetInt();
        var max = r.GetFloat();
        var cur = r.GetFloat();
        
        var senderEndpoint = sender?.EndPoint?.ToString() ?? "unknown";

        if (!AITool.aiById.TryGetValue(aiId, out var cmc) || !cmc)
        {
            Debug.LogWarning($"[AI-HP][SERVER-RECV]  AI不存在: aiId={aiId} from={senderEndpoint}");
            return;
        }

        var h = cmc.Health;
        if (!h)
        {
            Debug.LogWarning($"[AI-HP][SERVER-RECV]  AI无Health组件: aiId={aiId} from={senderEndpoint}");
            return;
        }

        var serverCurrentHp = h.CurrentHealth;
        var serverMaxHp = h.MaxHealth;
        var applyMax = max > 0f ? max : h.MaxHealth;
        var maxForClamp = applyMax > 0f ? applyMax : h.MaxHealth;
        var clampedCur = maxForClamp > 0f ? Mathf.Clamp(cur, 0f, maxForClamp) : Mathf.Max(0f, cur);

        var wasDead = false;
        try
        {
            wasDead = h.IsDead;
        }
        catch
        {
        }

        bool clientReportDead = cur <= 0f;
        bool serverCurrentlyDead = serverCurrentHp <= 0f;
        
        Debug.Log($"[AI-HP][SERVER-RECV] aiId={aiId} from={senderEndpoint} | 客户端报告: hp={cur:F1}/{max:F1} dead={clientReportDead} | 服务器当前: hp={serverCurrentHp:F1}/{serverMaxHp:F1} dead={serverCurrentlyDead}");

        HealthM.Instance.ForceSetHealth(h, applyMax, clampedCur, false);

        Debug.Log($"[AI-HP][SERVER-APPLY] aiId={aiId} 应用血量: {clampedCur:F1}/{applyMax:F1} wasDead={wasDead}");

        try
        {
            _srvInClientReportBroadcast = true;
            Server_BroadcastAiHealth(aiId, applyMax, clampedCur);
        }
        finally { _srvInClientReportBroadcast = false; }

        if (clampedCur <= 0f && !wasDead)
        {
            bool firstDeath = _srvDeathHandled.Add(aiId);
            Debug.Log($"[AI-HP][SERVER-DEATH] AI死亡触发 aiId={aiId} first={firstDeath} from={senderEndpoint} serverHpBefore={serverCurrentHp:F1}/{serverMaxHp:F1}");
            if (!firstDeath)
            {
                Debug.Log($"[AI-HP][SERVER-DEATH] 已在其它路径处理(可能 host-kill) aiId={aiId} 跳过重复死亡管线");
                return;
            }

            // 记录死亡ID供后续投掷/弹丸入口快速拦截
            try { COOPManager.RegisterAIDead(aiId); } catch { }
            Debug.Log($"[AI-THROW-GUARD] 标记AI死亡 aiId={aiId}");

            // 构造最小死亡伤害信息（原逻辑可能需要这些字段触发掉落）
            var di = new DamageInfo();
            try { di.damageValue = Mathf.Max(1f, applyMax > 0f ? applyMax : 1f); di.finalDamage = di.damageValue; } catch { }
            try { di.damagePoint = cmc.transform.position; } catch { }
            try { di.damageNormal = Vector3.up; } catch { }
            try { di.toDamageReceiver = cmc.mainDamageReceiver; } catch { }
            try { if (PlayerStatuses != null && sender != null && PlayerStatuses.TryGetValue(sender, out var st) && st != null) di.fromCharacter = CharacterMainControl.Main; } catch { }

            // 原逻辑后续会用 di（下面仍有一系列 try 修改 di 字段）。保持接口兼容。

            // （保留后续原始 OnDeadEvent / TryFireOnDead 及补偿协程代码继续在此 if 内执行）

            try
            {
                di.toDamageReceiver = cmc.mainDamageReceiver;
            }
            catch
            {
            }

            try
            {
                if (PlayerStatuses != null && sender != null && PlayerStatuses.TryGetValue(sender, out var st) && st != null)
                    di.fromCharacter = CharacterMainControl.Main;
            }
            catch
            {
            }

            try
            {
                // 确保服务器侧 CreateFromItem 补丁能识别“死亡上下文”——之前若未走 CharacterMainControl.OnDead 可能没有标记
                DeadLootSpawnContext.InOnDead = cmc;
                Debug.Log($"[AI-HP][SERVER-DEATH] SetSpawnContext aiId={aiId}");
                // 提前确保生成并注册尸体箱（为后续物品填充提供稳定 lootUid，避免 -1 广播导致多占位）
                // 客户端路径同样不再触发早期空箱
                // try { TryEarlyCorpseSetup(aiId, cmc); } catch { }
                Debug.Log($"[AI-HP][SERVER-DEATH] Invoke OnDeadEvent BEGIN aiId={aiId}");
                cmc.Health.OnDeadEvent?.Invoke(di);
                Debug.Log($"[AI-HP][SERVER-DEATH] Invoke OnDeadEvent DONE aiId={aiId}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[AI-HP][SERVER-DEATH] OnDeadEvent异常 aiId={aiId}: {e.Message}");
            }

            // 埋点（按AI粒度）：仅检查该 aiId 是否已有尸体箱（避免被其它AI的尸体误判）
            try
            {
                var hasCorpse = DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId);
                Debug.Log($"[AI-HP][SERVER-DEATH] AfterOnDead corpseForThisAi={hasCorpse}");
            }
            catch { }

            try
            {
                Debug.Log($"[AI-HP][SERVER-DEATH] TryFireOnDead BEGIN aiId={aiId}");
                AITool.TryFireOnDead(cmc.Health, di);
                Debug.Log($"[AI-HP][SERVER-DEATH] TryFireOnDead DONE aiId={aiId}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[AI-HP][SERVER-DEATH] TryFireOnDead异常 aiId={aiId}: {e.Message}");
            }
            finally
            {
                // 结束后清理标记，避免后续普通 CreateFromItem 被误当成尸体路径
                DeadLootSpawnContext.InOnDead = null;
            }

            // 再次按AI确认
            try
            {
                var hasCorpse2 = DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId);
                Debug.Log($"[AI-HP][SERVER-DEATH] AfterTryFire corpseForThisAi={hasCorpse2}");
            }
            catch { }

            // 服务器也应当禁用 AI 行为，避免出现“0血继续挥舞”视觉残留
            try
            {
                var aiCtrl = cmc.GetComponent<AICharacterController>();
                if (aiCtrl && aiCtrl.enabled)
                {
                    aiCtrl.enabled = false;
                    Debug.Log($"[AI-HP][SERVER-DEATH] 禁用AICharacterController aiId={aiId}");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AI-HP][SERVER-DEATH] 禁用AI控制失败 aiId={aiId}: {e.Message}");
            }

            // 尝试隐藏血条（与客户端保持一致，减少空血悬浮）
            try
            {
                var hbm = HealthBarManager.Instance;
                if (hbm != null)
                {
                    var miGet = AccessTools.DeclaredMethod(typeof(HealthBarManager), "GetActiveHealthBar", new[] { typeof(Health) });
                    var hb = miGet?.Invoke(hbm, new object[] { h }) as HealthBar;
                    if (hb != null)
                    {
                        var miRel = AccessTools.DeclaredMethod(typeof(HealthBar), "Release", Type.EmptyTypes);
                        if (miRel != null) miRel.Invoke(hb, null); else hb.gameObject.SetActive(false);
                        Debug.Log($"[AI-HP][SERVER-DEATH] 隐藏血条 aiId={aiId}");
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AI-HP][SERVER-DEATH] 隐藏血条失败 aiId={aiId}: {e.Message}");
            }

            // 注意：立即 SetActive(false) 会让尸体战利品/拾取容器初始化失效（客户端报告空尸体）。
            // 暂时改为保持对象激活，仅关闭行为与血条；后续可加入延迟隐藏或播放死亡动画。
            Debug.Log($"[AI-HP][SERVER-DEATH] 跳过立即隐藏GameObject 保留交互 aiId={aiId}");

            // ★ 补偿：服务器侧确保生成可同步的尸体战利品箱
            try
            {
                // 补偿协程已移除：不再尝试早期/强制生成尸体箱，防止双重生成
                Debug.Log($"[AI-HP][SERVER-DEATH] 补偿协程已禁用 aiId={aiId}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AI-HP][SERVER-DEATH] 启动尸体箱补偿协程失败 aiId={aiId}: {e.Message}");
            }

            // 最终按AI确认
            try
            {
                var hasCorpseFinal = DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId);
                if (!hasCorpseFinal) Debug.LogWarning($"[AI-HP][SERVER-DEATH] PostStartCompensation noCorpseForThisAi aiId={aiId}");
                else Debug.Log($"[AI-HP][SERVER-DEATH] PostStartCompensation corpseOkForThisAi aiId={aiId}");
            }
            catch { }

            // ★ 延迟隐藏：等待尸体箱稳定后再隐藏原 AI 模型，避免主机端残留一个 0 血可见模型
            try { if (cmc) ModBehaviourF.Instance.StartCoroutine(Server_HideDeadModelAfterCorpse(aiId, cmc)); } catch { }
        }
        else if (clampedCur <= 0f && wasDead)
        {
            Debug.Log($"[AI-HP][SERVER-DEATH] AI已死亡(重复) aiId={aiId} from={senderEndpoint}");
        }
    }

    // ===================== 补偿尸体箱生成 =====================
    private System.Collections.IEnumerator EnsureServerCorpseLoot(int aiId, CharacterMainControl cmc)
    {
        // 优化：逐帧尝试捕获原生生成的尸体箱，尽早分配稳定ID，避免 lootUid=-1 广播造成客户端多占位
        const int maxProbeFrames = 2; // 最多等待 2 帧
        for (int f = 0; f < maxProbeFrames; f++)
        {
            // 若该 ai 已经有关联尸体箱则直接退出（避免重复补偿）
            try
            {
                if (DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId))
                {
                    Debug.Log($"[AI-HP][SERVER-DEATH][COMP] 已存在尸体箱(早期) 跳过补偿 aiId={aiId} frameProbe={f}");
                    yield break;
                }
            }
            catch { }

            // 尝试在半径内直接找原生生成的箱并立刻注册（减少重复箱）
            InteractableLootbox early = null;
            try
            {
                var all = GameObject.FindObjectsOfType<InteractableLootbox>();
                var bestEarly = 9f;
                foreach (var b in all)
                {
                    if (!b || b.Inventory == null) continue;
                    var d2 = (b.transform.position - cmc.transform.position).sqrMagnitude;
                    if (d2 < bestEarly)
                    {
                        bestEarly = d2;
                        early = b;
                    }
                }
            }
            catch { }

            if (early && DeadLootBox.Instance)
            {
                bool canReuseEarly = true;
                try
                {
                    var tag = early.GetComponent<CorpseTag>();
                    if (tag && tag.AiId > 0 && tag.AiId != aiId) canReuseEarly = false; // 已被其他AI占用
                }
                catch { }

                if (canReuseEarly)
                {
                    DeadLootBox.Instance.Server_OnDeadLootboxSpawned(early, cmc);
                    Debug.Log($"[AI-HP][SERVER-DEATH][COMP] 早期复用/注册尸体箱 aiId={aiId} frameProbe={f} invCount={(early.Inventory?early.Inventory.Content.Count:0)}");
                    yield break;
                }
            }

            yield return null; // 下一帧再探测
        }

        // 若该 ai 已经有关联尸体箱则直接退出（避免重复补偿）
        try
        {
            if (DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId))
            {
                Debug.Log($"[AI-HP][SERVER-DEATH][COMP] 已存在尸体箱，跳过补偿 aiId={aiId}");
                yield break;
            }
        }
        catch { }

        if (!cmc)
            yield break;

    // 在 AI 位置 3m 内找现存的 InteractableLootbox 作为尸体箱（兜底第二轮）
        InteractableLootbox nearest = null;
        var best = 9f; // 3m 半径^2
        try
        {
            var all = GameObject.FindObjectsOfType<InteractableLootbox>();
            foreach (var b in all)
            {
                if (!b || b.Inventory == null) continue;
                var d2 = (b.transform.position - cmc.transform.position).sqrMagnitude;
                if (d2 < best)
                {
                    best = d2;
                    nearest = b;
                }
            }
        }
        catch { }

        if (nearest && DeadLootBox.Instance)
        {
            // 只有当该箱未被其他 AI 使用（无 CorpseTag 或 CorpseTag.AiId==当前）才复用；否则强制新建
            bool canReuse = false;
            try
            {
                var tag = nearest.GetComponent<CorpseTag>();
                canReuse = tag == null || tag.AiId == aiId;
            }
            catch { }

            if (canReuse)
            {
                DeadLootBox.Instance.Server_OnDeadLootboxSpawned(nearest, cmc);
                Debug.Log($"[AI-HP][SERVER-DEATH] 补偿复用附近箱 aiId={aiId} boxHash={nearest.GetHashCode()} items={(nearest.Inventory?nearest.Inventory.Content.Count:0)} reuse={canReuse}");
                yield break;
            }
            else
            {
                Debug.Log($"[AI-HP][SERVER-DEATH] 附近箱已有其他AI使用，强制创建新箱 aiId={aiId} existingTagAi={(nearest.GetComponent<CorpseTag>()?.AiId.ToString() ?? "none")}");
            }
        }

        // 没找到现成的：强制生成一个预制体尸体箱再广播（彻底兜底）
        try
        {
            var prefab = LootManager.Instance != null ? LootManager.Instance.ResolveDeadLootPrefabOnServer() : null;
            if (prefab == null)
            {
                Debug.LogWarning($"[AI-HP][SERVER-DEATH][FORCE-SPAWN] 预制体解析失败 aiId={aiId}");
                yield break;
            }

            var spawnPos = cmc ? cmc.transform.position : Vector3.zero;
            var rot = cmc ? cmc.transform.rotation : Quaternion.identity;
            var go = GameObject.Instantiate(prefab.gameObject, spawnPos, rot);
            var box = go ? go.GetComponent<InteractableLootbox>() : null;
            if (!box || box.Inventory == null)
            {
                Debug.LogWarning($"[AI-HP][SERVER-DEATH][FORCE-SPAWN] 实例化失败或无Inventory aiId={aiId}");
                yield break;
            }

            // 注册位置键，防止客户端解析不到
            try { LootManager.Instance.Server_ForceRegisterLootbox(box, box.Inventory); } catch { }

            // 标记未鉴定（有些版本 prefab 可能已默认 NeedInspection=false）
            try { box.needInspect = true; } catch { }
            try { box.Inventory.NeedInspection = true; } catch { }
            try
            {
                foreach (var it in box.Inventory)
                {
                    if (!it) continue; it.Inspected = false;
                }
            }
            catch { }

            if (DeadLootBox.Instance)
            {
                DeadLootBox.Instance.Server_OnDeadLootboxSpawned(box, cmc);
                Debug.Log($"[AI-HP][SERVER-DEATH][FORCE-SPAWN] 强制生成并广播尸体箱 aiId={aiId} pos={spawnPos.x:F2},{spawnPos.y:F2},{spawnPos.z:F2}");
            }
            else
            {
                Debug.LogWarning($"[AI-HP][SERVER-DEATH][FORCE-SPAWN] DeadLootBox.Instance 不存在 aiId={aiId}");
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[AI-HP][SERVER-DEATH][FORCE-SPAWN] 生成异常 aiId={aiId}: {e.Message}");
        }
    }

    private System.Collections.IEnumerator Server_HideDeadModelAfterCorpse(int aiId, CharacterMainControl cmc)
    {
        if (!IsServer || aiId == 0 || cmc == null) yield break;
        int frames = 0;
        // 最长等待 ~2 秒（120 帧）以确保补偿/原生生成完成
        while (frames < 120)
        {
            bool hasCorpse = false;
            try { hasCorpse = DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId); } catch { }
            if (hasCorpse) break;
            frames++;
            yield return null;
        }

        // 再额外等待 1 帧，避免与刚生成的交互组件初始化冲突
        yield return null;

        try
        {
            if (cmc && cmc.gameObject && cmc.gameObject.activeSelf)
            {
                cmc.gameObject.SetActive(false);
                Debug.Log($"[AI-HP][SERVER-DEATH] HideDeadModel aiId={aiId} afterFrames={frames}");
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[AI-HP][SERVER-DEATH] HideDeadModel failed aiId={aiId}: {e.Message}");
        }
    }


    public void Client_ApplyAiHealth(int aiId, float max, float cur)
    {
        if (IsServer) return;

        bool isDead = cur <= 0f;
        
        // AI 尚未注册：缓存 max/cur，等 RegisterAi 时一起冲
        if (!AITool.aiById.TryGetValue(aiId, out var cmc) || !cmc)
        {
            COOPManager.AIHandle._cliPendingAiHealth[aiId] = cur;
            if (max > 0f) COOPManager.AIHandle._cliPendingAiMax[aiId] = max;
            if (VerboseClientCache)
                Debug.Log($"[AI-HP][CLIENT-RECV]  AI未注册，缓存血量: aiId={aiId} max={max:F1} cur={cur:F1} dead={isDead}");
            return;
        }

        var h = cmc.Health;
        if (!h)
        {
            Debug.LogWarning($"[AI-HP][CLIENT-RECV]  AI无Health组件: aiId={aiId}");
            return;
        }
        
        var clientCurrentHp = h.CurrentHealth;
        if (VerboseClientRecv)
            Debug.Log($"[AI-HP][CLIENT-RECV] aiId={aiId} | 服务器同步: hp={cur:F1}/{max:F1} dead={isDead} | 客户端当前: hp={clientCurrentHp:F1}");

        try
        {
            var prev = 0f;
            _cliLastAiHp.TryGetValue(aiId, out prev);
            _cliLastAiHp[aiId] = cur;

            var delta = prev - cur; // 掉血为正
            if (delta > 0.01f)
            {
                var pos = cmc.transform.position + Vector3.up * 1.1f;
                var di = new DamageInfo();
                di.damagePoint = pos;
                di.damageNormal = Vector3.up;
                di.damageValue = delta;
                // 如果运行库里有 finalDamage 字段就能显示更准的数值（A 节已经做了优先显示）
                try
                {
                    di.finalDamage = delta;
                }
                catch
                {
                }

                LocalHitKillFx.PopDamageText(pos, di);
            }
        }
        catch
        {
        }

        // 写入/更新 Max 覆盖（只在给到有效 max 时）
        if (max > 0f)
        {
            COOPManager.AIHandle._cliAiMaxOverride[h] = max;
            // 顺便把 defaultMaxHealth 调大，触发一次 OnMaxHealthChange（即使有 item stat，我也同步一下，保险）
            try
            {
                FI_defaultMax?.SetValue(h, Mathf.RoundToInt(max));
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

        // 读一下当前 client 视角的 Max（注意：此时 get_MaxHealth 已有 Harmony 覆盖，能拿到“权威 max”）
        var nowMax = 0f;
        try
        {
            nowMax = h.MaxHealth;
        }
        catch
        {
        }

        // ——避免被 SetHealth() 按“旧 Max”夹住：当 cur>nowMax 时，直接反射写 _currentHealth —— 
        if (nowMax > 0f && cur > nowMax + 0.0001f)
        {
            try
            {
                FI__current?.SetValue(h, cur);
            }
            catch
            {
            }

            try
            {
                h.OnHealthChange?.Invoke(h);
            }
            catch
            {
            }
        }
        else
        {
            // 常规路径
            try
            {
                h.SetHealth(Mathf.Max(0f, cur));
            }
            catch
            {
                try
                {
                    FI__current?.SetValue(h, Mathf.Max(0f, cur));
                }
                catch
                {
                }
            }

            try
            {
                h.OnHealthChange?.Invoke(h);
            }
            catch
            {
            }
        }

        // 起血条兜底
        try
        {
            h.showHealthBar = true;
        }
        catch
        {
        }

        try
        {
            h.RequestHealthBar();
        }
        catch
        {
        }

        // 死亡则本地立即隐藏，防"幽灵AI"
        if (cur <= 0f)
        {
            // 去重：同一 AI 多次进入死亡分支时只输出精简日志
            if (_clientDeathHandled.Add(aiId))
                Debug.Log($"[AI-HP][CLIENT-DEATH] 客户端处理AI死亡 aiId={aiId}");
            else
            {
                Debug.Log($"[AI-HP][CLIENT-DEATH][SKIP] 已处理重复死亡 aiId={aiId}");
                return; // 后续完整流程跳过，避免重复冻结/特效
            }

            // 标记死亡上下文，确保本地任何 CreateFromItem （若仍会被调用）被拦截，持续少量帧
            if (DeadLootSpawnContext.InOnDead == null)
            {
                DeadLootSpawnContext.InOnDead = cmc;
                ModBehaviourF.Instance.StartCoroutine(ClearClientDeathContextLater(aiId, cmc));
                Debug.Log($"[AI-HP][CLIENT-DEATH] SetSpawnContext aiId={aiId}");
            }
            
            try
            {
                var ai = cmc.GetComponent<AICharacterController>();
                if (ai)
                {
                    ai.enabled = false;
                    Debug.Log($"[AI-HP][CLIENT-DEATH] 禁用AICharacterController aiId={aiId}");
                }

                // 允许客户端在主机击杀后对残留“幽灵”进行补杀以触发最终掉落：不再立即禁用全部碰撞
                // 仅静止刚体，减少乱漂移；保留碰撞供后续一击补杀（如果服务器尚未生成尸体箱）
                try
                {
                    var bodies = cmc.GetComponentsInChildren<Rigidbody>(true);
                    foreach (var rb in bodies)
                    {
                        if (!rb) continue;
                        rb.isKinematic = true;
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                    }
                    Debug.Log($"[AI-HP][CLIENT-DEATH] 仅冻结刚体(保留碰撞用于补杀) count={bodies.Length} aiId={aiId}");
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[AI-HP][CLIENT-DEATH] 冻结刚体失败 aiId={aiId}: {e.Message}");
                }

                // 释放/隐藏血条
                try
                {
                    var miGet = AccessTools.DeclaredMethod(typeof(HealthBarManager), "GetActiveHealthBar", new[] { typeof(Health) });
                    var hb = miGet?.Invoke(HealthBarManager.Instance, new object[] { h }) as HealthBar;
                    if (hb != null)
                    {
                        var miRel = AccessTools.DeclaredMethod(typeof(HealthBar), "Release", Type.EmptyTypes);
                        if (miRel != null) miRel.Invoke(hb, null);
                        else hb.gameObject.SetActive(false);
                        Debug.Log($"[AI-HP][CLIENT-DEATH] 隐藏血条 aiId={aiId}");
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[AI-HP][CLIENT-DEATH] 隐藏血条失败: {e.Message}");
                }

                // 同服务器一样避免立即 SetActive(false)，否则本地会缺失尸体搜索；保留激活供 Loot / Interactable 使用。
                Debug.Log($"[AI-HP][CLIENT-DEATH] 跳过立即隐藏GameObject 保持尸体交互 aiId={aiId}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[AI-HP][CLIENT-DEATH] 处理死亡异常: {e.Message}");
            }


            if (AITool._cliAiDeathFxOnce.Add(aiId))
            {
                FxManager.Client_PlayAiDeathFxAndSfx(cmc);
                Debug.Log($"[AI-HP][CLIENT-DEATH] 播放死亡特效 aiId={aiId}");
            }
            else
            {
                Debug.Log($"[AI-HP][CLIENT-DEATH] 跳过重复的死亡特效 aiId={aiId}");
            }

            // 客户端延迟隐藏模型：等待检测到对应尸体箱存在后再隐藏，解决主机击杀时客机残留“空血静止AI”问题
            try { if (cmc) ModBehaviourF.Instance.StartCoroutine(Client_HideDeadModelAfterCorpse(aiId, cmc)); } catch { }
        }
    }

    private System.Collections.IEnumerator ClearClientDeathContextLater(int aiId, CharacterMainControl cmc)
    {
        // 维持 1.0 秒上下文，扩大窗口覆盖更迟到的掉落创建，进一步避免本地双生
        var until = Time.time + 1.0f;
        while (Time.time < until) yield return null;
        if (DeadLootSpawnContext.InOnDead == cmc)
        {
            DeadLootSpawnContext.InOnDead = null;
            Debug.Log($"[AI-HP][CLIENT-DEATH] ClearSpawnContext aiId={aiId}");
        }
    }

    // 客户端死亡处理去重集合
    private static readonly HashSet<int> _clientDeathHandled = new();

    // 服务器：在最早的死亡入口尝试生成或注册尸体箱，避免后续物品填充阶段出现 lootUid=-1 的临时广播
    private void TryEarlyCorpseSetup(int aiId, CharacterMainControl cmc)
    {
        if (!IsServer || aiId <= 0 || cmc == null) return;
        if (DeadLootBox.Instance && DeadLootBox.Instance.Server_HasCorpseForAi(aiId)) return; // 已有

        InteractableLootbox candidate = null;
        // 1) 近距离探测已有箱（可能原生或其它补丁刚生成空壳）
        try
        {
            var all = GameObject.FindObjectsOfType<InteractableLootbox>();
            var best = 9f; // 3m^2
            foreach (var b in all)
            {
                if (!b || b.Inventory == null) continue;
                var d2 = (b.transform.position - cmc.transform.position).sqrMagnitude;
                if (d2 < best)
                {
                    best = d2;
                    candidate = b;
                }
            }
        }
        catch { }

        bool newlySpawned = false;
        if (!candidate)
        {
            // 2) 强制实例化预制体（原生尚未生成）
            try
            {
                var prefab = LootManager.Instance != null ? LootManager.Instance.ResolveDeadLootPrefabOnServer() : null;
                if (prefab)
                {
                    var go = GameObject.Instantiate(prefab.gameObject, cmc.transform.position, cmc.transform.rotation);
                    candidate = go ? go.GetComponent<InteractableLootbox>() : null;
                    newlySpawned = candidate;
                }
            }
            catch { }
        }

        if (!candidate || candidate.Inventory == null)
        {
            Debug.Log($"[AI-HP][SERVER-DEATH][EARLY] 未找到或创建有效尸体箱 aiId={aiId}");
            return;
        }

        try
        {
            // 注册稳定ID（DeadLootBox 会分配 lootUid 并打 CorpseTag）
            DeadLootBox.Instance.Server_OnDeadLootboxSpawned(candidate, cmc);
            // 可选：短暂静音，避免填充过程的多次广播（只保留后续 rebroadcast）
            try { if (candidate.Inventory) LootManager.Instance.Server_MuteLoot(candidate.Inventory, 0.4f); } catch { }
            Debug.Log($"[AI-HP][SERVER-DEATH][EARLY] {(newlySpawned ? "强制生成" : "复用")}/注册尸体箱成功 aiId={aiId} invCount={(candidate.Inventory?candidate.Inventory.Content.Count:0)}");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[AI-HP][SERVER-DEATH][EARLY] 注册尸体箱异常 aiId={aiId}: {e.Message}");
        }
    }

    // 客户端：与服务器类似等待尸体箱出现后隐藏原 AI 模型，避免长时间双占位（模型+尸体箱）
    // （保证类末尾前添加补枪/兜底方法）
    private System.Collections.IEnumerator Client_HideDeadModelAfterCorpse(int aiId, CharacterMainControl cmc)
    {
        if (IsServer || aiId == 0 || cmc == null) yield break;
        int frames = 0;
        // 最长等待 ~2 秒（120 帧），与服务器策略一致
        while (frames < 120)
        {
            bool hasCorpse = false;
            try
            {
                var boxes = GameObject.FindObjectsOfType<InteractableLootbox>();
                foreach (var b in boxes)
                {
                    if (!b) continue;
                    var tag = b.GetComponent<CorpseTag>();
                    if (tag && tag.AiId == aiId)
                    {
                        hasCorpse = true; break;
                    }
                }
            }
            catch { }
            if (hasCorpse) break;
            frames++; yield return null;
        }
        // 再等待 1 帧防止与刚生成的交互初始化冲突
        yield return null;
        try
        {
            if (cmc && cmc.gameObject && cmc.gameObject.activeSelf)
            {
                cmc.gameObject.SetActive(false);
                Debug.Log($"[AI-HP][CLIENT-DEATH] HideDeadModel aiId={aiId} afterFrames={frames}");
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[AI-HP][CLIENT-DEATH] HideDeadModel failed aiId={aiId}: {e.Message}");
        }
    }

}