using System;
using System.Globalization;
using System.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace DesCast;

internal static unsafe class SkyProbe
{
    public static string Dump(
        IDataManager data,
        uint territoryId,
        GameView.HouseLocation? house,
        SkyManager? skyManager,
        out string shortSummary)
    {
        var sb = new StringBuilder(1536);
        sb.AppendLine($"=== DesCast skyprobe ({DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}) ===");

        var bg = string.Empty;
        try
        {
            var row = data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRowOrDefault(territoryId);
            if (row is { } r) bg = r.Bg.ToString();
        }
        catch { }

        sb.AppendLine($"TerritoryType={territoryId} Bg='{bg}' HouseId={house?.Id ?? 0}");

        if (skyManager != null)
            sb.AppendLine($"  SkyManager: {skyManager.DescribeStatus()}");

        try
        {
            var env = EnvManager.Instance();
            if (env == null)
            {
                sb.AppendLine("EnvManager=null");
                shortSummary = $"terr={territoryId} env=null";
                return sb.ToString();
            }

            var secs = env->DayTimeSeconds;
            var hours = ((secs / 3600f) % 24f + 24f) % 24f;
            var hh = (int)hours;
            var mm = (int)((hours - hh) * 60f);
            sb.AppendLine(
                string.Create(CultureInfo.InvariantCulture,
                    $"EnvManager=0x{(nint)env:X} DayTimeSeconds={secs:0.0} ({hh:00}:{mm:00}) " +
                    $"ActiveWeather={env->ActiveWeather} TransitionProgress={env->TransitionProgress:0.000}"));

            string? envSetName = null;
            if (env->EnvSpace != null)
            {
                var sp = env->EnvSpace;
                var eh = sp->EnvSetResourceHandle;
                if (eh != null)
                {
                    envSetName = eh->FileName.ToString();
                    sb.AppendLine($"  EnvSpace.EnvSet len={eh->Length} loadState={eh->LoadState} path='{envSetName}'");
                }
                else
                {
                    sb.AppendLine("  EnvSpace.EnvSet=null");
                }

                var sh = sp->SoundSetResourceHandle;
                if (sh != null)
                    sb.AppendLine($"  EnvSpace.SoundSet path='{sh->FileName}'");

                if (sp->EnvLocation != null)
                    AppendLocation(sb, "EnvSpace.Location", sp->EnvLocation);
            }
            else
            {
                sb.AppendLine("  EnvSpace=null");
            }

            if (env->EnvScene != null)
            {
                var sc = env->EnvScene;
                var spaces = sc->EnvSpaces;
                for (var i = 0; i < spaces.Length; i++)
                {
                    var eh = spaces[i].EnvSetResourceHandle;
                    if (eh == null) continue;
                    var s = eh->FileName.ToString();
                    if (envSetName == null && !string.IsNullOrWhiteSpace(s)) envSetName = s;
                    sb.AppendLine($"  EnvScene.EnvSpaces[{i}] len={eh->Length} loadState={eh->LoadState} path='{s}'");
                }

                var count = sc->LocationCount;
                sb.AppendLine($"  EnvScene=0x{(nint)sc:X} LocationCount={count}");
                if (sc->Locations != null)
                {
                    var max = Math.Min(count, 32u);
                    for (uint i = 0; i < max; i++)
                    {
                        var loc = sc->Locations[i];
                        if (loc == null) continue;
                        AppendLocation(sb, $"EnvScene.Loc[{i}]", loc);
                    }
                }
            }
            else
            {
                sb.AppendLine("  EnvScene=null");
            }

            var st = (RawEnvState*)((byte*)env + 0x58);
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  EnvState: SkyTextureID={st->SkyTextureID} Rain={st->Rain:0.000}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"    Lighting: Sun=({st->Lighting.SunlightColor.X:0.000},{st->Lighting.SunlightColor.Y:0.000},{st->Lighting.SunlightColor.Z:0.000}) " +
                $"Moon=({st->Lighting.MoonlightColor.X:0.000},{st->Lighting.MoonlightColor.Y:0.000},{st->Lighting.MoonlightColor.Z:0.000}) " +
                $"Amb=({st->Lighting.AmbientColor.X:0.000},{st->Lighting.AmbientColor.Y:0.000},{st->Lighting.AmbientColor.Z:0.000}) " +
                $"AmbScale={st->Lighting.AmbientLightScale:0.000} AmbSat={st->Lighting.AmbientSaturation:0.000} LightDist={st->Lighting.LightDistance:0.000}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"    Stars: ConstInt={st->Stars.ConstellationIntensity:0.000} ConstCnt={st->Stars.ConstellationCount:0.000} " +
                $"StarCnt={st->Stars.StarCount:0.000} Galaxy={st->Stars.GalaxyIntensity:0.000} StarInt={st->Stars.StarIntensity:0.000} " +
                $"MoonCol=({st->Stars.MoonColor.X:0.000},{st->Stars.MoonColor.Y:0.000},{st->Stars.MoonColor.Z:0.000},{st->Stars.MoonColor.W:0.000}) MoonBright={st->Stars.MoonBrightness:0.000}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"    Fog: Color=({st->Fog.Color.X:0.000},{st->Fog.Color.Y:0.000},{st->Fog.Color.Z:0.000},{st->Fog.Color.W:0.000}) " +
                $"Dist={st->Fog.Distance:0.00} Thick={st->Fog.Thickness:0.000} SkySmooth={st->Fog.SkySmoothness:0.00} " +
                $"SkyOpac={st->Fog.SkyOpacity:0.000} FogOpac={st->Fog.FogOpacity:0.000} SunVis={st->Fog.SunVisibility:0.000}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"    Clouds: Col1=({st->Clouds.CloudColor1.X:0.000},{st->Clouds.CloudColor1.Y:0.000},{st->Clouds.CloudColor1.Z:0.000}) " +
                $"Col2=({st->Clouds.CloudColor2.X:0.000},{st->Clouds.CloudColor2.Y:0.000},{st->Clouds.CloudColor2.Z:0.000}) " +
                $"Shadow={st->Clouds.ShadowStop:0.000} Height={st->Clouds.CloudHeight:0.000} Tex={st->Clouds.CloudTexture} SideTex={st->Clouds.CloudSideTexture}"));

            shortSummary = string.Create(CultureInfo.InvariantCulture,
                $"terr={territoryId} time={hh:00}:{mm:00} sky={st->SkyTextureID} envSet='{envSetName ?? "null"}'");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"ERR {ex.GetType().Name}: {ex.Message}");
            shortSummary = $"terr={territoryId} err={ex.GetType().Name}";
        }

        return sb.ToString();
    }

    public static string SetTimeHours(float hours)
    {
        try
        {
            var env = EnvManager.Instance();
            if (env == null) return "EnvManager unavailable.";
            var prev = ((env->DayTimeSeconds / 3600f) % 24f + 24f) % 24f;
            var clamped = ((hours % 24f) + 24f) % 24f;
            env->DayTimeSeconds = clamped * 3600f;
            return string.Create(CultureInfo.InvariantCulture,
                $"time {prev:0.00}h -> {clamped:0.00}h (DayTimeSeconds={env->DayTimeSeconds:0.0})");
        }
        catch (Exception ex)
        {
            return $"SetTimeHours error: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static void AppendLocation(StringBuilder sb, string label, EnvLocation* loc)
    {
        var amb = string.Empty;
        var cube = string.Empty;
        try { amb = loc->AmbientSetResourcePath.BufferString; } catch { }
        try { cube = loc->EnvironmentCubemapResourcePath.BufferString; } catch { }
        sb.AppendLine($"  {label} pos=({loc->Position.X:0.0},{loc->Position.Y:0.0},{loc->Position.Z:0.0}) amb='{amb}' cube='{cube}'");
    }
}
