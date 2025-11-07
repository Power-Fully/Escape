using System.Collections.Generic;
using UnityEngine;

namespace EscapeFromDuckovCoopMod
{
    /// <summary>
    /// 日志节流：在热启动窗口内对高频错误/警告做一次性或采样输出，避免大量堆栈影响性能。
    /// 默认热窗口 5 秒，可扩展。
    /// </summary>
    internal static class LogThrottle
    {
        private static readonly Dictionary<string, int> _errorCounts = new();
        private static readonly Dictionary<string, int> _warnCounts = new();
        private static float _startTime;
        private const float HOT_WINDOW_SEC = 5f;
        private static bool _inited;

        private static void EnsureInit()
        {
            if (_inited) return;
            _startTime = Time.realtimeSinceStartup;
            _inited = true;
        }

        private static bool InHotWindow => Time.realtimeSinceStartup - _startTime <= HOT_WINDOW_SEC;

        public static void ErrorOnce(string key)
        {
            EnsureInit();
            if (!_errorCounts.ContainsKey(key))
            {
                _errorCounts[key] = 1;
                Debug.LogError(key); // 首次带堆栈
            }
            else if (InHotWindow)
            {
                _errorCounts[key]++;
                if (_errorCounts[key] % 50 == 0) // 每 50 次回报一次汇总
                    Debug.LogError(key + " [SUPPRESSED x" + _errorCounts[key] + "]");
            }
            else
            {
                // 热窗口结束：稀疏继续（如每 200 次）
                _errorCounts[key]++;
                if (_errorCounts[key] % 200 == 0)
                    Debug.LogError(key + " [SUPPRESSED x" + _errorCounts[key] + "]");
            }
        }

        public static void WarnOnce(string key)
        {
            EnsureInit();
            if (!_warnCounts.ContainsKey(key))
            {
                _warnCounts[key] = 1;
                Debug.LogWarning(key);
            }
            else if (InHotWindow)
            {
                _warnCounts[key]++;
                if (_warnCounts[key] % 100 == 0)
                    Debug.LogWarning(key + " [SUPPRESSED x" + _warnCounts[key] + "]");
            }
            else
            {
                _warnCounts[key]++;
                if (_warnCounts[key] % 300 == 0)
                    Debug.LogWarning(key + " [SUPPRESSED x" + _warnCounts[key] + "]");
            }
        }
    }
}
