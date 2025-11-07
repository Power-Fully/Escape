using System;
using System.Collections.Generic;
using EscapeFromDuckovCoopMod.Framework.Simulation;
using EscapeFromDuckovCoopMod.Framework.Streaming;

namespace EscapeFromDuckovCoopMod.Framework.Presentation
{
    /// <summary>
    /// 表现层绑定：消费 SimulationSnapshot 与 ProxySpawnPipeline 阶段状态，驱动可视代理更新。
    /// 当前为骨架，仅记录最后快照与阶段变更日志。
    /// </summary>
    public sealed class PresentationBinder
    {
        private SimulationSnapshot? _lastSnapshot;
        private readonly List<string> _stageLogs = new();

        public void ApplySnapshot(SimulationSnapshot snapshot)
        {
            _lastSnapshot = snapshot; // 后续可做差异更新
        }

        public void OnPipelineStageChanged(AiSpawnContext ctx)
        {
            _stageLogs.Add($"[PIPE] id={ctx.Id} stage={ctx.Stage} downgraded={ctx.Downgraded} vis={ctx.Visible}");
            if (_stageLogs.Count > 32)
                _stageLogs.RemoveAt(0);
        }

        public IReadOnlyList<string> RecentStageLogs => _stageLogs;
        public SimulationSnapshot? LastSnapshot => _lastSnapshot;
    }
}
