// Escape-From-Duckov-Coop-Mod-Preview
// Copyright (C) 2025  Mr.sans and InitLoader's team
//
// This program is not a free software.
// It's distributed under a license based on AGPL-3.0,
// with strict additional restrictions:
//  YOU MUST NOT use this software for commercial purposes.
//  YOU MUST NOT use this software to run a headless game server.
//  YOU MUST include a conspicuous notice of attribution to
//  Mr-sans-and-InitLoader-s-team/Escape-From-Duckov-Coop-Mod-Preview as the original author.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.

namespace EscapeFromDuckovCoopMod;

public sealed class NetAiVisibilityGuard : MonoBehaviour
{
    private bool _inited;
    private Light[] _lights;
    private ParticleSystem[] _particles;
    private Renderer[] _renderers;
    private bool _visible;
    private float _lastEvalTime;
    private const float EVAL_INTERVAL = 0.5f; // 半秒评估一次，避免每帧遍历组件
    private const float HIDE_DISTANCE = 180f; // 超出此距离直接隐藏（与服务器远距离降频一致）
    private const float SHOW_DISTANCE = 160f; // 回显阈值（迟滞避免抖动）

    private void EnsureCache()
    {
        if (_inited) return;
        _renderers = GetComponentsInChildren<Renderer>(true);
        _lights = GetComponentsInChildren<Light>(true);
        _particles = GetComponentsInChildren<ParticleSystem>(true);
        _inited = true;
    }

    public void SetVisible(bool v)
    {
        EnsureCache();
        if (_renderers != null)
            foreach (var r in _renderers)
                if (r)
                    r.enabled = v;
        if (_lights != null)
            foreach (var l in _lights)
                if (l)
                    l.enabled = v;
        if (_particles != null)
            foreach (var ps in _particles)
            {
                if (!ps) continue;
                var em = ps.emission;
                em.enabled = v;
            }
        //这些可能是无意义的开关hhhhhh
        _visible = v;
    }

    private void Update()
    {
        var main = CharacterMainControl.Main;
        if (!main) return;
        if (Time.time - _lastEvalTime < EVAL_INTERVAL) return;
        _lastEvalTime = Time.time;

        var d = (main.transform.position - transform.position).sqrMagnitude;
        var hide2 = HIDE_DISTANCE * HIDE_DISTANCE;
        var show2 = SHOW_DISTANCE * SHOW_DISTANCE;
        if (_visible && d > hide2) SetVisible(false);
        else if (!_visible && d < show2) SetVisible(true);
    }
}