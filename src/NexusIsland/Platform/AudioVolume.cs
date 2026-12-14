using System.Runtime.InteropServices;

namespace NexusIsland.Platform;

/// <summary>Default audio endpoint volume via Core Audio (IMMDeviceEnumerator).</summary>
internal static class AudioVolume
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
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

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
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
            if (enumeratorType is null)
            {
                FileLogger.Write("audio: MMDeviceEnumerator CLSID unavailable");
                return null;
            }

            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;

            // Try Multimedia role first, then Console — some setups only answer one of them.
            foreach (int role in new[] { eMultimedia, 0 /* eConsole */ })
            {
                int hr = enumerator.GetDefaultAudioEndpoint(eRender, role, out var device);
                if (hr != 0 || device is null)
                {
                    FileLogger.Write($"audio: GetDefaultAudioEndpoint(role={role}) hr=0x{hr:X8}");
                    continue;
                }

                object? iface = null;
                hr = device.Activate(IID_IAudioEndpointVolume, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out iface);
                if (hr != 0 || iface is null)
                {
                    FileLogger.Write($"audio: device Activate endpoint volume hr=0x{hr:X8}");
                    continue;
                }

                return (IAudioEndpointVolume)iface;
            }

            return null;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"audio: endpoint resolution threw: {ex.Message}");
            return null;
        }
    }

    /// <summary>dB range reported by typical endpoints (e.g. -65.25..0).</summary>
    private const float MinDb = -65.25f;

    private static double DbToScalar(float db) => Math.Clamp(Math.Pow(10, db / 20.0), 0, 1);
    private static float ScalarToDb(double scalar) =>
        scalar <= 0.0001 ? MinDb : Math.Max(MinDb, (float)(20 * Math.Log10(scalar)));

    /// <returns>Volume 0..1, or null when the endpoint is unavailable.</returns>
    public static double? GetScalar()
    {
        var endpoint = GetEndpoint();
        if (endpoint is null)
        {
            FileLogger.Write("audio: no default render endpoint");
            return null;
        }

        if (endpoint.GetMasterVolumeLevelScalar(out float level) == 0)
        {
            return Math.Clamp(level, 0, 1);
        }

        // Fallback: some drivers/endpoints fail the scalar query but answer dB fine.
        if (endpoint.GetMasterVolumeLevel(out float db) == 0)
        {
            FileLogger.Write($"audio: scalar read failed, using dB fallback ({db:0.0} dB)");
            return DbToScalar(db);
        }

        FileLogger.Write("audio: both scalar and dB volume reads failed");
        return null;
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
        if (endpoint is null) return;
        double clamped = Math.Clamp(value, 0, 1);
        int hr = endpoint.SetMasterVolumeLevelScalar((float)clamped, Guid.Empty);
        if (hr != 0)
        {
            // Fallback via dB (also covers scalar-set failures on some drivers).
            endpoint.SetMasterVolumeLevel(ScalarToDb(clamped), Guid.Empty);
        }
    }

    public static void SetMute(bool mute)
    {
        var endpoint = GetEndpoint();
        endpoint?.SetMute(mute, Guid.Empty);
    }
}
