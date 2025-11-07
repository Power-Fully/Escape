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

using System;
using System.Collections.Generic;
using Object = UnityEngine.Object;
using LiteNetLib;

namespace EscapeFromDuckovCoopMod;

public class Door
{
    [ThreadStatic] public static bool _applyingDoor; // 客户端正在应用网络下发，避免误触发本地拦截
    public static bool BaselineApplied; // 客户端：是否已经收到并应用门基线
    // 关卡尚未初始化时的待应用队列：key->closed
    private static readonly Dictionary<int, bool> _pendingStates = new();
    private static float _lastFlushLogTime;
    private NetService Service => NetService.Instance;

    private bool IsServer => Service != null && Service.IsServer;
    private NetManager NetManagerInst => Service?.netManager;
    private NetDataWriter WriterInst => Service?.writer;
    private NetPeer ConnectedPeerInst => Service?.connectedPeer;
    private PlayerStatus LocalPlayerStatusInst => Service?.localPlayerStatus;
    private bool NetworkStartedFlag => Service != null && Service.networkStarted;


    // 与 Door.GetKey 一致的稳定 Key：Door_{round(pos*10)} 的 GetHashCode
    public int ComputeDoorKey(Transform t)
    {
        if (!t) return 0;
        var p = t.position * 10f;
        var k = new Vector3Int(
            Mathf.RoundToInt(p.x),
            Mathf.RoundToInt(p.y),
            Mathf.RoundToInt(p.z)
        );
        return $"Door_{k}".GetHashCode();
    }

    // 通过 key 找场景里的 Door（优先用其缓存字段 doorClosedDataKeyCached）
    public global::Door FindDoorByKey(int key)
    {
        if (key == 0) return null;
        var doors = Object.FindObjectsOfType<global::Door>(true);
        var fCache = AccessTools.Field(typeof(global::Door), "doorClosedDataKeyCached");
        var mGetKey = AccessTools.Method(typeof(global::Door), "GetKey");

        foreach (var d in doors)
        {
            if (!d) continue;
            var k = 0;
            try
            {
                k = (int)fCache.GetValue(d);
            }
            catch
            {
            }

            if (k == 0)
                try
                {
                    k = (int)mGetKey.Invoke(d, null);
                }
                catch
                {
                }

            if (k == key) return d;
        }

        return null;
    }

    // 客户端：请求把某门设为 closed/open
    public void Client_RequestDoorSetState(global::Door d, bool closed)
    {
        if (IsServer || ConnectedPeerInst == null || d == null) return;

        var key = 0;
        try
        {
            // 优先用缓存字段；无则重算（与 Door.GetKey 一致）
            key = (int)AccessTools.Field(typeof(global::Door), "doorClosedDataKeyCached").GetValue(d);
        }
        catch
        {
        }

        if (key == 0) key = ComputeDoorKey(d.transform);
        if (key == 0) return;

        var w = WriterInst;
        if (w == null) return;
        w.Reset();
        w.Put((byte)Op.DOOR_REQ_SET);
        w.Put(key);
        w.Put(closed);
        ConnectedPeerInst.Send(w, DeliveryMethod.ReliableOrdered);
    }

    // 主机：处理客户端的设门请求
    public void Server_HandleDoorSetRequest(NetPeer peer, NetPacketReader reader)
    {
        if (!IsServer) return;
        var key = reader.GetInt();
        var closed = reader.GetBool();

        var door = FindDoorByKey(key);
        if (!door) return;

        // 调原生 API，走动画/存档/切 NavMesh
        if (closed) door.Close();
        else door.Open();
        // Postfix 里会统一广播；为保险也可在此再广播一次（双发也没坏处）
        // Server_BroadcastDoorState(key, closed);
    }

    // 主机：广播一条门状态
    public void Server_BroadcastDoorState(int key, bool closed)
    {
        if (!IsServer) return;
        var w = WriterInst;
        if (w == null) return;
        w.Reset();
        w.Put((byte)Op.DOOR_STATE);
        w.Put(key);
        w.Put(closed);
        NetManagerInst.SendToAll(w, DeliveryMethod.ReliableOrdered);
    }

    // 主机：发送一次性门状态基线（全量）
    public void Server_SendDoorBaseline()
    {
    if (!IsServer) return;
    var w = WriterInst;
        if (w == null) return;

        try
        {
            var doors = UnityEngine.Object.FindObjectsOfType<global::Door>(true);
            // 预收集
            var list = new List<(int key, bool closed)>();
            foreach (var d in doors)
            {
                if (!d) continue;
                var key = 0;
                try { key = (int)AccessTools.Field(typeof(global::Door), "doorClosedDataKeyCached").GetValue(d); } catch { }
                if (key == 0) key = ComputeDoorKey(d.transform);
                if (key == 0) continue;
                var closed = true; // 默认 closed，若能读到 IsOpen 则覆盖
                try { closed = !d.IsOpen; } catch { }
                list.Add((key, closed));
            }

            // 压缩：按 key 升序排序，使用负 count 作为压缩哨兵 + VarInt delta
            list.Sort((a,b) => a.key.CompareTo(b.key));
            w.Reset();
            w.Put((byte)Op.DOOR_BASELINE);
            w.Put(-list.Count); // 负值表示后续是 delta 压缩格式
            int lastKey = 0;
            foreach (var (key, closed) in list)
            {
                var delta = key - lastKey;
                NetEncoding.WriteVarInt(w, delta);
                w.Put(closed);
                lastKey = key;
            }
            NetManagerInst.SendToAll(w, DeliveryMethod.ReliableOrdered);
            try { Performance.PerformanceMetrics.RecordDoorBaselinePacket(w.Length); } catch { }
            Debug.Log($"[DOOR][BASELINE][SEND] count={list.Count}");
        }
        catch (Exception ex)
        {
            Debug.LogError("[DOOR][BASELINE][ERROR] " + ex);
        }
    }

    // 客户端：应用门状态（反射调用 SetClosed，确保 NavMeshCut/插值/存档一致）
    public void Client_ApplyDoorState(int key, bool closed)
    {
        if (IsServer) return;

        // 关卡未初始化：仅缓存，不立即调用底层 API（避免 Unity 内部报错堆栈）
        if (!LevelManager.LevelInited)
        {
            _pendingStates[key] = closed; // 覆盖最新
            DoorStateCache.SetCachedState(key, closed);
            BaselineApplied = true; // 若收到单条状态也可认为基线或增量已经开始
            return;
        }

        var door = FindDoorByKey(key);
        if (!door)
        {
            // 若关卡已初始化但暂未找到对象，仍缓存以便后续 Flush（极端场景：对象延迟生成）
            _pendingStates[key] = closed;
            DoorStateCache.SetCachedState(key, closed);
            return;
        }

        try
        {
            _applyingDoor = true;
            var mSetClosed2 = AccessTools.Method(typeof(global::Door), "SetClosed", new[] { typeof(bool), typeof(bool) });
            if (mSetClosed2 != null)
                mSetClosed2.Invoke(door, new object[] { closed, true });
            else
            {
                if (closed) AccessTools.Method(typeof(global::Door), "Close")?.Invoke(door, null);
                else AccessTools.Method(typeof(global::Door), "Open")?.Invoke(door, null);
            }
        }
        catch (Exception ex)
        {
            Debug.LogError("[DOOR][APPLY][ERROR] key=" + key + " closed=" + closed + " ex=" + ex.Message);
            _pendingStates[key] = closed; // 回退到队列，稍后再试
        }
        finally { _applyingDoor = false; }
    }

    // 客户端：应用基线（覆盖本地缓存，不立即驱动动画，只保证状态一致）
    public void Client_ApplyDoorBaseline(NetPacketReader reader)
    {
        if (IsServer) return;
        DoorStateCache.Reset();
        var rawCount = reader.GetInt();
        bool compressed = rawCount < 0;
        var count = compressed ? -rawCount : rawCount;
        int applied = 0;
        int lastKey = 0;
        for (int i = 0; i < count; i++)
        {
            if (!compressed && reader.AvailableBytes < 9) break; // 旧格式保护
            int key;
            if (compressed)
            {
                if (reader.AvailableBytes <= 0) break;
                var delta = NetEncoding.ReadVarInt(reader);
                key = lastKey + delta;
                lastKey = key;
                if (reader.AvailableBytes < 1) break; // bool 还没到
            }
            else
            {
                key = reader.GetInt();
            }
            var closed = reader.GetBool();
            DoorStateCache.SetCachedState(key, closed);
            applied++;

            // 若关卡未初始化：全部暂存，等待 Flush
            if (!LevelManager.LevelInited)
            {
                _pendingStates[key] = closed;
                continue;
            }

            var d = FindDoorByKey(key);
            if (!d)
            {
                _pendingStates[key] = closed; // 对象尚未生成，后续 Flush
                continue;
            }
            try
            {
                _applyingDoor = true;
                var current = false;
                try { current = !d.IsOpen; } catch { }
                if (current != closed)
                {
                    var mSetClosed2 = AccessTools.Method(typeof(global::Door), "SetClosed", new[] { typeof(bool), typeof(bool) });
                    if (mSetClosed2 != null)
                        mSetClosed2.Invoke(d, new object[] { closed, true });
                    else
                    {
                        if (closed) AccessTools.Method(typeof(global::Door), "Close")?.Invoke(d, null);
                        else AccessTools.Method(typeof(global::Door), "Open")?.Invoke(d, null);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[DOOR][BASELINE][DEFER] key=" + key + " ex=" + ex.Message);
                _pendingStates[key] = closed; // 重试队列
            }
            finally { _applyingDoor = false; }
        }
        BaselineApplied = true;
        Debug.Log($"[DOOR][BASELINE][RECV] format={(compressed ? "compressed" : "legacy")} total={count} applied={applied}");
        try { Performance.PerformanceMetrics.MarkDoorBaselineReceived(); } catch { }
        TryFlushPending(); // 收到后尝试立即刷新（若 Level 已经完成初始化）
    }

    // 关卡初始化后调用（在 Mod.LevelManager_OnLevelInitialized 或其他安全点）
    public static void TryFlushPending()
    {
        if (!LevelManager.LevelInited) return;
        if (_pendingStates.Count == 0) return;
        int applied = 0;
        foreach (var kv in _pendingStates.ToArray())
        {
            var d = COOPManager.Door.FindDoorByKey(kv.Key);
            if (!d) continue;
            try
            {
                _applyingDoor = true;
                var current = false; try { current = !d.IsOpen; } catch { }
                if (current != kv.Value)
                {
                    var mSetClosed2 = AccessTools.Method(typeof(global::Door), "SetClosed", new[] { typeof(bool), typeof(bool) });
                    if (mSetClosed2 != null)
                        mSetClosed2.Invoke(d, new object[] { kv.Value, true });
                    else
                    {
                        if (kv.Value) AccessTools.Method(typeof(global::Door), "Close")?.Invoke(d, null);
                        else AccessTools.Method(typeof(global::Door), "Open")?.Invoke(d, null);
                    }
                }
                applied++;
            }
            catch (Exception ex)
            {
                Debug.LogError("[DOOR][FLUSH][ERROR] key=" + kv.Key + " ex=" + ex.Message);
            }
            finally { _applyingDoor = false; }
        }
        _pendingStates.Clear();
        var now = Time.unscaledTime;
        if (now - _lastFlushLogTime > 0.5f)
        {
            Debug.Log("[DOOR][FLUSH] applied=" + applied);
            _lastFlushLogTime = now;
        }
    }
}