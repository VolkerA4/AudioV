using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace XboxGameBarProject
{
    internal sealed class SessionGroupInfo
    {
        public string Key;
        public string Name;
        public float Volume;  // highest volume among the app's sessions
        public bool Muted;    // true only if every session is muted
    }

    // Per-app volume mixer over the default output device's audio sessions.
    // Several sessions from the same program (e.g. browser tabs) are presented as one app.
    internal static class AudioSessions
    {
        private const string SystemKey = "system";

        private static readonly Dictionary<string, string> NameCache = new Dictionary<string, string>();
        private static readonly Dictionary<string, byte[]> IconCache = new Dictionary<string, byte[]>();
        private static readonly Dictionary<string, string> ExeByKey = new Dictionary<string, string>();

        // Requests can arrive concurrently, so every cache below is guarded by this lock.
        private static readonly object CacheLock = new object();
        private static readonly Dictionary<uint, ProcInfo> PidCache = new Dictionary<uint, ProcInfo>();
        private static readonly HashSet<uint> SeenPids = new HashSet<uint>();

        private struct ProcInfo
        {
            public string Key;
            public string Name;
            public string Exe;
        }

        public static bool TryList(out List<SessionGroupInfo> groups, out string error)
        {
            var byKey = new Dictionary<string, SessionGroupInfo>();
            var order = new List<SessionGroupInfo>();
            var mutedAll = new Dictionary<string, bool>();

            lock (CacheLock) SeenPids.Clear();

            bool ok = Enumerate((key, name, exe, volume) =>
            {
                volume.GetMasterVolume(out float v);
                volume.GetMute(out bool m);
                if (!byKey.TryGetValue(key, out var g))
                {
                    g = new SessionGroupInfo { Key = key, Name = name, Volume = v };
                    byKey[key] = g;
                    order.Add(g);
                    mutedAll[key] = m;
                }
                else
                {
                    g.Volume = Math.Max(g.Volume, v);
                    mutedAll[key] = mutedAll[key] && m;
                }
                if (exe != null) lock (CacheLock) ExeByKey[key] = exe;
            }, out error);

            if (ok)
            {
                lock (CacheLock)
                {
                    foreach (var pid in PidCache.Keys.Where(p => !SeenPids.Contains(p)).ToList()) PidCache.Remove(pid);
                }
            }

            foreach (var g in order) g.Muted = mutedAll[g.Key];
            groups = order;
            return ok;
        }

        public static bool TrySetVolume(string key, float volume, out string error)
        {
            var ctx = CoreAudio.OwnChange;
            float clamped = Math.Max(0f, Math.Min(1f, volume));
            return Enumerate((k, n, e, vol) => { if (k == key) vol.SetMasterVolume(clamped, ref ctx); }, out error);
        }

        public static bool TrySetMute(string key, bool mute, out string error)
        {
            var ctx = CoreAudio.OwnChange;
            return Enumerate((k, n, e, vol) => { if (k == key) vol.SetMute(mute, ref ctx); }, out error);
        }

        // PNG bytes of the program's icon, or null (the widget then shows a generic speaker).
        public static byte[] GetIcon(string key)
        {
            string exe;
            lock (CacheLock)
            {
                if (IconCache.TryGetValue(key, out var cached)) return cached;
                ExeByKey.TryGetValue(key, out exe);
            }

            byte[] png = null;
            if (exe != null && File.Exists(exe))
            {
                try
                {
                    using (var icon = Icon.ExtractAssociatedIcon(exe))
                    using (var bmp = icon.ToBitmap())
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Png);
                        png = ms.ToArray();
                    }
                }
                catch
                {
                    png = null;
                }
            }
            if (png != null) lock (CacheLock) IconCache[key] = png; // never cache a miss: the exe may just not be known yet
            return png;
        }

        private static bool Enumerate(Action<string, string, string, ISimpleAudioVolume> visit, out string error)
        {
            error = null;
            object enumeratorObj = null;
            IMMDevice device = null;
            object managerObj = null;
            try
            {
                enumeratorObj = Activator.CreateInstance(Type.GetTypeFromCLSID(CoreAudio.EnumeratorClsid));
                ((IMMDeviceEnumerator)enumeratorObj).GetDefaultAudioEndpoint(0, CoreAudio.EMultimedia, out device);
                var iid = typeof(IAudioSessionManager2).GUID;
                device.Activate(ref iid, CoreAudio.ClsctxAll, IntPtr.Zero, out managerObj);

                ((IAudioSessionManager2)managerObj).GetSessionEnumerator(out IAudioSessionEnumerator sessions);
                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    sessions.GetSession(i, out object sessionObj);
                    try
                    {
                        var control = (IAudioSessionControl2)sessionObj;
                        control.GetState(out int state);
                        if (state == 2 /* AudioSessionStateExpired */) continue;

                        Describe(control, out string key, out string name, out string exe);
                        visit(key, name, exe, (ISimpleAudioVolume)sessionObj);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sessionObj);
                    }
                }
                Marshal.ReleaseComObject(sessions);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (managerObj != null) Marshal.ReleaseComObject(managerObj);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumeratorObj != null) Marshal.ReleaseComObject(enumeratorObj);
            }
        }

        private static void Describe(IAudioSessionControl2 control, out string key, out string name, out string exe)
        {
            exe = null;
            if (control.IsSystemSoundsSession() == 0)
            {
                key = SystemKey;
                name = "System Sounds";
                return;
            }

            control.GetProcessId(out uint pid);

            lock (CacheLock)
            {
                SeenPids.Add(pid);
                // Looking up a process's exe path is slow and the mixer polls ~10x a second,
                // so remember the answer per process id (pruned once the process stops showing up).
                if (PidCache.TryGetValue(pid, out var known))
                {
                    key = known.Key;
                    name = known.Name;
                    exe = known.Exe;
                    return;
                }

                string procName = null;
                try
                {
                    using (var proc = Process.GetProcessById((int)pid))
                    {
                        procName = proc.ProcessName;
                        try { exe = proc.MainModule.FileName; } catch { /* protected or elevated process */ }
                    }
                }
                catch
                {
                    // Process already gone.
                }

                key = exe != null ? exe.ToLowerInvariant() : "pid:" + pid;
                name = FriendlyName(key, exe, procName);
                if (procName != null)
                {
                    PidCache[pid] = new ProcInfo { Key = key, Name = name, Exe = exe };
                }
            }
        }

        private static string FriendlyName(string key, string exe, string procName)
        {
            if (NameCache.TryGetValue(key, out var cached)) return cached;

            string name = null;
            if (exe != null)
            {
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(exe);
                    name = FirstNonEmpty(info.FileDescription, info.ProductName);
                }
                catch
                {
                    // Fall back to the file name below.
                }
            }
            name = FirstNonEmpty(name, procName, "Unknown app");
            NameCache[key] = name;
            return name;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }
            return null;
        }
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2
    {
        // IAudioSessionManager slots (unused, kept so the vtable lines up).
        [PreserveSig] int GetAudioSessionControl();
        [PreserveSig] int GetSimpleAudioVolume();
        void GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        void RegisterSessionNotification(IAudioSessionNotification notification);
        void UnregisterSessionNotification(IAudioSessionNotification notification);
        [PreserveSig] int RegisterDuckNotification();
        [PreserveSig] int UnregisterDuckNotification();
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    // Includes the IAudioSessionControl slots first because COM interfaces here can't inherit.
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2
    {
        void GetState(out int state);
        [PreserveSig] int GetDisplayName();
        [PreserveSig] int SetDisplayName();
        [PreserveSig] int GetIconPath();
        [PreserveSig] int SetIconPath();
        [PreserveSig] int GetGroupingParam();
        [PreserveSig] int SetGroupingParam();
        void RegisterAudioSessionNotification(IAudioSessionEvents events);
        void UnregisterAudioSessionNotification(IAudioSessionEvents events);
        [PreserveSig] int GetSessionIdentifier();
        [PreserveSig] int GetSessionInstanceIdentifier();
        void GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession(); // S_OK (0) means this is the System Sounds session
        [PreserveSig] int SetDuckingPreference();
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, ref Guid eventContext);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
