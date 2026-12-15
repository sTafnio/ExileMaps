using System;
using System.Collections.Generic;
using ExileCore2.PoEMemory.Elements.AtlasElements;
using ExileCore2.Shared.Interfaces;
using GameOffsets2.Native;

namespace ExileMaps;

// AtlasPanel fields read from the game's memory, where ExileCore2 is on an old layout. Offsets are PoE2 1.0.0.4.3's
// (build 2026-12-15_9C7A8F1E); there ExileCore2 finds no nodes, no connections, seed 0 and no picked maps, and its
// ServerData.AtlasStats is empty. Read-only.
internal static class PanelReads
{
    private const int DescriptionsOffset = 0x5C0;    // vector of 0x18-byte entries: i32 x, y, node element, 3D description
    private const int PointsOffset = 0x5D8;          // vector of 0x44-byte entries: i32 x, y, then 5 x {i32 x, y, curve}
    private const int SelectionOpenOffset = 0x67F;   // u8, 1 while the Rite selection is open
    private const int SeedOffset = 0x688;            // i32, the Rite's seed
    private const int SelectableOffset = 0x690;      // vector of {i32 x, i32 y}: the valid starts, then the next maps
    private const int PickedOffset = 0x6A8;          // vector of {i32 x, i32 y}: the maps picked, in order
    private const int OwnerOffset = 0x308;           // AtlasPanel -> owner
    private const int ClientOffset = 0x1B0;          // owner -> client
    private const int AtlasStatsOffset = 0x3CA8;     // client -> atlas stats
    private const int StatRecordsOffset = 0x418;     // vector of 0x28-byte records: u32 Stats key at +0, i32 value at +8
    private const int DescriptionSize = 0x18;
    private const int PointsSize = 0x44;
    private const int PointsSlots = 5;
    private const int RecordSize = 0x28;
    private const int RecordValue = 8;
    private const int MaxRecords = 4096;
    private const int MaxCoords = 1024;
    private const int MaxNodes = 65536;

    private sealed record NodeList(long Begin, byte[] Raw, List<AtlasNodeDescription> Nodes);
    private static NodeList lastNodes;

    // The loaded atlas nodes. ExileCore2's list when it has one, so a HUD update takes over by itself.
    public static List<AtlasNodeDescription> Nodes(AtlasPanel panel)
    {
        if (panel == null || panel.Address == 0) return [];
        var core = panel.Descriptions;
        if (core is { Count: > 0 }) return core;

        var raw = ReadVector(panel.M, panel.Address + DescriptionsOffset, DescriptionSize, MaxNodes, out long begin);
        if (raw == null || raw.Length == 0) return [];
        var last = lastNodes;
        if (last != null && last.Begin == begin && last.Raw.AsSpan().SequenceEqual(raw)) return last.Nodes;

        var nodes = new List<AtlasNodeDescription>(raw.Length / DescriptionSize);
        for (int i = 0; i < raw.Length; i += DescriptionSize)
            nodes.Add(panel.GetObject<AtlasNodeDescription>(begin + i));
        lastNodes = new NodeList(begin, raw, nodes);
        return nodes;
    }

    // Each node's connection slots; an empty slot is (0, 0). ExileCore2's list when it has one.
    public static List<AtlasPointSet> Points(AtlasPanel panel)
    {
        if (panel == null || panel.Address == 0) return [];
        var core = panel.Points;
        if (core is { Count: > 0 }) return core;

        var raw = ReadVector(panel.M, panel.Address + PointsOffset, PointsSize, MaxNodes, out _);
        if (raw == null) return [];
        var points = new List<AtlasPointSet>(raw.Length / PointsSize);
        for (int i = 0; i < raw.Length; i += PointsSize)
        {
            var targets = new List<Vector2i>(PointsSlots);
            for (int t = 0; t < PointsSlots; t++)
                targets.Add(CoordAt(raw, i + 8 + t * 12));
            points.Add(new AtlasPointSet(CoordAt(raw, i), targets));
        }
        return points;
    }

    public static bool SelectionActive(IMemory m, long panel) =>
        panel != 0 && m.Read<byte>(panel + SelectionOpenOffset) == 1;

    public static int RiteSeed(IMemory m, long panel) => panel == 0 ? 0 : m.Read<int>(panel + SeedOffset);

    public static List<Vector2i> SelectableMaps(IMemory m, long panel) => Coords(m, panel, SelectableOffset);

    public static List<Vector2i> PickedMaps(IMemory m, long panel) => Coords(m, panel, PickedOffset);

    private static List<Vector2i> Coords(IMemory m, long panel, int offset)
    {
        var list = new List<Vector2i>();
        if (panel == 0) return list;
        var raw = ReadVector(m, panel + offset, 8, MaxCoords, out _);
        for (int i = 0; i < (raw?.Length ?? 0); i += 8)
            list.Add(CoordAt(raw, i));
        return list;
    }

    private static Vector2i CoordAt(byte[] raw, int at) =>
        new(BitConverter.ToInt32(raw, at), BitConverter.ToInt32(raw, at + 4));

    // A std::vector's bytes; empty for an empty one, null when its pointers make no sense.
    private static byte[] ReadVector(IMemory m, long address, int entrySize, int maxEntries, out long begin)
    {
        begin = m.Read<long>(address);
        long bytes = m.Read<long>(address + 8) - begin;
        if (bytes == 0) return [];
        if (begin == 0 || bytes < 0 || bytes % entrySize != 0 || bytes / entrySize > maxEntries) return null;
        var raw = m.ReadBytes(begin, (int)bytes);
        return raw?.Length == bytes ? raw : null;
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
        var raw = ReadVector(m, stats + StatRecordsOffset, RecordSize, MaxRecords, out _);
        if (raw == null) return null;
        var result = new Dictionary<int, int>();
        for (int r = 0; r + RecordSize <= raw.Length; r += RecordSize)
        {
            int id = (int)BitConverter.ToUInt32(raw, r);
            result[id] = result.GetValueOrDefault(id) + BitConverter.ToInt32(raw, r + RecordValue);
        }
        return result;
    }
}
