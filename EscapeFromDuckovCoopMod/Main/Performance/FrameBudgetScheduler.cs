using System.Collections.Generic;
using UnityEngine;

namespace EscapeFromDuckovCoopMod.Performance
{
    /// <summary>
    /// 帧预算调度器：集中调度分帧执行的后台任务（AI 分阶段生成 / 尸体初始化 / 缓存预热等）。
    /// </summary>
    public static class FrameBudgetScheduler
    {
        private static readonly List<IFrameTask> _tasks = new();
        private static readonly List<IFrameTask> _toAdd = new();
        private static readonly List<IFrameTask> _toRemove = new();
        private static float _frameStartTime;
        private static float _consumedMs;
        public static float LastFrameOverBudgetMs { get; private set; }
        public static bool HadAnyTaskEver; // 是否曾有任务注册过（用于性能阶段标记）
        public static bool HasPendingTasks => _tasks.Count > 0 || _toAdd.Count > 0; // 外部轮询判定阶段完成

        /// <summary>
        /// 注册一个任务。任务在下一帧开始被调度。
        /// </summary>
        public static void RegisterTask(IFrameTask task)
        {
            if (task == null) return;
            _toAdd.Add(task);
            HadAnyTaskEver = true;
            PerformanceMetrics.NotifySpawnTaskRegistered();
        }

        /// <summary>
        /// 外部入口：每帧调用一次，应尽量早于其它大批量逻辑。
        /// </summary>
        public static void UpdateFrame(float deltaTime)
        {
            _frameStartTime = Time.realtimeSinceStartup;
            _consumedMs = 0f;
            LastFrameOverBudgetMs = 0f;

            // 合并新增
            if (_toAdd.Count > 0)
            {
                _tasks.AddRange(_toAdd);
                _toAdd.Clear();
            }

            if (_tasks.Count == 0) return;

            var frameBudgetMs = PerformanceTuner.FrameBudgetMs;

            // 轮询调度：按照顺序执行，支持任务内部再做批量分配
            int executedSteps = 0;
            foreach (var t in _tasks)
            {
                if (t.IsFinished)
                {
                    _toRemove.Add(t);
                    continue;
                }

                // 预算不足 → 提前结束本帧
                _consumedMs = (Time.realtimeSinceStartup - _frameStartTime) * 1000f;
                if (_consumedMs >= frameBudgetMs)
                {
                    LastFrameOverBudgetMs = _consumedMs - frameBudgetMs;
                    break;
                }

                // 执行一个 step
                t.ExecuteStep();
                executedSteps++;
            }

            // 清理已完成任务
            if (_toRemove.Count > 0)
            {
                foreach (var r in _toRemove) _tasks.Remove(r);
                _toRemove.Clear();
                if (!HasPendingTasks)
                {
                    PerformanceMetrics.TryMarkAIPhasesComplete();
                }
            }

            // 仅在未稳定阶段输出轻量日志：每帧或当超预算/执行步数大于0
            if (!PerformanceMetrics.IsStable && (executedSteps > 0 || LastFrameOverBudgetMs > 0f))
            {
                Debug.Log($"[PERF][FB] tasks={_tasks.Count} steps={executedSteps} consumed={(Time.realtimeSinceStartup - _frameStartTime)*1000f:F2}ms over={LastFrameOverBudgetMs:F2}ms budget={PerformanceTuner.FrameBudgetMs:F1}ms");
            }
        }
    }

    /// <summary>
    /// 分帧任务接口：每帧执行一个 step，内部决定一次执行的实际工作量。
    /// </summary>
    public interface IFrameTask
    {
        bool IsFinished { get; }
        void ExecuteStep();
    }
}
