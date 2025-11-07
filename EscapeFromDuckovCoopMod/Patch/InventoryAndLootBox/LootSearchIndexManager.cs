using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ItemStatsSystem;
using UnityEngine;

namespace EscapeFromDuckovCoopMod
{
    // Small helper to store/advance per-loot search indices.
    // Prefer stable loot UID when available (client _cliLootByUid), fallback to Inventory reference.
    public static class LootSearchIndexManager
    {
        // key by lootUid when available
        private static readonly Dictionary<int, int> _byUid = new();

        // fallback by Inventory reference equality
        private static readonly ConditionalWeakTable<Inventory, IndexHolder> _byInv = new();

        private class IndexHolder { public int Index; }

        // Clear any stored index for an Inventory
        public static void ClearIndexFor(object invObj)
        {
            var inv = invObj as ItemStatsSystem.Inventory;
            if (inv == null) return;
            try
            {
                // try uid first
                var uid = FindLootUid(inv);
                if (uid >= 0)
                {
                    _byUid.Remove(uid);
                    return;
                }
            }
            catch { }

            try { _byInv.Remove(inv); } catch { }
        }

        // Ensure there is an index for this inventory. If existing index is out-of-range, replace with candidateIndex.
        public static void EnsureIndexFor(object invObj, int candidateIndex, int lastIndex)
        {
            var inv = invObj as ItemStatsSystem.Inventory;
            if (inv == null) return;
            try
            {
                var uid = FindLootUid(inv);
                if (uid >= 0)
                {
                    if (!_byUid.TryGetValue(uid, out var cur) || cur > lastIndex)
                    {
                        _byUid[uid] = candidateIndex;
                        Debug.Log($"[LootSearch] EnsureIndexFor: uid={uid} -> {candidateIndex}");
                    }
                    return;
                }
            }
            catch { }

            try
            {
                if (!_byInv.TryGetValue(inv, out var h) || h.Index > lastIndex)
                {
                    _byInv.Remove(inv);
                    _byInv.Add(inv, new IndexHolder { Index = candidateIndex });
                    Debug.Log($"[LootSearch] EnsureIndexFor: invRef={inv.GetInstanceID()} -> {candidateIndex}");
                }
            }
            catch { }
        }

        // Get index for inventory (uid preferred). Returns 0 if none known.
        public static int GetIndexFor(object invObj)
        {
            var inv = invObj as ItemStatsSystem.Inventory;
            if (inv == null) return 0;
            try
            {
                var uid = FindLootUid(inv);
                if (uid >= 0 && _byUid.TryGetValue(uid, out var v)) return v;
            }
            catch { }

            try
            {
                if (_byInv.TryGetValue(inv, out var h)) return h.Index;
            }
            catch { }

            return 0;
        }

        // Adjust index based on an item being taken from position 'takenPos' in inv.
        // If the current index was after takenPos, decrement it. If equal, keep it (items shift into this slot).
        public static void NotifyItemTaken(object invObj, int takenPos)
        {
            var inv = invObj as ItemStatsSystem.Inventory;
            if (inv == null) return;
            try
            {
                var uid = FindLootUid(inv);
                if (uid >= 0)
                {
                    if (_byUid.TryGetValue(uid, out var cur))
                    {
                        if (takenPos < cur) _byUid[uid] = Mathf.Max(0, cur - 1);
                        // if takenPos == cur -> keep cur (next item shifted into cur)
                        Debug.Log($"[LootSearch] NotifyItemTaken: uid={uid}, takenPos={takenPos}, oldIdx={cur}, newIdx={_byUid[uid]}");
                    }
                    return;
                }
            }
            catch { }

            try
            {
                if (_byInv.TryGetValue(inv, out var h))
                {
                    var old = h.Index;
                    if (takenPos < h.Index) h.Index = Mathf.Max(0, h.Index - 1);
                    Debug.Log($"[LootSearch] NotifyItemTaken: invRef={inv.GetInstanceID()}, takenPos={takenPos}, oldIdx={old}, newIdx={h.Index}");
                }
            }
            catch { }
        }

        // Try to find stable loot uid from LootManager mappings. If not found returns -1.
        private static int FindLootUid(object invObj)
        {
            var inv = invObj as ItemStatsSystem.Inventory;
            if (inv == null) return -1;
            try
            {
                var lm = LootManager.Instance;
                if (lm == null) return -1;
                // scan client map for the Inventory
                foreach (var kv in lm._cliLootByUid)
                {
                    if (ReferenceEquals(kv.Value, inv)) return kv.Key;
                }
            }
            catch { }

            return -1;
        }
    }
}
