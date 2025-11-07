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

public class AIRequest : MonoBehaviour
{
    public static AIRequest Instance;
    private static readonly List<(int id, int seed)> _pendingSeedPairs = new();
    private static float _lastSeedFlushTime;
    private const int SEED_BATCH_THRESHOLD = 32; // 每批最大条数
    private const float SEED_BATCH_INTERVAL = 0.06f; // 最长延迟 60ms 刷新

    private static NetService Service => NetService.Instance;
    private static bool IsServer => Service != null && Service.IsServer;
    private static NetManager NetManager => Service?.netManager;
    private static NetDataWriter Writer => Service?.writer;
    private static NetPeer ConnectedPeer => Service?.connectedPeer;
    private static PlayerStatus LocalPlayerStatus => Service?.localPlayerStatus;
    private static bool NetworkStarted => Service != null && Service.networkStarted;

    public void Init()
    {
        Instance = this;
    }

    // 主机：针对单个 Root 发送增量种子（包含 guid 与兼容 id 两条映射）
    public void Server_SendRootSeedDelta(CharacterSpawnerRoot r, NetPeer target = null)
    {
        if (!IsServer || r == null) return;

        var idA = AITool.StableRootId(r); // 现有策略：优先用 SpawnerGuid
        var idB = AITool.StableRootId_Alt(r); // 兼容策略：忽略 guid，用 名称+位置+场景

        var seed = AITool.DeriveSeed(COOPManager.AIHandle.sceneSeed, idA);
        COOPManager.AIHandle.aiRootSeeds[idA] = seed; // 主机本地记录，便于调试

        // 改为加入待批处理列表（单条或双条）
        _pendingSeedPairs.Add((idA, seed));
        if (idA != idB) _pendingSeedPairs.Add((idB, seed));
        Server_TryFlushSeedBatch(target);
    }

    // 供补丁调用的排队接口（未来可替换所有直接发送）
    public void Server_QueueRootSeedDelta(CharacterSpawnerRoot r, NetPeer target = null)
    {
        Server_SendRootSeedDelta(r, target);
    }

    private void Server_TryFlushSeedBatch(NetPeer target = null)
    {
        if (!IsServer) return;
        var now = Time.realtimeSinceStartup;
        if (_pendingSeedPairs.Count == 0) return;
        if (_pendingSeedPairs.Count < SEED_BATCH_THRESHOLD && now - _lastSeedFlushTime < SEED_BATCH_INTERVAL)
            return; // 还没到阈值也未超时

        var w = Writer;
        if (w == null) return;
        w.Reset();
        w.Put((byte)Op.AI_SEED_BATCH);
        // 压缩格式：count 为负数表示后续使用 VarInt + Delta（按 id 升序）
        _pendingSeedPairs.Sort((a,b)=>a.id.CompareTo(b.id));
        var lastId = 0; // 仅对 id 做 delta；seed 使用绝对值，避免 deltaSeed 可能为负导致 VarInt 异常
        w.Put(-_pendingSeedPairs.Count);
        foreach (var pr in _pendingSeedPairs)
        {
            var deltaId = pr.id - lastId;
            if (deltaId < 0)
            {
                // 理论不应发生；防御性处理：回退写 0 并日志
                NetEncoding.WriteVarInt(w, 0);
                Debug.LogWarning($"[AI-SEED][BATCH][WARN] deltaId<0 id={pr.id} lastId={lastId}");
            }
            else
            {
                NetEncoding.WriteVarInt(w, deltaId);
            }
            // 直接写绝对 seed（已保证非负）
            NetEncoding.WriteVarInt(w, pr.seed);
            lastId = pr.id;
        }

        if (target == null) CoopTool.BroadcastReliable(w);
        else target.Send(w, DeliveryMethod.ReliableOrdered);

        Debug.Log($"[AI-SEED][BATCH] Flush count={_pendingSeedPairs.Count}");
        try { Performance.PerformanceMetrics.RecordSeedBatchPacket(w.Length); } catch { }
        _pendingSeedPairs.Clear();
        _lastSeedFlushTime = now;
    }

    // 手动兜底：场景或玩家就绪后可强制 flush 未满批次
    public void Server_ForceFlushSeeds()
    {
        Server_TryFlushSeedBatch();
    }

    public void Server_TryRebroadcastIconLater(int aiId, CharacterMainControl cmc)
    {
        if (!IsServer || aiId == 0 || !cmc) return;
        if (!AIName._iconRebroadcastScheduled.Add(aiId)) return; // 只安排一次

        StartCoroutine(AIName.IconRebroadcastRoutine(aiId, cmc));
    }
}