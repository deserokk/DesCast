using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using DesCast.UI;

namespace DesCast;

internal static class ScreenHint
{

    private const float DwellSeconds = 0.30f;

    private const float GraceSeconds = 0.55f;

    private const float FadeInSeconds = 0.16f;
    private const float FadeOutSeconds = 0.22f;

    internal const float NearYalms = SpatialAudio.FullVolumeYalms;

    internal const float PropFallbackYalms = 2.5f;

    private const int MaxNameChars = 22;

    internal static ScreenPlacement? NearRadio { get; private set; }

    private static volatile bool somewhereWithDevices;

    internal static void Near(ScreenPlacement? radio, bool anyDevicesHere)
    {
        NearRadio = radio;
        somewhereWithDevices = anyDevicesHere;
    }

    private sealed class Pip
    {
        internal float Dwell;
        internal float Grace;
        internal float Alpha;

        internal ScreenPlacement? For;

        internal string Name = string.Empty;
        internal ScreenPlacement? NamedFor;

        internal bool Advance(ScreenPlacement? trigger, float dt)
        {
            if (trigger is not null && !ReferenceEquals(For, trigger))
            {

                For = trigger;
                Dwell = 0f;
            }

            if (trigger is not null)
            {
                Dwell = Math.Min(DwellSeconds, Dwell + dt);
                Grace = GraceSeconds;
            }
            else
            {
                Grace = Math.Max(0f, Grace - dt);
            }

            var want = Dwell >= DwellSeconds && Grace > 0f;
            Alpha = want
                ? Math.Min(1f, Alpha + dt / FadeInSeconds)
                : Math.Max(0f, Alpha - dt / FadeOutSeconds);

            if (Grace <= 0f && Alpha <= 0f)
            {
                Dwell = 0f;
                For = null;
            }

            return Alpha > 0.01f && For is not null;
        }

        internal string Label(ScreenPlacement device)
        {
            if (ReferenceEquals(NamedFor, device)) return Name;

            NamedFor = device;
            Name = device.Name.Length <= MaxNameChars
                ? device.Name
                : device.Name[..(MaxNameChars - 1)] + "…";
            return Name;
        }

        internal void Forget()
        {
            For = null;
            NamedFor = null;
            Dwell = 0f;
            Grace = 0f;
            Alpha = 0f;
        }
    }

    private static readonly Pip RemotePip = new();
    private static readonly Pip NotePip = new();

    internal static void Tick(
        Configuration cfg, bool uiHidden, bool inLayout, bool canPlace,
        bool buildHidden, bool remoteOpen,
        Action<ScreenPlacement?> openRemote, Action<ScreenPlacement?> openRadio,
        Action openBuild, Action openMain, Action openSettings)
    {
        if (!cfg.ScreenHint && !(inLayout && buildHidden))
        {
            RemotePip.Forget();
            NotePip.Forget();
            return;
        }

        if (!Dormancy.Awake
            && RemotePip.Alpha <= 0f && RemotePip.Grace <= 0f
            && NotePip.Alpha <= 0f && NotePip.Grace <= 0f)
            return;

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.25f);

        var gazed = cfg.ScreenHint ? VolumeControl.AimedScreen : null;
        if (gazed is not null && (Plugin.IsSilentSpeaker(gazed)
                                  || gazed.Kind is ScreenPlacement.EmitterKind.Info
                                      or ScreenPlacement.EmitterKind.Dampener
                                      or ScreenPlacement.EmitterKind.HouseLight
                                      or ScreenPlacement.EmitterKind.PropSwap
                                      or ScreenPlacement.EmitterKind.GlassPane
                                      or ScreenPlacement.EmitterKind.SkySwap
                                      or ScreenPlacement.EmitterKind.Whiteboard))
            gazed = null;

        var remoteUp = RemotePip.Advance(gazed, dt);
        var noteUp = cfg.ScreenHint && NotePip.Advance(NearRadio, dt);

        if (uiHidden) return;

        var arranging = cfg.ScreenHint && !cfg.HintLocked && somewhereWithDevices;
        var recallBuild = inLayout && buildHidden;

        if (remoteUp || arranging || recallBuild)
            Draw(cfg, "##descast-pip-remote", radio: false,
                 RemotePip, arranging, recallBuild, canPlace, remoteOpen,
                 openRemote, openRadio, openBuild, openMain, openSettings);

        if (noteUp || arranging)
            Draw(cfg, "##descast-pip-note", radio: true,
                 NotePip, arranging, recallBuild: false, canPlace, remoteOpen,
                 openRemote, openRadio, openBuild, openMain, openSettings);
    }

    private static void Draw(
        Configuration cfg, string id, bool radio, Pip pip, bool arranging,
        bool recallBuild, bool canPlace, bool remoteOpen,
        Action<ScreenPlacement?> openRemote, Action<ScreenPlacement?> openRadio,
        Action openBuild, Action openMain, Action openSettings)
    {
        var device = pip.For;
        var vp = ImGui.GetMainViewport();

        var fx = radio ? cfg.NoteButtonFx : cfg.RemoteButtonFx;
        var fy = radio ? cfg.NoteButtonFy : cfg.RemoteButtonFy;

        if (fx < 0f || fy < 0f)
        {

            fx = 0.84f;
            fy = radio ? 0.62f : 0.55f;
        }

        ImGui.SetNextWindowPos(vp.Pos + new Vector2(fx * vp.Size.X, fy * vp.Size.Y),
                               arranging ? ImGuiCond.Appearing : ImGuiCond.Always);

        var flags = ImGuiWindowFlags.NoTitleBar
                  | ImGuiWindowFlags.NoResize
                  | ImGuiWindowFlags.NoMove
                  | ImGuiWindowFlags.NoScrollbar
                  | ImGuiWindowFlags.NoScrollWithMouse
                  | ImGuiWindowFlags.NoCollapse
                  | ImGuiWindowFlags.NoBackground
                  | ImGuiWindowFlags.NoSavedSettings
                  | ImGuiWindowFlags.NoFocusOnAppearing
                  | ImGuiWindowFlags.NoNavFocus
                  | ImGuiWindowFlags.AlwaysAutoResize;

        Neon.Push();

        if (!ImGui.Begin(id, flags))
        {
            ImGui.End();
            Neon.Pop();
            return;
        }

        bool pressed;
        var recallPrimary = !radio && recallBuild && (remoteOpen || pip.Alpha <= 0.01f);
        using (Chrome.PushSurface())
        {
            var alpha = arranging
                ? MathF.Max(pip.Alpha, 0.9f)
                : recallBuild && !radio
                    ? MathF.Max(pip.Alpha, 0.92f)
                    : pip.Alpha;

            var box = MathF.Round(38f * Chrome.Scale);
            pressed = Chrome.IconPill(
                radio ? "##pip-note-btn" : "##pip-remote-btn",
                radio ? FontAwesomeIcon.Music : FontAwesomeIcon.Tv,
                box, Neon.Accent, alpha: alpha, lit: arranging || recallPrimary);

            var hot = ImGui.IsItemHovered();

            if (arranging)
            {

                if (ImGui.IsItemActive())
                    ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta);

                pressed = false;
            }

            if (hot)
            {

                ImGui.BeginTooltip();

                if (arranging)
                {
                    ImGui.TextUnformatted("Drag me somewhere out of the way");
                    ImGui.TextDisabled("right-click to lock");
                }
                else if (recallPrimary)
                {
                    ImGui.TextUnformatted("Edit Devices");
                    ImGui.TextDisabled("Click to reopen  ·  Right-click for menus");
                }
                else
                {
                    if (device is not null) ImGui.TextUnformatted(pip.Label(device));
                    ImGui.TextDisabled(radio ? "Open its songs" : "Open the remote");

                    if (cfg.RemoteKey is { IsBound: true } bind)
                    {
                        ImGui.SameLine();
                        ImGui.TextDisabled("\u2014 " + bind.ToString());
                    }

                    if (!radio && canPlace)
                        ImGui.TextDisabled("Right-click for menus");
                }

                ImGui.EndTooltip();
            }

            if (ImGui.BeginPopupContextWindow(radio ? "##pip-note-menu" : "##pip-remote-menu"))
            {
                if (!radio)
                {
                    if (canPlace && ImGui.MenuItem("Edit Devices")) openBuild();
                    if (ImGui.MenuItem("Rooms & Setup")) openMain();
                    if (ImGui.MenuItem("Settings")) openSettings();
                    ImGui.Separator();
                }

                if (arranging)
                {
                    if (ImGui.MenuItem("Lock in place")) { cfg.HintLocked = true; cfg.Save(); }
                }
                else if (ImGui.MenuItem("Move these buttons"))
                {
                    cfg.HintLocked = false;
                    cfg.Save();
                }

                if (ImGui.MenuItem("Hide them"))
                {
                    cfg.ScreenHint = false;
                    cfg.HintLocked = true;
                    cfg.Save();
                }

                ImGui.EndPopup();
            }

            if (arranging && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var now = ImGui.GetWindowPos() - vp.Pos;
                var nx = vp.Size.X > 1f ? now.X / vp.Size.X : fx;
                var ny = vp.Size.Y > 1f ? now.Y / vp.Size.Y : fy;

                if (MathF.Abs(nx - fx) > 0.0005f || MathF.Abs(ny - fy) > 0.0005f)
                {
                    if (radio) { cfg.NoteButtonFx = nx; cfg.NoteButtonFy = ny; }
                    else { cfg.RemoteButtonFx = nx; cfg.RemoteButtonFy = ny; }
                    cfg.Save();
                }
            }
        }

        ImGui.End();
        Neon.Pop();

        if (pressed)
        {
            if (recallPrimary) openBuild();
            else if (radio) openRadio(device);
            else openRemote(device);
        }
    }

    internal static void Forget()
    {
        RemotePip.Forget();
        NotePip.Forget();
        NearRadio = null;
    }
}
