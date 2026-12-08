using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Win32.SafeHandles;

namespace FreedomToVideo.AI;

/// <summary>Selects a DXCore compute adapter and registers its device and queue with ORT's native DML provider.</summary>
internal static unsafe class NpuDirectMlProvider
{
    private static readonly Guid AdapterFactoryId = new("78ee5945-c36e-4b13-a669-005dd11c0f06");
    private static readonly Guid AdapterListId = new("526c7776-40e9-459b-b711-f32ad76dfc28");
    private static readonly Guid AdapterId = new("f0db4c7f-fe5a-42a2-bd62-f2a6cf6fc83e");
    private static readonly Guid GenericMl = new("b71b0d41-1088-422f-a27c-0250b7d3a988");
    private static readonly Guid CoreCompute = new("248e2800-a793-4724-abaa-23a6de1be090");
    private static readonly Guid Graphics = new("0c9ece4d-2f6e-4f01-8c96-e89e331b47b1");
    private static readonly Guid HardwareNpu = new("d46140c4-add7-451b-9e56-06fe8c3b58ed");
    private static readonly Guid HardwareGpu = new("b69eb219-3ded-4464-979f-a00bd4687006");
    private static readonly Guid HardwareMediaAccelerator = new("66bdb96a-050b-44c7-a4fd-d144ce0ab443");
    private static readonly Guid D3D12DeviceId = new("189819f1-1db6-4b57-be54-1821339b85f7");
    private static readonly Guid CommandQueueId = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
    private static readonly Guid DirectMlDeviceId = new("6dbd6437-96fd-423f-a98c-ae5e7c2a573f");

    private const int FeatureLevelCore = 0x1000;
    private const int FeatureLevelGeneric = 0x100;
    private const int DirectMlFeatureLevel5 = 0x5000;
    private const int ComputeQueue = 2;
    private const int OrtApiVersion = 20; // ONNX Runtime 1.20.x
    private const uint AdapterLuid = 0;
    private const uint DriverDescription = 2;
    private const uint IsHardware = 11;

    internal static InferenceSession CreateSession(string modelPath, Func<SessionOptions> createOptions,
        bool hasDetectedComputeAccelerator, out string adapterName)
    {
        Guid factoryId = AdapterFactoryId;
        Marshal.ThrowExceptionForHR(DXCoreCreateAdapterFactory(in factoryId, out nint factoryPointer));
        using var factory = new ComHandle(factoryPointer);
        // The first DXCore factory method after IUnknown is CreateAdapterList.
        var createAdapterList = (delegate* unmanaged[Stdcall]<nint, uint, Guid*, Guid*, nint*, int>)Vtable(factory)[3];
        Exception? lastFailure = null;
        var triedLuid = new HashSet<long>();

        foreach (Guid filter in new[] { GenericMl, CoreCompute })
        {
            Guid attribute = filter;
            Guid listId = AdapterListId;
            nint listPointer = 0;
            if (createAdapterList(factory.DangerousGetHandle(), 1, &attribute, &listId, &listPointer) < 0)
                continue;

            using var list = new ComHandle(listPointer);
            var getAdapter = (delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Vtable(list)[3];
            var getCount = (delegate* unmanaged[Stdcall]<nint, uint>)Vtable(list)[4];
            uint count = getCount(list.DangerousGetHandle());
            for (uint index = 0; index < count; index++)
            {
                Guid adapterId = AdapterId;
                nint adapterPointer = 0;
                if (getAdapter(list.DangerousGetHandle(), index, &adapterId, &adapterPointer) < 0)
                    continue;

                using var adapter = new ComHandle(adapterPointer);
                if (!IsNpuAdapter(adapter, hasDetectedComputeAccelerator)) continue;
                long luid = 0;
                if (ReadProperty(adapter, AdapterLuid, sizeof(long), &luid) >= 0 && !triedLuid.Add(luid)) continue;

                try
                {
                    adapterName = ReadDriverDescription(adapter);
                    return CreateSessionForAdapter(modelPath, createOptions, adapter.DangerousGetHandle());
                }
                catch (Exception ex)
                {
                    lastFailure = ex;
                }
            }
        }

        throw new InvalidOperationException(lastFailure is null
            ? "No compatible DXCore NPU adapter is available."
            : $"Could not initialize DirectML on a DXCore NPU: {lastFailure.Message}", lastFailure);
    }

    private static bool IsNpuAdapter(ComHandle adapter, bool hasDetectedComputeAccelerator)
    {
        byte isHardware = 0;
        if (ReadProperty(adapter, IsHardware, sizeof(byte), &isHardware) < 0 || isHardware == 0) return false;
        if (SupportsAttribute(adapter, HardwareNpu)) return true;
        // Older drivers can expose a compute-only adapter without the NPU hardware type.
        return hasDetectedComputeAccelerator && !SupportsAttribute(adapter, Graphics)
            && !SupportsAttribute(adapter, HardwareGpu) && !SupportsAttribute(adapter, HardwareMediaAccelerator);
    }

    private static bool SupportsAttribute(ComHandle adapter, Guid attribute)
    {
        var isSupported = (delegate* unmanaged[Stdcall]<nint, Guid*, byte>)Vtable(adapter)[4];
        return isSupported(adapter.DangerousGetHandle(), &attribute) != 0;
    }

    private static int ReadProperty(ComHandle adapter, uint property, nuint size, void* destination)
    {
        var getProperty = (delegate* unmanaged[Stdcall]<nint, uint, nuint, void*, int>)Vtable(adapter)[6];
        return getProperty(adapter.DangerousGetHandle(), property, size, destination);
    }

    private static string ReadDriverDescription(ComHandle adapter)
    {
        var getSize = (delegate* unmanaged[Stdcall]<nint, uint, nuint*, int>)Vtable(adapter)[7];
        nuint size = 0;
        if (getSize(adapter.DangerousGetHandle(), DriverDescription, &size) >= 0 && size is > 0 and <= 4096)
        {
            byte* description = stackalloc byte[(int)size];
            if (ReadProperty(adapter, DriverDescription, size, description) >= 0)
            {
                string text = System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>(description, (int)size)).TrimEnd('\0', ' ');
                if (text.Length > 0) return text;
            }
        }
        return "DXCore NPU";
    }

    private static InferenceSession CreateSessionForAdapter(string modelPath, Func<SessionOptions> createOptions, nint adapter)
    {
        Guid d3dId = D3D12DeviceId;
        if (D3D12CreateDevice(adapter, FeatureLevelCore, in d3dId, out nint devicePointer) < 0)
            Marshal.ThrowExceptionForHR(D3D12CreateDevice(adapter, FeatureLevelGeneric, in d3dId, out devicePointer));
        using var device = new ComHandle(devicePointer);

        // ID3D12Device follows IUnknown and ID3D12Object. CreateCommandQueue follows GetNodeCount.
        var createQueue = (delegate* unmanaged[Stdcall]<nint, QueueDescription*, Guid*, nint*, int>)Vtable(device)[8];
        var description = new QueueDescription { Type = ComputeQueue };
        Guid queueId = CommandQueueId;
        nint queuePointer = 0;
        Marshal.ThrowExceptionForHR(createQueue(devicePointer, &description, &queueId, &queuePointer));
        using var queue = new ComHandle(queuePointer);

        Guid dmlId = DirectMlDeviceId;
        Marshal.ThrowExceptionForHR(DMLCreateDevice1(devicePointer, 0, DirectMlFeatureLevel5, in dmlId, out nint dmlPointer));
        using var dml = new ComHandle(dmlPointer);

        using SessionOptions options = createOptions();
        AppendDeviceProvider(options, dmlPointer, queuePointer);
        return new InferenceSession(modelPath, options);
    }

    private static void AppendDeviceProvider(SessionOptions options, nint dmlDevice, nint queue)
    {
        OrtApiBase apiBase = Marshal.PtrToStructure<OrtApiBase>(OrtGetApiBase());
        var getApi = (delegate* unmanaged[Stdcall]<uint, nint>)apiBase.GetApi;
        nint apiPointer = getApi(OrtApiVersion);
        if (apiPointer == 0) throw new NotSupportedException("ONNX Runtime C API v20 is unavailable.");
        OrtApi api = Marshal.PtrToStructure<OrtApi>(apiPointer);
        var getProviderApi = (delegate* unmanaged[Stdcall]<byte*, uint, nint*, nint>)api.GetExecutionProviderApi;
        byte* providerName = stackalloc byte[] { (byte)'D', (byte)'M', (byte)'L', 0 };
        nint dmlApi = 0;
        CheckOrtStatus(api, getProviderApi(providerName, OrtApiVersion, &dmlApi));
        if (dmlApi == 0) throw new NotSupportedException("ONNX Runtime DirectML provider API is unavailable.");

        // OrtDmlApi exposes the device-and-queue registration immediately after the adapter-index overload.
        var append = Marshal.GetDelegateForFunctionPointer<AppendDmlDevice>(Marshal.ReadIntPtr(dmlApi, IntPtr.Size));
        CheckOrtStatus(api, append(options, dmlDevice, queue));
    }

    private static void CheckOrtStatus(OrtApi api, nint status)
    {
        if (status == 0) return;
        var getMessage = (delegate* unmanaged[Stdcall]<nint, nint>)api.GetErrorMessage;
        var releaseStatus = (delegate* unmanaged[Stdcall]<nint, void>)api.ReleaseStatus;
        try
        {
            throw new InvalidOperationException(Marshal.PtrToStringUTF8(getMessage(status)) ?? "DirectML provider registration failed.");
        }
        finally
        {
            releaseStatus(status);
        }
    }

    private static nint* Vtable(ComHandle handle) => *(nint**)handle.DangerousGetHandle();

    private sealed class ComHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        // Each creation/query returns one owned COM reference.
        public ComHandle(nint pointer) : base(ownsHandle: true) => SetHandle(pointer);

        protected override bool ReleaseHandle()
        {
            Marshal.Release(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueDescription
    {
        public int Type;
        public int Priority;
        public int Flags;
        public uint NodeMask;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint AppendDmlDevice(SessionOptions options, nint dmlDevice, nint commandQueue);

    [DllImport("dxcore.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DXCoreCreateAdapterFactory(in Guid iid, out nint factory);

    [DllImport("d3d12.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D12CreateDevice(nint adapter, int featureLevel, in Guid iid, out nint device);

    [DllImport("DirectML.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DMLCreateDevice1(nint device, uint flags, int featureLevel, in Guid iid, out nint dmlDevice);

    [DllImport("onnxruntime", ExactSpelling = true)]
    private static extern nint OrtGetApiBase();
}
