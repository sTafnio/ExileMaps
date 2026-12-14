using System;
using System.Collections.Generic;
using ExileCore2.Shared.Interfaces;
using GameOffsets2.Native;

namespace ExileMaps;

// ExileCore2 returns wrong Rite values on PoE2 1.0.0.2 (build 2026-12-11_FD0F0DAA):
// AtlasPanel.IsRitualForetoldSelectionActive is always false, AtlasPanel.SelectableForetoldRitualMaps reads 4 bytes
// late (+0x68C) and comes back empty, and ServerData.AtlasStats is empty, so rolls lose the stat-gated rows, the
// second mod and the longer line. These read the game's own fields; core's RitualForetoldSeed and
// SelectedForetoldRitualMaps are right and stay in use. Read-only.
internal static class RiteReads
{
    private const int SelectionOpenOffset = 0x677;   // u8, 1 while the Rite selection is open
    private const int SelectableOffset = 0x688;      // vector of {i32 x, i32 y}: the valid starts, then the next maps
    private const int OwnerOffset = 0x308;           // AtlasPanel -> owner
    private const int ClientOffset = 0x1B0;          // owner -> client
    private const int AtlasStatsOffset = 0x3CA8;     // client -> atlas stats
    private const int StatRecordsOffset = 0x418;     // vector of 0x28-byte records: u32 Stats key at +0, i32 value at +8
    private const int RecordSize = 0x28;
    private const int RecordValue = 8;
    private const int MaxRecords = 4096;
    private const int MaxSelectable = 1024;

    public static bool SelectionActive(IMemory m, long panel) =>
        panel != 0 && m.Read<byte>(panel + SelectionOpenOffset) == 1;

    public static List<Vector2i> SelectableMaps(IMemory m, long panel)
    {
        var list = new List<Vector2i>();
        if (panel == 0) return list;
        long begin = m.Read<long>(panel + SelectableOffset);
        long bytes = m.Read<long>(panel + SelectableOffset + 8) - begin;
        if (begin == 0 || bytes <= 0 || bytes % 8 != 0 || bytes / 8 > MaxSelectable) return list;
        var raw = m.ReadBytes(begin, (int)bytes);
        for (int i = 0; i + 8 <= raw.Length; i += 8)
            list.Add(new Vector2i(BitConverter.ToInt32(raw, i), BitConverter.ToInt32(raw, i + 4)));
        return list;
    }

    // As the game builds the roll's stat list: Stats key -> value, a repeated key summed. Null when unreadable.
    public static Dictionary<int, int> AtlasStats(IMemory m, long panel)
    {
        if (panel == 0) return null;
        long owner = m.Read<long>(panel + OwnerOffset);
        if (owner == 0) return null;
        long client = m.Read<long>(owner + ClientOffset);
        if (client == 0) return null;
        long stats = m.Read<long>(client + AtlasStatsOffset);
        if (stats == 0) return null;
        long begin = m.Read<long>(stats + StatRecordsOffset);
        long bytes = m.Read<long>(stats + StatRecordsOffset + 8) - begin;
        var result = new Dictionary<int, int>();
        if (bytes == 0) return result;
        if (begin == 0 || bytes < 0 || bytes % RecordSize != 0 || bytes / RecordSize > MaxRecords) return null;
        var raw = m.ReadBytes(begin, (int)bytes);
        for (int r = 0; r + RecordSize <= raw.Length; r += RecordSize)
        {
            int id = (int)BitConverter.ToUInt32(raw, r);
            result[id] = result.GetValueOrDefault(id) + BitConverter.ToInt32(raw, r + RecordValue);
        }
        return result;
    }
}
