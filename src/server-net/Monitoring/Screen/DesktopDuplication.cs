using System.Runtime.InteropServices;
using System.Runtime.Versioning;
namespace Axperf.Server.Monitoring.Screen;

/// <summary>
/// DXGI Desktop Duplication capture of one monitor. Unlike GDI BitBlt/PrintWindow it sees video that a
/// player (e.g. ACS Pro) renders on a hardware overlay/flip plane, i.e. what the operator actually sees.
/// Raw COM vtable calls keep this dependency-free. Not thread-safe: use from one thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DesktopDuplication : IDisposable
{
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint numLevels, uint sdk, out IntPtr device, out int level, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QI(IntPtr self, ref Guid iid, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint Rel(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPtr(IntPtr self, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumOut(IntPtr self, uint idx, out IntPtr obj);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutDesc(IntPtr self, IntPtr desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DupOut(IntPtr self, IntPtr device, out IntPtr dup);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Acquire(IntPtr self, uint timeoutMs, IntPtr frameInfo, out IntPtr resource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrameD(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTex2D(IntPtr self, ref Tex2DDesc desc, IntPtr init, out IntPtr tex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyRegion(IntPtr self, IntPtr dst, uint dstSub, uint x, uint y, uint z, IntPtr src, uint srcSub, ref Box box);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapD(IntPtr self, IntPtr res, uint sub, int mapType, uint flags, out Mapped m);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapD(IntPtr self, IntPtr res, uint sub);

    [StructLayout(LayoutKind.Sequential)] private struct Tex2DDesc { public uint Width, Height, MipLevels, ArraySize; public int Format; public uint SampleCount, SampleQuality; public int Usage; public uint BindFlags, CPUAccessFlags, MiscFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct Box { public uint Left, Top, Front, Right, Bottom, Back; }
    [StructLayout(LayoutKind.Sequential)] private struct Mapped { public IntPtr Data; public uint RowPitch, DepthPitch; }

    private static T Fn<T>(IntPtr obj, int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));
    private static void Release(IntPtr p) { if (p != IntPtr.Zero) Fn<Rel>(p, 2)(p); }
    private static void Check(int hr, string what) { if (hr < 0) throw new COMException(what + " failed", hr); }

    private static Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public const int WaitTimeout = unchecked((int)0x887A0027), AccessLost = unchecked((int)0x887A0026);

    private IntPtr device, context, dup, staging;
    private uint stW, stH;
    private readonly IntPtr frameInfo = Marshal.AllocHGlobal(128);
    private bool frameHeld, disposed;
    public int Width { get; }
    public int Height { get; }
    /// <summary>
    /// QueryPerformanceCounter time at which the desktop image returned by the last <see cref="Grab"/> was presented
    /// (DXGI_OUTDUPL_FRAME_INFO.LastPresentTime). Same units as <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>.
    /// </summary>
    public long LastPresentQpc { get; private set; }

    /// <summary>Wall-clock time of the last grabbed image's presentation, independent of when this process got to read it.</summary>
    public DateTimeOffset PresentedUtc(DateTimeOffset nowUtc, long nowQpc)
    {
        if (LastPresentQpc <= 0 || LastPresentQpc > nowQpc) return nowUtc;
        var ago = (nowQpc - LastPresentQpc) / (double)System.Diagnostics.Stopwatch.Frequency;
        return ago < 60 ? nowUtc.AddSeconds(-ago) : nowUtc;
    }

    public DesktopDuplication(int outputIndex)
    {
        Check(D3D11CreateDevice(IntPtr.Zero, 1 /*HARDWARE*/, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device, out _, out context), "D3D11CreateDevice");
        IntPtr dxgiDev = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero, desc = Marshal.AllocHGlobal(256);
        try
        {
            Check(Fn<QI>(device, 0)(device, ref IID_IDXGIDevice, out dxgiDev), "QueryInterface(IDXGIDevice)");
            Check(Fn<GetPtr>(dxgiDev, 7)(dxgiDev, out adapter), "IDXGIDevice.GetAdapter");
            Check(Fn<EnumOut>(adapter, 7)(adapter, (uint)outputIndex, out output), "IDXGIAdapter.EnumOutputs");
            // DXGI_OUTPUT_DESC: WCHAR[32] DeviceName, RECT DesktopCoordinates, ...
            Check(Fn<OutDesc>(output, 7)(output, desc), "IDXGIOutput.GetDesc");
            Width = Marshal.ReadInt32(desc, 72) - Marshal.ReadInt32(desc, 64); Height = Marshal.ReadInt32(desc, 76) - Marshal.ReadInt32(desc, 68);
            Check(Fn<QI>(output, 0)(output, ref IID_IDXGIOutput1, out output1), "QueryInterface(IDXGIOutput1)");
            Check(Fn<DupOut>(output1, 22)(output1, device, out dup), "IDXGIOutput1.DuplicateOutput");
        }
        catch { Dispose(); throw; }
        finally { Release(output1); Release(output); Release(adapter); Release(dxgiDev); Marshal.FreeHGlobal(desc); }
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for a new desktop image and returns the given region as luminance.
    /// Null when the screen did not change (nothing new was presented). Throws COMException on access loss
    /// (desktop switch, UAC prompt, resolution change): dispose and recreate.
    /// </summary>
    public GrayImage? Grab(int x, int y, int w, int h, uint timeoutMs)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > Width || y + h > Height) throw new ArgumentOutOfRangeException(nameof(w), "Region outside the monitor");
        if (frameHeld) { Fn<ReleaseFrameD>(dup, 14)(dup); frameHeld = false; }
        int hr = Fn<Acquire>(dup, 8)(dup, timeoutMs, frameInfo, out var res);
        if (hr == WaitTimeout) return null;
        Check(hr, "AcquireNextFrame");
        frameHeld = true;
        try
        {
            // DXGI_OUTDUPL_FRAME_INFO.LastPresentTime == 0 means only the pointer moved: no new image.
            var presented = Marshal.ReadInt64(frameInfo, 0);
            if (presented == 0) return null;
            LastPresentQpc = presented;
            Check(Fn<QI>(res, 0)(res, ref IID_ID3D11Texture2D, out var tex), "QueryInterface(ID3D11Texture2D)");
            try
            {
                EnsureStaging((uint)w, (uint)h);
                var box = new Box { Left = (uint)x, Top = (uint)y, Front = 0, Right = (uint)(x + w), Bottom = (uint)(y + h), Back = 1 };
                Fn<CopyRegion>(context, 46)(context, staging, 0, 0, 0, 0, tex, 0, ref box);
            }
            finally { Release(tex); }
        }
        finally { Release(res); }
        Check(Fn<MapD>(context, 14)(context, staging, 0, 1 /*READ*/, 0, out var m), "Map");
        try
        {
            var bytes = new byte[(int)m.RowPitch * h];
            Marshal.Copy(m.Data, bytes, 0, bytes.Length);
            return GrayImage.FromBgra(bytes, w, h, (int)m.RowPitch);
        }
        finally { Fn<UnmapD>(context, 15)(context, staging, 0); }
    }

    private void EnsureStaging(uint w, uint h)
    {
        if (staging != IntPtr.Zero && stW == w && stH == h) return;
        Release(staging); staging = IntPtr.Zero;
        var d = new Tex2DDesc { Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = 87 /*B8G8R8A8_UNORM*/, SampleCount = 1, Usage = 3 /*STAGING*/, CPUAccessFlags = 0x20000 /*READ*/ };
        Check(Fn<CreateTex2D>(device, 5)(device, ref d, IntPtr.Zero, out staging), "CreateTexture2D");
        stW = w; stH = h;
    }

    public void Dispose()
    {
        if (disposed) return; disposed = true;
        if (frameHeld && dup != IntPtr.Zero) { try { Fn<ReleaseFrameD>(dup, 14)(dup); } catch (COMException) { } frameHeld = false; }
        Release(staging); Release(dup); Release(context); Release(device);
        staging = dup = context = device = IntPtr.Zero;
        Marshal.FreeHGlobal(frameInfo);
    }
}
