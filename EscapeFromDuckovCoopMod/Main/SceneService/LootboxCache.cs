// Caching layer for InteractableLootbox lookups
// 仅缓存引用映射与世界战利品标记，避免频繁 FindObjectsOfType
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using Duckov.UI;
using Duckov.Utilities;
using ItemStatsSystem;

namespace EscapeFromDuckovCoopMod;

internal static class LootboxCache
{
    private static bool _dirty = true;
    private static int _builtFrame = -1;

    // inventory -> lootbox
    private static readonly Dictionary<Inventory, InteractableLootbox> _invToBox = new();
    private static readonly List<InteractableLootbox> _boxes = new();

    // 世界战利品标记（只缓存 true 避免误判）
    private static readonly HashSet<Inventory> _worldLoot = new();

    private static bool _initialized;
    private static bool _warming; // 正在异步预热
    private static bool _warmComplete; // 预热完成后标记

    // 性能调优参数
    private const int WARM_BATCH_SIZE = 40; // 每批处理的 lootbox 数
    private const int WARM_WORLD_FLAG_BATCH = 60; // 每批世界标记处理数量
    private const int WARM_YIELD_MS = 2; // 每批后最短等待毫秒（近似）

    // 统计
    private static int _warmTotal;
    private static int _warmBatches;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        SceneManager.sceneLoaded += (_, __) => MarkDirty();
        MarkDirty();
    }

    public static void MarkDirty()
    {
        _dirty = true;
    }

    public static void EnsureBuilt()
    {
        // 若预热完成且未标记脏，直接返回（无需重复扫描）
        if (_warmComplete && !_dirty) return;
        if (!_dirty && _builtFrame == Time.frameCount) return;
        _dirty = false;
        _builtFrame = Time.frameCount;

        _boxes.Clear();
        _invToBox.Clear();

        try
        {
            var all = UnityEngine.Object.FindObjectsOfType<InteractableLootbox>(true);
            foreach (var b in all)
            {
                if (!b) continue;
                var inv = b.Inventory;
                if (inv)
                {
                    _invToBox[inv] = b;
                }
                _boxes.Add(b);
                PrimeWorldLootFlag(b);
            }
        }
        catch { }
    }

    private static void PrimeWorldLootFlag(InteractableLootbox b)
    {
        if (!b) return;
        var inv = b.Inventory;
        if (!inv) return;
        if (_worldLoot.Contains(inv)) return;
        try
        {
            if (b.GetComponent<LootBoxLoader>() != null)
            {
                _worldLoot.Add(inv);
            }
        }
        catch { }
    }

    public static void NoteLootboxInventory(Inventory inv, InteractableLootbox box)
    {
        if (!inv || !box) return;
        _invToBox[inv] = box;
        PrimeWorldLootFlag(box);
    }

    public static bool IsWorldLoot(Inventory inv)
    {
        if (!inv) return false;
        EnsureBuilt();
        return _worldLoot.Contains(inv);
    }

    public static bool IsLootboxInventoryCached(Inventory inv)
    {
        if (!inv) return false;
        EnsureBuilt();
        return _invToBox.ContainsKey(inv);
    }

    public static bool TryGetBox(Inventory inv, out InteractableLootbox box)
    {
        EnsureBuilt();
        return _invToBox.TryGetValue(inv, out box) && box;
    }

    public static IEnumerable<InteractableLootbox> EnumerateBoxes()
    {
        EnsureBuilt();
        return _boxes;
    }

    // =============== 异步预热 ===============
    public static void StartWarmup(MonoBehaviour host)
    {
        if (_warming || _warmComplete) return;
        if (host == null) return;
        host.StartCoroutine(WarmupCoroutine());
    }

    private static System.Collections.IEnumerator WarmupCoroutine()
    {
        _warming = true; _warmComplete = false; _warmTotal = 0; _warmBatches = 0;
        _dirty = false; // 预热即视为构建，将替换 EnsureBuilt 的扫描
        _boxes.Clear();
        _invToBox.Clear();

        InteractableLootbox[] all = null;
        try { all = UnityEngine.Object.FindObjectsOfType<InteractableLootbox>(true); } catch { }
        if (all == null) all = new InteractableLootbox[0];

        for (int i = 0; i < all.Length; i++)
        {
            var b = all[i];
            if (b)
            {
                var inv = b.Inventory;
                if (inv) _invToBox[inv] = b;
                _boxes.Add(b);
            }

            _warmTotal++;
            // 批处理：每 WARM_BATCH_SIZE 个 yield 一次
            if (_warmTotal % WARM_BATCH_SIZE == 0)
            {
                _warmBatches++;
                yield return null; // 等待一帧，避免进图卡顿
            }
        }

        // 分批世界标记填充
        for (int i = 0; i < _boxes.Count; i++)
        {
            PrimeWorldLootFlag(_boxes[i]);
            if (i % WARM_WORLD_FLAG_BATCH == 0) yield return null;
        }

        _warmComplete = true; _warming = false; _builtFrame = Time.frameCount;
        Debug.Log($"[LOOT][CACHE][WARMUP-DONE] boxes={_boxes.Count} batches={_warmBatches}");
    }

    public static bool IsWarming => _warming;
    public static bool WarmComplete => _warmComplete;
}
