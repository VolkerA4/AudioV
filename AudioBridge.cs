using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.AppService;
using Windows.ApplicationModel.Background;
using Windows.Foundation.Collections;

namespace XboxGameBarProject
{
    internal enum AudioDevice { Speakers, Microphone }

    internal struct AudioState
    {
        public bool Ok;
        public float Volume;
        public bool Muted;
        public string Error;
    }

    internal sealed class AudioDeviceInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public override string ToString() => Name;
    }

    internal struct AudioDeviceList
    {
        public bool Ok;
        public List<AudioDeviceInfo> Devices;
        public string DefaultId;
        public string Error;
    }

    internal sealed class AudioSessionInfo
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public float Volume { get; set; }
        public bool Muted { get; set; }
    }

    internal struct AudioSessionList
    {
        public bool Ok;
        public List<AudioSessionInfo> Sessions;
        public string Error;
    }

    // Widget side of the AudioVHelper link: hosts the AppService the helper connects to, launches the
    // helper on demand, and turns requests into results.
    //
    // It heals itself. If the helper dies or hangs, or Windows drops the connection (for example while the
    // app was suspended), a failed request throws the dead connection away, starts a fresh helper and
    // retries once, so the widget recovers without the user doing anything.
    internal static class AudioBridge
    {
        private const int RequestTimeoutMs = 4000;  // a helper that doesn't answer in this time is treated as hung
        private const int ConnectTimeoutMs = 6000;  // how long to wait for a newly launched helper to connect
        private static readonly TimeSpan MinLaunchInterval = TimeSpan.FromSeconds(1); // never hammer launches

        private static readonly object StateLock = new object();
        private static readonly SemaphoreSlim connectLock = new SemaphoreSlim(1, 1);
        private static AppServiceConnection connection;
        private static BackgroundTaskDeferral connectionDeferral;
        private static TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>();
        private static DateTime lastLaunchUtc = DateTime.MinValue;

        // True when a request failed even after restarting the helper. Interacting with the widget then
        // forces a fresh helper (see RecoverAsync).
        public static bool IsFaulted { get; private set; }

        public static void OnAppServiceActivated(AppServiceTriggerDetails details, BackgroundTaskDeferral deferral)
        {
            var conn = details.AppServiceConnection;
            conn.ServiceClosed += (s, e) => OnConnectionClosed(conn);

            AppServiceConnection oldConn;
            BackgroundTaskDeferral oldDeferral;
            lock (StateLock)
            {
                oldConn = connection;
                oldDeferral = connectionDeferral;
                connection = conn;
                connectionDeferral = deferral;
            }
            Discard(oldConn, oldDeferral); // a newer helper replaces any older one
            ready.TrySetResult(true);
        }

        // Called when a connection closes, and when Windows cancels the background task that hosts it.
        public static void OnConnectionClosed(AppServiceConnection conn)
        {
            BackgroundTaskDeferral deferral;
            lock (StateLock)
            {
                if (!ReferenceEquals(connection, conn)) return; // an older connection closing: nothing to do
                deferral = connectionDeferral;
                connection = null;
                connectionDeferral = null;
                ready = new TaskCompletionSource<bool>();
            }
            Discard(null, deferral);
        }

        private static void Discard(AppServiceConnection conn, BackgroundTaskDeferral deferral)
        {
            try { conn?.Dispose(); } catch { }
            try { deferral?.Complete(); } catch { }
        }

        // Returns a live connection, launching the helper if there isn't one. 'failed' is the connection a
        // request just failed on: it is thrown away unless another caller has already replaced it.
        private static async Task<AppServiceConnection> EnsureConnectedAsync(AppServiceConnection failed = null)
        {
            var current = connection;
            if (current != null && failed == null) return current;

            await connectLock.WaitAsync();
            try
            {
                AppServiceConnection stale = null;
                BackgroundTaskDeferral staleDeferral = null;
                lock (StateLock)
                {
                    if (failed != null && ReferenceEquals(connection, failed))
                    {
                        stale = connection;
                        staleDeferral = connectionDeferral;
                        connection = null;
                        connectionDeferral = null;
                        ready = new TaskCompletionSource<bool>();
                    }
                }
                Discard(stale, staleDeferral);

                if (connection != null) return connection; // someone else already restarted it

                var wait = lastLaunchUtc + MinLaunchInterval - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                lastLaunchUtc = DateTime.UtcNow;

                var readyTask = ready.Task;
                try
                {
                    // The helper replaces any stale copy of itself when it starts.
                    await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync();
                }
                catch
                {
                    return null;
                }

                await Task.WhenAny(readyTask, Task.Delay(ConnectTimeoutMs));
                return connection;
            }
            finally
            {
                connectLock.Release();
            }
        }

        // Throws away the current helper connection and starts a fresh helper. Used when the user interacts
        // with a widget that is in a failed state.
        public static async Task RecoverAsync()
        {
            var conn = await EnsureConnectedAsync(failed: connection);
            IsFaulted = conn == null;
        }

        public static Task<AudioState> GetAsync(AudioDevice device) => SendAsync("get", device, null);
        public static Task<AudioState> SetVolumeAsync(AudioDevice device, float volume) => SendAsync("setVolume", device, volume);
        public static Task<AudioState> SetMuteAsync(AudioDevice device, bool muted) => SendAsync("setMute", device, muted);

        public static async Task<AudioDeviceList> GetDevicesAsync(AudioDevice device)
        {
            return ParseDevices(await SendRawAsync("listDevices", device, null));
        }

        public static async Task<AudioDeviceList> SetDefaultDeviceAsync(AudioDevice device, string deviceId)
        {
            return ParseDevices(await SendRawAsync("setDefault", device, deviceId));
        }

        public static async Task<AudioSessionList> GetSessionsAsync()
        {
            var reply = await SendRawAsync("listSessions", AudioDevice.Speakers, null);
            var list = new AudioSessionList { Sessions = new List<AudioSessionInfo>() };
            if (reply.Error != null)
            {
                list.Error = reply.Error;
                return list;
            }

            var keys = (string[])reply.Message["keys"];
            var names = (string[])reply.Message["names"];
            var volumes = (float[])reply.Message["volumes"];
            var muted = (bool[])reply.Message["muted"];
            for (int i = 0; i < keys.Length; i++)
            {
                list.Sessions.Add(new AudioSessionInfo { Key = keys[i], Name = names[i], Volume = volumes[i], Muted = muted[i] });
            }
            list.Ok = true;
            return list;
        }

        public static async Task SetSessionVolumeAsync(string key, float volume) =>
            await SendRawAsync("setSession", AudioDevice.Speakers, volume, key);

        public static async Task SetSessionMuteAsync(string key, bool muted) =>
            await SendRawAsync("muteSession", AudioDevice.Speakers, muted, key);

        // PNG bytes of the app's icon, or null when it has none.
        public static async Task<byte[]> GetSessionIconAsync(string key)
        {
            var reply = await SendRawAsync("getIcon", AudioDevice.Speakers, null, key);
            if (reply.Error == null && reply.Message.TryGetValue("icon", out object icon))
            {
                return icon as byte[];
            }
            return null;
        }

        private static async Task<AudioState> SendAsync(string op, AudioDevice device, object value)
        {
            var reply = await SendRawAsync(op, device, value);
            if (reply.Error != null)
            {
                return new AudioState { Error = reply.Error };
            }
            return new AudioState { Ok = true, Volume = (float)reply.Message["volume"], Muted = (bool)reply.Message["muted"] };
        }

        private struct Reply
        {
            public ValueSet Message;
            public string Error; // null when the helper reported ok
        }

        private static AudioDeviceList ParseDevices(Reply reply)
        {
            var list = new AudioDeviceList { Devices = new List<AudioDeviceInfo>() };
            if (reply.Error != null)
            {
                list.Error = reply.Error;
                return list;
            }

            var ids = (string[])reply.Message["ids"];
            var names = (string[])reply.Message["names"];
            for (int i = 0; i < ids.Length; i++)
            {
                list.Devices.Add(new AudioDeviceInfo { Id = ids[i], Name = names[i] });
            }
            list.DefaultId = (string)reply.Message["defaultId"];
            list.Ok = true;
            return list;
        }

        private static async Task<Reply> SendRawAsync(string op, AudioDevice device, object value, string key = null)
        {
            string lastError = "Starting audio helper...";
            AppServiceConnection failed = null;

            // Two tries: if the first fails the connection is dead or the helper is hung, so restart it and retry.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var conn = await EnsureConnectedAsync(failed);
                if (conn == null)
                {
                    lastError = "Starting audio helper...";
                    failed = null;
                    continue;
                }

                var request = new ValueSet
                {
                    ["op"] = op,
                    ["dev"] = device == AudioDevice.Microphone ? "mic" : "spk"
                };
                if (value != null) request["value"] = value;
                if (key != null) request["key"] = key;

                try
                {
                    var send = conn.SendMessageAsync(request).AsTask();
                    send.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

                    if (await Task.WhenAny(send, Task.Delay(RequestTimeoutMs)) != send)
                    {
                        lastError = "Audio helper isn't responding";
                        failed = conn;
                        continue;
                    }

                    var result = await send;
                    if (result.Status != AppServiceResponseStatus.Success)
                    {
                        lastError = "Helper: " + result.Status;
                        failed = conn;
                        continue;
                    }

                    IsFaulted = false;
                    var msg = result.Message;
                    if (msg.TryGetValue("ok", out object ok) && (bool)ok)
                    {
                        return new Reply { Message = msg };
                    }
                    return new Reply { Error = msg.TryGetValue("error", out object err) ? err as string : "Audio error" };
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    failed = conn;
                }
            }

            IsFaulted = true;
            return new Reply { Error = lastError };
        }
    }
}
