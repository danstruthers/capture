using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Interop;

/// <summary>
/// Windows' process loopback (Windows 10 21H1 or later): an audio client that records what Windows
/// plays as a loopback stream does, but of chosen processes only, or of all but those. The capture
/// client records the default playback device so, without its own sound (callers who talk back),
/// so that callers are never recorded while everything else the PC plays is.
/// </summary>
[SupportedOSPlatform("windows10.0.19043")]
internal static unsafe class ProcessLoopback
{
    /// <summary>The activation parameters for everything Windows plays but the sound of process <paramref name="processId"/> and its children.</summary>
    public static AUDIOCLIENT_ACTIVATION_PARAMS Excluding(uint processId)
    {
        var parameters = new AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK };
        parameters.ProcessLoopbackParams.TargetProcessId = processId;
        parameters.ProcessLoopbackParams.ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE;
        return parameters;
    }

    /// <summary>
    /// An audio client for <paramref name="parameters"/>, not yet initialized: the caller gives it a
    /// format of its own (it has no mix format), as a loopback stream, and releases it. Windows makes
    /// it asynchronously; this waits for at most <paramref name="timeout"/>. Throws if it cannot be made.
    /// </summary>
    public static IAudioClient* Activate(AUDIOCLIENT_ACTIVATION_PARAMS parameters, TimeSpan timeout)
    {
        ActivationHandler* handler = ActivationHandler.Create();
        IActivateAudioInterfaceAsyncOperation* operation = null;
        try
        {
            var blob = new PROPVARIANT();
            blob.vt = (ushort)VARENUM.VT_BLOB;
            blob.blob.cbSize = (uint)sizeof(AUDIOCLIENT_ACTIVATION_PARAMS);
            blob.blob.pBlobData = (byte*)&parameters;
            fixed (char* device = VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK)
            {
                HResults.Check(ActivateAudioInterfaceAsync(device, __uuidof<IAudioClient>(), &blob, (IActivateAudioInterfaceCompletionHandler*)handler, &operation), "ask Windows to record what it plays without this program's sound");
            }

            if (!handler->WaitForCompletion(timeout))
            {
                throw new TimeoutException($"Windows did not open the recording of what it plays within {timeout.TotalSeconds:0.#} s.");
            }

            HRESULT result;
            IUnknown* client = null;
            HResults.Check(operation->GetActivateResult(&result, &client), "open the recording of what Windows plays");
            HResults.Check(result, "open the recording of what Windows plays");
            return (IAudioClient*)client;
        }
        finally
        {
            Com.Release(operation);
            ((IUnknown*)handler)->Release();
        }
    }

    /// <summary>
    /// The IActivateAudioInterfaceCompletionHandler that ActivateAudioInterfaceAsync calls when it
    /// is done, made by hand as a COM object in native memory, as <see cref="ItemClosedHandler"/> is:
    /// it sets an event that <see cref="WaitForCompletion"/> waits on. It says it is agile, as Windows
    /// asks, and lives (with its event) until both the waiter and Windows have let it go.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationHandler
    {
        private static readonly Guid IUnknownIid = new("00000000-0000-0000-c000-000000000046");
        private static readonly Guid IAgileObjectIid = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
        private static readonly void** s_vtable = MakeVtable();

        private void** _vtable;
        private int _references;
        private HANDLE _completed;

        /// <summary>A new handler, with one reference, the caller's.</summary>
        public static ActivationHandler* Create()
        {
            var handler = (ActivationHandler*)NativeMemory.AllocZeroed((nuint)sizeof(ActivationHandler));
            handler->_vtable = s_vtable;
            handler->_references = 1;
            handler->_completed = CreateEventW(null, TRUE, FALSE, null);
            if (handler->_completed == HANDLE.NULL)
            {
                NativeMemory.Free(handler);
                throw new InvalidOperationException($"Could not make an event: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError())}.");
            }

            return handler;
        }

        /// <summary>Waits for Windows to say the activation is done; false if it has not within <paramref name="timeout"/>.</summary>
        public readonly bool WaitForCompletion(TimeSpan timeout) =>
            WaitForSingleObject(_completed, (uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue - 1)) == WAIT.WAIT_OBJECT_0;

        private static void** MakeVtable()
        {
            var vtable = (void**)NativeMemory.Alloc((nuint)(4 * sizeof(void*)));
            vtable[0] = (delegate* unmanaged[MemberFunction]<ActivationHandler*, Guid*, void**, int>)&QueryInterface;
            vtable[1] = (delegate* unmanaged[MemberFunction]<ActivationHandler*, uint>)&AddRef;
            vtable[2] = (delegate* unmanaged[MemberFunction]<ActivationHandler*, uint>)&Release;
            vtable[3] = (delegate* unmanaged[MemberFunction]<ActivationHandler*, IActivateAudioInterfaceAsyncOperation*, int>)&ActivateCompleted;
            return vtable;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
        private static int QueryInterface(ActivationHandler* self, Guid* iid, void** result)
        {
            if (*iid == IID.IID_IActivateAudioInterfaceCompletionHandler || *iid == IUnknownIid || *iid == IAgileObjectIid)
            {
                Interlocked.Increment(ref self->_references);
                *result = self;
                return S.S_OK;
            }

            *result = null;
            return E.E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
        private static uint AddRef(ActivationHandler* self) => (uint)Interlocked.Increment(ref self->_references);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
        private static uint Release(ActivationHandler* self)
        {
            int left = Interlocked.Decrement(ref self->_references);
            if (left == 0)
            {
                CloseHandle(self->_completed);
                NativeMemory.Free(self);
            }

            return (uint)left;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
        private static int ActivateCompleted(ActivationHandler* self, IActivateAudioInterfaceAsyncOperation* operation)
        {
            SetEvent(self->_completed);
            return S.S_OK;
        }
    }
}
