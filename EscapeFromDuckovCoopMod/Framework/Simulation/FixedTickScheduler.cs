using System;
using System.Diagnostics;

namespace EscapeFromDuckovCoopMod.Framework.Simulation
{
    /// <summary>
    /// 固定步长逻辑调度器：与渲染帧解耦。通过 Accumulator 保证逻辑稳定 Tick。
    /// 使用者：在 MonoBehaviour.Update 中调用 Pump(deltaTime)。
    /// </summary>
    public sealed class FixedTickScheduler
    {
        public int TargetHz { get; }
        public double FixedDelta { get; }

        private double _accumulator;
        private int _tick;
        private double _logicTime;
        private readonly Stopwatch _sw = Stopwatch.StartNew();

        public delegate void LogicTickDelegate(int tick, double logicTime, double fixedDelta);
        public event LogicTickDelegate? OnLogicTick;

        public FixedTickScheduler(int targetHz = 30)
        {
            TargetHz = targetHz <= 0 ? 30 : targetHz;
            FixedDelta = 1.0 / TargetHz;
        }

        /// <summary>
        /// 推进调度器。deltaRender = 本帧真实渲染间隔（秒）。
        /// </summary>
        public void Pump(double deltaRender)
        {
            _accumulator += deltaRender;
            // 防止极端卡顿导致长时间积压 —— 限制最多连续补帧次数
            int safety = 0;
            while (_accumulator >= FixedDelta && safety < TargetHz * 2)
            {
                _accumulator -= FixedDelta;
                _tick++;
                _logicTime += FixedDelta;
                OnLogicTick?.Invoke(_tick, _logicTime, FixedDelta);
                safety++;
            }
        }

        public int CurrentTick => _tick;
        public double LogicTime => _logicTime;
    }
}
