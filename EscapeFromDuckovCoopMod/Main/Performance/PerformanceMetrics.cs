using UnityEngine;
using System.Text;

namespace EscapeFromDuckovCoopMod.Performance
{
    /// <summary>
    /// 负责采集 “进图到稳定” 各阶段耗时：场景进入、网络就绪、本地玩家就绪、AI阶段完成、稳定帧。
    /// 设计目标：
    ///  1. 低侵入：只在关键点记录 Time.realtimeSinceStartup。
    ///  2. 可重复：每次换图重新复位；多次统计可后续扩展平均值。
    ///  3. 可扩展：提供简单事件上报接口。
    /// </summary>
    internal static class PerformanceMetrics
    {
        private static float _enterMapTs;
        private static float _networkReadyTs;
        private static float _localPlayerReadyTs;
    private static float _doorBaselineRecvTs;
    private static float _aiPhasesCompleteTs;
    private static float _manifestSentTs;
    private static float _manifestRecvTs;
        private static float _stableFrameTs;

        private static bool _enterMapMarked;
        private static bool _networkReadyMarked;
        private static bool _localReadyMarked;
    private static bool _doorBaselineRecvMarked;
    private static bool _aiCompleteMarked;
    private static bool _manifestSentMarked;
    private static bool _manifestRecvMarked;
        private static bool _stableMarked;

    // === Packet size metrics ===
    private static int _seedBatchBytesTotal, _seedBatchPackets;
    private static int _transformBytesTotal, _transformPackets;
    private static int _animBytesTotal, _animPackets;
    private static int _manifestBytesTotal, _manifestPackets;
    private static int _manifestDeltaBytesTotal, _manifestDeltaPackets;
    private static int _doorBaselineBytes = 0;

    // 最近一次（便于 UI 或调试查询）
    public static int LastSeedBatchBytes { get; private set; }
    public static int LastTransformBytes { get; private set; }
    public static int LastAnimBytes { get; private set; }
    public static int LastManifestBytes { get; private set; }
    public static int LastManifestDeltaBytes { get; private set; }
    public static int LastDoorBaselineBytes { get; private set; }

        private const int FRAME_WINDOW = 120; // 约 2 秒 (60fps) 滑动窗口
        private static readonly float[] _frameDurations = new float[FRAME_WINDOW];
        private static int _frameIndex;
        private static int _filled;
        private static bool _spawnTaskSeen;

        private static float _sceneLastIdHash; // 用于换图检测（简易）

        public static bool IsStable => _stableMarked;

        public static void ResetIfSceneChanged(string sceneId)
        {
            // 场景 id 变化：复位状态
            var hash = string.IsNullOrEmpty(sceneId) ? 0f : sceneId.GetHashCode();
            if (Mathf.Approximately(hash, _sceneLastIdHash)) return;
            _sceneLastIdHash = hash;
            Reset();
            _enterMapTs = Time.realtimeSinceStartup;
            _enterMapMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] EnterMap start ts=" + _enterMapTs + " scene=" + sceneId);
#endif
        }

        private static void Reset()
        {
            _enterMapTs = _networkReadyTs = _localPlayerReadyTs = _aiPhasesCompleteTs = _stableFrameTs = _manifestSentTs = _manifestRecvTs = _doorBaselineRecvTs = 0f;
            _enterMapMarked = _networkReadyMarked = _localReadyMarked = _aiCompleteMarked = _stableMarked = _manifestSentMarked = _manifestRecvMarked = _doorBaselineRecvMarked = false;
            _frameIndex = 0; _filled = 0;
            _spawnTaskSeen = false;

            _seedBatchBytesTotal = _seedBatchPackets = 0;
            _transformBytesTotal = _transformPackets = 0;
            _animBytesTotal = _animPackets = 0;
            _manifestBytesTotal = _manifestPackets = 0;
            _manifestDeltaBytesTotal = _manifestDeltaPackets = 0;
            _doorBaselineBytes = 0;
            LastSeedBatchBytes = LastTransformBytes = LastAnimBytes = LastManifestBytes = LastManifestDeltaBytes = LastDoorBaselineBytes = 0;
        }

        public static void MarkNetworkReady()
        {
            if (_networkReadyMarked) return;
            _networkReadyTs = Time.realtimeSinceStartup;
            _networkReadyMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] NetworkReady dt=" + (_networkReadyTs - _enterMapTs).ToString("F3") + "s");
#endif
        }

        public static void MarkLocalPlayerReady()
        {
            if (_localReadyMarked) return;
            _localPlayerReadyTs = Time.realtimeSinceStartup;
            _localReadyMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] LocalPlayerReady dt=" + (_localPlayerReadyTs - _networkReadyTs).ToString("F3") + "s");
#endif
        }

        public static void NotifySpawnTaskRegistered()
        {
            _spawnTaskSeen = true;
        }

        public static void MarkManifestSent()
        {
            if (_manifestSentMarked) return;
            _manifestSentTs = Time.realtimeSinceStartup;
            _manifestSentMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] ManifestSent dt=" + (_manifestSentTs - _localPlayerReadyTs).ToString("F3") + "s");
#endif
        }

        public static void MarkManifestReceived()
        {
            if (_manifestRecvMarked) return;
            _manifestRecvTs = Time.realtimeSinceStartup;
            _manifestRecvMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] ManifestRecv dt=" + (_manifestRecvTs - _manifestSentTs).ToString("F3") + "s");
#endif
        }

    public static void MarkDoorBaselineReceived()
    {
        if (_doorBaselineRecvMarked) return;
        _doorBaselineRecvTs = Time.realtimeSinceStartup;
        _doorBaselineRecvMarked = true;
#if DEBUG
        Debug.Log("[PERF][MET] DoorBaselineRecv dt=" + (_doorBaselineRecvTs - _localPlayerReadyTs).ToString("F3") + "s");
#endif
    }

        public static void TryMarkAIPhasesComplete()
        {
            if (_aiCompleteMarked) return;
            if (!_spawnTaskSeen) return; // 没有任何 spawn 任务则不记
            _aiPhasesCompleteTs = Time.realtimeSinceStartup;
            _aiCompleteMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] AIPhasesComplete dt=" + (_aiPhasesCompleteTs - _localPlayerReadyTs).ToString("F3") + "s");
#endif
            TryFinalizeIfStable();
        }

        /// <summary>
        /// 每帧调用：更新滑动窗口，检查是否达到“稳定帧”条件。
        /// 条件：窗口满且平均帧时长 < 20ms (约50fps以上) 且 AI 阶段完成。
        /// </summary>
        public static void UpdateFrameWindow(float deltaTime)
        {
            if (_stableMarked) return;
            _frameDurations[_frameIndex] = deltaTime * 1000f;
            _frameIndex = (_frameIndex + 1) % FRAME_WINDOW;
            if (_filled < FRAME_WINDOW) _filled++;
            if (_filled < FRAME_WINDOW) return; // 窗口未满
            if (!_aiCompleteMarked) return; // 必须先完成 AI 分阶段

            float sum = 0f;
            for (int i = 0; i < FRAME_WINDOW; i++) sum += _frameDurations[i];
            float avg = sum / FRAME_WINDOW;
            if (avg < 20f) // 阈值可调
            {
                MarkStable(avg);
            }
        }

        private static void MarkStable(float avgMs)
        {
            if (_stableMarked) return;
            _stableFrameTs = Time.realtimeSinceStartup;
            _stableMarked = true;
#if DEBUG
            Debug.Log("[PERF][MET] StableFrame avg=" + avgMs.ToString("F2") + "ms dt=" + (_stableFrameTs - _aiPhasesCompleteTs).ToString("F3") + "s");
#endif
            DumpSummary();
        }

        private static void TryFinalizeIfStable()
        {
            // 若 AI 完成时窗口已满且已足够流畅，可直接判稳
            if (_filled == FRAME_WINDOW)
            {
                float sum = 0f;
                for (int i = 0; i < FRAME_WINDOW; i++) sum += _frameDurations[i];
                float avg = sum / FRAME_WINDOW;
                if (avg < 20f) MarkStable(avg);
            }
        }

        private static void DumpSummary()
        {
            var sb = new StringBuilder();
            sb.AppendLine("[PERF][SUMMARY] Load pipeline durations:");
            sb.AppendLine("  EnterMap -> NetworkReady: " + (_networkReadyTs - _enterMapTs).ToString("F3") + "s");
            sb.AppendLine("  NetworkReady -> LocalPlayerReady: " + (_localPlayerReadyTs - _networkReadyTs).ToString("F3") + "s");
            if (_doorBaselineRecvMarked)
                sb.AppendLine("  LocalPlayerReady -> DoorBaselineRecv: " + (_doorBaselineRecvTs - _localPlayerReadyTs).ToString("F3") + "s");
            if (_manifestSentMarked)
                sb.AppendLine("  LocalPlayerReady -> ManifestSent: " + (_manifestSentTs - _localPlayerReadyTs).ToString("F3") + "s");
            if (_manifestRecvMarked)
                sb.AppendLine("  ManifestSent -> ManifestRecv: " + (_manifestRecvTs - _manifestSentTs).ToString("F3") + "s");
            // 若有 DoorBaselineRecv 也纳入“准备阶段”参考，但仍以后续节点作为起点
            var readyBaseline = _manifestRecvMarked ? _manifestRecvTs : (_doorBaselineRecvMarked ? _doorBaselineRecvTs : _localPlayerReadyTs);
            sb.AppendLine("  PostReady -> AIPhasesComplete: " + (_aiPhasesCompleteTs - readyBaseline).ToString("F3") + "s");
            sb.AppendLine("  AIPhasesComplete -> StableFrame: " + (_stableFrameTs - _aiPhasesCompleteTs).ToString("F3") + "s");
            sb.AppendLine("  Total EnterMap -> StableFrame: " + (_stableFrameTs - _enterMapTs).ToString("F3") + "s");

            // Packet stats
            sb.AppendLine("[PERF][SUMMARY] Packet sizes (compressed):");
            if (_seedBatchPackets > 0)
                sb.AppendLine("  AI_SEED_BATCH avg=" + (_seedBatchBytesTotal / (float)_seedBatchPackets).ToString("F1") + "B packets="+_seedBatchPackets+" total="+_seedBatchBytesTotal+"B");
            if (_transformPackets > 0)
                sb.AppendLine("  AI_TRANSFORM_SNAPSHOT avg=" + (_transformBytesTotal / (float)_transformPackets).ToString("F1") + "B packets="+_transformPackets+" total="+_transformBytesTotal+"B");
            if (_animPackets > 0)
                sb.AppendLine("  AI_ANIM_SNAPSHOT avg=" + (_animBytesTotal / (float)_animPackets).ToString("F1") + "B packets="+_animPackets+" total="+_animBytesTotal+"B");
            if (_manifestPackets > 0)
                sb.AppendLine("  AI_SPAWN_MANIFEST size=" + _manifestBytesTotal + "B");
            if (_manifestDeltaPackets > 0)
                sb.AppendLine("  AI_SPAWN_MANIFEST_DELTA avg=" + (_manifestDeltaBytesTotal / (float)_manifestDeltaPackets).ToString("F1") + "B packets="+_manifestDeltaPackets+" total="+_manifestDeltaBytesTotal+"B");
            if (_doorBaselineBytes > 0)
                sb.AppendLine("  DOOR_BASELINE size=" + _doorBaselineBytes + "B");
            Debug.Log(sb.ToString());
        }

        // === Public record APIs (调用点在发送/接收处) ===
        public static void RecordSeedBatchPacket(int bytes)
        {
            LastSeedBatchBytes = bytes; _seedBatchBytesTotal += bytes; _seedBatchPackets++;
        }
        public static void RecordTransformPacket(int bytes)
        {
            LastTransformBytes = bytes; _transformBytesTotal += bytes; _transformPackets++;
        }
        public static void RecordAnimPacket(int bytes)
        {
            LastAnimBytes = bytes; _animBytesTotal += bytes; _animPackets++;
        }
        public static void RecordManifestPacket(int bytes)
        {
            LastManifestBytes = bytes; _manifestBytesTotal += bytes; _manifestPackets++;
        }
        public static void RecordManifestDeltaPacket(int bytes)
        {
            LastManifestDeltaBytes = bytes; _manifestDeltaBytesTotal += bytes; _manifestDeltaPackets++;
        }
        public static void RecordDoorBaselinePacket(int bytes)
        {
            LastDoorBaselineBytes = bytes; _doorBaselineBytes = bytes; // 仅一次
        }
    }
}
