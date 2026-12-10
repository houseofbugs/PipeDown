using System.Runtime.InteropServices;

namespace PipeDown.Audio;

/// <summary>
/// Subscribes to Windows CoreAudio IMMNotificationClient hardware endpoint events
/// so USB/wireless headset disconnects, sleeps, and replugs are handled instantaneously without crashing WASAPI.
/// Keeps the native IMMDeviceEnumerator alive for the lifetime of the subscription.
/// </summary>
public sealed class AudioEndpointWatcher : IMMNotificationClient, IDisposable
{
    private IMMDeviceEnumerator? _enumerator;
    private bool _registered;
    private bool _disposed;

    public event Action<string, uint>? DeviceStateChanged;
    public event Action<string>? DeviceAdded;
    public event Action<string>? DeviceRemoved;
    public event Action<EDataFlow, ERole, string?>? DefaultDeviceChanged;

    public bool IsRegistered => _registered;

    public AudioEndpointWatcher()
    {
        try
        {
            Guid clsid = WasapiGuids.CLSID_MMDeviceEnumerator;
            Guid iid = WasapiGuids.IID_IMMDeviceEnumerator;
            int hr = NativeMethods.CoCreateInstance(ref clsid, IntPtr.Zero, NativeMethods.CLSCTX_ALL, ref iid, out object obj);
            if (hr == 0 && obj is IMMDeviceEnumerator enumerator)
            {
                _enumerator = enumerator;
                if (_enumerator.RegisterEndpointNotificationCallback(this) == 0)
                {
                    _registered = true;
                }
            }
        }
        catch
        {
            _registered = false;
        }
    }

    int IMMNotificationClient.OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
    {
        try { DeviceStateChanged?.Invoke(pwstrDeviceId, dwNewState); } catch { }
        return 0;
    }

    int IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId)
    {
        try { DeviceAdded?.Invoke(pwstrDeviceId); } catch { }
        return 0;
    }

    int IMMNotificationClient.OnDeviceRemoved(string pwstrDeviceId)
    {
        try { DeviceRemoved?.Invoke(pwstrDeviceId); } catch { }
        return 0;
    }

    int IMMNotificationClient.OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
    {
        try { DefaultDeviceChanged?.Invoke(flow, role, pwstrDefaultDeviceId); } catch { }
        return 0;
    }

    int IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_enumerator != null)
        {
            if (_registered)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
                _registered = false;
            }
            try { Marshal.ReleaseComObject(_enumerator); } catch { }
            _enumerator = null;
        }
    }
}
