// Escape-From-Duckov-Coop-Mod-Preview
// 网络压缩编码辅助：VarInt 与后续可扩展 Delta。
using LiteNetLib;
using System;

namespace EscapeFromDuckovCoopMod
{
    internal static class NetEncoding
    {
        // 无符号 VarInt（7-bit continuation）。仅用于非负整型字段（id/count等）。
        public static void WriteVarInt(NetDataWriter w, int value)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "VarInt only supports non-negative values");
            uint v = (uint)value;
            while (v >= 0x80)
            {
                w.Put((byte)(v | 0x80));
                v >>= 7;
            }
            w.Put((byte)v);
        }

        public static int ReadVarInt(NetPacketReader r)
        {
            int shift = 0;
            int result = 0;
            while (true)
            {
                if (r.AvailableBytes <= 0) throw new Exception("VarInt truncated");
                byte b = r.GetByte();
                result |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 35) throw new Exception("VarInt too long");
            }
            return result;
        }
    }
}
