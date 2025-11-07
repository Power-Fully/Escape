// 轻量级全局注册：用于在客户端快捷键拦截中回退识别“这是一个尸体箱”
// 当尚未扫描到 CorpseTag（或组件暂未附着）时，通过 Inventory 或 lootUid 映射找到 aiId
using System.Collections.Generic;
using UnityEngine;
using ItemStatsSystem; // 引入 Inventory 所在命名空间

namespace EscapeFromDuckovCoopMod
{
    public static class CorpseLootRegistry
    {
    private static readonly Dictionary<Inventory, int> _aiIdByInv = new();
        private static readonly Dictionary<int, int> _aiIdByLootUid = new();

        // 允许重复注册：后一次覆盖前一次；aiId!=0 才认为是尸体
    public static void Register(int aiId, int lootUid, Inventory inv, InteractableLootbox box)
        {
            if (inv == null) return;
            if (aiId == 0) return; // 0 视为非尸体
            _aiIdByInv[inv] = aiId;
            if (lootUid >= 0) _aiIdByLootUid[lootUid] = aiId;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            Debug.Log($"[LOOT][CORPSE][REG] Registry add aiId={aiId} lootUid={lootUid} invHash={inv.GetHashCode()} boxHash={(box?box.GetHashCode():0)}");
#endif
        }

        public static bool TryGetAiId(Inventory inv, out int aiId)
        {
            if (inv != null && _aiIdByInv.TryGetValue(inv, out aiId) && aiId != 0)
                return true;
            aiId = 0;
            return false;
        }

        public static bool TryGetAiIdByLootUid(int lootUid, out int aiId)
        {
            if (lootUid >= 0 && _aiIdByLootUid.TryGetValue(lootUid, out aiId) && aiId != 0)
                return true;
            aiId = 0;
            return false;
        }
    }
}
