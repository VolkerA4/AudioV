using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Imaging;

namespace XboxGameBarProject
{
    // One app in the volume mixer: icon tile (mute), name, move up/down buttons and a volume slider.
    public sealed partial class MixerRow : UserControl
    {
        private const string SpeakerGlyph = "";
        private const string SpeakerMutedGlyph = "";

        private bool updating;
        private bool hovered;
        private bool dragging;

        internal MixerRow(string key)
        {
            InitializeComponent();
            Key = key;

            VolumeSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => { dragging = true; UpdateThumb(); }), true);
            VolumeSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler((s, e) => { dragging = false; UpdateThumb(); }), true);
            VolumeSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((s, e) => { dragging = false; UpdateThumb(); }), true);
        }

        public string Key { get; }
        public bool Muted { get; private set; }
        public bool IsDragging => dragging;
        public bool HasIcon { get; private set; }

        internal event Action<MixerRow, float> VolumeChanged; // 0..1
        internal event Action<MixerRow> MuteClicked;
        internal event Action<MixerRow, float> UnmuteAtRequested; // click on a muted slider: unmute + set volume (0..1)
        internal event Action<MixerRow> MoveUpClicked;
        internal event Action<MixerRow> MoveDownClicked;

        internal void Update(AudioSessionInfo session, bool movedUp, bool movedDown)
        {
            NameText.Text = session.Name;
            Muted = session.Muted;

            // Don't fight the user while they drag the slider.
            if (!dragging)
            {
                updating = true;
                VolumeSlider.Value = Math.Round(session.Volume * 100);
                updating = false;
            }

            VolumeSlider.IsEnabled = !Muted;
            VolumeSlider.IsHitTestVisible = !Muted; // the host catches clicks while muted (see Host_PointerPressed)
            BadgeIcon.Glyph = Muted ? SpeakerMutedGlyph : SpeakerGlyph;
            AppImage.Opacity = FallbackIcon.Opacity = NameText.Opacity = Muted ? 0.5 : 1.0;
            // An arrow lights up while it is the active choice; selecting it again resets the position.
            SetArrowActive(UpIcon, UpActiveIcon, movedUp);
            SetArrowActive(DownIcon, DownActiveIcon, movedDown);
        }

        private static void SetArrowActive(FontIcon normal, FontIcon active, bool on)
        {
            normal.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            active.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void SetIcon(BitmapImage image)
        {
            if (image == null) return;
            AppImage.Source = image;
            AppImage.Visibility = Visibility.Visible;
            FallbackIcon.Visibility = Visibility.Collapsed;
            HasIcon = true;
        }

        // The thumb shows on hover, while dragging, or with keyboard focus, and stays hidden otherwise.
        private void UpdateThumb()
        {
            bool show = hovered || dragging || VolumeSlider.FocusState == FocusState.Keyboard;
            VolumeSlider.Tag = show ? 1.0 : 0.0;
        }

        private void Host_PointerEntered(object sender, PointerRoutedEventArgs e) { hovered = true; UpdateThumb(); }
        private void Host_PointerExited(object sender, PointerRoutedEventArgs e) { hovered = false; UpdateThumb(); }
        // Clicking a muted row's slider unmutes the app and jumps to the clicked position.
        private void Host_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (VolumeSlider.IsHitTestVisible) return; // not muted: the slider handles its own clicks
            e.Handled = true;
            UnmuteAtRequested?.Invoke(this, SliderMath.VolumeAt(VolumeSlider, e.GetCurrentPoint(VolumeSlider).Position.X));
        }

        private void VolumeSlider_FocusChanged(object sender, RoutedEventArgs e) => UpdateThumb();

        private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (updating) return;
            VolumeChanged?.Invoke(this, (float)(e.NewValue / 100.0));
        }

        private void IconButton_Click(object sender, RoutedEventArgs e) => MuteClicked?.Invoke(this);
        private void UpButton_Click(object sender, RoutedEventArgs e) => MoveUpClicked?.Invoke(this);
        private void DownButton_Click(object sender, RoutedEventArgs e) => MoveDownClicked?.Invoke(this);
    }
}
