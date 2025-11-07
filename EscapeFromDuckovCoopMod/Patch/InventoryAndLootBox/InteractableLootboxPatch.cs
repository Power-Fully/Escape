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

namespace EscapeFromDuckovCoopMod;

[HarmonyPatch(typeof(InteractableLootbox), "StartLoot")]
internal static class Patch_Lootbox_StartLoot_RequestState
{
    private static void Postfix(InteractableLootbox __instance, ref bool __result)
    {
        if (!__result) return;

    var m = ModBehaviourF.Instance;
    if (m == null || !m.NetworkStarted || m.IsServer) return;

        var inv = __instance ? __instance.Inventory : null;
        if (inv == null) return;

        if (LootSearchWorldGate.ShouldBypassWorldLoot(inv))
        {
            inv.Loading = false;
            WorldLootPrime.PrimeIfClient(__instance);
            return;
        }

        inv.Loading = true; // 先挂起 UI
        COOPManager.LootNet.Client_RequestLootState(inv); // 请求快照
        LootManager.Instance.KickLootTimeout(inv); // 每次开箱都拉起 1.5s 兜底，避免二次打开卡死
    }
}

[HarmonyPatch(typeof(InteractableLootbox), "OnInteractStop")]
internal static class Patch_Lootbox_OnInteractStop_DisableFogWhenAllInspected
{
    private static void Postfix(InteractableLootbox __instance)
    {
        var inv = __instance?.Inventory;
        if (inv == null) return;

        // 判断是否全部已检视
        var allInspected = true;
        var last = inv.GetLastItemPosition();
        for (var i = 0; i <= last; i++)
        {
            var it = inv.GetItemAt(i);
            if (it != null && !it.Inspected)
            {
                allInspected = false;
                break;
            }
        }

        if (allInspected) inv.NeedInspection = false;
    }
}

[HarmonyPatch(typeof(InteractableLootbox), "get_Inventory")]
internal static class Patch_Lootbox_GetInventory_Safe
{
    // 已存在：异常/空返回时强制创建
    private static Exception Finalizer(InteractableLootbox __instance, ref Inventory __result, Exception __exception)
    {
        try
        {
            if (__instance != null && (__exception != null || __result == null))
            {
                var mCreate = AccessTools.Method(typeof(InteractableLootbox), "GetOrCreateInventory", new[] { typeof(InteractableLootbox) });
                if (mCreate != null)
                {
                    var inv = (Inventory)mCreate.Invoke(null, new object[] { __instance });
                    if (inv != null)
                    {
                        __result = inv;
                        return null; // 吞掉异常
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static void Postfix(InteractableLootbox __instance, ref Inventory __result)
    {
        if (__result != null) return;

        // 用 LevelManager.LootBoxInventories 做二次兜底
        try
        {
            var key = ModBehaviourF.Instance != null
                ? LootManager.Instance.ComputeLootKey(__instance.transform)
                : __instance.GetHashCode();

            // 看 InteractableLootbox.Inventories
            var dict1 = InteractableLootbox.Inventories;
            if (dict1 != null && dict1.TryGetValue(key, out var inv1) && inv1)
            {
                __result = inv1;
                return;
            }

            // 再看 LevelManager.LootBoxInventories
            var lm = LevelManager.Instance;
            var dict2 = lm != null ? LevelManager.LootBoxInventories : null;
            if (dict2 != null && dict2.TryGetValue(key, out var inv2) && inv2)
            {
                __result = inv2;

                // 顺便把 InteractableLootbox.Inventories 也对齐一次
                try
                {
                    if (dict1 != null) dict1[key] = inv2;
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

[HarmonyPatch(typeof(InteractableLootbox), "get_Inventory")]
internal static class Patch_Lootbox_GetInventory_Register
{
    private static void Postfix(InteractableLootbox __instance, ref Inventory __result)
    {
        try
        {
            if (!__result) return;

            var key = ModBehaviourF.Instance != null
                ? LootManager.Instance.ComputeLootKey(__instance.transform)
                : __instance.GetHashCode();

            var dictA = InteractableLootbox.Inventories;
            if (dictA != null) dictA[key] = __result;

            var lm = LevelManager.Instance;
            var dictB = lm != null ? LevelManager.LootBoxInventories : null;
            if (dictB != null) dictB[key] = __result;
        }
        catch
        {
        }
    }
}

// 阻断：客户端在“死亡路径”里不要本地创建（避免双生）
[HarmonyPatch(typeof(InteractableLootbox), "CreateFromItem")]
internal static class Patch_Lootbox_CreateFromItem_BlockClient
{
    // 完整签名用于启发式判断
    private static bool Prefix(
        Item item,
        Vector3 position,
        Quaternion rotation,
        bool moveToMainScene,
        InteractableLootbox prefab,
        bool filterDontDropOnDead)
    {
    var mod = ModBehaviourF.Instance;
    if (mod == null || !mod.NetworkStarted || mod.IsServer) return true;

        bool inContext = DeadLootSpawnContext.InOnDead != null;
        bool heuristicAiDeath = false;
        if (!inContext)
        {
            // 部分 AI 死亡路径可能未设置上下文；利用 filterDontDropOnDead / prefab 名称等进行辅助判断
            try
            {
                if (filterDontDropOnDead) heuristicAiDeath = true; // 原始调用在死亡路径会传 true
                else if (prefab && prefab.name != null && prefab.name.Contains("EnemyDie", System.StringComparison.OrdinalIgnoreCase)) heuristicAiDeath = true;
            }
            catch { }
        }

        if (inContext || heuristicAiDeath)
        {
            Debug.Log("[LOOT][CREATE] Client blocked local CreateFromItem (AI death heuristic)." );
            return false;
        }

        // 监控：若以后出现双生，可看到允许但死亡条件已满足的情况
        if (prefab && prefab.name != null && prefab.name.Contains("EnemyDie", System.StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log("[LOOT][CREATE] Client allowed CreateFromItem (EnemyDie prefab) — not in death context." );
        }
        return true;
    }
}

// 广播：服务端在 CreateFromItem 返回实例的这一刻立即广播 spawn + state
// 移除延迟二次注册补丁：仅保留原生一次生成，避免双生
// [HarmonyPatch(typeof(InteractableLootbox), "CreateFromItem")]
// internal static class Patch_Lootbox_CreateFromItem_DeferredSpawn { }

[HarmonyPatch(typeof(InteractableLootbox), "CreateFromItem")]
internal static class Patch_Lootbox_CreateFromItem_Register
{
    private static void Postfix(InteractableLootbox __result)
    {
        try
        {
            return;
            //之前排查击杀卡顿ret了的，优化好了一点之后就忘记放行了好像也不会影响正常的东西，能用就先别管：）

            if (!__result) return;
            var inv = __result.Inventory;
            if (!inv) return;

            var key = ModBehaviourF.Instance != null
                ? LootManager.Instance.ComputeLootKey(__result.transform)
                : __result.GetHashCode(); // 兜底

            var dict = InteractableLootbox.Inventories;
            if (dict != null) dict[key] = inv;
        }
        catch
        {
        }
    }
}

// 移除高优先级延帧逻辑：保证服务端一次性立即生成尸体箱
// [HarmonyPatch(typeof(InteractableLootbox), "CreateFromItem")]
// [HarmonyPriority(Priority.High)]
// internal static class Patch_Lootbox_CreateFromItem_DeferOnServerFromOnDead { }

[HarmonyPatch(typeof(InteractableLootbox), "StartLoot")]
internal static class Patch_Lootbox_StartLoot_RequestState_AndPrime
{
    private static void Postfix(InteractableLootbox __instance)
    {
    var m = ModBehaviourF.Instance;
    if (m == null || !m.NetworkStarted || m.IsServer) return;

        var inv = __instance ? __instance.Inventory : null;
        if (!inv) return;

        try
        {
            inv.Loading = true;
        }
        catch
        {
        }

        COOPManager.LootNet.Client_RequestLootState(inv);
        LootManager.Instance.KickLootTimeout(inv);

        if (!LootboxDetectUtil.IsPrivateInventory(inv) && LootboxDetectUtil.IsLootboxInventory(inv))
        {
            var needInspect = false;
            try
            {
                needInspect = inv.NeedInspection;
            }
            catch
            {
            }

            if (!needInspect)
            {
                var hasUninspected = false;
                try
                {
                    foreach (var it in inv)
                        if (it != null && !it.Inspected)
                        {
                            hasUninspected = true;
                            break;
                        }
                }
                catch
                {
                }

                if (hasUninspected) inv.NeedInspection = true;
            }
        }
    }
}