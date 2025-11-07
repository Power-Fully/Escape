using System.Collections.Generic;
using UnityEngine;

namespace EscapeFromDuckovCoopMod.Performance
{
    /// <summary>
    /// 单个待生成实体的最小信息。后续可扩展更多字段（PrefabId/Loadout等）。
    /// </summary>
    public struct SpawnInfo
    {
        public int Id;
        public Vector3 Position;
        public int Priority; // 0=高(附近/玩家相关),1=中,2=远
        public float DistanceToPlayer;
        public CharacterMainControl Cmc; // 引用待注册实体（服务器侧分阶段登记）
    }

    /// <summary>
    /// 批量下发的生成清单。
    /// </summary>
    public class SpawnManifest
    {
        public List<SpawnInfo> Infos = new();
    }

    /// <summary>
    /// 将 Manifest 拆分成阶段队列并注册为调度任务。
    /// 外部在收到服务器初始包后调用 ProcessManifest。
    /// </summary>
    public static class SpawnManifestProcessor
    {
        public static void ProcessManifest(SpawnManifest manifest, Vector3 playerPos)
        {
            if (manifest == null || manifest.Infos.Count == 0) return;

            var phase0 = new Queue<SpawnInfo>();
            var phase1 = new Queue<SpawnInfo>();
            var phase2 = new Queue<SpawnInfo>();

            foreach (var info in manifest.Infos)
            {
                var d = Vector3.Distance(playerPos, info.Position);
                var p = info.Priority;
                // 简单分层：优先附近 & 高优先级
                if (p == 0 || d < 50f) phase0.Enqueue(info);
                else if (d < 120f) phase1.Enqueue(info);
                else phase2.Enqueue(info);
            }

            FrameBudgetScheduler.RegisterTask(new SpawnPhaseTask(phase0, "PHASE0"));
            FrameBudgetScheduler.RegisterTask(new SpawnPhaseTask(phase1, "PHASE1"));
            FrameBudgetScheduler.RegisterTask(new SpawnPhaseTask(phase2, "PHASE2"));
        }

        /// <summary>
        /// 直接用一组已分类的 AI 信息（含 Cmc 引用）构建阶段任务；用于服务器端在 Root Postfix 中调用。
        /// </summary>
        public static void ProcessInfos(List<SpawnInfo> infos, Vector3 playerPos)
        {
            if (infos == null || infos.Count == 0) return;
            var phase0 = new Queue<SpawnInfo>();
            var phase1 = new Queue<SpawnInfo>();
            var phase2 = new Queue<SpawnInfo>();

            foreach (var info in infos)
            {
                var d = Vector3.Distance(playerPos, info.Position);
                var p = info.Priority;
                if (p == 0 || d < 50f) phase0.Enqueue(info);
                else if (d < 120f) phase1.Enqueue(info);
                else phase2.Enqueue(info);
            }

            FrameBudgetScheduler.RegisterTask(new SpawnPhaseTask(phase0, "PHASE0"));
            FrameBudgetScheduler.RegisterTask(new SpawnPhaseTask(phase1, "PHASE1"));
            FrameBudgetScheduler.RegisterTask(new SpawnPhaseTask(phase2, "PHASE2"));
        }
    }

    /// <summary>
    /// 分阶段生成任务：每个阶段自己在一个任务内消费队列，遵守 PerformanceTuner.AISpawnBudget。
    /// </summary>
    internal class SpawnPhaseTask : IFrameTask
    {
        private readonly Queue<SpawnInfo> _queue;
        private readonly string _tag;
        public bool IsFinished => _queue.Count == 0;

        public SpawnPhaseTask(Queue<SpawnInfo> q, string tag)
        {
            _queue = q;
            _tag = tag;
        }

        public void ExecuteStep()
        {
            if (_queue.Count == 0) return;
            var budget = PerformanceTuner.AISpawnBudget;
            var spawned = 0;
            while (spawned < budget && _queue.Count > 0)
            {
                var info = _queue.Dequeue();
                TrySpawn(info);
                spawned++;
            }
#if DEBUG
            if (spawned > 0)
                Debug.Log($"[SPAWN][{_tag}] batch spawned={spawned} remain={_queue.Count} budget={budget}");
#endif
        }

        private void TrySpawn(SpawnInfo info)
        {
            // 分阶段“注册+广播”逻辑：服务端延迟登记 AI，降低首帧峰值。
            // 仅在服务器侧生效；客户端不进行延迟注册（客户端由原有补绑定逻辑驱动）。
            if (ModBehaviourF.Instance != null && !ModBehaviourF.Instance.IsServer) return;
            if (info.Cmc == null) return;
            // 已经注册过则跳过（防重复）
            if (AITool.aiById.ContainsKey(info.Id)) return;

            try
            {
                COOPManager.AIHandle.RegisterAi(info.Id, info.Cmc);
                COOPManager.AIHandle.Server_BroadcastAiLoadout(info.Id, info.Cmc);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[SPAWN][PHASE] RegisterAi failed aiId={info.Id}: {ex.Message}");
            }
        }
    }
}
