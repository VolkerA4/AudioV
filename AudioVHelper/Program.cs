using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.AppService;
using Windows.Foundation.Collections;
using XboxGameBarProject;

namespace AudioVHelper
{
    // Full-trust companion process: the UWP widget can't create Core Audio COM objects itself,
    // so it sends get/set requests here over an AppService and this process does the real work.
    internal static class Program
    {
        private const string ServiceName = "AudioVService";
        private const int ConnectAttempts = 5;
        private const int ChangeDelayMs = 30; // one change often fires several notifications: send one ping
        private static readonly ManualResetEvent Done = new ManualResetEvent(false);
        private static AppServiceConnection live; // keeps the open connection referenced for the helper's lifetime
        private static readonly object PingLock = new object();
        private static Timer pingTimer;
        private static bool pingDevices;

        [MTAThread]
        private static void Main()
        {
            StopOtherInstances();
            Task.Run(ConnectAsync);
            Done.WaitOne();
        }

        // There should only ever be one helper. A relaunch means the widget decided the old one was dead or
        // hung, so make sure it really is gone before this one takes over.
        private static void StopOtherInstances()
        {
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("AudioVHelper"))
            {
                try
                {
                    if (p.Id != self)
                    {
                        p.Kill();
                        p.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Already exited, or not ours to stop.
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        private static async Task ConnectAsync()
        {
            try
            {
                for (int attempt = 1; attempt <= ConnectAttempts; attempt++)
                {
                    var connection = new AppServiceConnection
                    {
                        AppServiceName = ServiceName,
                        PackageFamilyName = Package.Current.Id.FamilyName
                    };
                    connection.RequestReceived += OnRequestReceived;
                    // Widget went away (or closed the connection): nothing left to serve.
                    connection.ServiceClosed += (s, e) => Done.Set();

                    var status = await connection.OpenAsync();
                    if (status == AppServiceConnectionStatus.Success)
                    {
                        live = connection;
                        StartWatching();
                        return;
                    }

                    // The widget may still be starting up: wait a moment and try again.
                    connection.Dispose();
                    await Task.Delay(500);
                }
            }
            catch
            {
                // Fall through and exit; the widget will start a new helper when it next needs one.
            }
            Done.Set();
        }

        // ---- Pushing changes to the widget ----
        // Audio changes made anywhere in Windows send the widget a "changed" ping, so it refreshes at once
        // instead of waiting for its next poll. Pings are coalesced: a burst of notifications sends one.

        private static void StartWatching()
        {
            pingTimer = new Timer(_ => SendPing());
            AudioWatcher.Changed += devices =>
            {
                lock (PingLock)
                {
                    pingDevices |= devices;
                    pingTimer.Change(ChangeDelayMs, Timeout.Infinite);
                }
            };
            try
            {
                AudioWatcher.Start();
            }
            catch
            {
                // Without notifications the widget still polls, just less promptly.
            }
        }

        private static async void SendPing()
        {
            bool devices;
            lock (PingLock)
            {
                devices = pingDevices;
                pingDevices = false;
            }
            try
            {
                await live.SendMessageAsync(new ValueSet { ["op"] = "changed", ["devices"] = devices });
            }
            catch
            {
                // The widget is going away; its next request (if any) starts a fresh helper.
            }
        }

        private static async void OnRequestReceived(AppServiceConnection sender, AppServiceRequestReceivedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                ValueSet response;
                try
                {
                    response = Handle(args.Request.Message);
                }
                catch (Exception ex)
                {
                    // A bad request must never take the whole helper down.
                    response = new ValueSet { ["ok"] = false, ["error"] = ex.GetType().Name + ": " + ex.Message };
                }
                await args.Request.SendResponseAsync(response);
            }
            catch
            {
                // The widget closed the connection mid-request; nothing to reply to.
            }
            finally
            {
                deferral.Complete();
            }
        }

        private static ValueSet HandleSessions(string op, ValueSet request, ValueSet response)
        {
            string error = null;
            string key = request.ContainsKey("key") ? request["key"] as string : null;
            bool ok = true;

            switch (op)
            {
                case "setSession":
                    ok = AudioSessions.TrySetVolume(key, Convert.ToSingle(request["value"]), out error);
                    break;
                case "muteSession":
                    ok = AudioSessions.TrySetMute(key, Convert.ToBoolean(request["value"]), out error);
                    break;
                case "getIcon":
                    var png = AudioSessions.GetIcon(key);
                    if (png != null) response["icon"] = png;
                    break;
                case "listSessions":
                    ok = WriteSessions(response, "", out error);
                    break;
            }

            response["ok"] = ok;
            if (!ok) response["error"] = error ?? "Audio session error";
            return response;
        }

        private static ValueSet HandleDevices(string op, bool isMic, ValueSet request, ValueSet response)
        {
            string error = null;
            if (op == "setDefault" && !AudioDevices.TrySetDefault(request["value"] as string, out error))
            {
                response["ok"] = false;
                response["error"] = error;
                return response;
            }

            // Both ops answer with the current device list so the widget can redraw straight away.
            bool ok = WriteDevices(response, "", isMic, out error);
            response["ok"] = ok;
            if (!ok) response["error"] = error;
            return response;
        }

        // ---- Snapshot: everything one poll needs, in a single round trip ----
        // Fields are prefixed per part ("spk.", "mic.", "apps.", "out.", "in.") and each part carries its
        // own ok/error, so one failing part doesn't hide the others.

        private static ValueSet HandleSnapshot(ValueSet request, ValueSet response)
        {
            WriteEndpoint(response, "spk.", AudioEndpoint.Speakers);
            WriteEndpoint(response, "mic.", AudioEndpoint.Microphone);
            WritePart(response, "apps.", WriteSessions(response, "apps.", out string error), error);

            bool devices = request.ContainsKey("value") && Convert.ToBoolean(request["value"]);
            if (devices)
            {
                WritePart(response, "out.", WriteDevices(response, "out.", false, out error), error);
                WritePart(response, "in.", WriteDevices(response, "in.", true, out error), error);
            }
            response["ok"] = true;
            return response;
        }

        private static void WritePart(ValueSet response, string prefix, bool ok, string error)
        {
            response[prefix + "ok"] = ok;
            if (!ok) response[prefix + "error"] = error ?? "Audio error";
        }

        private static void WriteEndpoint(ValueSet response, string prefix, AudioEndpoint endpoint)
        {
            bool ok = endpoint.TryGet(out float volume, out bool muted, out string error);
            WritePart(response, prefix, ok, error);
            if (ok)
            {
                response[prefix + "volume"] = volume;
                response[prefix + "muted"] = muted;
            }
        }

        private static bool WriteSessions(ValueSet response, string prefix, out string error)
        {
            if (!AudioSessions.TryList(out var groups, out error)) return false;

            var keys = new string[groups.Count];
            var names = new string[groups.Count];
            var volumes = new float[groups.Count];
            var muted = new bool[groups.Count];
            for (int i = 0; i < groups.Count; i++)
            {
                keys[i] = groups[i].Key;
                names[i] = groups[i].Name;
                volumes[i] = groups[i].Volume;
                muted[i] = groups[i].Muted;
            }
            response[prefix + "keys"] = keys;
            response[prefix + "names"] = names;
            response[prefix + "volumes"] = volumes;
            response[prefix + "muted"] = muted;
            return true;
        }

        private static bool WriteDevices(ValueSet response, string prefix, bool isMic, out string error)
        {
            if (!AudioDevices.TryList(isMic, out var devices, out string defaultId, out error)) return false;

            var ids = new string[devices.Count];
            var names = new string[devices.Count];
            for (int i = 0; i < devices.Count; i++)
            {
                ids[i] = devices[i].Id;
                names[i] = devices[i].Name;
            }
            response[prefix + "ids"] = ids;
            response[prefix + "names"] = names;
            response[prefix + "defaultId"] = defaultId ?? string.Empty;
            return true;
        }

        private static ValueSet Handle(ValueSet request)
        {
            var response = new ValueSet();
            bool isMic = (request["dev"] as string) == "mic";
            var endpoint = isMic ? AudioEndpoint.Microphone : AudioEndpoint.Speakers;
            string op = request["op"] as string;

            if (op == "snapshot")
            {
                return HandleSnapshot(request, response);
            }
            if (op == "listDevices" || op == "setDefault")
            {
                return HandleDevices(op, isMic, request, response);
            }
            if (op == "listSessions" || op == "setSession" || op == "muteSession" || op == "getIcon")
            {
                return HandleSessions(op, request, response);
            }

            switch (op)
            {
                case "setVolume":
                    endpoint.TrySetVolume(Convert.ToSingle(request["value"]));
                    break;
                case "setMute":
                    endpoint.TrySetMute(Convert.ToBoolean(request["value"]));
                    break;
            }

            // Every request answers with the resulting state so the widget stays in sync.
            if (endpoint.TryGet(out float volume, out bool muted, out string error))
            {
                response["ok"] = true;
                response["volume"] = volume;
                response["muted"] = muted;
            }
            else
            {
                response["ok"] = false;
                response["error"] = error ?? "Unknown audio error";
            }
            return response;
        }
    }
}
