using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.ML.OnnxRuntime;
using FreedomToVideo.Services;

namespace FreedomToVideo.AI;

public enum AiAccelerationMode
{
    Auto = 0,
    PreferNpu = 1,
    PreferGpu = 2,
    CpuOnly = 3
}

public sealed record GpuAdapterInfo(
    int DeviceId,
    string Description,
    uint VendorId,
    long DedicatedVideoMemoryMb);

public sealed class HardwareProbeSnapshot
{
    public IReadOnlyList<GpuAdapterInfo> Gpus { get; init; } = Array.Empty<GpuAdapterInfo>();
    public IReadOnlyList<string> Npus { get; init; } = Array.Empty<string>();
    public GpuAdapterInfo? BestGpu { get; init; }
    public bool HasNpu => Npus.Count > 0;
    public int OsBuild { get; init; }
    public bool SupportsDirectMl => Environment.Is64BitProcess && OsBuild >= AiAcceleratorService.DirectMlMinimumOsBuild && (BestGpu is not null || HasNpu);

    public string DeviceSummaryText
    {
        get
        {
            // GPUs/NPUs are not probed below 1903, so "not detected" would be misleading there.
            if (OsBuild < AiAcceleratorService.DirectMlMinimumOsBuild)
                return LanguageManager.Pick($"CPU 전용 환경 (GPU/NPU 가속은 Windows 10 1903 이상 필요, 현재 빌드 {OsBuild})", $"CPU only (GPU/NPU acceleration needs Windows 10 1903 or later; this is build {OsBuild})");

            var parts = new List<string>();
            if (HasNpu) parts.Add($"NPU: {string.Join(", ", Npus)}");
            if (Gpus.Count > 0) parts.Add($"GPU: {string.Join(", ", Gpus.Select(g => g.Description))}");
            if (parts.Count == 0) parts.Add(LanguageManager.Pick("CPU 전용 환경 (별도 GPU/NPU 미감지)", "CPU only (no GPU/NPU found)"));
            return string.Join("  |  ", parts);
        }
    }
}

/// <summary>
/// Manages offline ONNX Runtime DirectML GPU / Windows 11 MCDM NPU hardware acceleration
/// with guaranteed zero-crash CPU fallback across Windows 10/11 (x64 &amp; x86).
/// </summary>
public sealed class AiAcceleratorService
{
    /// <summary>PCI vendor ID used by Microsoft software and virtual display adapters.</summary>
    public const uint MicrosoftAdapterVendorId = 0x1414;

    /// <summary>
    /// Windows 10 1903 is the first build with an inbox System32\DirectML.dll (it is never bundled).
    /// Older builds such as 1803/1809 skip GPU/NPU probing and run every model on the CPU provider.
    /// </summary>
    public const int DirectMlMinimumOsBuild = 18362;

    public static AiAcceleratorService Instance { get; } = new();

    private readonly object _probeLock = new();
    private HardwareProbeSnapshot? _hardware;
    private int _dmlPreloadAttempted;
    private volatile bool _dmlRuntimeFailed;
    private string? _activeSummary;
    private bool _reinitPending;
    private volatile AiAccelerationMode _mode = AiAccelerationMode.Auto;

    private AiAcceleratorService() { }

    public AiAccelerationMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    public string ActiveSummary => _activeSummary ?? (_reinitPending
        ? LanguageManager.Pick("CPU (재초기화 대기)", "CPU (pending re-init)")
        : LanguageManager.Pick("CPU (초기화 대기)", "CPU (not initialized yet)"));

    public bool IsDirectMlRuntimeFailed => _dmlRuntimeFailed;

    public void ResetRuntimeFailureFlag()
    {
        _dmlRuntimeFailed = false;
        _activeSummary = null;
        _reinitPending = true;
    }

    public HardwareProbeSnapshot GetHardwareSnapshot()
    {
        if (_hardware is not null) return _hardware;
        lock (_probeLock)
        {
            if (_hardware is not null) return _hardware;
            _hardware = ProbeHardware();
            return _hardware;
        }
    }

    /// <summary>Adaptive intra-op threads for the primary detector (2/3 of logical cores, capped [2..8]).</summary>
    internal static int PrimaryCpuThreads => Math.Clamp(Environment.ProcessorCount * 2 / 3, 2, 8);
    /// <summary>Adaptive intra-op threads for concurrent auxiliary models (1/4 of logical cores, capped [1..3]).</summary>
    internal static int AuxiliaryCpuThreads => Math.Clamp(Environment.ProcessorCount / 4, 1, 3);

    public InferenceSession CreateSession(
        string modelPath,
        bool allowHardwareAcceleration,
        out string activeProvider,
        out bool usingDirectMl,
        int? cpuIntraOpThreads = null)
    {
        HardwareProbeSnapshot hw = GetHardwareSnapshot();

        bool allowDml = allowHardwareAcceleration
                        && !_dmlRuntimeFailed
                        && _mode != AiAccelerationMode.CpuOnly
                        && Environment.Is64BitProcess
                        && hw.OsBuild >= DirectMlMinimumOsBuild;

        if (allowDml)
        {
            EnsureDirectMlPreloaded();

            // 1) Try MCDM NPU (e.g., Intel AI Boost / AMD XDNA / Qualcomm Hexagon) when requested or detected
            if ((_mode == AiAccelerationMode.PreferNpu) || (_mode == AiAccelerationMode.Auto && hw.HasNpu))
            {
                try
                {
                    var npuSession = NpuDirectMlProvider.CreateSession(modelPath, BuildDirectMlOptions, hw.HasNpu, out string npuName);
                    activeProvider = $"DirectML NPU ({npuName})";
                    _activeSummary = activeProvider;
                    _reinitPending = false;
                    usingDirectMl = true;
                    Services.AppLog.Info($"AI session [DirectML NPU]: {System.IO.Path.GetFileName(modelPath)} on {npuName}");
                    return npuSession;
                }
                catch (Exception ex)
                {
                    Services.AppLog.Info($"DirectML NPU EP unavailable for {System.IO.Path.GetFileName(modelPath)} ({ex.Message}); trying GPU/CPU.");
                }
            }

            // 2) Try best hardware DXGI GPU (dedicated VRAM GPU preferred, then integrated iGPU)
            if (hw.BestGpu is { } gpu && _mode != AiAccelerationMode.CpuOnly)
            {
                try
                {
                    using SessionOptions gpuOpts = BuildDirectMlOptions();
                    gpuOpts.AppendExecutionProvider_DML(gpu.DeviceId);
                    var gpuSession = new InferenceSession(modelPath, gpuOpts);
                    activeProvider = $"DirectML GPU ({gpu.Description})";
                    _activeSummary = activeProvider;
                    _reinitPending = false;
                    usingDirectMl = true;
                    Services.AppLog.Info($"AI session [DirectML GPU #{gpu.DeviceId}]: {System.IO.Path.GetFileName(modelPath)} on {gpu.Description}");
                    return gpuSession;
                }
                catch (Exception ex)
                {
                    Services.AppLog.Warn($"DirectML GPU #{gpu.DeviceId} init failed ({ex.Message}); falling back to CPU.");
                }
            }
        }

        using SessionOptions cpuOpts = BuildCpuOptions(cpuIntraOpThreads);
        InferenceSession cpu = new(modelPath, cpuOpts);
        // x86 never uses DirectML, so every acceleration preference ends here with the same label.
        activeProvider = !Environment.Is64BitProcess && _mode != AiAccelerationMode.CpuOnly
            ? LanguageManager.Pick("CPU (32비트 x86 안정 모드)", "CPU (32-bit x86 safe mode)")
            : "CPU (ONNX Runtime)";
        if (_activeSummary is null)
        {
            _activeSummary = activeProvider;
            _reinitPending = false;
        }
        usingDirectMl = false;
        Services.AppLog.Info($"AI session [{activeProvider}]: {System.IO.Path.GetFileName(modelPath)}");
        return cpu;
    }

    public InferenceSession CreateCpuFallbackSession(string modelPath, string reason, out string activeProvider, int? cpuIntraOpThreads = null)
    {
        _dmlRuntimeFailed = true;
        Services.AppLog.Warn($"Switching AI model {System.IO.Path.GetFileName(modelPath)} to CPU fallback: {reason}");
        activeProvider = LanguageManager.Pick("CPU (DirectML 예외 자동 폴백)", "CPU (fell back after a DirectML error)");
        _activeSummary = activeProvider;
        _reinitPending = false;
        using SessionOptions cpuOpts = BuildCpuOptions(cpuIntraOpThreads);
        return new InferenceSession(modelPath, cpuOpts);
    }

    private static SessionOptions BuildCpuOptions(int? intraOpThreads = null)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = intraOpThreads is int requested
                ? Math.Clamp(requested, 1, Environment.ProcessorCount)
                : Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1
        };
        // Several CPU sessions (detector, road scene, landmark, debris, cargo) run concurrently during a scan.
        // Spinning worker threads then burn the cores the other sessions need (ONNX Runtime threading guide),
        // so idle intra-op threads block instead of spinning. FTV_ORT_SPIN=1 restores spinning for A/B checks.
        if (Environment.GetEnvironmentVariable("FTV_ORT_SPIN") != "1")
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return options;
    }

    private static SessionOptions BuildDirectMlOptions() => new()
    {
        EnableMemoryPattern = false,
        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
    };

    private void EnsureDirectMlPreloaded()
    {
        if (Interlocked.Exchange(ref _dmlPreloadAttempted, 1) != 0) return;
        try
        {
            // Load Windows inbox DirectML.dll from System32 (GPL-3.0 Section 1 System Library); never bundle proprietary DirectML.dll.
            NativeLibrary.TryLoad("DirectML.dll", typeof(AiAcceleratorService).Assembly, DllImportSearchPath.System32, out _);
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("DirectML.dll System32 preload notice: " + ex.Message);
        }
    }

    private static HardwareProbeSnapshot ProbeHardware()
    {
        int osBuild = Environment.OSVersion.Version.Build;
        var gpus = new List<GpuAdapterInfo>();
        var npus = new List<string>();

        if (osBuild >= DirectMlMinimumOsBuild)
        {
            TryEnumerateDxgiGpus(gpus);
            TryEnumerateComputeAcceleratorNpus(npus);
        }

        GpuAdapterInfo? bestGpu = gpus
            .OrderByDescending(g => g.DedicatedVideoMemoryMb >= 512 ? 1 : 0)
            .ThenByDescending(g => g.DedicatedVideoMemoryMb)
            .ThenBy(g => g.DeviceId)
            .FirstOrDefault();

        return new HardwareProbeSnapshot
        {
            Gpus = gpus,
            Npus = npus,
            BestGpu = bestGpu,
            OsBuild = osBuild
        };
    }

    private static void TryEnumerateDxgiGpus(List<GpuAdapterInfo> output)
    {
        try
        {
            Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            int hr = CreateDXGIFactory1(ref iid, out object? factoryObj);
            if (hr < 0 || factoryObj is not IDXGIFactory1 factory) return;

            try
            {
                for (uint i = 0; i < 16; i++)
                {
                    int enumHr = factory.EnumAdapters1(i, out IDXGIAdapter1? adapter);
                    if (enumHr != 0 || adapter is null) break;
                    try
                    {
                        if (adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc) == 0)
                        {
                            const uint DxgiAdapterFlagSoftware = 2;
                            if ((desc.Flags & DxgiAdapterFlagSoftware) != 0) continue;
                            // Microsoft (0x1414) adapters are the Basic Render Driver (WARP) and Hyper-V/remote
                            // display devices. VMs, VDI sessions and PCs without a GPU driver can report the Basic
                            // Render Driver without the software flag; DirectML cannot use these or is slower than CPU.
                            if (desc.VendorId == MicrosoftAdapterVendorId) continue;
                            string name = (desc.Description ?? string.Empty).Trim();
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            long vramMb = (long)(desc.DedicatedVideoMemory.ToUInt64() / (1024UL * 1024UL));
                            output.Add(new GpuAdapterInfo((int)i, name, desc.VendorId, vramMb));
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("DXGI GPU enumeration skipped: " + ex.Message);
        }
    }

    private static void TryEnumerateComputeAcceleratorNpus(List<string> output)
    {
        // GUID_DEVCLASS_COMPUTEACCELERATOR: covers Intel AI Boost, AMD IPU/XDNA, Qualcomm Hexagon NPU
        Guid computeAccClass = new("f01a9d53-3ff6-48d2-9f97-c8a7004be10c");
        IntPtr devInfo = IntPtr.Zero;
        try
        {
            devInfo = SetupDiGetClassDevsW(ref computeAccClass, null, IntPtr.Zero, DIGCF_PRESENT);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return;

            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var buf = new char[256];
            for (uint i = 0; SetupDiEnumDeviceInfo(devInfo, i, ref devData); i++)
            {
                string? name = ReadDeviceProperty(devInfo, ref devData, SPDRP_FRIENDLYNAME, buf)
                               ?? ReadDeviceProperty(devInfo, ref devData, SPDRP_DEVICEDESC, buf);
                if (!string.IsNullOrWhiteSpace(name) && !output.Contains(name, StringComparer.OrdinalIgnoreCase))
                    output.Add(name);
            }
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("NPU SetupAPI probe skipped: " + ex.Message);
        }
        finally
        {
            if (devInfo != IntPtr.Zero && devInfo != new IntPtr(-1))
                SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static string? ReadDeviceProperty(IntPtr devInfo, ref SP_DEVINFO_DATA devData, uint prop, char[] buf)
    {
        if (!SetupDiGetDeviceRegistryPropertyW(devInfo, ref devData, prop, out _, buf, (uint)(buf.Length * 2), out uint reqBytes) || reqBytes < 2)
            return null;
        int chars = Math.Clamp((int)(reqBytes / 2) - 1, 0, buf.Length);
        string val = new string(buf, 0, chars).TrimEnd('\0', ' ');
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    // ---------------- P/Invoke & COM Definitions ----------------
    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppFactory);

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid Name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        // IDXGIFactory
        [PreserveSig] int EnumAdapters(uint Adapter, out IntPtr ppAdapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr WindowHandle, uint Flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr pWindowHandle);
        [PreserveSig] int CreateSwapChain(IntPtr pDevice, IntPtr pDesc, out IntPtr ppSwapChain);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr Module, out IntPtr ppAdapter);
        // IDXGIFactory1
        [PreserveSig] int EnumAdapters1(uint Adapter, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1? ppAdapter);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, IntPtr pData);
        [PreserveSig] int SetPrivateDataInterface(ref Guid Name, IntPtr pUnknown);
        [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, IntPtr pData);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
        // IDXGIAdapter
        [PreserveSig] int EnumOutputs(uint Output, out IntPtr ppOutput);
        [PreserveSig] int GetDesc(IntPtr pDesc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid InterfaceName, out long pUMDVersion);
        // IDXGIAdapter1
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint Flags;
    }

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        [Out] char[] PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);
}

/// <summary>
/// Serialized, zero-crash ONNX session wrapper shared by hardware-accelerated detectors/SR.
/// Automatically falls back to CPU if DirectML throws during inference.
/// </summary>
public sealed class ManagedOnnxSession : IDisposable
{
    private readonly Func<string> _modelPathProvider;
    private readonly bool _allowHardwareAcceleration;
    private readonly Func<int?>? _cpuThreadOverride;
    private readonly object _sessionLock = new();
    private readonly object _runLock = new();
    private volatile InferenceSession? _session;
    private bool _initAttempted;
    private volatile bool _usingDirectMl;
    private volatile bool _disposed;

    private volatile string? _activeProvider;

    public ManagedOnnxSession(
        Func<string> modelPathProvider,
        string defaultInputName,
        bool allowHardwareAcceleration = true,
        Func<int?>? cpuThreadOverride = null)
    {
        _modelPathProvider = modelPathProvider;
        InputName = defaultInputName;
        _allowHardwareAcceleration = allowHardwareAcceleration;
        _cpuThreadOverride = cpuThreadOverride;
    }

    public string InputName { get; private set; }
    public string ActiveProvider => _activeProvider ?? LanguageManager.Pick("대기 중", "Waiting");
    public bool UsingDirectMl => _usingDirectMl;
    public bool IsModelFilePresent => System.IO.File.Exists(_modelPathProvider());

    public bool EnsureReady() => GetOrCreateSession() is not null;

    /// <summary>Static input shape of the first model input (e.g. [1, 3, 960, 960]), or null when unavailable.</summary>
    public int[]? InputShape => GetOrCreateSession()?.InputMetadata.Values.FirstOrDefault()?.Dimensions;

    public void ResetSession()
    {
        lock (_runLock)
        {
            lock (_sessionLock)
            {
                _session?.Dispose();
                _session = null;
                _initAttempted = false;
                _usingDirectMl = false;
                _activeProvider = null;
            }
        }
    }

    public TResult Run<TResult>(
        Func<string, NamedOnnxValue> inputFactory,
        Func<IDisposableReadOnlyCollection<DisposableNamedOnnxValue>, TResult> outputParser)
    {
        lock (_runLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ManagedOnnxSession));
            InferenceSession session = GetOrCreateSession()
                ?? throw new InvalidOperationException("ONNX model session is unavailable.");
            try
            {
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                    session.Run(new[] { inputFactory(InputName) });
                return outputParser(results);
            }
            catch (Exception ex) when (_usingDirectMl && !_disposed)
            {
                string path = _modelPathProvider();
                lock (_sessionLock)
                {
                    _session?.Dispose();
                    _session = null;
                    _initAttempted = false;
                    _usingDirectMl = false;
                    _session = AiAcceleratorService.Instance.CreateCpuFallbackSession(path, ex.Message, out string provider, _cpuThreadOverride?.Invoke());
                    _activeProvider = provider;
                    InputName = _session.InputMetadata.Keys.FirstOrDefault() ?? InputName;
                    session = _session;
                }
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> retryResults =
                    session.Run(new[] { inputFactory(InputName) });
                return outputParser(retryResults);
            }
        }
    }

    private InferenceSession? GetOrCreateSession()
    {
        if (_disposed) return null;
        if (_session is not null) return _session;
        lock (_sessionLock)
        {
            if (_disposed || _session is not null) return _session;
            if (_initAttempted) return null;
            _initAttempted = true;
            string modelPath = _modelPathProvider();
            if (!System.IO.File.Exists(modelPath)) return null;
            try
            {
                _session = AiAcceleratorService.Instance.CreateSession(
                    modelPath,
                    _allowHardwareAcceleration,
                    out string provider,
                    out bool usedDml,
                    _cpuThreadOverride?.Invoke());
                _usingDirectMl = usedDml;
                _activeProvider = provider;
                InputName = _session.InputMetadata.Keys.FirstOrDefault() ?? InputName;
                return _session;
            }
            catch (Exception ex)
            {
                Services.AppLog.Warn($"Failed to init ONNX model {System.IO.Path.GetFileName(modelPath)}: {ex.Message}");
                _session = null;
                return null;
            }
        }
    }

    public void Dispose()
    {
        lock (_runLock)
        {
            lock (_sessionLock)
            {
                if (_disposed) return;
                _disposed = true;
                _session?.Dispose();
                _session = null;
            }
        }
    }
}
