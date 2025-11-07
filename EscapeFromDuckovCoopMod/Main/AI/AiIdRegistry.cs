// Escape-From-Duckov-Coop-Mod-Preview
// AI 稳定 ID 注册表：提供跨 Manifest 初始与增量一致的 aiId 分配。
// 方案：按首次扫描顺序记录 (GameObject.GetInstanceID 或 CMC 引用哈希) -> 递增整型 ID。
// Late Spawn：新出现的 AI 若不在表，则附加到尾部，发送增量 Manifest。

using System;
using System.Collections.Generic;
using UnityEngine;

namespace EscapeFromDuckovCoopMod
{
    internal static class AiIdRegistry
    {
        private static readonly Dictionary<CharacterMainControl, int> _map = new();
        private static readonly Dictionary<int, CharacterMainControl> _rev = new();
        private static int _nextId = 1; // 从 1 开始更直观；0 保留为无效
        private static int _sessionVersion; // 会话版本戳（种子+时间）
        private static bool _initialized;

        public static int SessionVersion => _sessionVersion;
        public static bool Initialized => _initialized;

        public static void Reset()
        {
            _map.Clear();
            _rev.Clear();
            _nextId = 1;
            _sessionVersion = Environment.TickCount ^ UnityEngine.Random.Range(int.MinValue, int.MaxValue);
            _initialized = false;
        }

        public static void EnsureInitialScan()
        {
            if (_initialized) return;
            var all = GameObject.FindObjectsOfType<CharacterMainControl>(true);
            foreach (var cmc in all)
            {
                if (!AITool.IsRealAI(cmc)) continue;
                RegisterIfAbsent(cmc);
            }
            _initialized = true;
        }

        public static int RegisterIfAbsent(CharacterMainControl cmc)
        {
            if (!cmc) return 0;
            if (_map.TryGetValue(cmc, out var id)) return id;
            id = _nextId++;
            _map[cmc] = id;
            _rev[id] = cmc;
            return id;
        }

        public static IEnumerable<(CharacterMainControl cmc, int id)> EnumerateAll()
        {
            foreach (var kv in _map)
                if (kv.Key) yield return (kv.Key, kv.Value);
        }

        public static List<(int id, Vector3 pos)> CollectLateSpawns()
        {
            var list = new List<(int id, Vector3 pos)>();
            var all = GameObject.FindObjectsOfType<CharacterMainControl>(true);
            foreach (var cmc in all)
            {
                if (!AITool.IsRealAI(cmc)) continue;
                if (_map.ContainsKey(cmc)) continue; // 已存在
                var id = RegisterIfAbsent(cmc);
                list.Add((id, cmc.transform.position));
            }
            return list;
        }
    }
}
