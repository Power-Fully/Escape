// 临时健康追踪器：前若干秒定期输出当前 Max/Cur 以及反射字段，帮助定位 40 锁死来源
using UnityEngine;

namespace EscapeFromDuckovCoopMod
{
    public class HealthDebugTracker : MonoBehaviour
    {
        private Health _h;
        private float _next;
        private int _ticks;
        public float Interval = 0.2f; // 5Hz
        public int MaxTicks = 30;      // ~6 秒

        void Start()
        {
            _h = GetComponentInChildren<Health>(true);
            Debug.Log("[HP][TRACKER] attached hash=" + GetHashCode());
        }

        void Update()
        {
            if (!_h) return;
            if (Time.time < _next) return;
            _next = Time.time + Interval;
            _ticks++;
            float mx=0, cur=0, defMx=0, lastMx=0;
            try { mx = _h.MaxHealth; } catch {}
            try { cur = _h.CurrentHealth; } catch {}
            try { defMx = (float)(HealthTool.FI_defaultMax?.GetValue(_h) ?? 0); } catch {}
            try { lastMx = (float)(HealthTool.FI_lastMax?.GetValue(_h) ?? 0); } catch {}
            string path = gameObject.name;
            try {
                // 构造层级路径以便区分多个 Health 组件归属
                Transform t = transform;
                int depth=0;
                while (t.parent != null && depth < 6) { path = t.parent.name + "/" + path; t = t.parent; depth++; }
            } catch {}
            bool isLocal = CharacterMainControl.Main && _h == CharacterMainControl.Main.Health;
            Debug.Log($"[HP][TRACE][{_ticks}] mx={mx:F1} cur={cur:F1} defField={defMx:F1} lastField={lastMx:F1} local={isLocal} path={path}");
            if (_ticks >= MaxTicks) Destroy(this);
        }
    }
}
