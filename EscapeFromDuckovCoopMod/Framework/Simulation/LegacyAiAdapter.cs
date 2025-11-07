using System.Collections.Generic;
using EscapeFromDuckovCoopMod.Framework.Simulation;

namespace EscapeFromDuckovCoopMod.Framework.Simulation
{
    /// <summary>
    /// 旧有 AI 系统过渡适配：收集当前活动 AI 的最小信息，生成 SimulationSnapshot。
    /// 实际接入时需从现有 AIHandle / Net 同步模块查询数据。
    /// </summary>
    public sealed class LegacyAiAdapter
    {
        private readonly List<AISimState> _buffer = new();

        public SimulationSnapshot BuildSnapshot(int tick, double logicTime)
        {
            _buffer.Clear();
            // TODO: 从旧系统拉取真实 AI 数据，这里填入模拟数据以便骨架编译。
            for (int i = 0; i < 8; i++)
            {
                _buffer.Add(new AISimState
                {
                    Id = 1000 + i,
                    Px = i * 1.2f,
                    Py = 0,
                    Pz = i * 0.8f,
                    RotY = 0,
                    Health = 100,
                    Flags = 0
                });
            }
            return new SimulationSnapshot(tick, logicTime, new List<AISimState>(_buffer));
        }
    }
}
