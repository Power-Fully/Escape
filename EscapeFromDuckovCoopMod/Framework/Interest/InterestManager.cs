using System;
using System.Collections.Generic;
using EscapeFromDuckovCoopMod.Framework.Streaming;

namespace EscapeFromDuckovCoopMod.Framework.Interest
{
    /// <summary>
    /// 简易可视域/兴趣管理：根据玩家位置与最大半径决定哪些 AI 允许继续昂贵阶段。
    /// 后续可替换为四叉树/分区。此处只骨架逻辑。
    /// </summary>
    public sealed class InterestManager
    {
        public float VisibleRadius = 60f; // 可配置
        private readonly Func<(float x,float y,float z)> _playerPosProvider;

        public InterestManager(Func<(float x,float y,float z)> playerPosProvider)
        {
            _playerPosProvider = playerPosProvider;
        }

        public void UpdateVisibility(IReadOnlyList<AiSpawnContext> contexts)
        {
            var (px,py,pz) = _playerPosProvider();
            float r2 = VisibleRadius * VisibleRadius;
            foreach (var ctx in contexts)
            {
                // 这里没有实际位置数据，后续接入真实坐标：暂用 Id 派生成“伪位置”供骨架演示
                float ax = (ctx.Id % 100) * 0.5f;
                float az = (ctx.Id / 100 % 100) * 0.5f;
                float dx = ax - px;
                float dz = az - pz;
                bool inRange = dx * dx + dz * dz <= r2;
                ctx.Visible = inRange; // 不可见 => Pipeline 暂停其阶段推进
            }
        }
    }
}
