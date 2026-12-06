using System;
using System.Diagnostics;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DesCast;

internal static class Dormancy
{

    private static volatile bool awake = true;

    internal static bool Awake => awake;

    private static long seenTerritory = -1;

    private static long revalidateAt;

    private static readonly long RevalidateTicks = Stopwatch.Frequency * 2;

    internal static string Why { get; private set; } = "not read yet";

    internal static uint Territory { get; private set; }

    internal static string PlaceName { get; private set; } = "unknown";

    internal static void Observe()
    {
        var territory = Plugin.ClientState.TerritoryType;

        if (territory == 0) return;

        var moved = territory != seenTerritory;
        if (!moved)
        {
            if (awake) return;
            if (Stopwatch.GetTimestamp() < revalidateAt) return;
        }

        seenTerritory = territory;
        revalidateAt = Stopwatch.GetTimestamp() + RevalidateTicks;

        if (moved)
        {
            Territory = territory;
            PlaceName = NameOf(territory);
        }

        var (wake, why) = Read();
        Why = why;

        if (wake == awake) return;

        awake = wake;
        Plugin.Log.Debug($"[dormancy] DesCast is {(wake ? "awake" : "asleep")} in territory "
                         + $"{territory} ({PlaceName}): {why}");
    }

    private static unsafe (bool Awake, string Why) Read()
    {
        try
        {
            var info = TerritoryInfo.Instance();

            if (info is null)
                return (true, "the game would not say where we are, so nothing is switched off");

            return info->InSanctuary
                ? (true, "a sanctuary, so screens and music can exist here")
                : (false, "not a sanctuary, so there is no house and no screen to find");
        }
        catch (Exception ex)
        {

            if (!loggedFailure)
            {
                loggedFailure = true;
                Plugin.Log.Error(
                    $"[dormancy] TerritoryInfo is unavailable ({ex.GetType().Name}: {ex.Message}), "
                    + "so DesCast cannot tell a duty from a house and will stay fully awake "
                    + "everywhere. ⚠ This is a game signature that moved — a Dalamud or "
                    + "FFXIVClientStructs update fixes it. Nothing is wrong with your screens.");
            }

            return (true, $"could not be read ({ex.GetType().Name}), so nothing is switched off");
        }
    }

    private static bool loggedFailure;

    private static string NameOf(uint territory)
    {
        try
        {
            var name = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                             .GetRowOrDefault(territory)?.PlaceName
                             .ValueNullable?.Name.ExtractText();

            return string.IsNullOrEmpty(name) ? $"territory {territory}" : name;
        }
        catch
        {

            return $"territory {territory}";
        }
    }
}
