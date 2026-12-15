using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using ExileImGui2;
using GameOffsets2.Native;
using SColor = System.Drawing.Color;

namespace ExileMaps;

// The Rite reward table: a reward belongs to a (step, slot) cell, not to a map. Step k is the line's (k+1)-th map,
// the slot its place among the previous map's connections sorted by (x, y), picked maps and empty slots left out.
// A cell clicked becomes its step's target; the planner then only takes routes through every target.
public partial class ExileMapsCore
{
    private const int RiteSlots = 5;
    private const double RiteReachBudgetMs = 40;

    private bool riteWindowActive;
    private int riteWindowTick;
    private bool riteTableActive;
    private string riteStatus;
    private string riteStatusTip;
    private int riteTableSeed;
    private int riteTableDepth;
    private int riteTableLimit;
    private int riteTargetsVersion;
    private int[] riteTaken = [];
    private List<Vector2i> riteTakenMaps = new();
    private bool[,] riteReach = new bool[0, RiteSlots];
    private bool riteReachCut;
    private (int seed, int depth, Vector2i tip, int limit, bool unlocked, int valid, int starts, int mapVer) riteReachKey;
    private readonly Dictionary<(int step, int slot), Vector2i> riteRouteMaps = new();

    private static readonly Dictionary<int, int> NoRiteTargets = new();

    private static readonly Dictionary<string, string> RiteShortNames = new(StringComparer.Ordinal)
    {
        ["RitualRiteOtherMapsIncreasedTribute"] = "Others: +25% tribute",
        ["RitualRiteOtherMapsFreeRerolls"] = "Others: free 1st reroll",
        ["RitualRiteOtherMapsRerollCost"] = "Others: reroll -20% cost",
        ["RitualRiteOtherMapsAdditionalRerolls"] = "Others: +1 reroll",
        ["RitualRiteOtherMapsAdditionalPacks"] = "Others: +1 Wildwood pack",
        ["RitualRiteOtherMapsRewardsAmount"] = "Others: +20% favours",
        ["RitualRiteContainsVeryRareUnique"] = "Very rare unique",
    };

    private static string RiteShortName(RitualModDef d)
    {
        if (d == null) return "-";
        if (RiteShortNames.TryGetValue(d.id, out var name)) return name;
        if (!string.IsNullOrEmpty(d.item)) return d.count > 1 ? $"{d.count}x {d.item}" : d.item;
        return ForetellText(d);
    }

    // The targets of the shown seed; another seed clears them.
    private Dictionary<int, int> RiteTargets(int seed)
    {
        var f = Settings.Features;
        f.RitualTargets ??= new();
        if (seed != 0 && f.RitualTargetSeed != seed)
        {
            f.RitualTargetSeed = seed;
            if (f.RitualTargets.Count > 0) { f.RitualTargets.Clear(); riteTargetsVersion++; }
        }
        return f.RitualTargets;
    }

    // The targets the searches obey: none while the table is off, since they can't be seen or cleared then.
    private Dictionary<int, int> RiteTargetMap() =>
        Settings.Features.RitualRewardTable ? Settings.Features.RitualTargets ?? NoRiteTargets : NoRiteTargets;

    private void ToggleRiteTarget(int step, int slot)
    {
        var targets = RiteTargets(riteTableSeed);
        if (targets.TryGetValue(step, out int cur) && cur == slot) targets.Remove(step);
        else targets[step] = slot;
        riteTargetsVersion++;
        if (riteTableDepth == 0 && Settings.Features.RitualPlanner) ritualStartSearchPending = true;
    }

    // How routes are ranked: by the foretelling weights when any reward in the grid has one, else by price.
    private enum RiteRank { None, Weight, Price }
    private RiteRank riteRank;

    private const string RiteNoRankNote = "No prices or weights: enable NinjaPricer or set weights";

    private RiteRank RiteRankNow()
    {
        bool priced = false;
        int limit = RitualMaxLine();
        for (int step = 1; step < limit; step++)
            for (int slot = 0; slot < (step == 1 ? RiteSlots : RiteSlots - 1); slot++)
            {
                var mods = ForetellRoll(step, slot);
                if (MathF.Abs(ForetellWeightOf(mods)) >= 0.05f) return RiteRank.Weight;
                priced |= ForetellValueOf(mods) > 0f;
            }
        return priced ? RiteRank.Price : RiteRank.None;
    }

    private float RiteScore(List<RitualModDef> mods) =>
        riteRank == RiteRank.Price ? ForetellValueOf(mods) : ForetellWeightOf(mods);

    private bool RiteCellReached(int step, int slot) =>
        step >= 0 && step < riteReach.GetLength(0) && slot >= 0 && slot < RiteSlots && riteReach[step, slot];

    private string RiteNoRouteWhy()
    {
        var ahead = RiteTargetMap().Where(p => p.Key >= riteTableDepth).OrderBy(p => p.Key).ToList();
        if (!riteReachCut)
            foreach (var (step, slot) in ahead)
                if (!RiteCellReached(step, slot)) return $"no line reaches step {step} slot {slot + 1}";
        return ahead.Count > 1 ? "no line passes through all the targets" : "no line reaches the target";
    }

    // Per frame while the selection is open: targets kept for this seed, the slot taken at each picked step and the
    // cells a whole valid line can reach (redone when the line, the game's list of maps to pick or the map data change).
    private void RefreshRiteTable(int seed, int depth, List<Vector2i> selected, List<Vector2i> options)
    {
        RiteTargets(seed);
        if (!Settings.Features.RitualRewardTable) return;
        int limit = RitualMaxLine();
        RitualValidNow();

        var taken = new int[Math.Max(limit, 1)];
        Array.Fill(taken, -1);
        var walk = new List<Vector2i>();
        for (int k = 0; k < selected.Count; k++)
        {
            if (k > 0 && k < taken.Length)
                taken[k] = RitualCandidatesMemo(selected[k - 1], walk).FindIndex(v => SameCoord(v, selected[k]));
            walk.Add(selected[k]);
        }
        riteTaken = taken;
        riteTakenMaps = new List<Vector2i>(selected);

        var key = (seed, depth, depth > 0 ? selected[^1] : default, limit, Settings.Features.RitualPlanUnlockedOnly,
            ritualValidHash, options.Count, mapCacheVersion);
        if (!key.Equals(riteReachKey))
        {
            riteReachKey = key;
            var reach = new bool[Math.Max(limit, 1), RiteSlots];
            var s = new RiteSearch
            {
                Limit = limit,
                Deadline = Stopwatch.GetTimestamp() + (long)(RiteReachBudgetMs * Stopwatch.Frequency / 1000.0),
            };
            if (depth == 0)
            {
                foreach (var start in options)
                {
                    if (s.TimedOut) break;
                    if (!RitualSelectable(start) || !RitualPlannable(start)) continue;
                    RiteReachWalk(1, start, new List<Vector2i> { start }, false, reach, s);
                }
            }
            else RiteReachWalk(depth, selected[^1], new List<Vector2i>(selected), true, reach, s);
            riteReach = reach;
            riteReachCut = s.TimedOut;
        }

        riteTableSeed = seed;
        riteTableDepth = depth;
        riteTableLimit = limit;
        riteTableActive = true;
    }

    // Laid out in the last frames and the game's selection still open: the window's state is current.
    private bool RiteWindowLive()
    {
        if (!riteWindowActive || TickCount - riteWindowTick > 2) return false;
        try { return PanelReads.SelectionActive(GameController.Memory, AtlasPanel?.Address ?? 0); }
        catch { return false; }
    }

    // Marks the cells of every whole line after tip (its next map being step `depth`); true when one gets to the end.
    private bool RiteReachWalk(int depth, Vector2i tip, List<Vector2i> line, bool liveStep, bool[,] reach, RiteSearch s)
    {
        if (depth >= s.Limit) return true;
        if (s.Expired()) return false;
        var candidates = RitualCandidatesMemo(tip, line);
        bool any = false;
        for (int i = 0; i < candidates.Count && i < RiteSlots; i++)
        {
            var c = candidates[i];
            if (liveStep ? !RitualSelectableNow(c) : !RitualSelectable(c)) continue;
            if (!RitualPlannable(c)) continue;
            line.Add(c);
            bool whole = RiteReachWalk(depth + 1, c, line, false, reach, s);
            line.RemoveAt(line.Count - 1);
            if (whole) { reach[depth, i] = true; any = true; }
        }
        return any;
    }

    private void DrawRiteTable()
    {
        if (!RiteWindowLive() || !riteTableActive) return;
        int limit = riteTableLimit, depth = riteTableDepth;
        if (limit < 2) return;
        var targets = RiteTargets(riteTableSeed);

        const float pad = 3f;
        float lineH = ImGui.GetTextLineHeight();
        int steps = limit - 1;
        var cells = new RiteCell[limit, RiteSlots];
        var colW = new float[RiteSlots];
        for (int slot = 0; slot < RiteSlots; slot++) colW[slot] = ImGui.CalcTextSize($"Slot {slot + 1}").X;
        float maxValue = 0f;
        for (int step = 1; step <= steps; step++)
            for (int slot = 0; slot < RiteSlots; slot++)
            {
                if (slot == RiteSlots - 1 && step != 1) continue;
                var cell = RiteCellAt(step, slot);
                cells[step, slot] = cell;
                maxValue = MathF.Max(maxValue, cell.Value);
                foreach (var line in cell.Lines) colW[slot] = MathF.Max(colW[slot], ImGui.CalcTextSize(line.text).X);
            }

        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(2f, 1f));
        var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendX;
        if (ImGui.BeginTable("##rite_grid", RiteSlots + 1, flags))
        {
            ImGui.TableSetupColumn("Step", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Step").X);
            for (int slot = 0; slot < RiteSlots; slot++)
                ImGui.TableSetupColumn($"Slot {slot + 1}", ImGuiTableColumnFlags.WidthFixed, colW[slot] + pad * 2f);
            ImGui.TableHeadersRow();

            for (int step = 1; step <= steps; step++)
            {
                int rowLines = 1;
                for (int slot = 0; slot < RiteSlots; slot++)
                    if (cells[step, slot] is { } c) rowLines = Math.Max(rowLines, c.Lines.Count);
                float rowH = rowLines * lineH + pad * 2f;

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (step < depth) ImGui.TextDisabled(step.ToString());
                else ImGui.TextUnformatted(step.ToString());

                for (int slot = 0; slot < RiteSlots; slot++)
                {
                    ImGui.TableNextColumn();
                    if (cells[step, slot] is not { } c) continue;
                    bool isTarget = targets.TryGetValue(step, out int t) && t == slot;
                    DrawRiteCell(step, slot, c, new Vector2(colW[slot] + pad * 2f, rowH), pad, isTarget, maxValue);
                }
            }
            ImGui.EndTable();
        }
        ImGui.PopStyleVar();

        int live = targets.Count(p => p.Key >= depth && p.Key < limit);
        if (targets.Count > 0)
        {
            ImGui.TextUnformatted($"{live} target{(live == 1 ? "" : "s")} ahead");
            ImGui.SameLine();
            if (ImGui.SmallButton("Clear targets")) { targets.Clear(); riteTargetsVersion++; }
        }
        foreach (var (step, slot) in targets)
            if (step < depth && step < riteTaken.Length && riteTaken[step] != slot)
                ImGui.TextDisabled($"step {step} was taken in slot {riteTaken[step] + 1}, not the target slot {slot + 1}");
        if (riteReachCut) ImGui.TextDisabled($"reach check stopped at its {RiteReachBudgetMs:0} ms budget: nothing dimmed");
        if (!Settings.Features.RitualPlanner && targets.Count > 0) ImGui.TextDisabled("turn on the Route planner to plan through the targets");
    }

    private sealed class RiteCell
    {
        public List<RitualModDef> Mods;
        public float Value;
        public float Weight;
        public bool Picked;
        public bool Taken;
        public bool Dim;
        public bool Route;
        public readonly List<(string text, SColor color)> Lines = new();
    }

    private static readonly SColor RitualTargetColor = SColor.FromArgb(255, 255, 152, 105);
    private static readonly SColor RiteRouteFrame = SColor.FromArgb(255, 255, 220, 90);
    private static readonly SColor RiteSubText = SColor.FromArgb(255, 170, 170, 170);

    // A cell's rewards, value, and the map on it (the one taken there, or the route's), as text lines.
    private RiteCell RiteCellAt(int step, int slot)
    {
        var mods = ForetellRoll(step, slot);
        var c = new RiteCell { Mods = mods, Value = ForetellValueOf(mods), Weight = ForetellWeightOf(mods) };
        c.Picked = step < riteTableDepth;
        c.Taken = c.Picked && step < riteTaken.Length && riteTaken[step] == slot;
        c.Dim = c.Picked ? !c.Taken : !riteReachCut && !RiteCellReached(step, slot);
        c.Route = riteRouteMaps.TryGetValue((step, slot), out var routeMap);

        float alpha = c.Dim ? 0.35f : 1f;
        foreach (var m in mods) c.Lines.Add((RiteShortName(m), EColor.Fade(ForetellColor(m), alpha)));
        if (c.Value > 0f) c.Lines.Add(($"{c.Value:0.##} {foretellPriceUnit}", EColor.Fade(RiteSubText, alpha)));
        if (c.Taken && step < riteTakenMaps.Count) c.Lines.Add(($"{NodeNameAt(riteTakenMaps[step])} (taken)", SColor.White));
        else if (c.Route) c.Lines.Add((NodeNameAt(routeMap), EColor.Fade(RiteRouteFrame, 0.8f)));
        return c;
    }

    private void DrawRiteCell(int step, int slot, RiteCell c, Vector2 size, float pad, bool isTarget, float maxValue)
    {
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;

        ImGui.InvisibleButton($"##rite_cell_{step}_{slot}", size);
        bool hovered = ImGui.IsItemHovered();
        if (!c.Picked && ImGui.IsItemClicked(ImGuiMouseButton.Left)) ToggleRiteTarget(step, slot);

        // Ranked by price, the ramp follows the cell's share of the grid's best value.
        float ramp = riteRank == RiteRank.Price && maxValue > 0f ? c.Value / maxValue * maxForetellWeight : c.Weight;
        SColor bg = MathF.Abs(ramp) < 0.5f
            ? SColor.FromArgb(70, 70, 70, 70)
            : EColor.Fade(WeightRampColor(ramp, minForetellWeight, maxForetellWeight), 0.35f);
        if (c.Dim) bg = SColor.FromArgb(50, 25, 25, 25);
        if (c.Taken) bg = SColor.FromArgb(130, 80, 130, 80);
        if (isTarget) bg = EColor.Fade(RitualTargetColor, 0.45f);
        dl.AddRectFilled(min, max, EColor.U32(bg), 3f);
        if (isTarget) dl.AddRect(min, max, EColor.U32(RitualTargetColor), 3f, 2f, ImDrawFlags.None);
        if (c.Route) dl.AddRect(min + new Vector2(1f, 1f), max - new Vector2(1f, 1f), EColor.U32(RiteRouteFrame), 3f, 2f, ImDrawFlags.None);
        if (hovered && !c.Picked) dl.AddRect(min, max, EColor.U32(SColor.FromArgb(160, 255, 255, 255)), 3f, 1f, ImDrawFlags.None);

        float lineH = ImGui.GetTextLineHeight();
        var at = min + new Vector2(pad, pad);
        foreach (var (text, color) in c.Lines)
        {
            dl.AddText(at, EColor.U32(color), text);
            at.Y += lineH;
        }

        if (hovered)
        {
            var tip = string.Join("\n", c.Mods.Select(ForetellText));
            tip += $"\nstep {step}, slot {slot + 1}   weight {c.Weight:0.#}";
            if (c.Value > 0f) tip += $"   {c.Value:0.##} {foretellPriceUnit}";
            if (c.Taken) tip += "\ntaken";
            else if (c.Picked) tip += "\nthis step is already picked";
            else
            {
                if (c.Dim) tip += "\nno whole line reaches this cell";
                tip += isTarget ? "\nclick to clear the target" : "\nclick to make it this step's target";
            }
            ImGui.SetTooltip(tip);
        }
    }
}
