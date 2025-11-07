using System.Collections.Generic;

namespace EscapeFromDuckovCoopMod
{
    /// <summary>
    /// 客户端/服务器门状态缓存，避免重复广播与重复应用导致的音频/堆栈噪音。
    /// 简单 int->bool 缓存，可后续扩展为时间戳或脏标记。
    /// </summary>
    internal static class DoorStateCache
    {
        private static readonly Dictionary<int, bool> _states = new();
        private static bool _baselineReceived;

        public static bool TryGetCachedState(int key, out bool state) => _states.TryGetValue(key, out state);
        public static void SetCachedState(int key, bool state) => _states[key] = state;
        public static void Reset()
        {
            _states.Clear();
            _baselineReceived = false;
        }
        public static void MarkBaselineReceived() => _baselineReceived = true;
        public static bool BaselineReceived => _baselineReceived;
    }
}
