using System;

namespace EscapeFromDuckovCoopMod.Framework.Streaming
{
    /// <summary>
    /// 资源加载票据：描述单个资源意图与状态。可被调度器排序、降级或取消。
    /// </summary>
    public enum TicketState : byte
    {
        Queued,
        Loading,
        Ready,
        Error,
        Downgraded
    }

    public sealed class AssetTicket
    {
        public string Key { get; }
        public int Priority { get; set; } // 数字越大优先级越高
        public TicketState State { get; internal set; } = TicketState.Queued;
        public float EnqueueTime { get; }
        public float? ReadyTime { get; internal set; }
        public Action<object?>? OnReady; // 简化: 回调, object 可为实际资源对象

        public AssetTicket(string key, int priority, float enqueueTime)
        {
            Key = key;
            Priority = priority;
            EnqueueTime = enqueueTime;
        }

        public override string ToString() => $"Ticket[{Key}] p={Priority} state={State}";
    }
}
