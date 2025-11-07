using System;
using System.Collections.Generic;

namespace EscapeFromDuckovCoopMod.Framework.Streaming
{
    /// <summary>
    /// AI 渐进加载阶段。
    /// </summary>
    public enum SpawnStage : byte
    {
        LogicalAllocated,
        ProxySpawned,
        BaseModelRequested,
        BaseModelReady,
        AnimatorReady,
        EquipBatching,
        Activated,
        Downgraded
    }

    public sealed class AiSpawnRequest
    {
        public int Id;
        public string ModelKey = string.Empty;
        public bool IsBoss;
        public int InitialPriority; // 用于队列排序
    }

    public sealed class AiSpawnContext
    {
        public int Id;
        public SpawnStage Stage;
        public bool IsBoss;
        public int Priority;
        public double StageEnterTime;
        public List<AssetTicket> Tickets = new();
        public bool Visible; // Interest 管理更新
        public bool Downgraded; // 是否已被降级（低模/占位）
    }

    /// <summary>
    /// 负责调度 AI 的渐进加载阶段推进。真正的资源加载集成后替换内部假实现。
    /// 当前仅提供骨架与阶段流转事件。
    /// </summary>
    public sealed class ProxySpawnPipeline
    {
        private readonly List<AiSpawnContext> _active = new();
        private readonly Queue<AiSpawnRequest> _pending = new();

        public delegate void StageChangedDelegate(AiSpawnContext ctx);
        public event StageChangedDelegate? OnStageChanged;

        // 每帧允许推进的昂贵阶段配额（骨架）
        public int QuotaInstantiate = 3;
        public int QuotaAnimatorInit = 2;
        public int QuotaEquipBatch = 4;

        public void Enqueue(AiSpawnRequest req)
        {
            _pending.Enqueue(req);
        }

        public void Pump(double logicTime)
        {
            // 分配逻辑槽到 ProxySpawned
            while (_pending.Count > 0 && QuotaInstantiate > 0)
            {
                var req = _pending.Dequeue();
                var ctx = new AiSpawnContext
                {
                    Id = req.Id,
                    Stage = SpawnStage.ProxySpawned,
                    IsBoss = req.IsBoss,
                    Priority = req.InitialPriority,
                    StageEnterTime = logicTime,
                    Visible = true // 初始假设可见，后续由 InterestManager 修正
                };
                _active.Add(ctx);
                QuotaInstantiate--;
                OnStageChanged?.Invoke(ctx);
            }

            // 推进其它阶段（简化：顺序推进，不做真实资源检查）
            foreach (var ctx in _active)
            {
                if (!ctx.Visible) continue; // 不可见则暂停昂贵阶段

                switch (ctx.Stage)
                {
                    case SpawnStage.ProxySpawned:
                        ctx.Stage = SpawnStage.BaseModelRequested;
                        ctx.StageEnterTime = logicTime;
                        OnStageChanged?.Invoke(ctx);
                        break;
                    case SpawnStage.BaseModelRequested:
                        ctx.Stage = SpawnStage.BaseModelReady;
                        ctx.StageEnterTime = logicTime;
                        OnStageChanged?.Invoke(ctx);
                        break;
                    case SpawnStage.BaseModelReady:
                        if (QuotaAnimatorInit > 0)
                        {
                            ctx.Stage = SpawnStage.AnimatorReady;
                            ctx.StageEnterTime = logicTime;
                            QuotaAnimatorInit--;
                            OnStageChanged?.Invoke(ctx);
                        }
                        break;
                    case SpawnStage.AnimatorReady:
                        if (QuotaEquipBatch > 0)
                        {
                            ctx.Stage = SpawnStage.EquipBatching;
                            ctx.StageEnterTime = logicTime;
                            QuotaEquipBatch--;
                            OnStageChanged?.Invoke(ctx);
                        }
                        break;
                    case SpawnStage.EquipBatching:
                        ctx.Stage = SpawnStage.Activated;
                        ctx.StageEnterTime = logicTime;
                        OnStageChanged?.Invoke(ctx);
                        break;
                }
            }
        }

        public IReadOnlyList<AiSpawnContext> Active => _active;
    }
}
