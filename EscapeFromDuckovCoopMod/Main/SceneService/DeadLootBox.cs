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

using System.Collections;
using ItemStatsSystem;
using UnityEngine.SceneManagement;

namespace EscapeFromDuckovCoopMod;

public class DeadLootBox : MonoBehaviour
{
    // 改为 static 避免编译器将相关条件优化为恒真/恒假导致“不可达代码”警告被提升为错误
    public static bool EAGER_BROADCAST_LOOT_STATE_ON_SPAWN = true; // ★ 立即广播，减少首次开箱与主机不同步现象
    public static DeadLootBox Instance;
    // 去重映射：AI→已广播过的尸体箱 Inventory
    private readonly Dictionary<int, Inventory> _srvAiCorpseInvByAiId = new();
    // 去重映射：Inventory→稳定 lootUid
    private readonly Dictionary<Inventory, int> _srvLootUidByInv = new();

    private NetService Service => NetService.Instance;
    private bool IsServer => Service != null && Service.IsServer;
    private NetManager NetManager => Service?.netManager; // underlying fields from NetService
    private NetDataWriter Writer => Service?.writer;
    private NetPeer ConnectedPeer => Service?.connectedPeer;
    private PlayerStatus LocalPlayerStatus => Service?.localPlayerStatus;
    private bool NetworkStarted => Service != null && Service.networkStarted;

    // ==== 性能调优参数（可后续迁移到统一 PerformanceTuner）====
    private const int CORPSE_INIT_ITEMS_PER_FRAME = 12; // 单帧最多处理未鉴定标记的物品数量
    private const int CORPSE_INIT_LOG_SAMPLE = 5;       // 每 5 个尸体输出一次详细生成日志
    private static int _corpseSpawnCounter = 0;
    private readonly Queue<(Inventory inv, int lootUid)> _pendingCorpseInit = new();


    public void Init()
    {
        Instance = this;
    }

    public void SpawnDeadLootboxAt(int aiId, int lootUid, Vector3 pos, Quaternion rot)
    {
        try
        {
            Debug.Log($"[LOOT][SPAWN][CLIENT] Begin aiId={aiId} lootUid={lootUid} pos={pos.x:F2},{pos.y:F2},{pos.z:F2}");
            AITool.TryClientRemoveNearestAICorpse(pos, 3.0f);

            var prefab = GetDeadLootPrefabOnClient(aiId);
            if (!prefab)
            {
                Debug.LogWarning("[LOOT] DeadLoot prefab not found on client, spawn aborted.");
                return;
            }
            else
            {
                Debug.Log($"[LOOT][SPAWN][CLIENT] PrefabResolved aiId={aiId} lootUid={lootUid} prefab={prefab.name}");
            }

            var go = Instantiate(prefab, pos, rot);
            var box = go ? go.GetComponent<InteractableLootbox>() : null;
            if (!box) return;

            var inv = box.Inventory;
            if (!inv)
            {
                Debug.LogWarning("[Client DeadLootBox Spawn] Inventory is null!");
                return;
            }

            WorldLootPrime.PrimeIfClient(box);

            // --- 新增：客户端也立即赋予 CorpseTag（此前仅服务器端赋值，导致客户端检测不到是尸体箱） ---
            try
            {
                if (aiId != 0)
                {
                    var tagComp = go.GetComponent<CorpseTag>();
                    if (!tagComp) tagComp = go.AddComponent<CorpseTag>();
                    tagComp.AiId = aiId;
                    Debug.Log($"[LOOT][CORPSE][REG] ClientTag aiId={aiId} lootUid={lootUid} invHash={inv.GetHashCode()}");
                    // 注册到全局尸体箱映射，供快捷键检测回退使用
                    // 显式转换 Inventory 类型以匹配注册表泛型键
                    CorpseLootRegistry.Register(aiId, lootUid, inv as ItemStatsSystem.Inventory, box);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[LOOT][CORPSE][REG] ClientTag assign failed: " + e.Message);
            }

            // 用主机广播的 pos 注册 posKey → inv（旧兜底仍保留）
            var dict = InteractableLootbox.Inventories;
            if (dict != null)
            {
                var correctKey = LootManager.ComputeLootKeyFromPos(pos);
                var wrongKey = -1;
                foreach (var kv in dict)
                    if (kv.Value == inv && kv.Key != correctKey)
                    {
                        wrongKey = kv.Key;
                        break;
                    }

                if (wrongKey != -1) dict.Remove(wrongKey);
                dict[correctKey] = inv;
            }

            //稳定 ID → inv
            if (lootUid >= 0)
            {
                LootManager.Instance._cliLootByUid[lootUid] = inv;
                LootSearchWorldGate.RegisterAuthoritativeLoot(inv);
            }

            // 若快照先到，这里优先吃缓存
            if (lootUid >= 0 && LootManager.Instance._pendingLootStatesByUid.TryGetValue(lootUid, out var pack))
            {
                LootManager.Instance._pendingLootStatesByUid.Remove(lootUid);
                Debug.Log($"[LOOT][STATE][CLIENT] Applying cached snapshot lootUid={lootUid} items={pack.Item2.Count}");

                COOPManager.LootNet._applyingLootState = true;
                try
                {
                    var cap = Mathf.Clamp(pack.capacity, 1, 128);
                    inv.Loading = true; // ★ 进入批量
                    inv.SetCapacity(cap);

                    for (var i = inv.Content.Count - 1; i >= 0; --i)
                    {
                        Item removed;
                        inv.RemoveAt(i, out removed);
                        try
                        {
                            if (removed) Destroy(removed.gameObject);
                        }
                        catch
                        {
                        }
                    }

                    foreach (var (p, snap) in pack.Item2)
                    {
                        var item = ItemTool.BuildItemFromSnapshot(snap);
                        if (item) inv.AddAt(item, p);
                    }
                }
                finally
                {
                    inv.Loading = false; // ★ 结束批量
                    COOPManager.LootNet._applyingLootState = false;
                }

                WorldLootPrime.PrimeIfClient(box);
                Debug.Log($"[LOOT][SPAWN][CLIENT] Finished from cache lootUid={lootUid}");
                return; // 吃完缓存就不再发请求
            }

            // 正常路径：请求一次状态 + 超时兜底
            COOPManager.LootNet.Client_RequestLootState(inv);
            Debug.Log($"[LOOT][STATE][CLIENT] Requested loot state lootUid={lootUid} aiId={aiId}");
            StartCoroutine(LootManager.Instance.ClearLootLoadingTimeout(inv, 1.5f));

            // ★ 客户端去重清理：延迟几帧后只移除“持续空且未登记稳定ID且无有效CorpseTag”的重复空壳
            Client_CleanupNearbyDuplicateLootboxes(pos, inv, 3.2f);
        }
        catch (Exception e)
        {
            Debug.LogError("[LOOT] SpawnDeadLootboxAt failed: " + e);
        }
    }

    private void Client_CleanupNearbyDuplicateLootboxes(Vector3 pos, Inventory primaryInv, float radius)
    {
        StartCoroutine(Client_CleanupNearbyDuplicateLootboxesLater(pos, primaryInv, radius));
    }

    private System.Collections.IEnumerator Client_CleanupNearbyDuplicateLootboxesLater(Vector3 pos, Inventory primaryInv, float radius)
    {
        // 等待 3 帧，给稳定 lootUid 注册与 CorpseTag 赋值时间，避免误删真正的尸体箱
        for (int f = 0; f < 3; f++) yield return null;

        int removed = 0; int scanned = 0; int skippedTagged = 0; int skippedHasUid = 0; int skippedNonEmpty = 0;
        try
        {
            var boxes = GameObject.FindObjectsOfType<InteractableLootbox>();
            foreach (var b in boxes)
            {
                if (!b || !b.Inventory || ReferenceEquals(b.Inventory, primaryInv)) continue;
                var d = Vector3.Distance(b.transform.position, pos);
                if (d > radius) continue;
                scanned++;

                var inv = b.Inventory;
                bool hasUid = false;
                try
                {
                    foreach (var kv in LootManager.Instance._cliLootByUid)
                    {
                        if (kv.Value == inv) { hasUid = true; break; }
                    }
                }
                catch { }

                bool empty = true;
                var content = inv.Content;
                for (int i = 0; i < content.Count; ++i)
                    if (content[i] != null) { empty = false; break; }

                var tag = b.GetComponent<CorpseTag>();
                // 允许任何非 0 aiId (含负数) 视为有效尸体箱，避免被当成重复空壳销毁
                bool isCorpseTagged = tag && tag.AiId != 0;

                // 只移除：持续空 && 未登记稳定ID && (无CorpseTag 或 tag.AiId==0)
                if (empty && !hasUid && !isCorpseTagged)
                {
                    Debug.Log($"[LOOT][SPAWN][CLIENT][CLEANUP] remove empty duplicate (noUid/noTag) hash={b.GetHashCode()} pos={b.transform.position.x:F2},{b.transform.position.y:F2},{b.transform.position.z:F2}");
                    try { Destroy(b.gameObject); removed++; } catch { }
                    continue;
                }

                if (!empty) { skippedNonEmpty++; continue; }
                if (hasUid) { skippedHasUid++; continue; }
                if (isCorpseTagged) { skippedTagged++; continue; }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[LOOT][SPAWN][CLIENT] Cleanup scan failed: " + e.Message);
        }

        Debug.Log($"[LOOT][SPAWN][CLIENT] Cleanup summary scanned={scanned} removed={removed} skippedNonEmpty={skippedNonEmpty} skippedHasUid={skippedHasUid} skippedTagged={skippedTagged}");
    }


    private GameObject GetDeadLootPrefabOnClient(int aiId)
    {
        // 1) 首选：死亡 CMC 上的 private deadLootBoxPrefab
        try
        {
            // 修正：负 aiId 亦为合法分配，使用 !=0
            if (aiId != 0 && AITool.aiById.TryGetValue(aiId, out var cmc) && cmc)
            {
                Debug.LogWarning($"[SpawnDeadloot] AiID:{cmc.GetComponent<NetAiTag>().aiId}");
                if (cmc.deadLootBoxPrefab.gameObject == null) Debug.LogWarning("[SPawnDead] deadLootBoxPrefab.gameObject null!");


                if (cmc != null)
                {
                    var obj = cmc.deadLootBoxPrefab.gameObject;
                    if (obj) return obj;
                }
                else
                {
                    Debug.LogWarning("[SPawnDead] cmc is null!");
                }
            }
        }
        catch
        {
        }

        // 2) 兜底：沿用你现有逻辑（Main 或任意 CMC）
        try
        {
            var main = CharacterMainControl.Main;
            if (main)
            {
                var obj = main.deadLootBoxPrefab.gameObject;
                if (obj) return obj;
            }
        }
        catch
        {
        }

        try
        {
            var any = FindObjectOfType<CharacterMainControl>();
            if (any)
            {
                var obj = any.deadLootBoxPrefab.gameObject;
                if (obj) return obj;
            }
        }
        catch
        {
        }

        // 3) 最后兜底：尝试寻找到场景里任意已有的带 Inventory 的 InteractableLootbox 作为模板克隆
        try
        {
            var existing = GameObject.FindObjectsOfType<InteractableLootbox>();
            foreach (var b in existing)
            {
                if (!b || !b.Inventory) continue;
                var obj = b.gameObject;
                if (obj)
                {
                    Debug.Log("[LOOT][SPAWN][CLIENT] Fallback reuse existing lootbox template aiId=" + aiId);
                    return obj;
                }
            }
        }
        catch { }

        Debug.LogWarning("[LOOT][SPAWN][CLIENT] Prefab resolution failed (aiId=" + aiId + ")");
        return null;
    }

    public void Server_OnDeadLootboxSpawned(InteractableLootbox box, CharacterMainControl whoDied)
    {
        if (!IsServer || box == null) return;
        try
        {
            var inv = box.Inventory;
            var aiId = 0;
            if (whoDied)
            {
                var tag = whoDied.GetComponent<NetAiTag>();
                if (tag != null) aiId = tag.aiId;
                if (aiId == 0)
                {
                    foreach (var kv in AITool.aiById)
                    {
                        if (kv.Value == whoDied)
                        {
                            aiId = kv.Key;
                            break;
                        }
                    }
                }
            }

            // 额外防护：如果确认为 AI 实体但仍解析不到 aiId（=0），直接撤销该生成，避免产生“玩家遗失物”样式空箱
            bool isAiEntity = false;
            try
            {
                if (whoDied)
                {
                    isAiEntity = whoDied.GetComponent<AICharacterController>() != null || whoDied.GetComponent<NetAiTag>() != null;
                }
            }
            catch { }

            if (isAiEntity && aiId == 0)
            {
                Debug.LogWarning("[LOOT][CORPSE] Abort spawn: AI corpse without aiId (aiId=0) — prevent stray non-AI lootbox.");
                try
                {
                    // 仅在箱为空或无有效物品内容时销毁，避免误删环境箱
                    var empty = inv == null || inv.Content.Count == 0;
                    if (empty && box.gameObject) Destroy(box.gameObject);
                }
                catch { }
                return;
            }

            // 精简：若已有该 aiId 的尸体箱，直接忽略后续重复生成以避免双生（不再合并迁移）
            if (aiId != 0 && _srvAiCorpseInvByAiId.TryGetValue(aiId, out var existingInvSimple) && existingInvSimple && inv && existingInvSimple != inv)
            {
                Debug.Log($"[LOOT][CORPSE][DUP-SKIP] aiId={aiId} existingInvHash={existingInvSimple.GetHashCode()} newInvHash={inv.GetHashCode()} -> ignore new corpse box");
                try { if (box && box.gameObject) Destroy(box.gameObject); } catch { }
                return;
            }

            if (aiId != 0 && _srvAiCorpseInvByAiId.TryGetValue(aiId, out var sameInv) && sameInv && inv == sameInv)
            {
                Debug.Log($"[LOOT][CORPSE] Duplicate spawn suppressed aiId={aiId}");
                COOPManager.LootNet.Server_SendLootboxState(null, sameInv);
                return;
            }

            // 分配或复用稳定ID（含冲突再生成）
            int lootUid;
            if (inv && _srvLootUidByInv.TryGetValue(inv, out var reuseUid))
            {
                lootUid = reuseUid;
                Debug.Log($"[LOOT][CORPSE] Reuse lootUid={lootUid} aiId={aiId}");
            }
            else
            {
                var candidate = LootManager.Instance.AllocateUniqueLootUid(inv);
                if (inv && LootManager.Instance._srvLootByUid.TryGetValue(candidate, out var existedInv) && existedInv && existedInv != inv)
                {
                    Debug.Log($"[LOOT][CORPSE][REGEN] lootUid collision candidate={candidate} oldInvHash={existedInv.GetHashCode()} newInvHash={inv.GetHashCode()} -> realloc");
                    candidate = LootManager.Instance.AllocateUniqueLootUid(inv);
                }
                lootUid = candidate;
                if (inv)
                {
                    LootManager.Instance._srvLootByUid[lootUid] = inv;
                    _srvLootUidByInv[inv] = lootUid;
                    LootManager.Instance.Server_ForceRegisterLootbox(box, inv);
                }
            }

            if (aiId != 0 && inv && !_srvAiCorpseInvByAiId.ContainsKey(aiId)) _srvAiCorpseInvByAiId[aiId] = inv;

            // 为该尸体箱打上 CorpseTag，便于后续补偿与去重（如果预制体上已有则复用）
            try
            {
                if (box && aiId != 0)
                {
                    var tagComp = box.GetComponent<CorpseTag>();
                    if (!tagComp) tagComp = box.gameObject.AddComponent<CorpseTag>();
                    tagComp.AiId = aiId;
                    // 清理同 AI 已存在的重复空箱（只保留当前这一个）
                    try { CleanDuplicateCorpseBoxes(aiId, box); } catch { }
                }
            }
            catch { }

            if (inv)
            {
                inv.NeedInspection = true;
                try { Traverse.Create(inv).Field<bool>("hasBeenInspectedInLootBox").Value = false; } catch { }
                for (var i = 0; i < inv.Content.Count; ++i)
                {
                    var it = inv.GetItemAt(i);
                    if (it) it.Inspected = false;
                }
            }

            // 广播尸体箱生成
            Writer.Reset();
            Writer.Put((byte)Op.DEAD_LOOT_SPAWN);
            Writer.Put(SceneManager.GetActiveScene().buildIndex);
            Writer.Put(aiId);
            Writer.Put(lootUid);
            Writer.PutV3cm(box.transform.position);
            Writer.PutQuaternion(box.transform.rotation);
            NetManager.SendToAll(Writer, DeliveryMethod.ReliableOrdered);
            _corpseSpawnCounter++;
            if (_corpseSpawnCounter % CORPSE_INIT_LOG_SAMPLE == 1)
            {
                Debug.Log($"[LOOT][DEAD_LOOT_SPAWN][DETAIL] aiId={aiId} lootUid={lootUid} pos={box.transform.position.x:F2},{box.transform.position.y:F2},{box.transform.position.z:F2} items={(inv?inv.Content.Count:0)} invHash={(inv?inv.GetHashCode():0)}");
            }
            else
            {
                Debug.Log($"[LOOT][DEAD_LOOT_SPAWN] aiId={aiId} lootUid={lootUid} items={(inv?inv.Content.Count:0)}");
            }

            if (EAGER_BROADCAST_LOOT_STATE_ON_SPAWN)
                StartCoroutine(RebroadcastDeadLootStateAfterFill(box, aiId, lootUid, inv ? inv.Content.Count : 0));

            // 分帧延迟初始化：避免击杀瞬间逐尸体遍历所有物品造成卡顿
            if (inv)
            {
                _pendingCorpseInit.Enqueue((inv, lootUid));
                if (_pendingCorpseInit.Count == 1) StartCoroutine(DeferredCorpseInitLoop());
            }

            // 扩展清理：补偿或原生注册完成后，移除附近 3m 内的未标记空箱（可能由早期逻辑或环境产生的占位）
            try
            {
                ExtendedCorpseCleanup(aiId, box.transform.position, box);
            }
            catch { }
        }
        catch (Exception e)
        {
            Debug.LogError("[LOOT] Server_OnDeadLootboxSpawned failed: " + e);
        }
    }

    // 分帧执行：每帧处理有限数量物品，设置 NeedInspection / Inspected=false
    private IEnumerator DeferredCorpseInitLoop()
    {
        while (_pendingCorpseInit.Count > 0)
        {
            var budget = CORPSE_INIT_ITEMS_PER_FRAME;
            // 本轮可能一次处理多个尸体；预算不足则留到下一帧
            while (budget > 0 && _pendingCorpseInit.Count > 0)
            {
                var (inv, lootUid) = _pendingCorpseInit.Peek();
                if (!inv)
                {
                    _pendingCorpseInit.Dequeue();
                    continue;
                }

                // 如果未设置 NeedInspection，先设置（只做一次）
                if (!inv.NeedInspection)
                {
                    try { inv.NeedInspection = true; } catch { }
                    try { Traverse.Create(inv).Field<bool>("hasBeenInspectedInLootBox").Value = false; } catch { }
                }

                // 逐物品置未鉴定（分片）
                var doneAll = true;
                try
                {
                    for (int i = 0; i < inv.Content.Count && budget > 0; ++i)
                    {
                        var it = inv.GetItemAt(i);
                        if (it && it.Inspected)
                        {
                            it.Inspected = false;
                            budget--; // 消耗预算
                        }
                    }
                    // 简单判定：没有任何已鉴定物品视为完成
                    for (int i = 0; i < inv.Content.Count; ++i)
                    {
                        var it = inv.GetItemAt(i);
                        if (it && it.Inspected)
                        {
                            doneAll = false;
                            break;
                        }
                    }
                }
                catch { }

                if (doneAll)
                {
                    _pendingCorpseInit.Dequeue();
                    Debug.Log($"[LOOT][CORPSE][INIT-DONE] lootUid={lootUid} items={inv.Content.Count}");
                }
                else
                {
                    // 未完成，留到下一帧继续；打一个轻量心跳日志（采样）
                    if (Time.frameCount % 60 == 0)
                        Debug.Log($"[LOOT][CORPSE][INIT-PROGRESS] lootUid={lootUid} remaining>0");
                    break; // 跳出内部 while，进入 yield 等待下一帧
                }
            }
            yield return null; // 下一帧继续
        }
    }

    // 查询某 AI 是否已有稳定尸体箱（用于补偿逻辑精确判断）
    public bool Server_HasCorpseForAi(int aiId)
    {
        if (aiId == 0) return false;
        return _srvAiCorpseInvByAiId.ContainsKey(aiId);
    }

    // 增强：加入 aiId 以便在空箱等待期间做“迟滞填充合并”(Late Swap)——扫描附近出现的已填充箱并触发合并逻辑
    public IEnumerator RebroadcastDeadLootStateAfterFill(InteractableLootbox box, int aiId, int lootUid, int initialCount)
    {
        if (!EAGER_BROADCAST_LOOT_STATE_ON_SPAWN) yield break;
        // 稀疏轮询 + 提前退出：减少大量空尸体产生时的每帧循环开销
        // 策略：初始等待 2 帧 -> 若仍为空，每 0.5s 检查一次，最多 10s；首个物品出现立即广播
        yield return null; yield return null;
        if (!box || !box.Inventory) yield break;
        var inv = box.Inventory;
        if (initialCount > 0) yield break; // 初始已有物品，不需要额外广播

        const float MAX_WAIT = 10f;          // 从 30s 缩短，提高高尸体密度场景性能
        const float CHECK_INTERVAL = 0.5f;    // 改为基于时间的稀疏检查
        var start = Time.time;
        var nextCheck = Time.time;
        var checks = 0;

        bool lateSwapDone = false; // 避免重复执行 late swap
        while (inv && inv.Content.Count == 0 && Time.time - start < MAX_WAIT)
        {
            if (Time.time >= nextCheck)
            {
                checks++;
                if (checks % 4 == 1) // 每 4 次 (~2 秒) 打一次日志心跳
                    Debug.Log($"[LOOT][STATE][SERVER-WAIT-CORPSE] lootUid={lootUid} emptyFor={(Time.time-start):F1}s checks={checks}");
                nextCheck += CHECK_INTERVAL;
                if (inv.Content.Count > 0) break;

                // Late Swap 条件：等待至少 1 秒且当前箱仍为空，且尚未执行过；尝试找到附近已填充但未注册为该 AI 尸体的箱
                if (!lateSwapDone && Time.time - start > 1f && aiId > 0)
                {
                    try
                    {
                        // 近距离 3m 半径内搜索
                        var all = GameObject.FindObjectsOfType<InteractableLootbox>();
                        InteractableLootbox candidate = null;
                        float best = 9f; // 3m^2
                        foreach (var b in all)
                        {
                            if (!b || b == box) continue;
                            var binv = b.Inventory; if (binv == null) continue;
                            int items = 0; try { items = binv.Content.Count; } catch { }
                            if (items <= 0) continue; // 需要已填充
                            // 不接受已经是该 AI 尸体标记的箱（那应该是我们自己）
                            var tag = b.GetComponent<CorpseTag>();
                            if (tag && tag.AiId != 0 && tag.AiId != aiId) continue; // 属于其他 AI
                            // 距离判断
                            var d2 = (b.transform.position - box.transform.position).sqrMagnitude;
                            if (d2 < best)
                            {
                                best = d2; candidate = b;
                            }
                        }

                        if (candidate)
                        {
                            lateSwapDone = true; // 标记避免重复
                            Debug.Log($"[LOOT][CORPSE][LATE-SCAN] lootUid={lootUid} aiId={aiId} foundFilledCandidate items={(candidate.Inventory?candidate.Inventory.Content.Count:0)} distSqr={best:F2} -> trigger merge");
                            // 触发标准重复生成入口，利用现有 Case A 合并逻辑迁移物品并销毁 candidate
                            CharacterMainControl cmc = null; try { AITool.aiById.TryGetValue(aiId, out cmc); } catch { }
                            try { Server_OnDeadLootboxSpawned(candidate, cmc); } catch { }
                            // 合并后 inv 可能已拥有物品（迁移完成），跳出循环广播更新
                            if (inv && inv.Content.Count > 0) break;
                        }
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[LOOT][CORPSE][LATE-SCAN] aiId={aiId} lootUid={lootUid} scanException: {e.Message}");
                    }
                }
            }
            yield return null; // 保持轻量：不做逐帧逻辑
        }

        if (inv && inv.Content.Count > 0)
        {
            COOPManager.LootNet.Server_SendLootboxState(null, inv);
            Debug.Log($"[LOOT][STATE][SERVER-REBROADCAST-FILL] lootUid={lootUid} items={inv.Content.Count} wait={(Time.time-start):F2}s checks={checks}");
        }
        else if (inv)
        {
            Debug.Log($"[LOOT][STATE][SERVER-REBROADCAST-GIVEUP] lootUid={lootUid} still empty after {MAX_WAIT:F1}s checks={checks}");
        }
    }


    public void Server_OnDeadLootboxSpawned(InteractableLootbox box)
    {
        if (!IsServer || box == null) return;
        try
        {
            var inv = box.Inventory;
            int lootUid;
            if (inv && _srvLootUidByInv.TryGetValue(inv, out var reuseUid))
            {
                lootUid = reuseUid;
            }
            else
            {
                lootUid = LootManager.Instance.AllocateUniqueLootUid(inv);
                if (inv)
                {
                    LootManager.Instance._srvLootByUid[lootUid] = inv;
                    _srvLootUidByInv[inv] = lootUid;
                    LootManager.Instance.Server_ForceRegisterLootbox(box, inv);
                }
            }

            if (inv) LootManager.Instance.Server_MuteLoot(inv, 2.0f);

            Writer.Reset();
            Writer.Put((byte)Op.DEAD_LOOT_SPAWN);
            Writer.Put(SceneManager.GetActiveScene().buildIndex);
            Writer.Put(0); // aiId=0 非AI场景
            Writer.Put(lootUid);
            Writer.PutV3cm(box.transform.position);
            Writer.PutQuaternion(box.transform.rotation);
            NetManager.SendToAll(Writer, DeliveryMethod.ReliableOrdered);
            Debug.Log($"[LOOT][DEAD_LOOT_SPAWN] Non-AI spawn lootUid={lootUid} pos={box.transform.position.x:F2},{box.transform.position.y:F2},{box.transform.position.z:F2} items={(inv?inv.Content.Count:0)} invHash={(inv?inv.GetHashCode():0)}");

            if (EAGER_BROADCAST_LOOT_STATE_ON_SPAWN && inv) COOPManager.LootNet.Server_SendLootboxState(null, inv);
        }
        catch (Exception e)
        {
            Debug.LogError("[LOOT] Server_OnDeadLootboxSpawned failed: " + e);
        }
    }

    // 仅服务器调用：清理同一 AI 的重复尸体箱（空的或没有内容的占位箱）
    private void CleanDuplicateCorpseBoxes(int aiId, InteractableLootbox primary)
    {
        // 允许负 aiId 参与重复清理，仅 aiId==0 视为非 AI
        if (!IsServer || aiId == 0 || !primary) return;
        try
        {
            var all = GameObject.FindObjectsOfType<InteractableLootbox>();
            int kept = 0;
            foreach (var b in all)
            {
                if (!b || b == primary) continue;
                var tag = b.GetComponent<CorpseTag>();
                if (tag == null || tag.AiId != aiId) continue;
                var inv = b.Inventory;
                bool empty = inv == null || inv.Content.Count == 0;
                // 销毁除第一个以外的箱；若非空但出现重复也销毁（避免显示 2 个有/无内容混合）
                if (kept == 0)
                {
                    // 第一个已经是 primary，不会进入这里
                    continue;
                }
                Debug.Log($"[LOOT][CORPSE] Cleanup duplicate corpse box aiId={aiId} empty={empty} invHash={(inv?inv.GetHashCode():0)} go={b.GetHashCode()}");
                try { Destroy(b.gameObject); } catch { }
            }
        }
        catch { }
    }

    // 扩展：清理附近没有 CorpseTag 或内容为空的非主尸体箱，避免“多个模型只有一个有物品”现象
    private void ExtendedCorpseCleanup(int aiId, Vector3 center, InteractableLootbox primary)
    {
        if (!IsServer || primary == null) return;
        const float radius = 3.2f; // 略大于探测半径
        float r2 = radius * radius;
        try
        {
            var all = GameObject.FindObjectsOfType<InteractableLootbox>();
            foreach (var b in all)
            {
                if (!b || b == primary) continue;
                var d2 = (b.transform.position - center).sqrMagnitude;
                if (d2 > r2) continue;

                var tag = b.GetComponent<CorpseTag>();
                var inv = b.Inventory;
                bool empty = inv == null || inv.Content.Count == 0;

                // 规则：同 AI 且不是 primary -> 已由 CleanDuplicateCorpseBoxes 处理；不同AI标记不动；无CorpseTag且空 -> 清理；无CorpseTag且非空但与 primary 距离近可能是环境箱，保留但可考虑改名(暂不处理)
                if (tag && aiId != 0 && tag.AiId == aiId && b != primary)
                {
                    Debug.Log($"[LOOT][CORPSE][EXT] destroy secondary tagged corpse aiId={aiId} invHash={(inv?inv.GetHashCode():0)}");
                    try { Destroy(b.gameObject); } catch { }
                    continue;
                }

                if ((!tag || tag.AiId == 0) && empty)
                {
                    Debug.Log($"[LOOT][CORPSE][EXT] destroy nearby empty untagged box aiId={aiId} invHash={(inv?inv.GetHashCode():0)}");
                    try { Destroy(b.gameObject); } catch { }
                    continue;
                }
            }
        }
        catch { }
    }
}