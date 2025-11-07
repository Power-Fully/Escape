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
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using Duckov.UI;
using Duckov.Utilities;
using ItemStatsSystem;
using UnityEngine;
using UnityEngine.SceneManagement;
using LiteNetLib;
using LiteNetLib.Utils;
using static EscapeFromDuckovCoopMod.LootNet;
using Object = UnityEngine.Object;

namespace EscapeFromDuckovCoopMod;

public static class LootUiGuards
{
    [ThreadStatic] public static int InLootAddAtDepth;
    [ThreadStatic] public static int BlockNextSendToInventory;
    public static bool InLootAddAt => InLootAddAtDepth > 0;
}

internal static class LootSearchWorldGate
{
    private static readonly Dictionary<Inventory, bool> _world = new();
    private static readonly HashSet<Inventory> _authoritative = new();

    private static MemberInfo _miNeedInspection;

    public static void EnsureWorldFlag(Inventory inv)
    {
        if (inv) _world[inv] = true; // 只缓存 true避免一次误判把容器永久当“非世界”
    }

    public static bool IsWorldLootByInventory(Inventory inv)
    {
        if (!inv) return false;
        if (_world.TryGetValue(inv, out var yes) && yes) return true;

        // 动态匹配（不缓存 false）
        try
        {
            var boxes = Object.FindObjectsOfType<InteractableLootbox>(true);
            foreach (var b in boxes)
            {
                if (!b) continue;
                if (b.Inventory == inv)
                {
                    var isWorld = b.GetComponent<LootBoxLoader>() != null;
                    if (isWorld) _world[inv] = true;
                    return isWorld;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    public static bool ShouldBypassWorldLoot(Inventory inv)
    {
        var mod = ModBehaviourF.Instance;
        if (mod == null || !mod.IsClient) return false;
        if (!mod.Client_StandaloneWorldLoot) return false;
        if (!IsWorldLootByInventory(inv)) return false;

        if (_authoritative.Contains(inv)) return false;

        return true;
    }

    public static void RegisterAuthoritativeLoot(Inventory inv)
    {
        if (inv) _authoritative.Add(inv);
    }

    internal static bool GetNeedInspection(Inventory inv)
    {
        if (inv == null) return false;
        try
        {
            var m = FindNeedInspectionMember(inv.GetType());
            if (m is FieldInfo fi) return (bool)(fi.GetValue(inv) ?? false);
            if (m is PropertyInfo pi) return (bool)(pi.GetValue(inv) ?? false);
        }
        catch
        {
        }

        return false;
    }

    private static MemberInfo FindNeedInspectionMember(Type t)
    {
        if (_miNeedInspection != null) return _miNeedInspection;
        _miNeedInspection = (MemberInfo)t.GetField("NeedInspection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                            ?? t.GetProperty("NeedInspection", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return _miNeedInspection;
    }

    internal static void TrySetNeedInspection(Inventory inv, bool v)
    {
        if (!inv) return;
        inv.NeedInspection = v;
    }


    internal static void ForceTopLevelUninspected(Inventory inv)
    {
        if (inv == null) return;
        try
        {
            foreach (var it in inv)
            {
                if (!it) continue;
                try
                {
                    it.Inspected = false;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}

internal static class WorldLootPrime
{
    public static void PrimeIfClient(InteractableLootbox lb)
    {
        var mod = ModBehaviourF.Instance;
        if (mod == null || mod.IsServer) return;
        if (!lb) return;

        var inv = lb.Inventory;
        if (!inv) return;

        // 把它标记成“世界容器”（只缓存 true，避免误判成 false）
        LootSearchWorldGate.EnsureWorldFlag(inv);

        // 已经是需搜索就别重复改（幂等）
        var need = false;
        try
        {
            need = inv.NeedInspection;
        }
        catch
        {
        }

        if (need) return;

        try
        {
            lb.needInspect = true;
        }
        catch
        {
        }

        try
        {
            inv.NeedInspection = true;
        }
        catch
        {
        }

        // 只把顶层物品置为未鉴定即可（Inventory 可 foreach）
        try
        {
            foreach (var it in inv)
            {
                if (!it) continue;
                try
                {
                    it.Inspected = false;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}

internal static class DeadLootSpawnContext
{
    [ThreadStatic] public static CharacterMainControl InOnDead;
}

public static class LootboxDetectUtil
{
    public static bool IsPrivateInventory(Inventory inv)
    {
        if (inv == null) return false;
        if (ReferenceEquals(inv, PlayerStorage.Inventory)) return true; // 仓库
        if (ReferenceEquals(inv, PetProxy.PetInventory)) return true; // 宠物包
        return false;
    }

    public static bool IsLootboxInventory(Inventory inv)
    {
        if (inv == null) return false;
        if (IsPrivateInventory(inv)) return false;

        // 1) 直接在全局字典中判定（O(n) 但不触发场景扫描）
        try
        {
            var dict = InteractableLootbox.Inventories;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    if (kv.Value != null && ReferenceEquals(kv.Value, inv))
                        return true;
                }
            }
        }
        catch { }

        // 2) 使用缓存：每帧至多一次 EnsureBuilt，避免多次 FindObjectsOfType
        try
        {
            LootboxCache.EnsureBuilt();
            if (LootboxCache.IsLootboxInventoryCached(inv)) return true;
        }
        catch { }

        // 不再进行额外的 Object.FindObjectsOfType 扫描（性能优化）
        return false;
    }
}

// 帧末统一广播调度：避免同帧多次 IsLootboxInventory 场景扫描 & 重复全量广播
internal enum DeferredInvEventType : byte
{
    AddAt = 1,
    AddItem = 2,
    RemoveAt = 3,
    Split = 4,
    Sort = 5,
    Reorder = 6,
}

internal struct DeferredInvEvent
{
    public Inventory inv;
    public DeferredInvEventType type;
    public int firstFrame;
    public int lastFrame;
    public int count;
}

internal static class DeferredLootboxDispatcher
{
    private static readonly Dictionary<Inventory, DeferredInvEvent> _events = new();
    private static int _recordFrame = -1;
    private static DispatcherBehaviour _beh;
    private const string GO_NAME = "__DeferredLootboxDispatcher";

    internal static void EnsureBehaviour()
    {
        if (_beh) return;
        var go = GameObject.Find(GO_NAME) ?? new GameObject(GO_NAME);
        Object.DontDestroyOnLoad(go);
        _beh = go.GetComponent<DispatcherBehaviour>();
        if (!_beh) _beh = go.AddComponent<DispatcherBehaviour>();
    }

    internal static void Enqueue(Inventory inv, DeferredInvEventType type)
    {
        if (!inv) return;
        EnsureBehaviour();
        var f = Time.frameCount;
        if (_recordFrame != f && _events.Count > 0)
        {
            // 上一帧未 flush（极罕），强制刷新
            ForceFlush();
        }
        _recordFrame = f;

        if (_events.TryGetValue(inv, out var e))
        {
            e.lastFrame = f;
            e.count++;
            if (IsStronger(type, e.type)) e.type = type;
            _events[inv] = e;
        }
        else
        {
            _events[inv] = new DeferredInvEvent
            {
                inv = inv,
                type = type,
                firstFrame = f,
                lastFrame = f,
                count = 1
            };
        }
    }

    private static bool IsStronger(DeferredInvEventType newer, DeferredInvEventType older)
    {
        int Rank(DeferredInvEventType t) => t switch
        {
            DeferredInvEventType.RemoveAt => 3,
            DeferredInvEventType.Sort => 3,
            DeferredInvEventType.AddAt => 2,
            DeferredInvEventType.AddItem => 2,
            DeferredInvEventType.Split => 2,
            DeferredInvEventType.Reorder => 2,
            _ => 1
        };
        return Rank(newer) > Rank(older);
    }

    internal static void LateFlush()
    {
        if (_events.Count == 0) return;
        var flushFrame = Time.frameCount;
        try { LootboxCache.EnsureBuilt(); } catch { }

        foreach (var kv in _events)
        {
            var ev = kv.Value;
            var inv = ev.inv;
            if (!inv) continue;
            if (!LootboxCache.IsLootboxInventoryCached(inv)) continue;
            if (LootboxDetectUtil.IsPrivateInventory(inv)) continue;
            if (LootManager.Instance && LootManager.Instance.Server_IsLootMuted(inv)) continue;

            var mod = ModBehaviourF.Instance;
            if (mod && mod.IsServer)
            {
                COOPManager.LootNet.Server_SendLootboxState(null, inv);
                Debug.Log($"[LOOT][DEFER][SERVER] frame={flushFrame} type={ev.type} inv={inv.GetHashCode()} events={ev.count}");
            }
            else if (mod && mod.IsClient)
            {
                Debug.Log($"[LOOT][DEFER][CLIENT] frame={flushFrame} type={ev.type} inv={inv.GetHashCode()} events={ev.count}");
            }
        }

        _events.Clear();
    }

    internal static void ForceFlush()
    {
        try { LateFlush(); } catch { }
    }

    private class DispatcherBehaviour : MonoBehaviour
    {
        private void LateUpdate() => LateFlush();
    }
}

public class LootManager : MonoBehaviour
{
    public static LootManager Instance;

    // static 计数器防止脚本重挂载导致重复从 1 开始
    private static int _nextLootUidStatic = 1;
    private static readonly object _lootUidLock = new();

    // 客户端：uid -> inv
    public readonly Dictionary<int, Inventory> _cliLootByUid = new();
    public readonly Dictionary<uint, (Inventory inv, int pos)> _cliPendingReorder = new();
    public readonly Dictionary<uint, PendingTakeDest> _cliPendingTake = new();
    public readonly Dictionary<int, (int capacity, List<(int pos, ItemSnapshot snap)>)> _pendingLootStatesByUid = new();

    // 服务器：uid -> inv
    public readonly Dictionary<int, Inventory> _srvLootByUid = new();
    public readonly Dictionary<Inventory, float> _srvLootMuteUntil = new(new RefEq<Inventory>());

    private NetService Service => NetService.Instance;
    private bool IsServer => Service != null && Service.IsServer;

    public void Init()
    {
        Instance = this;
        Debug.Log($"[LOOT][INIT] LootManager init next={_nextLootUidStatic}");
        LootboxCache.Initialize();
        // 异步预热：分帧扫描所有 InteractableLootbox，减少进图首帧卡顿
        LootboxCache.StartWarmup(this);
    }

    public int AllocateUniqueLootUid(Inventory inv = null)
    {
        for (int attempt = 0; attempt < 2048; attempt++)
        {
            int candidate;
            lock (_lootUidLock)
            {
                candidate = _nextLootUidStatic++;
                if (_nextLootUidStatic < 0) _nextLootUidStatic = 1; // 溢出保护
            }
            if (candidate < 0) continue;
            if (_srvLootByUid.ContainsKey(candidate))
            {
                Debug.Log($"[LOOT][UID][ALLOC] collision candidate={candidate} attempt={attempt}");
                continue;
            }
            Debug.Log($"[LOOT][UID][ALLOC] ok candidate={candidate} invHash={(inv?inv.GetHashCode():0)}");
            return candidate;
        }
        var fb = (int)(DateTime.UtcNow.Ticks & 0x7FFFFFFF);
        if (!_srvLootByUid.ContainsKey(fb)) return fb;
        Debug.LogWarning("[LOOT][UID] Exhausted attempts, fallback=0");
        return 0;
    }

    public int ComputeLootKey(Transform t)
    {
        if (!t) return -1;
        var v = t.position * 10f;
        return new Vector3Int(Mathf.RoundToInt(v.x), Mathf.RoundToInt(v.y), Mathf.RoundToInt(v.z)).GetHashCode();
    }

    public static int ComputeLootKeyFromPos(Vector3 pos)
    {
        var v = pos * 10f;
        return new Vector3Int(Mathf.RoundToInt(v.x), Mathf.RoundToInt(v.y), Mathf.RoundToInt(v.z)).GetHashCode();
    }

    public void PutLootId(NetDataWriter w, Inventory inv)
    {
        var scene = SceneManager.GetActiveScene().buildIndex;
        var posKey = -1;
        var instanceId = -1;

        var dict = InteractableLootbox.Inventories;
        if (inv != null && dict != null)
        {
            foreach (var kv in dict)
            {
                if (kv.Value == inv)
                {
                    posKey = kv.Key;
                    break;
                }
            }
        }

        if (inv != null && (posKey < 0 || instanceId < 0))
        {
            try
            {
                LootboxCache.EnsureBuilt();
                if (LootboxCache.TryGetBox(inv, out var box))
                {
                    posKey = ComputeLootKey(box.transform);
                    instanceId = box.GetInstanceID();
                }
                else
                {
                    foreach (var b in Object.FindObjectsOfType<InteractableLootbox>(true))
                    {
                        if (!b) continue;
                        if (b.Inventory == inv)
                        {
                            posKey = ComputeLootKey(b.transform);
                            instanceId = b.GetInstanceID();
                            LootboxCache.NoteLootboxInventory(inv, b);
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        var lootUid = -1;
        if (IsServer)
        {
            foreach (var kv in _srvLootByUid)
            {
                if (kv.Value == inv)
                {
                    lootUid = kv.Key;
                    break;
                }
            }
        }
        else
        {
            foreach (var kv in _cliLootByUid)
            {
                if (kv.Value == inv)
                {
                    lootUid = kv.Key;
                    break;
                }
            }
        }

        w.Put(scene); w.Put(posKey); w.Put(instanceId); w.Put(lootUid);
    }

    public IEnumerator ClearLootLoadingTimeout(Inventory inv, float seconds)
    {
        var t = 0f;
        while (inv && inv.Loading && t < seconds)
        {
            t += Time.deltaTime;
            yield return null;
        }
        if (inv && inv.Loading) inv.Loading = false;
    }

    public bool TryGetLootboxWorldPos(Inventory inv, out Vector3 pos)
    {
        pos = default;
        if (!inv) return false;
        LootboxCache.EnsureBuilt();
        if (LootboxCache.TryGetBox(inv, out var box) && box)
        {
            pos = box.transform.position;
            return true;
        }
        foreach (var b in Object.FindObjectsOfType<InteractableLootbox>(true))
        {
            if (!b) continue;
            if (b.Inventory == inv)
            {
                pos = b.transform.position;
                LootboxCache.NoteLootboxInventory(inv, b);
                return true;
            }
        }
        return false;
    }

    private bool TryResolveLootByHint(Vector3 posHint, out Inventory inv, float radius = 2.5f)
    {
        inv = null;
        LootboxCache.EnsureBuilt();
        var bestDist = float.MaxValue;
        foreach (var box in LootboxCache.EnumerateBoxes())
        {
            if (!box || box.Inventory == null) continue;
            var d = Vector3.Distance(box.transform.position, posHint);
            if (d < radius && d < bestDist)
            {
                bestDist = d;
                inv = box.Inventory;
            }
        }
        return inv != null;
    }

    public void KickLootTimeout(Inventory inv, float seconds = 1.5f) => StartCoroutine(ClearLootLoadingTimeout(inv, seconds));

    public static bool IsCurrentLootInv(Inventory inv)
    {
        var lv = LootView.Instance;
        return lv && inv && ReferenceEquals(inv, lv.TargetInventory);
    }

    public bool TryResolveLootById(int scene, int posKey, int iid, out Inventory inv)
    {
        inv = null;
        if (posKey != 0 && TryGetLootInvByKeyEverywhere(posKey, out inv)) return true;
        if (iid != 0)
        {
            try
            {
                LootboxCache.EnsureBuilt();
                foreach (var box in LootboxCache.EnumerateBoxes())
                {
                    if (!box) continue;
                    if (box.GetInstanceID() == iid && (scene < 0 || box.gameObject.scene.buildIndex == scene))
                    {
                        inv = box.Inventory;
                        if (inv)
                        {
                            LootboxCache.NoteLootboxInventory(inv, box);
                            return true;
                        }
                    }
                }
            }
            catch { }
        }
        return false;
    }

    public bool Server_TryResolveLootAggressive(int scene, int posKey, int iid, Vector3 posHint, out Inventory inv)
    {
        inv = null;
        if (TryResolveLootById(scene, posKey, iid, out inv)) return true;
        if (TryResolveLootByHint(posHint, out inv)) return true;

        LootboxCache.EnsureBuilt();
        InteractableLootbox best = null;
        float bestSqr = 9f; // 半径 3m
        foreach (var box in LootboxCache.EnumerateBoxes())
        {
            if (!box || !box.gameObject.activeInHierarchy) continue;
            if (scene >= 0 && box.gameObject.scene.buildIndex != scene) continue;
            var ds = (box.transform.position - posHint).sqrMagnitude;
            if (ds < bestSqr)
            {
                bestSqr = ds;
                best = box;
            }
        }
        if (!best) return false;
        inv = best.Inventory;
        if (!inv) return false;
        var dict = InteractableLootbox.Inventories;
        if (dict != null)
        {
            var key = ComputeLootKey(best.transform);
            dict[key] = inv;
        }
        LootboxCache.NoteLootboxInventory(inv, best);
        return true;
    }

    public void Server_HandleLootOpenRequest(NetPeer peer, NetPacketReader r)
    {
        if (!IsServer) return;
        var scene = r.GetInt();
        var posKey = r.GetInt();
        var iid = r.GetInt();
        var lootUid = -1;
        if (r.AvailableBytes >= 4) lootUid = r.GetInt();
        byte reqVer = 0;
        if (r.AvailableBytes >= 1) reqVer = r.GetByte();
        var posHint = Vector3.zero;
        if (r.AvailableBytes >= 12) posHint = r.GetV3cm();

        Inventory inv = null;
        if (lootUid >= 0) _srvLootByUid.TryGetValue(lootUid, out inv);
        if (LootboxDetectUtil.IsPrivateInventory(inv))
        {
            COOPManager.LootNet.Server_SendLootDeny(peer, "no_inv");
            return;
        }
        if (inv == null && !Server_TryResolveLootAggressive(scene, posKey, iid, posHint, out inv))
        {
            COOPManager.LootNet.Server_SendLootDeny(peer, "no_inv");
            return;
        }
        COOPManager.LootNet.Server_SendLootboxState(peer, inv);
    }

    public void NoteLootReorderPending(uint token, Inventory inv, int targetPos)
    {
        if (token != 0 && inv) _cliPendingReorder[token] = (inv, targetPos);
    }

    public static bool TryGetLootInvByKeyEverywhere(int posKey, out Inventory inv)
    {
        inv = null;

        // A) InteractableLootbox.Inventories
        var dictA = InteractableLootbox.Inventories;
        if (dictA != null && dictA.TryGetValue(posKey, out inv) && inv) return true;

        // B) LevelManager.LootBoxInventories
        try
        {
            var lm = LevelManager.Instance;
            var dictB = lm != null ? LevelManager.LootBoxInventories : null;
            if (dictB != null && dictB.TryGetValue(posKey, out inv) && inv)
            {
                // 顺手回填 A，保持一致
                try
                {
                    if (dictA != null) dictA[posKey] = inv;
                }
                catch
                {
                }

                return true;
            }
        }
        catch
        {
        }

        inv = null;
        return false;
    }


    public InteractableLootbox ResolveDeadLootPrefabOnServer()
    {
        var any = GameplayDataSettings.Prefabs;
        try
        {
            if (any != null && any.LootBoxPrefab_Tomb != null) return any.LootBoxPrefab_Tomb;
        }
        catch
        {
        }

        if (any != null) return any.LootBoxPrefab;

        return null; // 客户端收到 DEAD_LOOT_SPAWN 时也有兜底寻找预制体的逻辑
    }


    // 发送端：把 inv 内 item 的“路径”写进包里
    public void WriteItemRef(NetDataWriter w, Inventory inv, Item item)
    {
        // 找到 inv 中的“根物品”（顶层，不在任何槽位里）
        var root = item;
        while (root != null && root.PluggedIntoSlot != null) root = root.PluggedIntoSlot.Master;
        var rootIndex = inv != null ? inv.GetIndex(root) : -1;
        w.Put(rootIndex);

        // 从 item 逆向收集到根的槽位key，再反转写出
        var keys = new List<string>();
        var cur = item;
        while (cur != null && cur.PluggedIntoSlot != null)
        {
            var s = cur.PluggedIntoSlot;
            keys.Add(s.Key ?? "");
            cur = s.Master;
        }

        keys.Reverse();
        w.Put(keys.Count);
        foreach (var k in keys) w.Put(k ?? "");
    }


    // 接收端：用“路径”从 inv 找回 item
    public Item ReadItemRef(NetPacketReader r, Inventory inv)
    {
        var rootIndex = r.GetInt();
        var keyCount = r.GetInt();
        var it = inv.GetItemAt(rootIndex);
        for (var i = 0; i < keyCount && it != null; i++)
        {
            var key = r.GetString();
            var slot = it.Slots?.GetSlot(key);
            it = slot != null ? slot.Content : null;
        }

        return it;
    }


    // 统一解析容器 Inventory：优先稳定ID，再回落到三元标识
    public Inventory ResolveLootInv(int scene, int posKey, int iid, int lootUid)
    {
        Inventory inv = null;
        if (lootUid >= 0)
        {
            if (IsServer)
            {
                if (_srvLootByUid.TryGetValue(lootUid, out inv) && inv) return inv;
            }
            else
            {
                if (_cliLootByUid.TryGetValue(lootUid, out inv) && inv) return inv;
            }
        }
        if (TryResolveLootById(scene, posKey, iid, out inv) && inv) return inv;
        return null;
    }

    public bool Server_IsLootMuted(Inventory inv)
    {
        if (!inv) return false;
        if (_srvLootMuteUntil.TryGetValue(inv, out var until))
        {
            if (Time.time < until) return true;
            _srvLootMuteUntil.Remove(inv); // 过期清理
        }

        return false;
    }

    public void Server_MuteLoot(Inventory inv, float seconds)
    {
        if (!inv) return;
        _srvLootMuteUntil[inv] = Time.time + Mathf.Max(0.01f, seconds);
    }

    public void Server_ForceRegisterLootbox(InteractableLootbox box, Inventory inv)
    {
        if (!IsServer || box == null || inv == null) return;

        try
        {
            var key = ComputeLootKey(box.transform);
            if (InteractableLootbox.Inventories != null)
            {
                InteractableLootbox.Inventories[key] = inv;
            }
            var lm = LevelManager.Instance;
            if (lm != null && LevelManager.LootBoxInventories != null)
            {
                LevelManager.LootBoxInventories[key] = inv;
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[LOOT] Server_ForceRegisterLootbox failed: {e}");
        }
    }

    private sealed class RefEq<T> : IEqualityComparer<T> where T : class
    {
        public bool Equals(T a, T b) => ReferenceEquals(a, b);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}