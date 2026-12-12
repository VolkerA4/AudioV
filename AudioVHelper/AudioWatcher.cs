using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace XboxGameBarProject
{
    // Listens for audio changes made anywhere in Windows (volume keys, the Windows mixer, another app,
    // devices plugged in or out) and raises Changed, so the widget can refresh straight away instead of
    // polling. Changes this helper makes itself carry CoreAudio.OwnChange and are ignored.
    //
    // Watched: the default speaker and mic volume/mute, the device list and defaults, and every audio
    // session on the default speaker (new sessions, per-app volume/mute, sessions ending).
    internal static class AudioWatcher
    {
        private const int ResubscribeDelayMs = 250; // device changes come in bursts: settle first

        private static readonly object Gate = new object();
        private static readonly DeviceClient Devices = new DeviceClient();
        private static readonly VolumeClient Volumes = new VolumeClient();
        private static readonly SessionCreatedClient NewSessions = new SessionCreatedClient();
        private static readonly List<WatchedSession> Sessions = new List<WatchedSession>();

        private static IMMDeviceEnumerator enumerator;
        private static IAudioEndpointVolume speakerVolume;
        private static IAudioEndpointVolume micVolume;
        private static IAudioSessionManager2 sessionManager;
        private static Timer resubscribeTimer;

        // Raised on a COM thread. The argument is true when the device lists or defaults may have changed.
        public static event Action<bool> Changed;

        public static void Start()
        {
            lock (Gate)
            {
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudio.EnumeratorClsid));
                enumerator.RegisterEndpointNotificationCallback(Devices);
                resubscribeTimer = new Timer(_ => Resubscribe());
                Subscribe();
            }
        }

        private static void Raise(bool devices) => Changed?.Invoke(devices);

        // Notification callbacks must not call back into the audio APIs, so device changes re-subscribe later
        // on a timer thread.
        private static void ScheduleResubscribe()
        {
            Raise(true);
            lock (Gate) resubscribeTimer?.Change(ResubscribeDelayMs, Timeout.Infinite);
        }

        private static void Resubscribe()
        {
            lock (Gate)
            {
                Unsubscribe();
                Subscribe();
            }
            Raise(true); // the new default's sessions and volumes replace the old ones
        }

        // Called with Gate held.
        private static void Subscribe()
        {
            speakerVolume = WatchEndpoint(CoreAudio.ERender);
            micVolume = WatchEndpoint(CoreAudio.ECapture);

            IMMDevice device = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(CoreAudio.ERender, CoreAudio.EMultimedia, out device);
                var iid = typeof(IAudioSessionManager2).GUID;
                device.Activate(ref iid, CoreAudio.ClsctxAll, IntPtr.Zero, out object managerObj);
                sessionManager = (IAudioSessionManager2)managerObj;
                sessionManager.RegisterSessionNotification(NewSessions);

                // Listing the sessions once is also what switches on session-created notifications.
                sessionManager.GetSessionEnumerator(out IAudioSessionEnumerator list);
                list.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    list.GetSession(i, out object session);
                    WatchSession(session);
                }
                Marshal.ReleaseComObject(list);
            }
            catch
            {
                // No speaker device right now; a device change will subscribe again.
            }
            finally
            {
                if (device != null) Marshal.ReleaseComObject(device);
            }
        }

        // Called with Gate held.
        private static void Unsubscribe()
        {
            Release(ref speakerVolume);
            Release(ref micVolume);

            foreach (var watched in Sessions) watched.Dispose();
            Sessions.Clear();

            if (sessionManager != null)
            {
                try { sessionManager.UnregisterSessionNotification(NewSessions); } catch { }
                Marshal.ReleaseComObject(sessionManager);
                sessionManager = null;
            }
        }

        private static IAudioEndpointVolume WatchEndpoint(int flow)
        {
            IMMDevice device = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(flow, CoreAudio.EMultimedia, out device);
                var iid = typeof(IAudioEndpointVolume).GUID;
                device.Activate(ref iid, CoreAudio.ClsctxAll, IntPtr.Zero, out object endpointObj);
                var endpoint = (IAudioEndpointVolume)endpointObj;
                endpoint.RegisterControlChangeNotify(Volumes);
                return endpoint;
            }
            catch
            {
                return null; // e.g. no microphone connected
            }
            finally
            {
                if (device != null) Marshal.ReleaseComObject(device);
            }
        }

        private static void Release(ref IAudioEndpointVolume endpoint)
        {
            if (endpoint == null) return;
            try { endpoint.UnregisterControlChangeNotify(Volumes); } catch { }
            Marshal.ReleaseComObject(endpoint);
            endpoint = null;
        }

        // Takes ownership of the session object.
        private static void WatchSession(object session)
        {
            try
            {
                var control = (IAudioSessionControl2)session;
                var events = new SessionEvents();
                control.RegisterAudioSessionNotification(events);
                lock (Gate)
                {
                    // Sessions that have ended stop being useful: drop them while we're here.
                    Sessions.RemoveAll(w => w.Ended && w.DisposeAndTrue());
                    Sessions.Add(new WatchedSession(control, events));
                }
            }
            catch
            {
                Marshal.ReleaseComObject(session);
            }
        }

        private sealed class WatchedSession : IDisposable
        {
            private readonly IAudioSessionControl2 control;
            private readonly SessionEvents events;

            public WatchedSession(IAudioSessionControl2 control, SessionEvents events)
            {
                this.control = control;
                this.events = events;
            }

            public bool Ended => events.Ended;

            public bool DisposeAndTrue()
            {
                Dispose();
                return true;
            }

            public void Dispose()
            {
                try { control.UnregisterAudioSessionNotification(events); } catch { }
                Marshal.ReleaseComObject(control);
            }
        }

        // ---- COM callback objects ----

        [ComVisible(true)]
        public sealed class DeviceClient : IMMNotificationClient
        {
            public int OnDeviceStateChanged(string deviceId, int newState) { ScheduleResubscribe(); return 0; }
            public int OnDeviceAdded(string deviceId) { ScheduleResubscribe(); return 0; }
            public int OnDeviceRemoved(string deviceId) { ScheduleResubscribe(); return 0; }
            public int OnDefaultDeviceChanged(int flow, int role, string defaultDeviceId) { ScheduleResubscribe(); return 0; }
            public int OnPropertyValueChanged(string deviceId, PropertyKey key) => 0; // fires constantly; names rarely change
        }

        [ComVisible(true)]
        public sealed class VolumeClient : IAudioEndpointVolumeCallback
        {
            public int OnNotify(IntPtr data)
            {
                // AUDIO_VOLUME_NOTIFICATION_DATA starts with the event-context GUID.
                if (data != IntPtr.Zero && Marshal.PtrToStructure<Guid>(data) == CoreAudio.OwnChange) return 0;
                Raise(false);
                return 0;
            }
        }

        [ComVisible(true)]
        public sealed class SessionCreatedClient : IAudioSessionNotification
        {
            public int OnSessionCreated(object session)
            {
                // Register on another thread: the audio APIs mustn't be called from inside this callback.
                ThreadPool.QueueUserWorkItem(_ => WatchSession(session));
                Raise(false);
                return 0;
            }
        }

        [ComVisible(true)]
        public sealed class SessionEvents : IAudioSessionEvents
        {
            public volatile bool Ended;

            public int OnDisplayNameChanged(string name, IntPtr context) => 0;
            public int OnIconPathChanged(string path, IntPtr context) => 0;

            public int OnSimpleVolumeChanged(float volume, bool muted, IntPtr context)
            {
                if (context != IntPtr.Zero && Marshal.PtrToStructure<Guid>(context) == CoreAudio.OwnChange) return 0;
                Raise(false);
                return 0;
            }

            public int OnChannelVolumeChanged(int channelCount, IntPtr volumes, int changedChannel, IntPtr context) => 0;
            public int OnGroupingParamChanged(IntPtr groupingId, IntPtr context) => 0;

            public int OnStateChanged(int state)
            {
                if (state == 2 /* AudioSessionStateExpired */) Ended = true;
                Raise(false); // active/inactive/expired changes which apps the mixer lists
                return 0;
            }

            public int OnSessionDisconnected(int reason)
            {
                Ended = true;
                Raise(false);
                return 0;
            }
        }
    }

    // ---- Callback interfaces (implemented here, called by Windows) ----

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int newState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string defaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr data);
    }

    [ComImport, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionNotification
    {
        [PreserveSig] int OnSessionCreated([MarshalAs(UnmanagedType.IUnknown)] object session);
    }

    [ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioSessionEvents
    {
        [PreserveSig] int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr context);
        [PreserveSig] int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr context);
        [PreserveSig] int OnSimpleVolumeChanged(float volume, [MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
        [PreserveSig] int OnChannelVolumeChanged(int channelCount, IntPtr volumes, int changedChannel, IntPtr context);
        [PreserveSig] int OnGroupingParamChanged(IntPtr groupingId, IntPtr context);
        [PreserveSig] int OnStateChanged(int state);
        [PreserveSig] int OnSessionDisconnected(int reason);
    }
}
