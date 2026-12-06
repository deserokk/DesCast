using System;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;

namespace DesCast.UI;

internal sealed class Fonts : IDisposable
{
    private IFontHandle? title;
    private IFontHandle? body;
    private IFontHandle? label;
    private IFontHandle? icons;

    private float built;

    public IFontHandle Title => Text(ref title, 16f);

    public IFontHandle Body => Text(ref body, 14f);

    public IFontHandle Label => Text(ref label, 11f);

    public IFontHandle Icons => Icon(ref icons, 15f);

    public void Tick()
    {
        var scale = Chrome.Scale;
        if (Math.Abs(scale - built) < 0.01f) return;

        built = scale;
        Drop();
    }

    private static IFontHandle Text(ref IFontHandle? slot, float px)
    {
        slot ??= Plugin.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(
            e => e.OnPreBuild(tk =>
            {
                var face = tk.AddDalamudDefaultFont(px * Chrome.Scale);

                tk.AddGameGlyphs(
                    new GameFontStyle(GameFontFamily.Axis, px * Chrome.Scale), null, face);
            }));

        return slot;
    }

    private static IFontHandle Icon(ref IFontHandle? slot, float px)
    {
        slot ??= Plugin.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(
            e => e.OnPreBuild(tk =>
                tk.AddFontAwesomeIconFont(
                    new SafeFontConfig { SizePx = px * Chrome.Scale })));

        return slot;
    }

    private void Drop()
    {
        title?.Dispose();
        body?.Dispose();
        label?.Dispose();
        icons?.Dispose();
        title = null;
        body = null;
        label = null;
        icons = null;
    }

    public void Dispose() => Drop();
}
