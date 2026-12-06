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

    public ID3D11Device? Device => device;
    public ID3D11DeviceContext? Context => context;
    public ID3D11ShaderResourceView? DepthSrv => depthSrv;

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

    public CameraState? GetRenderCameraForComposite()
    {
        var cur = ReadRenderCamera();
        var outCam = prevRenderCam ?? cur;
        if (cur is not null) prevRenderCam = cur;
        return outCam;
    }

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
        depthSrv?.Dispose();
        depthCopy?.Dispose();

        context?.Dispose();
        depthSrv = null;
        depthCopy = null;
        context = null;
        device = null;
    }
}
