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

    private bool riteTableActive;
    private int riteTableTick;
    private int riteTableSeed;
    private int riteTableDepth;
    private int riteTableLimit;
    private int riteTargetsVersion;
    private int[] riteTaken = [];
    private bool[,] riteReach = new bool[0, RiteSlots];
    private bool riteReachCut;
    private (int seed, int depth, Vector2i tip, int limit, bool unlocked, int valid, int starts, int mapVer) riteReachKey;
    private readonly HashSet<(int step, int slot)> riteRouteCells = new();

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

    private const string RiteNoWeightsNote =
        "No foretelling weights set: enable NinjaPricer and press Auto-assign from prices, or set weights under Ritual foretellings";

    // Whether any reward in the current grid (steps 1 .. limit - 1) has a nonzero foretelling weight.
    private bool RiteGridHasWeights()
    {
        int limit = RitualMaxLine();
        for (int step = 1; step < limit; step++)
            for (int slot = 0; slot < (step == 1 ? RiteSlots : RiteSlots - 1); slot++)
                if (MathF.Abs(ForetellWeightOf(ForetellRoll(step, slot))) >= 0.05f) return true;
        return false;
    }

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
        if (foretellPricesStale) { RefreshForetellPrices(out foretellPriceNote); foretellPricesStale = false; }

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
        riteTableTick = TickCount;
    }

    // Laid out in the last frames and the game's selection still open: the table's state is current.
    private bool RiteTableLive()
    {
        if (!riteTableActive || TickCount - riteTableTick > 2) return false;
        try { return RiteReads.SelectionActive(GameController.Memory, AtlasPanel?.Address ?? 0); }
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
        if (!RiteTableLive()) return;
        int limit = riteTableLimit, depth = riteTableDepth;
        if (limit < 2) return;
        var targets = RiteTargets(riteTableSeed);

        int steps = limit - 1;
        var cells = new List<RitualModDef>[limit, RiteSlots];
        float textW = ImGui.CalcTextSize("Others: +1 Wildwood pack").X;
        int maxLines = 1;
        for (int step = 1; step <= steps; step++)
            for (int slot = 0; slot < RiteSlots; slot++)
            {
                if (slot == RiteSlots - 1 && step != 1) continue;
                var mods = ForetellRoll(step, slot);
                cells[step, slot] = mods;
                foreach (var m in mods) textW = MathF.Max(textW, ImGui.CalcTextSize(RiteShortName(m)).X);
                maxLines = Math.Max(maxLines, mods.Count + 1);
            }

        const float pad = 4f;
        float lineH = ImGui.GetTextLineHeight();
        var cellSize = new Vector2(textW + pad * 2f, maxLines * lineH + pad * 2f);

        ImGui.TextUnformatted($"Rite rewards   line {depth}/{limit}");
        Controls.Tip("A reward belongs to a step and a slot: the slot is the map's place among the previous map's\n" +
                     "connections sorted by x, then y. Click a cell to make it its step's target, click again to clear.");
        if (!RiteGridHasWeights()) ImGui.TextColored(EColor.ToVector4(RitualTargetColor), RiteNoWeightsNote);

        var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendX;
        if (ImGui.BeginTable("##rite_grid", RiteSlots + 1, flags))
        {
            ImGui.TableSetupColumn("Step", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Step 8").X);
            for (int slot = 0; slot < RiteSlots; slot++)
                ImGui.TableSetupColumn($"Slot {slot + 1}", ImGuiTableColumnFlags.WidthFixed, cellSize.X);
            ImGui.TableHeadersRow();

            for (int step = 1; step <= steps; step++)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (step < depth) ImGui.TextDisabled($"Step {step}");
                else ImGui.TextUnformatted($"Step {step}");

                for (int slot = 0; slot < RiteSlots; slot++)
                {
                    ImGui.TableNextColumn();
                    if (cells[step, slot] == null) continue;
                    bool isTarget = targets.TryGetValue(step, out int t) && t == slot;
                    DrawRiteCell(step, slot, cells[step, slot], cellSize, isTarget);
                }
            }
            ImGui.EndTable();
        }

        float routeValue = 0f, routeWeight = 0f;
        foreach (var (step, slot) in riteRouteCells)
            if (step < limit && slot < RiteSlots && cells[step, slot] is { } mods)
            {
                routeValue += ForetellValueOf(mods);
                routeWeight += ForetellWeightOf(mods);
            }
        if (riteRouteCells.Count > 0)
            ImGui.TextUnformatted($"Route (framed): {routeValue:0.##} {foretellPriceUnit}   weight {routeWeight:0.#}");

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
        if (!string.IsNullOrEmpty(ritualPlanNote)) ImGui.TextColored(EColor.ToVector4(RitualTargetColor), ritualPlanNote);
        if (riteReachCut) ImGui.TextDisabled($"reach check stopped at its {RiteReachBudgetMs:0} ms budget: nothing dimmed");
        if (!Settings.Features.RitualPlanner && targets.Count > 0) ImGui.TextDisabled("turn on the Route planner to plan through the targets");
    }

    private static readonly SColor RitualTargetColor = SColor.FromArgb(255, 255, 152, 105);
    private static readonly SColor RiteRouteFrame = SColor.FromArgb(255, 255, 220, 90);

    private void DrawRiteCell(int step, int slot, List<RitualModDef> mods, Vector2 size, bool isTarget)
    {
        const float pad = 4f;
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;

        bool picked = step < riteTableDepth;
        bool takenHere = picked && step < riteTaken.Length && riteTaken[step] == slot;
        bool dim = picked ? !takenHere : !riteReachCut && !RiteCellReached(step, slot);

        ImGui.InvisibleButton($"##rite_cell_{step}_{slot}", size);
        bool hovered = ImGui.IsItemHovered();
        if (!picked && ImGui.IsItemClicked(ImGuiMouseButton.Left)) ToggleRiteTarget(step, slot);

        float weight = ForetellWeightOf(mods);
        SColor bg = MathF.Abs(weight) < 0.5f
            ? SColor.FromArgb(70, 70, 70, 70)
            : EColor.Fade(WeightRampColor(weight, minForetellWeight, maxForetellWeight), 0.35f);
        if (dim) bg = SColor.FromArgb(50, 25, 25, 25);
        if (takenHere) bg = SColor.FromArgb(130, 80, 130, 80);
        if (isTarget) bg = EColor.Fade(RitualTargetColor, 0.45f);
        dl.AddRectFilled(min, max, EColor.U32(bg), 3f);
        if (isTarget) dl.AddRect(min, max, EColor.U32(RitualTargetColor), 3f, 2f, ImDrawFlags.None);
        if (riteRouteCells.Contains((step, slot)))
            dl.AddRect(min + new Vector2(2f, 2f), max - new Vector2(2f, 2f), EColor.U32(RiteRouteFrame), 3f, 2f, ImDrawFlags.None);
        if (hovered && !picked) dl.AddRect(min, max, EColor.U32(SColor.FromArgb(160, 255, 255, 255)), 3f, 1f, ImDrawFlags.None);

        float lineH = ImGui.GetTextLineHeight();
        var at = min + new Vector2(pad, pad);
        float alpha = dim ? 0.35f : 1f;
        foreach (var m in mods)
        {
            dl.AddText(at, EColor.U32(EColor.Fade(ForetellColor(m), alpha)), RiteShortName(m));
            at.Y += lineH;
        }
        double value = ForetellValueOf(mods);
        var sub = EColor.Fade(SColor.FromArgb(255, 180, 180, 180), alpha);
        if (value > 0) dl.AddText(at, EColor.U32(sub), $"{value:0.##} {foretellPriceUnit}");
        if (takenHere)
        {
            var tw = ImGui.CalcTextSize("taken").X;
            dl.AddText(new Vector2(max.X - tw - pad, max.Y - lineH - pad), EColor.U32(SColor.White), "taken");
        }

        if (hovered)
        {
            var tip = string.Join("\n", mods.Select(ForetellText));
            tip += $"\nstep {step}, slot {slot + 1}   weight {weight:0.#}";
            if (value > 0) tip += $"   {value:0.##} {foretellPriceUnit}";
            if (takenHere) tip += "\ntaken";
            else if (picked) tip += "\nthis step is already picked";
            else
            {
                if (dim) tip += "\nno whole line reaches this cell";
                tip += isTarget ? "\nclick to clear the target" : "\nclick to make it this step's target";
            }
            ImGui.SetTooltip(tip);
        }
    }
}
