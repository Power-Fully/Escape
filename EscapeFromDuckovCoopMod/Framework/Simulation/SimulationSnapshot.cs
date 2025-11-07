using System;
using System.Collections.Generic;

namespace EscapeFromDuckovCoopMod.Framework.Simulation
{
    /// <summary>
    /// 逻辑层一次 Tick 的不可变快照。仅包含表现层和网络层需要的最小字段。
    /// 后续可替换为更紧凑的序列化结构（例如 FlatBuffer / Proto）。
    /// </summary>
    public sealed class SimulationSnapshot
    {
        public readonly int Tick;              // 逻辑帧序号
        public readonly double Time;           // 逻辑时间（秒）
        public readonly IReadOnlyList<AISimState> AiStates; // AI 简化状态集合

        public SimulationSnapshot(int tick, double time, List<AISimState> aiStates)
        {
            Tick = tick;
            Time = time;
            AiStates = aiStates; // 不拷贝，外部创建后不可再修改
        }
    }

    /// <summary>
    /// AI 在逻辑层的最小存储单元。表现层只根据这些字段插值或驱动外观。
    /// </summary>
    public struct AISimState
    {
        public int Id;
        public float Px;    // 位置简化 X
        public float Py;    // 位置简化 Y
        public float Pz;    // 位置简化 Z
        public float RotY;  // 朝向（Y轴）
        public float Health; // 当前生命值
        public byte Flags;   // 位标记: bit0=InCombat bit1=IsBoss bit2=IsVisible bit3=Dead ...
    }
}
