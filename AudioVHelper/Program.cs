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
        private static readonly ManualResetEvent Done = new ManualResetEvent(false);
        private static AppServiceConnection live; // keeps the open connection referenced for the helper's lifetime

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
                    ok = AudioSessions.TryList(out var groups, out error);
                    if (ok)
                    {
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
                        response["keys"] = keys;
                        response["names"] = names;
                        response["volumes"] = volumes;
                        response["muted"] = muted;
                    }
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
            if (AudioDevices.TryList(isMic, out var devices, out string defaultId, out error))
            {
                var ids = new string[devices.Count];
                var names = new string[devices.Count];
                for (int i = 0; i < devices.Count; i++)
                {
                    ids[i] = devices[i].Id;
                    names[i] = devices[i].Name;
                }
                response["ok"] = true;
                response["ids"] = ids;
                response["names"] = names;
                response["defaultId"] = defaultId ?? string.Empty;
            }
            else
            {
                response["ok"] = false;
                response["error"] = error;
            }
            return response;
        }

        private static ValueSet Handle(ValueSet request)
        {
            var response = new ValueSet();
            bool isMic = (request["dev"] as string) == "mic";
            var endpoint = isMic ? AudioEndpoint.Microphone : AudioEndpoint.Speakers;
            string op = request["op"] as string;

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
            if (endpoint.TryGet(out float volume, out bool muted))
            {
                response["ok"] = true;
                response["volume"] = volume;
                response["muted"] = muted;
            }
            else
            {
                response["ok"] = false;
                response["error"] = endpoint.LastError ?? "Unknown audio error";
            }
            return response;
        }
    }
}
