using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DesCast;

internal static unsafe class UiRects
{

    public const int Max = 64;

    private static readonly string[] Hud =
    {

        "ChatLog",
        "ChatLogPanel_0", "ChatLogPanel_1", "ChatLogPanel_2", "ChatLogPanel_3",
        "_PartyList",
        "_ActionBar", "_ActionBar01", "_ActionBar02", "_ActionBar03", "_ActionBar04",
        "_ActionBar05", "_ActionBar06", "_ActionBar07", "_ActionBar08", "_ActionBar09",
        "_ActionBarEx", "_ActionCross",

        "_TargetInfo",
        "_TargetInfoMainTarget", "_TargetInfoCastBar", "_TargetInfoBuffDebuff",
        "_FocusTargetInfo",
        "_ParameterWidget",
        "_MainCommand",
        "_NaviMap",
    };

    private const string GaugePrefix = "JobHud";

    private static int CollectPaintedNodes(AtkUnitBase* unit, Span<Vector4> into)
    {
        const float joinGap = 3f;

        if (unit->RootNode == null || into.Length == 0) return 0;

        var count = 0;
        var budget = 400;

        var stack = stackalloc nint[32];
        var depth = 0;
        stack[depth++] = (nint)unit->RootNode->ChildNode;

        while (depth > 0 && budget > 0)
        {
            var node = (AtkResNode*)stack[--depth];

            for (; node != null && budget-- > 0; node = node->PrevSiblingNode)
            {
                if ((node->NodeFlags & NodeFlags.Visible) == 0) continue;

                if (node->ChildNode != null && depth < 32)
                    stack[depth++] = (nint)node->ChildNode;

                if (node->Type >= NodeType.Component)
                {
                    var component = ((AtkComponentNode*)node)->Component;
                    if (component != null && component->UldManager.NodeList != null
                        && component->UldManager.NodeListCount > 0 && depth < 32)
                        stack[depth++] = (nint)component->UldManager.NodeList[0];
                }

                var paints = node->Type is NodeType.Image or NodeType.Text
                                          or NodeType.NineGrid or NodeType.Counter;
                if (!paints || node->Alpha_2 == 0) continue;

                var w = node->Width * node->ScaleX * unit->Scale;
                var h = node->Height * node->ScaleY * unit->Scale;
                if (w <= 1f || h <= 1f) continue;

                var r = new Vector4(node->ScreenX, node->ScreenY,
                                    node->ScreenX + w, node->ScreenY + h);

                var merged = false;
                for (var j = 0; j < count; j++)
                {
                    var e = into[j];
                    if (r.X > e.Z + joinGap || r.Z < e.X - joinGap
                        || r.Y > e.W + joinGap || r.W < e.Y - joinGap) continue;

                    into[j] = new Vector4(
                        MathF.Min(e.X, r.X), MathF.Min(e.Y, r.Y),
                        MathF.Max(e.Z, r.Z), MathF.Max(e.W, r.W));
                    merged = true;
                    break;
                }

                if (!merged && count < into.Length) into[count++] = r;
            }
        }

        return count;
    }

    private static bool IsActionBar(string name)
        => name.StartsWith("_ActionBar", StringComparison.Ordinal);

    private static bool IsTargetInfo(string name)
        => name.StartsWith("_TargetInfo", StringComparison.Ordinal)
        || name == "_FocusTargetInfo";

    private static bool IsPartyList(string name)
        => name == "_PartyList";

    private static bool IsNonInteractiveHud(string name)
        => name.StartsWith(GaugePrefix, StringComparison.Ordinal)
        || IsTargetInfo(name)
        || name == "_ParameterWidget";

    private static int CollectActionBarButtons(AtkUnitBase* unit, Span<Vector4> into)
    {
        const int firstSlot = 9, lastSlot = 20;
        const float joinGap = 2f;

        var uld = &unit->UldManager;
        if (uld->NodeList == null || into.Length == 0) return 0;

        var count = 0;
        for (var slot = firstSlot; slot <= lastSlot && slot < uld->NodeListCount; slot++)
        {
            var node = uld->NodeList[slot];
            if (node == null || (node->NodeFlags & NodeFlags.Visible) == 0) continue;

            var w = node->Width * unit->Scale;
            var h = node->Height * unit->Scale;
            if (w <= 0f || h <= 0f) continue;

            var r = new Vector4(node->ScreenX, node->ScreenY,
                                node->ScreenX + w, node->ScreenY + h);

            var merged = false;
            for (var j = 0; j < count; j++)
            {
                var e = into[j];
                if (r.X > e.Z + joinGap || r.Z < e.X - joinGap
                    || r.Y > e.W + joinGap || r.W < e.Y - joinGap) continue;

                into[j] = new Vector4(
                    MathF.Min(e.X, r.X), MathF.Min(e.Y, r.Y),
                    MathF.Max(e.Z, r.Z), MathF.Max(e.W, r.W));
                merged = true;
                break;
            }

            if (!merged && count < into.Length) into[count++] = r;
        }

        return count;
    }

    public static string Dump(float viewportW, float viewportH)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  viewport {viewportW}x{viewportH} =====");

        try
        {
            var stage = AtkStage.Instance();
            if (stage == null || stage->RaptureAtkUnitManager == null)
                return sb.AppendLine("AtkStage or RaptureAtkUnitManager is null.").ToString();

            var units = &stage->RaptureAtkUnitManager->AtkUnitManager.AllLoadedUnitsList;
            Span<Vector4> scratch = stackalloc Vector4[Max];

            for (var i = 0; i < units->Count; i++)
            {
                var unit = units->Entries[i].Value;
                if (unit == null || unit->RootNode == null) continue;
                if (!unit->IsVisible) continue;

                var name = unit->NameString ?? "(null)";
                var listed = IsActionBar(name)
                             || name.StartsWith(GaugePrefix, StringComparison.Ordinal)
                             || Array.IndexOf(Hud, name) >= 0;
                var isWindow = unit->WindowNode != null;

                var produced = 0;
                if (IsActionBar(name)) produced = CollectActionBarButtons(unit, scratch);
                else if (listed || isWindow) produced = CollectPaintedNodes(unit, scratch);

                sb.AppendLine(
                    $"{name,-28} vis={unit->IsVisible,-5} vflags=0x{unit->VisibilityFlags:X} hidec={unit->UiFlagsHideCount} " +
                    $"rvis={((unit->RootNode->NodeFlags & NodeFlags.Visible) != 0 ? "y" : "n")} alpha={unit->Alpha,-4} " +
                    $"scale={unit->Scale:0.00} pos=({unit->X},{unit->Y}) root={unit->RootNode->Width}x{unit->RootNode->Height} " +
                    $"window={(isWindow ? "y" : "n")} listed={(listed ? "y" : "n")} rects={produced}");

                for (var r = 0; r < produced && r < 4; r++)
                    sb.AppendLine($"      rect {scratch[r].X:0},{scratch[r].Y:0} .. {scratch[r].Z:0},{scratch[r].W:0}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("Dump failed: " + ex);
        }

        return sb.ToString();
    }

    public static int Collect(Span<Vector4> into, float viewportW, float viewportH, bool interactiveOnly = false)
    {
        var count = 0;
        try
        {
            var stage = AtkStage.Instance();
            if (stage == null || stage->RaptureAtkUnitManager == null) return 0;

            var units = &stage->RaptureAtkUnitManager->AtkUnitManager.AllLoadedUnitsList;

            for (var i = 0; i < units->Count && count < into.Length; i++)
            {
                var unit = units->Entries[i].Value;
                if (unit == null || !unit->IsVisible || unit->RootNode == null) continue;
                if (unit->UiFlagsHideCount > 0) continue;
                if ((unit->RootNode->NodeFlags & NodeFlags.Visible) == 0 || unit->RootNode->Alpha_2 == 0) continue;
                if (unit->Scale == 0f || unit->Alpha == 0) continue;

                var name = unit->NameString;
                if (string.IsNullOrEmpty(name)) continue;

                var isWindow = unit->WindowNode != null;

                var wanted = isWindow
                             || name.StartsWith(GaugePrefix, StringComparison.Ordinal)
                             || Array.IndexOf(Hud, name) >= 0;
                if (!wanted) continue;
                if (interactiveOnly && !isWindow && IsNonInteractiveHud(name)) continue;

                if (IsActionBar(name))
                {
                    count += CollectActionBarButtons(unit, into[count..]);
                    continue;
                }

                if (IsTargetInfo(name) || IsPartyList(name) || name.StartsWith(GaugePrefix, StringComparison.Ordinal))
                {
                    count += CollectPaintedNodes(unit, into[count..]);
                    continue;
                }

                float left = unit->X, top = unit->Y, w, h;

                if (isWindow)
                {

                    var frame = &unit->WindowNode->AtkResNode;
                    w = frame->Width * unit->Scale;
                    h = frame->Height * unit->Scale;
                }
                else
                {

                    w = unit->RootNode->Width * unit->Scale;
                    h = unit->RootNode->Height * unit->Scale;
                }

                if (w <= 0f || h <= 0f) continue;

                if (w >= viewportW * 0.9f && h >= viewportH * 0.9f) continue;

                into[count++] = new Vector4(left, top, left + w, top + h);
            }
        }
        catch
        {

        }

        return count;
    }
}
