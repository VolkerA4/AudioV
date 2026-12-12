using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace XboxGameBarProject
{
    // Thin wrapper over the Core Audio default endpoint (render = speakers, capture = microphone).
    internal sealed class AudioEndpoint
    {
        private const int ERender = 0;
        private const int ECapture = 1;

        public static readonly AudioEndpoint Speakers = new AudioEndpoint(ERender);
        public static readonly AudioEndpoint Microphone = new AudioEndpoint(ECapture);

        private readonly int flow;

        private AudioEndpoint(int flow)
        {
            this.flow = flow;
        }

        public bool TryGet(out float volume, out bool muted, out string error)
        {
            volume = 0;
            muted = false;
            float v = 0;
            bool m = false;
            if (!Run(ep => { ep.GetMasterVolumeLevelScalar(out v); ep.GetMute(out m); }, out error))
            {
                return false;
            }
            volume = v;
            muted = m;
            return true;
        }

        public bool TrySetVolume(float volume)
        {
            var ctx = CoreAudio.OwnChange;
            return Run(ep => ep.SetMasterVolumeLevelScalar(Math.Max(0f, Math.Min(1f, volume)), ref ctx), out _);
        }

        public bool TrySetMute(bool mute)
        {
            var ctx = CoreAudio.OwnChange;
            return Run(ep => ep.SetMute(mute, ref ctx), out _);
        }

        // Opens the current default device each call so default-device changes are picked up.
        // The error is returned rather than stored, because requests can run at the same time.
        private bool Run(Action<IAudioEndpointVolume> action, out string error)
        {
            error = null;
            object enumeratorObj = null;
            IMMDevice device = null;
            object endpointObj = null;
            try
            {
                enumeratorObj = Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudio.EnumeratorClsid));
                var enumerator = (IMMDeviceEnumerator)enumeratorObj;
                enumerator.GetDefaultAudioEndpoint(flow, CoreAudio.EMultimedia, out device);
                var iid = typeof(IAudioEndpointVolume).GUID;
                device.Activate(ref iid, CoreAudio.ClsctxAll, IntPtr.Zero, out endpointObj);
                action((IAudioEndpointVolume)endpointObj);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (endpointObj != null) Marshal.ReleaseComObject(endpointObj);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumeratorObj != null) Marshal.ReleaseComObject(enumeratorObj);
            }
        }
    }

    internal sealed class AudioDeviceEntry
    {
        public string Id;
        public string Name;
    }

    // Lists active audio devices and changes the system default (all roles).
    internal static class AudioDevices
    {
        private static readonly PropertyKey FriendlyNameKey =
            new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };

        public static bool TryList(bool capture, out List<AudioDeviceEntry> devices, out string defaultId, out string error)
        {
            devices = new List<AudioDeviceEntry>();
            defaultId = null;
            error = null;
            int flow = capture ? 1 : 0;
            object enumeratorObj = null;
            try
            {
                enumeratorObj = Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudio.EnumeratorClsid));
                var enumerator = (IMMDeviceEnumerator)enumeratorObj;

                enumerator.EnumAudioEndpoints(flow, CoreAudio.DeviceStateActive, out IMMDeviceCollection collection);
                collection.GetCount(out uint count);
                for (uint i = 0; i < count; i++)
                {
                    collection.Item(i, out IMMDevice device);
                    device.GetId(out string id);
                    devices.Add(new AudioDeviceEntry { Id = id, Name = FriendlyName(device) ?? id });
                    Marshal.ReleaseComObject(device);
                }
                Marshal.ReleaseComObject(collection);

                try
                {
                    enumerator.GetDefaultAudioEndpoint(flow, CoreAudio.EMultimedia, out IMMDevice def);
                    def.GetId(out defaultId);
                    Marshal.ReleaseComObject(def);
                }
                catch (COMException)
                {
                    // No default device (e.g. no microphone connected): leave defaultId null.
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (enumeratorObj != null) Marshal.ReleaseComObject(enumeratorObj);
            }
        }

        public static bool TrySetDefault(string deviceId, out string error)
        {
            error = null;
            object policyObj = null;
            try
            {
                policyObj = Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudio.PolicyConfigClsid));
                var policy = (IPolicyConfig)policyObj;
                // Console, Multimedia and Communications, so every app follows the change.
                for (int role = 0; role < 3; role++)
                {
                    policy.SetDefaultEndpoint(deviceId, role);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (policyObj != null) Marshal.ReleaseComObject(policyObj);
            }
        }

        private static string FriendlyName(IMMDevice device)
        {
            IPropertyStore store = null;
            var value = new PropVariant();
            try
            {
                device.OpenPropertyStore(0 /* STGM_READ */, out store);
                var key = FriendlyNameKey;
                store.GetValue(ref key, out value);
                return value.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.ptr) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                PropVariantClear(ref value);
                if (store != null) Marshal.ReleaseComObject(store);
            }
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);
    }

    internal static class CoreAudio
    {
        public static readonly Guid EnumeratorClsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        public static readonly Guid PolicyConfigClsid = new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
        public const int EMultimedia = 1;
        public const int ClsctxAll = 23;
        public const int DeviceStateActive = 1;
        public const int ERender = 0;
        public const int ECapture = 1;

        // Passed with every change this helper makes, so the watcher can tell our own changes (which the
        // widget already knows about) from changes made elsewhere.
        public static readonly Guid OwnChange = new Guid("3D6A1E52-5C1B-4B8E-9E1F-6A0D2C7B9A41");
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    // x64 layout of PROPVARIANT: 8-byte header followed by a 16-byte value union.
    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant
    {
        public ushort vt;
        public ushort reserved1;
        public ushort reserved2;
        public ushort reserved3;
        public IntPtr ptr;
        public IntPtr ptr2;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        void RegisterEndpointNotificationCallback(IMMNotificationClient client);
        void UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(int access, out IPropertyStore properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        void UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        void SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        void GetMasterVolumeLevel(out float levelDb);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        void GetChannelVolumeLevel(uint channel, out float levelDb);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // Undocumented but long-stable interface used to change the default audio device.
    // Only SetDefaultEndpoint is called; the earlier slots exist to keep the vtable layout right.
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility();
    }
}
