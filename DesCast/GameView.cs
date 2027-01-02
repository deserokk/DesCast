using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;

namespace DesCast;

public sealed unsafe class GameView : IDisposable
{
    private ID3D11DeviceContext? context;
    private ID3D11Device? device;

    private ID3D11Texture2D? depthCopy;
    private ID3D11ShaderResourceView? depthSrv;
    private uint depthWidth, depthHeight;
    private Format depthFormat = Format.Unknown;
    private uint sampleCount, sampleQuality;

    private ID3D11Texture2D? sceneColorCopy;
    private ID3D11ShaderResourceView? sceneColorSrv;
    private ID3D11RenderTargetView? sceneColorRtv;
    private uint sceneColorWidth, sceneColorHeight;
    private Format sceneColorFormat = Format.Unknown;

    public ID3D11Device? Device => device;
    public ID3D11DeviceContext? Context => context;
    public ID3D11ShaderResourceView? DepthSrv => depthSrv;
    public ID3D11ShaderResourceView? SceneColorSrv => sceneColorSrv;
    public ID3D11RenderTargetView? SceneColorRtv => sceneColorRtv;
    internal bool HasDepthCopy => depthCopy != null;
    internal bool HasSceneColorCopy => sceneColorCopy != null;
    public uint SceneColorWidth => sceneColorWidth;
    public uint SceneColorHeight => sceneColorHeight;
    public string SceneColorStatus { get; private set; } = "none";

    public float RenderWidth { get; private set; }
    public float RenderHeight { get; private set; }

    public string? Error { get; private set; }

    public bool Ready => device != null && context != null;

    public bool Initialise()
    {
        if (Ready) return true;
        try
        {
            var dev = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            if (dev == null || dev->D3D11DeviceContext == null)
            {
                Error = "Game D3D11 device context not available yet.";
                return false;
            }

            var ctxPtr = (nint)dev->D3D11DeviceContext;
            Marshal.AddRef(ctxPtr);
            context = new ID3D11DeviceContext(ctxPtr);
            device = context.Device;
            Error = null;
            return true;
        }
        catch (Exception ex)
        {
            Error = $"D3D init failed: {ex.Message}";
            return false;
        }
    }

    public void CaptureDepth()
    {
        if (!Ready) return;
        try
        {
            nint gameDepth = 0;

            var rtm = RenderTargetManager.Instance();
            if (rtm != null && rtm->DepthStencil != null && rtm->DepthStencil->D3D11Texture2D != null)
            {
                gameDepth = (nint)rtm->DepthStencil->D3D11Texture2D;
                RenderWidth = rtm->Resolution_Width;
                RenderHeight = rtm->Resolution_Height;
            }
            else
            {

                var dev = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
                if (dev != null && dev->SwapChain != null
                    && dev->SwapChain->DepthStencil != null
                    && dev->SwapChain->DepthStencil->D3D11Texture2D != null)
                    gameDepth = (nint)dev->SwapChain->DepthStencil->D3D11Texture2D;
            }

            if (gameDepth == 0) return;

            Marshal.AddRef(gameDepth);
            using var src = new ID3D11Texture2D(gameDepth);
            EnsureDepthCopy(src.Description);
            context!.CopyResource(depthCopy!, src);
            Error = null;
        }
        catch (Exception ex)
        {
            Error = $"Depth capture failed: {ex.Message}";
        }
    }

    private void EnsureDepthCopy(Texture2DDescription desc)
    {
        if (depthCopy != null
            && depthWidth == desc.Width && depthHeight == desc.Height
            && depthFormat == desc.Format
            && sampleCount == desc.SampleDescription.Count
            && sampleQuality == desc.SampleDescription.Quality)
            return;

        depthSrv?.Dispose();
        depthCopy?.Dispose();
        depthSrv = null;
        depthCopy = null;

        depthWidth = desc.Width;
        depthHeight = desc.Height;
        depthFormat = desc.Format;
        sampleCount = desc.SampleDescription.Count;
        sampleQuality = desc.SampleDescription.Quality;

        depthCopy = device!.CreateTexture2D(new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1u,
            ArraySize = 1u,
            Format = desc.Format,
            SampleDescription = new SampleDescription(sampleCount, sampleQuality),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.DepthStencil,
            CPUAccessFlags = CpuAccessFlags.None,
        });

        var srvFormat = desc.Format switch
        {
            Format.R24G8_Typeless => Format.R24_UNorm_X8_Typeless,
            Format.R32_Typeless => Format.R32_Float,
            Format.R32G8X24_Typeless => Format.R32_Float_X8X24_Typeless,
            Format.D24_UNorm_S8_UInt => Format.R24_UNorm_X8_Typeless,
            Format.D32_Float => Format.R32_Float,
            _ => desc.Format,
        };

        depthSrv = device.CreateShaderResourceView(depthCopy, new ShaderResourceViewDescription
        {
            Format = srvFormat,
            ViewDimension = sampleCount > 1
                ? ShaderResourceViewDimension.Texture2DMultisampled
                : ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1u, MostDetailedMip = 0u },
        });
    }

    private readonly ID3D11RenderTargetView[] colorCaptureRtvs = new ID3D11RenderTargetView[1];

    private void ReleaseSceneColor()
    {
        sceneColorRtv?.Dispose();
        sceneColorSrv?.Dispose();
        sceneColorCopy?.Dispose();
        sceneColorRtv = null;
        sceneColorSrv = null;
        sceneColorCopy = null;
        sceneColorWidth = 0;
        sceneColorHeight = 0;
        sceneColorFormat = Format.Unknown;
    }

    public void CaptureSceneColor(ID3D11RenderTargetView? rtvOverride = null)
    {
        if (!Ready) return;
        colorCaptureRtvs[0] = null!;
        ID3D11DepthStencilView? dsv = null;
        ID3D11Texture2D? src = null;
        try
        {
            var via = "none";
            if (rtvOverride != null)
            {
                using var res = rtvOverride.Resource;
                src = res?.QueryInterfaceOrNull<ID3D11Texture2D>();
                if (src != null) via = "rtv";
            }

            if (src == null)
            {
                try
                {
                    var dev = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
                    if (dev != null && dev->SwapChain != null
                        && dev->SwapChain->BackBuffer != null
                        && dev->SwapChain->BackBuffer->D3D11Texture2D != null)
                    {
                        var bbPtr = (nint)dev->SwapChain->BackBuffer->D3D11Texture2D;
                        Marshal.AddRef(bbPtr);
                        src = new ID3D11Texture2D(bbPtr);
                        via = "scBb";
                    }
                }
                catch { }
            }

            if (src == null)
            {
                try
                {
                    var rtm = RenderTargetManager.Instance();
                    if (rtm != null && rtm->SwapChainBackBuffer != null
                        && rtm->SwapChainBackBuffer->D3D11Texture2D != null)
                    {
                        var bbPtr = (nint)rtm->SwapChainBackBuffer->D3D11Texture2D;
                        Marshal.AddRef(bbPtr);
                        src = new ID3D11Texture2D(bbPtr);
                        via = "swapBb";
                    }
                }
                catch { }
            }

            if (src == null)
            {
                context!.OMGetRenderTargets(1u, colorCaptureRtvs, out dsv);
                var rtv = colorCaptureRtvs[0];
                if (rtv != null)
                {
                    using var res = rtv.Resource;
                    src = res?.QueryInterfaceOrNull<ID3D11Texture2D>();
                    if (src != null) via = "omRtv";
                }
            }

            if (src == null)
            {
                SceneColorStatus = "no-src";
                return;
            }

            var desc = src.Description;
            if (desc.Width == 0 || desc.Height == 0)
            {
                SceneColorStatus = "no-src";
                return;
            }

            var srvFormat = desc.Format switch
            {
                Format.R8G8B8A8_Typeless => Format.R8G8B8A8_UNorm,
                Format.B8G8R8A8_Typeless => Format.B8G8R8A8_UNorm,
                Format.B8G8R8X8_Typeless => Format.B8G8R8X8_UNorm,
                Format.R10G10B10A2_Typeless => Format.R10G10B10A2_UNorm,
                Format.R16G16B16A16_Typeless => Format.R16G16B16A16_Float,
                _ => desc.Format,
            };

            if (sceneColorCopy == null
                || sceneColorWidth != desc.Width
                || sceneColorHeight != desc.Height
                || sceneColorFormat != srvFormat)
            {
                ReleaseSceneColor();

                sceneColorWidth = desc.Width;
                sceneColorHeight = desc.Height;
                sceneColorFormat = srvFormat;

                var hasRtvBind = true;
                try
                {
                    sceneColorCopy = device!.CreateTexture2D(new Texture2DDescription
                    {
                        Width = desc.Width,
                        Height = desc.Height,
                        MipLevels = 1u,
                        ArraySize = 1u,
                        Format = srvFormat,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                        CPUAccessFlags = CpuAccessFlags.None,
                    });
                }
                catch
                {
                    hasRtvBind = false;
                    sceneColorCopy = device!.CreateTexture2D(new Texture2DDescription
                    {
                        Width = desc.Width,
                        Height = desc.Height,
                        MipLevels = 1u,
                        ArraySize = 1u,
                        Format = srvFormat,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource,
                        CPUAccessFlags = CpuAccessFlags.None,
                    });
                }

                sceneColorSrv = device.CreateShaderResourceView(sceneColorCopy, new ShaderResourceViewDescription
                {
                    Format = srvFormat,
                    ViewDimension = ShaderResourceViewDimension.Texture2D,
                    Texture2D = new Texture2DShaderResourceView { MipLevels = 1u, MostDetailedMip = 0u },
                });

                if (hasRtvBind)
                {
                    try
                    {
                        sceneColorRtv = device.CreateRenderTargetView(sceneColorCopy, new RenderTargetViewDescription
                        {
                            Format = srvFormat,
                            ViewDimension = RenderTargetViewDimension.Texture2D,
                            Texture2D = new Texture2DRenderTargetView { MipSlice = 0u },
                        });
                    }
                    catch
                    {
                        sceneColorRtv?.Dispose();
                        sceneColorRtv = null;
                    }
                }
            }

            if (desc.SampleDescription.Count > 1)
                context!.ResolveSubresource(sceneColorCopy!, 0u, src, 0u, srvFormat);
            else
                context!.CopySubresourceRegion(sceneColorCopy!, 0u, 0u, 0u, 0u, src, 0u);

            SceneColorStatus = $"ok {desc.Width}x{desc.Height} {srvFormat} ({via})";
        }
        catch (Exception ex)
        {
            SceneColorStatus = $"err:{ex.GetType().Name}:{ex.Message}";
        }
        finally
        {
            src?.Dispose();
            colorCaptureRtvs[0]?.Dispose();
            colorCaptureRtvs[0] = null!;
            dsv?.Dispose();
        }
    }

    public readonly record struct CameraState(
        Matrix4x4 ViewProjection,
        Matrix4x4 InverseViewProjection,
        Vector3 Position);

    private FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager* Cameras()
    {
        try
        {
            return FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        }
        catch (Exception ex)
        {

            Error = CameraUnavailable;
            if (!loggedCameraFailure)
            {
                loggedCameraFailure = true;
                Plugin.Log.Error(
                    "[view] CameraManager is unavailable, so no screen can be drawn and the "
                    + $"volume keys cannot tell what you are looking at: {ex.GetType().Name}: "
                    + $"{ex.Message}. ⚠ This is a game signature that moved — a Dalamud or "
                    + "FFXIVClientStructs update fixes it. Nothing is wrong with your screens "
                    + "or your configuration.");
            }

            return null;
        }
    }

    private bool loggedCameraFailure;

    private const string CameraUnavailable =
        "The game's camera cannot be read, so DesCast cannot work out where a screen is on "
        + "your display. A game patch has moved a signature; this needs a Dalamud update, not "
        + "a change here.";

    private CameraState? prevRenderCam;

    public CameraState? GetCamera() => ReadRenderCamera();

    public CameraState? StepCompositeCamera(CameraState? cur)
    {
        var outCam = prevRenderCam ?? cur;
        if (cur is not null) prevRenderCam = cur;
        return outCam;
    }

    public CameraState? GetRenderCameraForComposite() => StepCompositeCamera(ReadRenderCamera());

    private CameraState? ReadRenderCamera()
    {
        var mgr = Cameras();
        if (mgr == null) return null;

        var active = mgr->GetActiveCamera();
        if (active == null) return null;

        RenderCamera* rc = active->CameraBase.SceneCamera.RenderCamera;
        if (rc == null) return null;

        var view = rc->ViewMatrix;
        view.M14 = 0f;
        view.M24 = 0f;
        view.M34 = 0f;
        view.M44 = 1f;

        var proj = rc->ProjectionMatrix;

        if (MathF.Abs(proj.M31) < 0.005f) proj.M31 = 0f;
        if (MathF.Abs(proj.M32) < 0.005f) proj.M32 = 0f;

        var viewProj = view * proj;

        if (!Matrix4x4.Invert(viewProj, out var inv)) return null;

        return new CameraState(viewProj, inv, rc->Origin);
    }

    public bool TryGetGizmoMatrices(out Matrix4x4 view, out Matrix4x4 proj)
    {
        view = Matrix4x4.Identity;
        proj = Matrix4x4.Identity;

        var mgr = Cameras();
        if (mgr == null) return false;

        var active = mgr->GetActiveCamera();
        if (active == null) return false;

        RenderCamera* rc = active->CameraBase.SceneCamera.RenderCamera;
        if (rc == null) return false;

        view = rc->ViewMatrix;
        view.M14 = 0f;
        view.M24 = 0f;
        view.M34 = 0f;
        view.M44 = 1f;

        proj = rc->ProjectionMatrix;
        var near = MathF.Max(rc->NearPlane, 0.05f);
        var far = MathF.Max(rc->FarPlane, near + 100f);
        proj.M33 = far / (near - far);
        proj.M43 = (near * far) / (near - far);
        proj.M34 = -1f;
        proj.M44 = 0f;
        return true;
    }

    public readonly record struct HouseLocation(
        ulong Id, ushort WorldId, ushort TerritoryTypeId,
        byte WardIndex, byte PlotIndex, short RoomNumber)
    {

        public int WardNumber => WardIndex + 1;
        public int PlotNumber => PlotIndex + 1;

        public bool Matches(ScreenPlacement s)
            => s.HouseId != 0
                ? s.HouseId == Id

                : s.Ward == WardIndex && s.Plot == PlotIndex && s.Room == RoomNumber;

        public bool MigrateIdentity(ScreenPlacement s)
        {
            if (s.HouseId != 0) return false;
            s.HouseId = Id;
            s.Ward = s.Plot = s.Room = -1;
            return true;
        }
    }

    private HousingManager* Housing()
    {
        if (!Dormancy.Awake) return null;

        try
        {
            return HousingManager.Instance();
        }
        catch (Exception ex)
        {

            Error = HousingUnavailable;
            if (!loggedHousingFailure)
            {
                loggedHousingFailure = true;
                Plugin.Log.Error(
                    "[view] HousingManager is unavailable, so no screen will be found in any "
                    + $"house: {ex.GetType().Name}: {ex.Message}. ⚠ This is a game signature "
                    + "that moved — a Dalamud or FFXIVClientStructs update fixes it. Nothing "
                    + "is wrong with your screens or your configuration.");
            }

            return null;
        }
    }

    private bool loggedHousingFailure;

    private const string HousingUnavailable =
        "The game's housing manager cannot be read, so DesCast cannot tell which house you "
        + "are in. A game patch has moved a signature; this needs a Dalamud update, not a "
        + "change here.";

    public HouseLocation? GetLocation()
    {
        var hm = Housing();
        if (hm == null || !hm->IsInside()) return null;

        var id = hm->GetCurrentIndoorHouseId();
        if (id.Id == 0) return null;

        return new HouseLocation(
            id.Id, id.WorldId, id.TerritoryTypeId,
            id.WardIndex, id.PlotIndex, id.RoomNumber);
    }

    public readonly record struct OutdoorPlot(
        ushort WorldId, ushort TerritoryTypeId, byte WardIndex, byte PlotIndex)
    {
        public bool MatchesHouseId(ulong houseId)
        {
            if (houseId == 0) return false;
            HouseId hid = houseId;
            return !hid.IsApartment && !hid.IsWorkshop && hid.RoomNumber == 0
                && hid.WorldId == WorldId
                && hid.TerritoryTypeId == TerritoryTypeId
                && hid.WardIndex == WardIndex
                && hid.PlotIndex == PlotIndex;
        }
    }

    public OutdoorPlot? GetOutdoorPlot()
    {
        var hm = Housing();
        if (hm == null || hm->IsInside() || !hm->IsOutside()) return null;

        var ward = hm->GetCurrentWard();
        var plot = hm->GetCurrentPlot();
        if (ward < 0 || plot < 0) return null;

        var terr = (ushort)Plugin.ClientState.TerritoryType;
        if (terr == 0) return null;

        var worldId = hm->GetCurrentHouseId().WorldId;
        if (worldId == 0)
            worldId = (ushort)(Plugin.Objects.LocalPlayer?.CurrentWorld.RowId ?? 0);
        if (worldId == 0) return null;

        return new OutdoorPlot(worldId, terr, (byte)ward, (byte)plot);
    }

    public bool CanPlaceHere()
    {
        var hm = Housing();
        return hm != null && hm->IsInside() && hm->HasHousePermissions();
    }

    public bool InTheOpen()
    {
        var hm = Housing();
        return hm != null && !hm->IsInside();
    }

    public void Dispose()
    {
        ReleaseSceneColor();
        depthSrv?.Dispose();
        depthCopy?.Dispose();

        context?.Dispose();
        depthSrv = null;
        depthCopy = null;
        context = null;
        device = null;
    }
}
