using UnityEngine;

namespace EscapeFromDuckovCoopMod.Performance
{
    /// <summary>
    /// 运行期可调的性能参数与简单自适应逻辑。
    /// 后续可接入配置/命令行/热更新界面。
    /// </summary>
    public static class PerformanceTuner
    {
        // 目标每帧用于后台批处理的最大毫秒预算
        public static float FrameBudgetMs = 4.0f;
        // 每次调度尝试生成的 AI 上限（会被自适应收缩或扩张）
        public static int AISpawnBudget = 12;
        // 单任务执行一次的逻辑成本估值（用于公平轮转，可扩展为动态测量）
        public static int DefaultTaskCost = 1;
        // 连续多帧超预算阈值后强制降级的最少帧数
        private static int _overBudgetStrike;
    private const int STRIKE_THRESHOLD = 3; // 连续超预算帧阈值
    private const int MIN_SPAWN_BUDGET = 4; // 自适应最小 AI 生成预算
    private const int MAX_SPAWN_BUDGET = 32; // 自适应最大 AI 生成预算

        /// <summary>
        /// 自适应调节：上一帧如果超预算则降低 AISpawnBudget，反之缓慢升高。
        /// </summary>
        public static void AdaptiveTune(float lastFrameOverBudgetMs)
        {
            if (lastFrameOverBudgetMs > 0.25f) // 超过 0.25ms 认为有明显压力
            {
                _overBudgetStrike++;
                if (_overBudgetStrike >= STRIKE_THRESHOLD)
                {
                    AISpawnBudget = Mathf.Max(MIN_SPAWN_BUDGET, AISpawnBudget - 2);
                    _overBudgetStrike = 0; // 重置计数
#if DEBUG
                    Debug.Log($"[PERF][ADAPT] OverBudget shrink AISpawnBudget={AISpawnBudget}");
#endif
                }
            }
            else
            {
                _overBudgetStrike = 0;
                // 温和恢复：不超过最大值
                if (AISpawnBudget < MAX_SPAWN_BUDGET && lastFrameOverBudgetMs <= 0f)
                {
                    AISpawnBudget++;
#if DEBUG
                    Debug.Log($"[PERF][ADAPT] Recover AISpawnBudget={AISpawnBudget}");
#endif
                }
            }
        }
    }
}
