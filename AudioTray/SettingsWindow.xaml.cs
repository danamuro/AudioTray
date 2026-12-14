using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;

namespace AudioTray;

public partial class SettingsWindow : Window
{
    private static readonly SolidColorBrush ActiveBorder = new(MediaColor.FromRgb(56, 189, 248)); // Sky blue
    private static readonly SolidColorBrush ActiveBg = new(MediaColor.FromArgb(90, 56, 189, 248));
    private static readonly SolidColorBrush InactiveBorder = new(MediaColor.FromArgb(53, 255, 255, 255));
    private static readonly SolidColorBrush InactiveBg = new(MediaColor.FromArgb(37, 255, 255, 255));

    private bool _isLoaded = false;

    public SettingsWindow()
    {
        InitializeComponent();
        Icon = IconHelper.CreateAppIconImage(64);
        HighlightCurrentSelection();
        UpdateWidgetToggleUI();
        UpdateHoverToggleUI();
        UpdateVolumeFlyoutToggleUI();
        InitVolumeDurationSlider();
        InitWidgetLeftOffsetSlider();
        InitBackdropSliders();
        InitSpotifyUI();
        _isLoaded = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        SpotifyService.Instance.ConnectionChanged -= OnSpotifyConnectionChanged;
        base.OnClosed(e);
    }

    private void UpdateWidgetToggleUI()
    {
        bool enabled = AppSettings.Current.EnableTaskbarWidget;
        if (enabled)
        {
            BtnToggleWidget.BorderBrush = ActiveBorder;
            BtnToggleWidget.Background = ActiveBg;
            TxtToggleIcon.Text = "\uE73E"; // Checkmark
            TxtToggleStatus.Text = "Activado";
            TxtToggleStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 255, 255));
            PanelWidgetSizes.Opacity = 1.0;
            PanelWidgetSizes.IsEnabled = true;
        }
        else
        {
            BtnToggleWidget.BorderBrush = InactiveBorder;
            BtnToggleWidget.Background = InactiveBg;
            TxtToggleIcon.Text = "\uE711"; // Cross
            TxtToggleStatus.Text = "Desactivado";
            TxtToggleStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(148, 163, 184));
            PanelWidgetSizes.Opacity = 0.45;
            PanelWidgetSizes.IsEnabled = false;
        }
    }

    private void BtnToggleWidget_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.EnableTaskbarWidget = !AppSettings.Current.EnableTaskbarWidget;
        AppSettings.Current.Save();
        UpdateWidgetToggleUI();
    }

    private void InitWidgetLeftOffsetSlider()
    {
        int currentOffset = Math.Clamp(AppSettings.Current.WidgetLeftOffset, 0, 300);
        SliderWidgetLeftOffset.Value = currentOffset;
        TxtWidgetLeftOffset.Text = $"{currentOffset} px";
    }

    private void SliderWidgetLeftOffset_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoaded) return;
        int val = (int)Math.Clamp(Math.Round(e.NewValue), 0, 300);
        TxtWidgetLeftOffset.Text = $"{val} px";
        AppSettings.Current.WidgetLeftOffset = val;
        AppSettings.Current.Save();
    }

    private void SliderWidgetLeftOffset_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 2 : -2;
        SliderWidgetLeftOffset.Value = Math.Clamp(SliderWidgetLeftOffset.Value + delta, 0, 300);
        e.Handled = true;
    }

    private void UpdateHoverToggleUI()
    {
        bool enabled = AppSettings.Current.OpenFlyoutOnHover;
        if (enabled)
        {
            BtnToggleHoverFlyout.BorderBrush = ActiveBorder;
            BtnToggleHoverFlyout.Background = ActiveBg;
            TxtToggleHoverIcon.Text = "\uE73E"; // Checkmark
            TxtToggleHoverStatus.Text = "Activado";
            TxtToggleHoverStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 255, 255));
        }
        else
        {
            BtnToggleHoverFlyout.BorderBrush = InactiveBorder;
            BtnToggleHoverFlyout.Background = InactiveBg;
            TxtToggleHoverIcon.Text = "\uE711"; // Cross
            TxtToggleHoverStatus.Text = "Desactivado";
            TxtToggleHoverStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(148, 163, 184));
        }
    }

    private void BtnToggleHoverFlyout_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.OpenFlyoutOnHover = !AppSettings.Current.OpenFlyoutOnHover;
        AppSettings.Current.Save();
        UpdateHoverToggleUI();
    }

    private void UpdateVolumeFlyoutToggleUI()
    {
        bool enabled = AppSettings.Current.ShowFlyoutOnVolumeChange;
        if (enabled)
        {
            BtnToggleVolumeFlyout.BorderBrush = ActiveBorder;
            BtnToggleVolumeFlyout.Background = ActiveBg;
            TxtToggleVolumeIcon.Text = "\uE73E"; // Checkmark
            TxtToggleVolumeStatus.Text = "Activado";
            TxtToggleVolumeStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(255, 255, 255));
            PanelVolumeDuration.Opacity = 1.0;
            PanelVolumeDuration.IsEnabled = true;
        }
        else
        {
            BtnToggleVolumeFlyout.BorderBrush = InactiveBorder;
            BtnToggleVolumeFlyout.Background = InactiveBg;
            TxtToggleVolumeIcon.Text = "\uE711"; // Cross
            TxtToggleVolumeStatus.Text = "Desactivado";
            TxtToggleVolumeStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(148, 163, 184));
            PanelVolumeDuration.Opacity = 0.45;
            PanelVolumeDuration.IsEnabled = false;
        }
    }

    private void BtnToggleVolumeFlyout_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.ShowFlyoutOnVolumeChange = !AppSettings.Current.ShowFlyoutOnVolumeChange;
        AppSettings.Current.Save();
        UpdateVolumeFlyoutToggleUI();
    }

    private void InitVolumeDurationSlider()
    {
        double currentSec = Math.Clamp(AppSettings.Current.VolumeFlyoutDurationMs / 1000.0, 1.0, 6.0);
        SliderVolumeDuration.Value = currentSec;
        TxtVolumeDuration.Text = $"{currentSec:0.0} s";
    }

    private void SliderVolumeDuration_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoaded) return;
        double sec = Math.Round(e.NewValue, 1);
        TxtVolumeDuration.Text = $"{sec:0.0} s";
        AppSettings.Current.VolumeFlyoutDurationMs = (int)(sec * 1000);
        AppSettings.Current.Save();
    }

    private void SliderVolumeDuration_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 0.5 : -0.5;
        SliderVolumeDuration.Value = Math.Clamp(SliderVolumeDuration.Value + delta, 1.0, 6.0);
        e.Handled = true;
    }

    private void InitBackdropSliders()
    {
        // 1. Slider de opacidad / intensidad de la portada
        double currentOpacity = Math.Clamp(AppSettings.Current.BackdropOpacity, 0.15, 1.0);
        SliderBackdropOpacity.Value = currentOpacity;
        TxtBackdropOpacity.Text = (currentOpacity * 100).ToString("0") + "%";

        // 2. Slider de radio de desenfoque (blur)
        int currentBlur = Math.Clamp(AppSettings.Current.BackdropBlur, 2, 50);
        SliderBackdropBlur.Value = currentBlur;
        TxtBackdropBlur.Text = $"{currentBlur} px";
    }

    private void SliderBackdropOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoaded) return;
        double val = Math.Clamp(e.NewValue, 0.15, 1.0);
        TxtBackdropOpacity.Text = (val * 100).ToString("0") + "%";
        AppSettings.Current.BackdropOpacity = Math.Round(val, 2);
        AppSettings.Current.Save();
    }

    private void SliderBackdropOpacity_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 0.05 : -0.05;
        SliderBackdropOpacity.Value = Math.Clamp(SliderBackdropOpacity.Value + delta, 0.15, 1.0);
        e.Handled = true;
    }

    private void SliderBackdropBlur_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoaded) return;
        int val = (int)Math.Clamp(Math.Round(e.NewValue), 2, 50);
        TxtBackdropBlur.Text = $"{val} px";
        AppSettings.Current.BackdropBlur = val;
        AppSettings.Current.Save();
    }

    private void SliderBackdropBlur_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 2 : -2;
        SliderBackdropBlur.Value = Math.Clamp(SliderBackdropBlur.Value + delta, 2, 50);
        e.Handled = true;
    }

    private void HighlightCurrentSelection()
    {
        int current = AppSettings.Current.WidgetWidth;
        ResetBtn(BtnMini);
        ResetBtn(BtnCompact);
        ResetBtn(BtnNormal);
        ResetBtn(BtnWide);

        if (current <= 140) SetActive(BtnMini);
        else if (current <= 190) SetActive(BtnCompact);
        else if (current <= 240) SetActive(BtnNormal);
        else SetActive(BtnWide);
    }

    private static void ResetBtn(WpfButton btn)
    {
        btn.BorderBrush = InactiveBorder;
        btn.Background = InactiveBg;
    }

    private static void SetActive(WpfButton btn)
    {
        btn.BorderBrush = ActiveBorder;
        btn.Background = ActiveBg;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DragMove();
    }

    private void BtnSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int width))
        {
            AppSettings.Current.WidgetWidth = width;
            AppSettings.Current.Save();
            HighlightCurrentSelection();
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void BtnExitApp_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Application.Current.Shutdown();
    }

    private void InitSpotifyUI()
    {
        TxtSpotifyClientId.Text = AppSettings.Current.SpotifyClientId;
        TxtSpotifyClientSecret.Password = AppSettings.Current.SpotifyClientSecret;

        UpdateSpotifyConnectionUI(SpotifyService.Instance.IsConnected);
        SpotifyService.Instance.ConnectionChanged += OnSpotifyConnectionChanged;
    }

    private void OnSpotifyConnectionChanged(bool isConnected)
    {
        Dispatcher.Invoke(() => UpdateSpotifyConnectionUI(isConnected));
    }

    private void UpdateSpotifyConnectionUI(bool isConnected)
    {
        if (isConnected)
        {
            DotSpotifyStatus.Fill = new SolidColorBrush(MediaColor.FromRgb(29, 185, 84)); // #1DB954
            TxtSpotifyStatus.Text = "Conectado";
            TxtSpotifyStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(29, 185, 84));
            PanelSpotifyDisconnected.Visibility = Visibility.Collapsed;
            PanelSpotifyConnected.Visibility = Visibility.Visible;
        }
        else
        {
            DotSpotifyStatus.Fill = new SolidColorBrush(MediaColor.FromRgb(100, 116, 139)); // #64748B
            TxtSpotifyStatus.Text = "No conectado";
            TxtSpotifyStatus.Foreground = new SolidColorBrush(MediaColor.FromRgb(148, 163, 184));
            PanelSpotifyDisconnected.Visibility = Visibility.Visible;
            PanelSpotifyConnected.Visibility = Visibility.Collapsed;
        }
    }

    private async void BtnConnectSpotify_Click(object sender, RoutedEventArgs e)
    {
        string clientId = TxtSpotifyClientId.Text.Trim();
        string clientSecret = TxtSpotifyClientSecret.Password.Trim();

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            TxtSpotifyFeedback.Text = "⚠️ Debes ingresar el Client ID y el Client Secret antes de conectar.";
            TxtSpotifyFeedback.Foreground = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68)); // Red
            TxtSpotifyFeedback.Visibility = Visibility.Visible;
            return;
        }

        BtnConnectSpotify.IsEnabled = false;
        TxtSpotifyFeedback.Text = "⏳ Abriendo navegador... Inicia sesión y autoriza a AudioTray.";
        TxtSpotifyFeedback.Foreground = new SolidColorBrush(MediaColor.FromRgb(56, 189, 248)); // Sky blue
        TxtSpotifyFeedback.Visibility = Visibility.Visible;

        try
        {
            var (success, message) = await SpotifyService.Instance.AuthorizeAsync(clientId, clientSecret);
            if (success)
            {
                TxtSpotifyFeedback.Text = "✅ ¡Conectado con éxito a Spotify!";
                TxtSpotifyFeedback.Foreground = new SolidColorBrush(MediaColor.FromRgb(34, 197, 94)); // Green
            }
            else
            {
                TxtSpotifyFeedback.Text = $"❌ {message}";
                TxtSpotifyFeedback.Foreground = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68)); // Red
            }
        }
        catch (Exception ex)
        {
            TxtSpotifyFeedback.Text = $"❌ Error: {ex.Message}";
            TxtSpotifyFeedback.Foreground = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
        }
        finally
        {
            BtnConnectSpotify.IsEnabled = true;
            UpdateSpotifyConnectionUI(SpotifyService.Instance.IsConnected);
        }
    }

    private void BtnDisconnectSpotify_Click(object sender, RoutedEventArgs e)
    {
        SpotifyService.Instance.Disconnect();
        TxtSpotifyFeedback.Text = "Cuenta de Spotify desvinculada.";
        TxtSpotifyFeedback.Foreground = new SolidColorBrush(MediaColor.FromRgb(148, 163, 184));
        TxtSpotifyFeedback.Visibility = Visibility.Visible;
        UpdateSpotifyConnectionUI(false);
    }
}
