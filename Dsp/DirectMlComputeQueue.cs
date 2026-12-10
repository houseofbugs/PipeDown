using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace PipeDown.Dsp;

/// <summary>
/// Creates a dedicated Direct3D 12 ASYNC COMPUTE command queue (preferring D3D12_COMMAND_QUEUE_PRIORITY_HIGH)
/// and binds it to ONNX Runtime DirectML via OrtSessionOptionsAppendExecutionProviderEx_DML.
/// Keeping neural inference on the GPU's compute queue prevents 100%-load 3D game rendering from starving audio frames.
/// </summary>
internal static unsafe class DirectMlComputeQueue
{
    private static readonly Guid IID_ID3D12Device = new("189819f1-1db6-4b57-be54-1821339b85f7");
    private static readonly Guid IID_ID3D12CommandQueue = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
    private static readonly Guid IID_IDMLDevice = new("6dbd6437-96fd-423f-a98c-ae5e7c2a573f");

    private const uint D3D_FEATURE_LEVEL_11_0 = 0xb000u;
    private const int D3D12_COMMAND_LIST_TYPE_COMPUTE = 2;
    private const int D3D12_COMMAND_QUEUE_PRIORITY_NORMAL = 0;
    private const int D3D12_COMMAND_QUEUE_PRIORITY_HIGH = 100;
    private const int CreateCommandQueueVtableSlot = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D12CommandQueueDesc
    {
        public int Type;
        public int Priority;
        public uint Flags;
        public uint NodeMask;
    }

    [DllImport("d3d12.dll")]
    private static extern int D3D12CreateDevice(IntPtr pAdapter, uint minimumFeatureLevel, ref Guid riid, out IntPtr ppDevice);

    [DllImport("DirectML.dll")]
    private static extern int DMLCreateDevice(IntPtr d3d12Device, uint flags, ref Guid riid, out IntPtr ppv);

    [DllImport("onnxruntime.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr OrtSessionOptionsAppendExecutionProviderEx_DML(IntPtr options, IntPtr dmlDevice, IntPtr cmdQueue);

    public static bool TryAppendHighPriorityComputeDirectMl(SessionOptions sessionOptions, out string queueLabel)
    {
        queueLabel = "";
        IntPtr d3d12Device = IntPtr.Zero;
        IntPtr cmdQueue = IntPtr.Zero;
        IntPtr dmlDevice = IntPtr.Zero;
        bool addedRef = false;

        try
        {
            Guid iidDev = IID_ID3D12Device;
            int hrDev = D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_11_0, ref iidDev, out d3d12Device);
            if (hrDev != 0 || d3d12Device == IntPtr.Zero)
                return false;

            IntPtr* vtbl = *(IntPtr**)d3d12Device;
            var createQueueFn = (delegate* unmanaged[Stdcall]<IntPtr, D3D12CommandQueueDesc*, Guid*, IntPtr*, int>)vtbl[CreateCommandQueueVtableSlot];

            Guid iidQueue = IID_ID3D12CommandQueue;
            int chosenPriority = D3D12_COMMAND_QUEUE_PRIORITY_HIGH;
            var desc = new D3D12CommandQueueDesc
            {
                Type = D3D12_COMMAND_LIST_TYPE_COMPUTE,
                Priority = D3D12_COMMAND_QUEUE_PRIORITY_HIGH,
                Flags = 0,
                NodeMask = 0
            };

            int hrQueue = createQueueFn(d3d12Device, &desc, &iidQueue, &cmdQueue);
            if (hrQueue != 0 || cmdQueue == IntPtr.Zero)
            {
                if (cmdQueue != IntPtr.Zero)
                {
                    Marshal.Release(cmdQueue);
                    cmdQueue = IntPtr.Zero;
                }
                chosenPriority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL;
                desc.Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL;
                hrQueue = createQueueFn(d3d12Device, &desc, &iidQueue, &cmdQueue);
                if (hrQueue != 0 || cmdQueue == IntPtr.Zero)
                    return false;
            }

            Guid iidDml = IID_IDMLDevice;
            int hrDml = DMLCreateDevice(d3d12Device, 0u, ref iidDml, out dmlDevice);
            if (hrDml != 0 || dmlDevice == IntPtr.Zero)
                return false;

            sessionOptions.DangerousAddRef(ref addedRef);
            IntPtr ortOptsPtr = sessionOptions.DangerousGetHandle();
            if (ortOptsPtr == IntPtr.Zero)
                return false;

            IntPtr ortStatus = OrtSessionOptionsAppendExecutionProviderEx_DML(ortOptsPtr, dmlDevice, cmdQueue);
            if (ortStatus != IntPtr.Zero)
                return false;

            queueLabel = chosenPriority == D3D12_COMMAND_QUEUE_PRIORITY_HIGH
                ? "DirectML GPU (High-Priority Compute)"
                : "DirectML GPU (Async Compute)";
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (addedRef)
            {
                try { sessionOptions.DangerousRelease(); } catch { }
            }
            if (dmlDevice != IntPtr.Zero) Marshal.Release(dmlDevice);
            if (cmdQueue != IntPtr.Zero) Marshal.Release(cmdQueue);
            if (d3d12Device != IntPtr.Zero) Marshal.Release(d3d12Device);
        }
    }
}
