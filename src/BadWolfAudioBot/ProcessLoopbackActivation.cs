using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;

namespace BadWolfAudioBot;

// Windows application loopback activation, using the documented VT_BLOB
// AUDIOCLIENT_ACTIVATION_PARAMS contract. The capture worker is x64 and MTA.
internal static class ProcessLoopbackActivation
{
    private const string VirtualDevice = "VAD\\Process_Loopback";

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    // PROPVARIANT: VT_BLOB, followed by BLOB { ULONG cbSize; BYTE* pBlobData }.
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public uint Size;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public Blob Blob;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        in Guid iid, in PropVariant activationParams,
        [MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler callback,
        out IActivateAudioInterfaceAsyncOperation operation);

    public static AudioClient Activate(uint processId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            throw new PlatformNotSupportedException("Process loopback requires Windows build 20348 or later.");
        var args = new ActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = processId,
            ProcessLoopbackMode = 0 // INCLUDE_TARGET_PROCESS_TREE
        };
        nint data = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
        IActivateAudioInterfaceAsyncOperation? operation = null;
        var callback = new CompletionHandler();
        try
        {
            Marshal.StructureToPtr(args, data, false);
            var variant = new PropVariant
            {
                Type = 65, // VT_BLOB
                Blob = new Blob { Size = (uint)Marshal.SizeOf<ActivationParams>(), Data = data }
            };
            Guid iid = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(VirtualDevice,
                in iid, in variant, callback, out operation));
            // The callback is agile and is invoked on a Windows MTA thread.
            return new AudioClient(callback.Result.Task.GetAwaiter().GetResult());
        }
        finally
        {
            GC.KeepAlive(callback);
            if (operation is not null) Marshal.ReleaseComObject(operation);
            Marshal.FreeHGlobal(data);
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IProcessLoopbackAgileObject
    {
        public TaskCompletionSource<IAudioClient> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out int hr, out object audioClient);
                Marshal.ThrowExceptionForHR(hr);
                if (audioClient is not IAudioClient client)
                    throw new InvalidOperationException("Process loopback did not return an audio client.");
                Result.TrySetResult(client);
            }
            catch (Exception ex) { Result.TrySetException(ex); }
        }
    }
}

[ComImport, ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown),
 Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90")]
public interface IProcessLoopbackAgileObject { }
