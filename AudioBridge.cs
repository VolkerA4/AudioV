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

    // Everything one poll needs, fetched in a single round trip. Output/Input are only filled when
    // devices were requested.
    internal sealed class AudioSnapshot
    {
        public AudioState Speakers;
        public AudioState Microphone;
        public AudioSessionList Sessions;
        public AudioDeviceList? Output;
        public AudioDeviceList? Input;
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

        // Raised (on a background thread) when the helper reports an audio change made anywhere in
        // Windows. The argument is true when device lists or defaults may have changed too.
        public static event Action<bool> Changed;

        public static void OnAppServiceActivated(AppServiceTriggerDetails details, BackgroundTaskDeferral deferral)
        {
            var conn = details.AppServiceConnection;
            conn.ServiceClosed += (s, e) => OnConnectionClosed(conn);
            conn.RequestReceived += OnHelperMessage;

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

        // The helper pushes a "changed" ping whenever the audio state changes outside the widget.
        private static async void OnHelperMessage(AppServiceConnection sender, AppServiceRequestReceivedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var msg = args.Request.Message;
                if (msg.TryGetValue("op", out object op) && (op as string) == "changed")
                {
                    bool devices = msg.TryGetValue("devices", out object d) && d is bool b && b;
                    Changed?.Invoke(devices);
                }
                await args.Request.SendResponseAsync(new ValueSet());
            }
            catch
            {
                // The helper went away mid-message; nothing to answer.
            }
            finally
            {
                deferral.Complete();
            }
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
            return reply.Error != null
                ? new AudioSessionList { Sessions = new List<AudioSessionInfo>(), Error = reply.Error }
                : ParseSessions(reply.Message, "");
        }

        // Speakers, microphone and the app list (plus both device lists when asked) in one request.
        public static async Task<AudioSnapshot> GetSnapshotAsync(bool includeDevices)
        {
            var reply = await SendRawAsync("snapshot", AudioDevice.Speakers, includeDevices);
            if (reply.Error != null)
            {
                var failed = new AudioState { Error = reply.Error };
                var noDevices = new AudioDeviceList { Devices = new List<AudioDeviceInfo>(), Error = reply.Error };
                return new AudioSnapshot
                {
                    Speakers = failed,
                    Microphone = failed,
                    Sessions = new AudioSessionList { Sessions = new List<AudioSessionInfo>(), Error = reply.Error },
                    Output = includeDevices ? noDevices : (AudioDeviceList?)null,
                    Input = includeDevices ? noDevices : (AudioDeviceList?)null,
                };
            }

            var msg = reply.Message;
            return new AudioSnapshot
            {
                Speakers = ParseState(msg, "spk."),
                Microphone = ParseState(msg, "mic."),
                Sessions = ParseSessions(msg, "apps."),
                Output = includeDevices ? ParseDevices(msg, "out.") : (AudioDeviceList?)null,
                Input = includeDevices ? ParseDevices(msg, "in.") : (AudioDeviceList?)null,
            };
        }

        // A snapshot part reports its own ok/error; null means the part is ok.
        private static string PartError(ValueSet msg, string prefix)
        {
            if (msg.TryGetValue(prefix + "ok", out object ok) && (bool)ok) return null;
            return msg.TryGetValue(prefix + "error", out object err) ? err as string ?? "Audio error" : "Audio error";
        }

        private static AudioState ParseState(ValueSet msg, string prefix)
        {
            string error = PartError(msg, prefix);
            if (error != null) return new AudioState { Error = error };
            return new AudioState { Ok = true, Volume = (float)msg[prefix + "volume"], Muted = (bool)msg[prefix + "muted"] };
        }

        private static AudioSessionList ParseSessions(ValueSet msg, string prefix)
        {
            var list = new AudioSessionList { Sessions = new List<AudioSessionInfo>() };
            if (prefix.Length > 0 && (list.Error = PartError(msg, prefix)) != null) return list;

            var keys = (string[])msg[prefix + "keys"];
            var names = (string[])msg[prefix + "names"];
            var volumes = (float[])msg[prefix + "volumes"];
            var muted = (bool[])msg[prefix + "muted"];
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
            return reply.Error != null
                ? new AudioDeviceList { Devices = new List<AudioDeviceInfo>(), Error = reply.Error }
                : ParseDevices(reply.Message, "");
        }

        private static AudioDeviceList ParseDevices(ValueSet msg, string prefix)
        {
            var list = new AudioDeviceList { Devices = new List<AudioDeviceInfo>() };
            if (prefix.Length > 0 && (list.Error = PartError(msg, prefix)) != null) return list;

            var ids = (string[])msg[prefix + "ids"];
            var names = (string[])msg[prefix + "names"];
            for (int i = 0; i < ids.Length; i++)
            {
                list.Devices.Add(new AudioDeviceInfo { Id = ids[i], Name = names[i] });
            }
            list.DefaultId = (string)msg[prefix + "defaultId"];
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
