using System.Runtime.InteropServices;

namespace NexusIsland.Platform;

/// <summary>Default audio endpoint volume via Core Audio (IMMDeviceEnumerator).</summary>
internal static class AudioVolume
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-69443E67F50E");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private const int eRender = 0;
    private const int eMultimedia = 1;

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr props);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-69443E67F50E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private static IAudioEndpointVolume? GetEndpoint()
    {
        try
        {
            var enumeratorType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumeratorType is null) return null;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;
            if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var device) != 0 || device is null)
            {
                return null;
            }

            object? iface = null;
            if (device.Activate(IID_IAudioEndpointVolume, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out iface) != 0)
            {
                return null;
            }

            return (IAudioEndpointVolume)iface!;
        }
        catch
        {
            return null;
        }
    }

    /// <returns>Volume 0..1, or null when the endpoint is unavailable.</returns>
    public static double? GetScalar()
    {
        var endpoint = GetEndpoint();
        if (endpoint is null) return null;
        return endpoint.GetMasterVolumeLevelScalar(out float level) == 0 ? Math.Clamp(level, 0, 1) : null;
    }

    public static bool? GetMute()
    {
        var endpoint = GetEndpoint();
        if (endpoint is null) return null;
        return endpoint.GetMute(out bool mute) == 0 ? mute : null;
    }

    public static void SetScalar(double value)
    {
        var endpoint = GetEndpoint();
        endpoint?.SetMasterVolumeLevelScalar((float)Math.Clamp(value, 0, 1), Guid.Empty);
    }

    public static void SetMute(bool mute)
    {
        var endpoint = GetEndpoint();
        endpoint?.SetMute(mute, Guid.Empty);
    }
}
