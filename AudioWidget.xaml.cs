using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Gaming.XboxGameBar;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace XboxGameBarProject
{
    public sealed partial class AudioWidget : Page
    {
        private const string SpeakerGlyph = "";
        private const string SpeakerMutedGlyph = "";

        private readonly DispatcherTimer pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
        private readonly HashSet<Slider> dragging = new HashSet<Slider>();
        private readonly HashSet<Slider> hovered = new HashSet<Slider>();
        private readonly Dictionary<AudioDevice, float> pendingVolume = new Dictionary<AudioDevice, float>();
        private readonly HashSet<AudioDevice> sendingVolume = new HashSet<AudioDevice>();
        // The helper pushes a ping whenever audio changes anywhere in Windows, so polling is only a safety
        // net (for example if a notification is ever missed).
        private const int PollIntervalMs = 5000;
        private const int DevicePollEvery = 1;  // at this interval the device lists are cheap to include every time
        private const int MaxIconAttempts = 3;  // an app whose icon can't be read falls back to the speaker tile
        // Apps moved up / down, in the order they were moved. Everything else (including new apps) sits in between.
        private const string TopSetting = "MixerMovedUp";
        private const string BottomSetting = "MixerMovedDown";

        private readonly Dictionary<string, MixerRow> mixerRows = new Dictionary<string, MixerRow>();
        private readonly List<string> topKeys;    // in the order moved up: first item is the very top
        private readonly List<string> bottomKeys; // last item (first moved down) is the very bottom
        private readonly HashSet<string> iconLoading = new HashSet<string>();
        private readonly Dictionary<string, int> iconAttempts = new Dictionary<string, int>();
        private readonly Dictionary<string, float> pendingSessionVolume = new Dictionary<string, float>();
        private readonly HashSet<string> sendingSession = new HashSet<string>();
        private bool refreshingMixer;

        private bool updatingUi;
        private bool updatingCombos;
        private bool polling;
        private bool snapshotting;
        private bool pollQueued;
        private bool pollQueuedDevices;
        private int pollCount;

        public AudioWidget()
        {
            InitializeComponent();
            foreach (var slider in new[] { SpeakerSlider, MicSlider })
            {
                var sl = slider;
                sl.AddHandler(PointerPressedEvent, new Windows.UI.Xaml.Input.PointerEventHandler((s, e) => { dragging.Add(sl); UpdateThumb(sl); }), true);
                sl.AddHandler(PointerReleasedEvent, new Windows.UI.Xaml.Input.PointerEventHandler((s, e) => { dragging.Remove(sl); UpdateThumb(sl); }), true);
                sl.AddHandler(PointerCaptureLostEvent, new Windows.UI.Xaml.Input.PointerEventHandler((s, e) => { dragging.Remove(sl); UpdateThumb(sl); }), true);
            }
            topKeys = LoadKeys(TopSetting) ?? new List<string>();
            bottomKeys = LoadKeys(BottomSetting) ?? new List<string>();
            pollTimer.Tick += async (s, e) =>
            {
                pollCount++;
                await PollAsync(includeDevices: pollCount % DevicePollEvery == 0);
            };
            Loaded += (s, e) =>
            {
                pageLoaded = true;
                Window.Current.VisibilityChanged += Window_VisibilityChanged;
                AudioBridge.Changed += Bridge_Changed;
                UpdatePolling();
            };
            Unloaded += (s, e) =>
            {
                pageLoaded = false;
                Window.Current.VisibilityChanged -= Window_VisibilityChanged;
                AudioBridge.Changed -= Bridge_Changed;
                UpdatePolling();
            };
            // Safety net: if the pointer reaches the widget it is plainly visible, so make sure it is updating.
            PointerEntered += (s, e) => { if (pageLoaded && !pollTimer.IsEnabled) UpdatePolling(force: true); };
            // Any click on a widget whose helper has failed forces a fresh helper (handledEventsToo: buttons and
            // sliders mark their own pointer events handled, and we still want to see them).
            AddHandler(PointerPressedEvent, new Windows.UI.Xaml.Input.PointerEventHandler(async (s, e) =>
            {
                if (AudioBridge.IsFaulted) await RecoverHelperAsync();
            }), true);
        }

        // ---- Polling only while the widget can be seen ----
        // Game Bar keeps this app running after you close it, so a timer that never stops would keep the app
        // and the helper working for nothing. The widget is "shown" while Game Bar is open, or while it is
        // pinned on screen with Game Bar closed; otherwise polling pauses and resumes the moment it is shown.

        private XboxGameBarWidget widget; // null when launched outside Game Bar
        private bool pageLoaded;

        private bool IsShown => pageLoaded && (widget != null ? widget.Visible : Window.Current.Visible);

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            widget = e.Parameter as XboxGameBarWidget;
            if (widget != null) widget.VisibleChanged += Widget_VisibleChanged;
            UpdatePolling();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            if (widget != null) widget.VisibleChanged -= Widget_VisibleChanged;
            base.OnNavigatedFrom(e);
        }

        private async void Widget_VisibleChanged(XboxGameBarWidget sender, object args)
        {
            // Raised off the UI thread.
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => UpdatePolling());
        }

        private void Window_VisibilityChanged(object sender, Windows.UI.Core.VisibilityChangedEventArgs e) => UpdatePolling();

        private async void UpdatePolling(bool force = false)
        {
            if (!force && !IsShown)
            {
                pollTimer.Stop();
                return;
            }
            if (pollTimer.IsEnabled) return;

            pollCount = 0;
            pollTimer.Start();
            if (AudioBridge.IsFaulted)
            {
                await RecoverHelperAsync(); // left in a failed state while hidden: start fresh
                return;
            }
            await PollAsync(includeDevices: true);
        }

        // Something changed outside the widget (volume keys, the Windows mixer, a device plugged in...).
        private async void Bridge_Changed(bool devices)
        {
            // Raised off the UI thread.
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
            {
                if (!pollTimer.IsEnabled) return; // hidden: it refreshes fully when shown again
                await PollAsync(devices);
            });
        }

        // One poll: volumes, the app list and (when asked) the device lists, in a single helper request.
        // A poll asked for while one is running is queued and runs right after, so no change is missed.
        private async Task PollAsync(bool includeDevices)
        {
            if (snapshotting)
            {
                pollQueued = true;
                pollQueuedDevices |= includeDevices;
                return;
            }
            snapshotting = true;
            try
            {
                do
                {
                    pollQueued = false;
                    pollQueuedDevices = false;
                    var snapshot = await AudioBridge.GetSnapshotAsync(includeDevices);
                    ApplyAudio(snapshot.Speakers, snapshot.Microphone);
                    ApplyMixer(snapshot.Sessions);
                    if (snapshot.Input.HasValue) ApplyDevices(snapshot.Input.Value, InputCombo);
                    if (snapshot.Output.HasValue) ApplyDevices(snapshot.Output.Value, OutputCombo);
                    includeDevices = pollQueuedDevices;
                }
                while (pollQueued);
            }
            finally
            {
                snapshotting = false;
            }
        }

        // ---- Recovering from a failed audio helper ----
        // The bridge already restarts the helper and retries when a request fails. If it still can't get an
        // answer it marks itself faulted; the next click on the widget then forces a clean restart.

        private bool recovering;

        private async Task RecoverHelperAsync()
        {
            if (recovering) return;
            recovering = true;
            try
            {
                StatusText.Text = "Reconnecting audio helper...";
                StatusText.Visibility = Visibility.Visible;
                await AudioBridge.RecoverAsync();
                await PollAsync(includeDevices: true);
            }
            finally
            {
                recovering = false;
            }
        }

        // Pull the real system state so changes made elsewhere (keyboard, mixer) show up here.
        private async Task RefreshAsync()
        {
            if (polling) return;
            polling = true;
            try
            {
                var speakers = await AudioBridge.GetAsync(AudioDevice.Speakers);
                var mic = await AudioBridge.GetAsync(AudioDevice.Microphone);
                ApplyAudio(speakers, mic);
            }
            finally
            {
                polling = false;
            }
        }

        private void ApplyAudio(AudioState speakers, AudioState mic)
        {
            ApplyState(speakers, SpeakerSlider, SpeakerValue, SpeakerIcon, null, SpeakerButton);
            ApplyState(mic, MicSlider, MicValue, MicIcon, MicSlash, MicButton);

            string error = speakers.Error ?? mic.Error;
            StatusText.Text = error ?? string.Empty;
            StatusText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ApplyState(AudioState state, Slider slider, TextBlock value, FontIcon icon, UIElement slash, Button button)
        {
            if (!state.Ok)
            {
                slider.IsEnabled = false;
                button.IsEnabled = false;
                return;
            }

            int percent = (int)Math.Round(state.Volume * 100);

            // Don't fight the user while they drag the slider.
            if (!dragging.Contains(slider))
            {
                updatingUi = true;
                slider.Value = percent;
                updatingUi = false;
                value.Text = percent.ToString();
            }

            button.IsEnabled = true;
            slider.IsEnabled = !state.Muted;
            // A muted slider ignores input itself; its host catches clicks instead (see SliderHost_PointerPressed).
            slider.IsHitTestVisible = !state.Muted;
            value.Opacity = state.Muted ? 0.4 : 1.0;

            if (slash == null)
            {
                icon.Glyph = state.Muted ? SpeakerMutedGlyph : SpeakerGlyph;
            }
            else
            {
                slash.Visibility = state.Muted ? Visibility.Visible : Visibility.Collapsed;
            }
            icon.Opacity = state.Muted ? 0.6 : 1.0;
            if (slash != null) slash.Opacity = icon.Opacity; // keep the slash matching the icon
        }

        // ---- Volume mixer ----

        private async Task RefreshMixerAsync()
        {
            if (refreshingMixer) return;
            refreshingMixer = true;
            try
            {
                ApplyMixer(await AudioBridge.GetSessionsAsync());
            }
            finally
            {
                refreshingMixer = false;
            }
        }

        private void ApplyMixer(AudioSessionList list)
        {
            if (!list.Ok) return;

            var ordered = OrderSessions(list.Sessions);

            var present = new HashSet<string>(ordered.Select(s => s.Key));
            foreach (var gone in mixerRows.Keys.Where(k => !present.Contains(k)).ToList())
            {
                MixerPanel.Children.Remove(mixerRows[gone]);
                mixerRows.Remove(gone);
                iconAttempts.Remove(gone); // a returning app gets a new row, which needs its icon fetched again
            }

            foreach (var session in ordered)
            {
                if (!mixerRows.TryGetValue(session.Key, out var row))
                {
                    row = new MixerRow(session.Key);
                    row.VolumeChanged += (r, v) => QueueSessionVolume(r.Key, v);
                    row.MuteClicked += async r => { await AudioBridge.SetSessionMuteAsync(r.Key, !r.Muted); await RefreshMixerAsync(); };
                    row.UnmuteAtRequested += async (r, v) =>
                    {
                        await AudioBridge.SetSessionMuteAsync(r.Key, false);
                        await AudioBridge.SetSessionVolumeAsync(r.Key, v);
                        await RefreshMixerAsync();
                    };
                    row.MoveUpClicked += async r => { MoveUp(r.Key); await RefreshMixerAsync(); };
                    row.MoveDownClicked += async r => { MoveDown(r.Key); await RefreshMixerAsync(); };
                    mixerRows[session.Key] = row;
                    MixerPanel.Children.Add(row);
                }
                
                row.Update(session, movedUp: topKeys.Contains(session.Key), movedDown: bottomKeys.Contains(session.Key));
            }

            // Reorder only when nobody is mid-drag, so a slider never jumps out from under the pointer.
            if (!mixerRows.Values.Any(r => r.IsDragging))
            {
                for (int i = 0; i < ordered.Count; i++)
                {
                    var row = mixerRows[ordered[i].Key];
                    if (!ReferenceEquals(MixerPanel.Children[i], row))
                    {
                        MixerPanel.Children.Remove(row);
                        MixerPanel.Children.Insert(i, row);
                    }
                }
            }

            foreach (var row in mixerRows.Values.Where(r => !r.HasIcon).ToList())
            {
                if (!MayHaveIcon(row.Key) || iconLoading.Contains(row.Key)) continue;
                iconAttempts.TryGetValue(row.Key, out int attempts);
                if (attempts >= MaxIconAttempts) continue;
                iconAttempts[row.Key] = attempts + 1;
                _ = LoadIconAsync(row);
            }
        }

        // System Sounds, and apps whose program path the helper can't read ("pid:" keys), never have an icon.
        private static bool MayHaveIcon(string key) => key != "system" && !key.StartsWith("pid:", StringComparison.Ordinal);

        private async Task LoadIconAsync(MixerRow row)
        {
            iconLoading.Add(row.Key);
            try
            {
                // A miss is retried on later polls (the helper may not know the program's path yet), up to MaxIconAttempts.
                var bytes = await AudioBridge.GetSessionIconAsync(row.Key);
                if (bytes == null || bytes.Length == 0) return;

                using (var stream = new InMemoryRandomAccessStream())
                {
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    var image = new BitmapImage();
                    await image.SetSourceAsync(stream);
                    row.SetIcon(image);
                }
            }
            finally
            {
                iconLoading.Remove(row.Key);
            }
        }

        // While dragging, only the newest value matters: send one request at a time, always the latest.
        private async void QueueSessionVolume(string key, float volume)
        {
            pendingSessionVolume[key] = volume;
            if (!sendingSession.Add(key)) return;

            try
            {
                while (pendingSessionVolume.TryGetValue(key, out float next))
                {
                    pendingSessionVolume.Remove(key);
                    await AudioBridge.SetSessionVolumeAsync(key, next);
                }
            }
            finally
            {
                sendingSession.Remove(key);
            }
        }

        // Apps moved up first (in the order they were moved), then everyone else, then apps moved down
        // (first moved lowest). New apps land in the middle group: System Sounds, then A-Z.
        private List<AudioSessionInfo> OrderSessions(List<AudioSessionInfo> sessions)
        {
            var byKey = sessions.ToDictionary(s => s.Key);
            var top = topKeys.Where(byKey.ContainsKey).Select(k => byKey[k]);
            var bottom = bottomKeys.Where(byKey.ContainsKey).Select(k => byKey[k]);
            var middle = sessions
                .Where(s => !topKeys.Contains(s.Key) && !bottomKeys.Contains(s.Key))
                .OrderBy(s => s.Key == "system" ? 0 : 1)
                .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase);
            return top.Concat(middle).Concat(bottom).ToList();
        }

        // First app moved up takes the top spot, the next takes the second spot, and so on.
        // Selecting up on an app that is already moved up puts it back in the default (middle) group.
        private void MoveUp(string key)
        {
            bool wasUp = topKeys.Remove(key);
            bottomKeys.Remove(key);
            if (!wasUp) topKeys.Add(key);
            SaveOrdering();
        }

        // First app moved down takes the lowest spot, the next takes the second lowest, and so on.
        // Selecting down on an app that is already moved down puts it back in the default group.
        private void MoveDown(string key)
        {
            bool wasDown = bottomKeys.Remove(key);
            topKeys.Remove(key);
            if (!wasDown) bottomKeys.Insert(0, key);
            SaveOrdering();
        }

        private void SaveOrdering()
        {
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values[TopSetting] = string.Join("|", topKeys);
                values[BottomSetting] = string.Join("|", bottomKeys);
            }
            catch
            {
                // The new order still applies for this session if settings can't be written.
            }
        }

        // Returns null when the setting has never been saved, so callers can fall back.
        private static List<string> LoadKeys(string setting)
        {
            try
            {
                var saved = ApplicationData.Current.LocalSettings.Values[setting] as string;
                if (saved == null) return null;
                return saved.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            }
            catch
            {
                return null;
            }
        }

        private bool refreshingDevices;

        private async Task RefreshDevicesAsync()
        {
            if (refreshingDevices) return; // a failing helper can take a few seconds; don't stack requests
            refreshingDevices = true;
            try
            {
                ApplyDevices(await AudioBridge.GetDevicesAsync(AudioDevice.Microphone), InputCombo);
                ApplyDevices(await AudioBridge.GetDevicesAsync(AudioDevice.Speakers), OutputCombo);
            }
            finally
            {
                refreshingDevices = false;
            }
        }

        private void ApplyDevices(AudioDeviceList list, ComboBox combo)
        {
            if (!list.Ok)
            {
                combo.IsEnabled = false;
                return;
            }
            // Don't swap the list out from under someone who is choosing; the next poll catches up.
            if (combo.IsDropDownOpen) return;

            var current = combo.ItemsSource as List<AudioDeviceInfo>;
            if (current == null || !SameDevices(current, list.Devices))
            {
                current = list.Devices;
            }

            updatingCombos = true;
            try
            {
                if (!ReferenceEquals(combo.ItemsSource, current)) combo.ItemsSource = current;
                combo.SelectedItem = current.Find(d => d.Id == list.DefaultId);
                combo.IsEnabled = current.Count > 0;
            }
            finally
            {
                updatingCombos = false;
            }
        }

        private static bool SameDevices(List<AudioDeviceInfo> a, List<AudioDeviceInfo> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Id != b[i].Id || a[i].Name != b[i].Name) return false;
            }
            return true;
        }

        private async void InputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            await OnDeviceChosenAsync(AudioDevice.Microphone, InputCombo);

        private async void OutputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            await OnDeviceChosenAsync(AudioDevice.Speakers, OutputCombo);

        private async Task OnDeviceChosenAsync(AudioDevice device, ComboBox combo)
        {
            if (updatingCombos || !(combo.SelectedItem is AudioDeviceInfo chosen)) return;

            var list = await AudioBridge.SetDefaultDeviceAsync(device, chosen.Id);
            if (!list.Ok)
            {
                StatusText.Text = list.Error ?? "Couldn't change device";
                StatusText.Visibility = Visibility.Visible;
                return;
            }
            ApplyDevices(list, combo);
            await RefreshAsync(); // sliders now belong to the new default device
        }

        // The thumb shows on hover, while dragging, or with keyboard focus, and stays hidden otherwise.
        private void UpdateThumb(Slider slider)
        {
            bool show = hovered.Contains(slider) || dragging.Contains(slider) || slider.FocusState == FocusState.Keyboard;
            slider.Tag = show ? 1.0 : 0.0;
        }

        private static Slider SliderOf(object host) => (Slider)((Grid)host).Children[0];

        private void SliderHost_PointerEntered(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var slider = SliderOf(sender);
            hovered.Add(slider);
            UpdateThumb(slider);
        }

        private void SliderHost_PointerExited(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var slider = SliderOf(sender);
            hovered.Remove(slider);
            UpdateThumb(slider);
        }

        // Clicking a muted slider unmutes it and jumps to the clicked position.
        private async void SliderHost_PointerPressed(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var slider = SliderOf(sender);
            if (slider.IsHitTestVisible) return; // not muted: the slider handles its own clicks

            var device = ReferenceEquals(slider, SpeakerSlider) ? AudioDevice.Speakers : AudioDevice.Microphone;
            float volume = SliderMath.VolumeAt(slider, e.GetCurrentPoint(slider).Position.X);
            e.Handled = true;

            await AudioBridge.SetMuteAsync(device, false);
            await AudioBridge.SetVolumeAsync(device, volume);
            await RefreshAsync();
        }

        private void Slider_FocusChanged(object sender, RoutedEventArgs e) => UpdateThumb((Slider)sender);

        private async void SpeakerButton_Click(object sender, RoutedEventArgs e) => await ToggleMuteAsync(AudioDevice.Speakers);
        private async void MicButton_Click(object sender, RoutedEventArgs e) => await ToggleMuteAsync(AudioDevice.Microphone);

        private async Task ToggleMuteAsync(AudioDevice device)
        {
            var current = await AudioBridge.GetAsync(device);
            if (current.Ok)
            {
                await AudioBridge.SetMuteAsync(device, !current.Muted);
            }
            await RefreshAsync();
        }

        private void SpeakerSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (updatingUi) return;
            SpeakerValue.Text = ((int)e.NewValue).ToString();
            QueueVolume(AudioDevice.Speakers, (float)(e.NewValue / 100.0));
        }

        private void MicSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (updatingUi) return;
            MicValue.Text = ((int)e.NewValue).ToString();
            QueueVolume(AudioDevice.Microphone, (float)(e.NewValue / 100.0));
        }

        // While dragging, only the newest value matters: send one request at a time, always the latest.
        private async void QueueVolume(AudioDevice device, float volume)
        {
            pendingVolume[device] = volume;
            if (!sendingVolume.Add(device)) return;

            try
            {
                while (pendingVolume.TryGetValue(device, out float next))
                {
                    pendingVolume.Remove(device);
                    await AudioBridge.SetVolumeAsync(device, next);
                }
            }
            finally
            {
                sendingVolume.Remove(device);
            }
        }
    }
}
