using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VictusControlCenter.App.Services;
using VictusControlCenter.Contracts;
using System;
using System.Threading.Tasks;
using Windows.UI;

namespace VictusControlCenter.App.Views;

public sealed partial class GraphicsSwitcherPage : Page
{
    private GpuMuxMode _currentMode = GpuMuxMode.Hybrid;
    private GpuMuxMode? _pendingMuxTarget;
    private bool _needsReboot = true;
    private bool _pendingReboot;
    private bool _bypassIrSensor;

    public GraphicsSwitcherPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        ApplyLocalization();
        await LoadHardwareAndStateAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        base.OnNavigatedFrom(e);
    }

    private void OnPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(ApplyLocalization);
    }

    private async Task LoadHardwareAndStateAsync()
    {
        HardwareCapabilitiesDto? caps = await AppServiceLocator.PipeClient.GetCapabilitiesAsync();
        ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync();

        if (caps is not null)
        {
            _needsReboot = caps.GpuSwitchNeedsReboot;
            OptimusModeCard.Visibility = caps.SupportedGpuModes.Contains(GpuMuxMode.Optimus)
                ? Visibility.Visible
                : Visibility.Collapsed;

            DetectedAdaptersText.Text = caps.GpuNames.Count > 0
                ? string.Join("  •  ", caps.GpuNames)
                : MainWindow.Loc("Graphics_NoAdapters", "No GPU names reported by hardware service.");
        }
        else
        {
            VitalsSnapshot snap = AppServiceLocator.VitalsReader.Sample(null);
            string dgpu = string.IsNullOrWhiteSpace(snap.DiscreteGpuName) ? "Discrete GPU" : snap.DiscreteGpuName;
            string igpu = string.IsNullOrWhiteSpace(snap.IntegratedGpuName) ? "Integrated GPU" : snap.IntegratedGpuName;
            DetectedAdaptersText.Text = $"{dgpu}  •  {igpu}";
        }

        if (state is not null)
        {
            _currentMode = state.CurrentGpuMuxMode;
            _pendingReboot = state.PendingRebootForMux;
            _pendingMuxTarget = state.PendingMuxTarget;
            _bypassIrSensor = state.BypassIrSensor;

            if (_pendingReboot)
            {
                ShowPendingRebootBanner();
            }
            else if (_bypassIrSensor)
            {
                StatusInfoBar.Severity = InfoBarSeverity.Informational;
                StatusInfoBar.Title = MainWindow.Loc("Graphics_IrBypassLockedTitle", "Discrete Graphics Enforced");
                StatusInfoBar.Message = MainWindow.Loc(
                    "Graphics_IrBypassLockedMsg",
                    "IR Sensor Bypass is active, so graphics mode is locked to Discrete to avoid Hybrid MUX bugs on the embedded controller.");
                RestartNowBannerButton.Visibility = Visibility.Collapsed;
                StatusInfoBar.IsOpen = true;
            }
            else if (!string.IsNullOrWhiteSpace(state.LastWmiError))
            {
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.Title = MainWindow.Loc("Graphics_ServiceNoticeTitle", "Hardware Service Notice");
                StatusInfoBar.Message = state.LastWmiError;
                RestartNowBannerButton.Visibility = Visibility.Collapsed;
                StatusInfoBar.IsOpen = true;
            }
            else
            {
                StatusInfoBar.IsOpen = false;
            }
        }
        else
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = MainWindow.Loc("Common_ServiceOfflineTitle", "Hardware service offline");
            StatusInfoBar.Message = MainWindow.Loc(
                "Graphics_ServiceOfflineDesc",
                "Start VictusControlCenter.Service (elevated) to read and change BIOS MUX graphics mode.");
            RestartNowBannerButton.Visibility = Visibility.Collapsed;
            StatusInfoBar.IsOpen = true;
        }

        UpdateCardSelectionVisuals();
    }

    private async void GpuModeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string modeTag)
        {
            return;
        }

        GpuMuxMode targetMode = modeTag switch
        {
            "Discrete" => GpuMuxMode.Discrete,
            "Optimus" => GpuMuxMode.Optimus,
            _ => GpuMuxMode.Hybrid
        };

        await ApplyGraphicsModeAsync(targetMode);
    }

    private async void ResetDefaultButton_Click(object sender, RoutedEventArgs e)
    {
        (bool success, string? error) = await AppServiceLocator.PipeClient.ResetToDefaultAsync("Graphics");
        if (!success)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = MainWindow.Loc("Graphics_ResetFailed", "Reset Failed");
            StatusInfoBar.Message = error ?? MainWindow.Loc("Common_UnknownError", "Unknown IPC error.");
            RestartNowBannerButton.Visibility = Visibility.Collapsed;
            StatusInfoBar.IsOpen = true;
            return;
        }

        ServiceStateDto? updatedState = await AppServiceLocator.PipeClient.GetStateAsync();
        if (updatedState is not null)
        {
            _currentMode = updatedState.CurrentGpuMuxMode;
            _pendingReboot = updatedState.PendingRebootForMux;
            _pendingMuxTarget = updatedState.PendingMuxTarget;
        }
        else
        {
            _currentMode = GpuMuxMode.Hybrid;
            _pendingReboot = _needsReboot;
            _pendingMuxTarget = _needsReboot ? GpuMuxMode.Hybrid : null;
        }

        UpdateCardSelectionVisuals();
        await HandlePostSwitchAsync();
    }

    private async Task ApplyGraphicsModeAsync(GpuMuxMode targetMode)
    {
        (bool success, string? error) = await AppServiceLocator.PipeClient.SetGraphicsModeAsync(new SetGraphicsModeRequest
        {
            Mode = targetMode
        });

        if (!success)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = MainWindow.Loc("Graphics_SwitchFailed", "Graphics Switch Failed");
            StatusInfoBar.Message = error ?? MainWindow.Loc("Common_UnknownError", "Unable to contact hardware service.");
            RestartNowBannerButton.Visibility = Visibility.Collapsed;
            StatusInfoBar.IsOpen = true;
            return;
        }

        ServiceStateDto? updatedState = await AppServiceLocator.PipeClient.GetStateAsync();
        if (updatedState is not null)
        {
            _currentMode = updatedState.CurrentGpuMuxMode;
            _pendingReboot = updatedState.PendingRebootForMux;
            _pendingMuxTarget = updatedState.PendingMuxTarget;
        }
        else
        {
            if (_needsReboot)
            {
                _pendingReboot = true;
                _pendingMuxTarget = targetMode;
            }
            else
            {
                _currentMode = targetMode;
                _pendingReboot = false;
                _pendingMuxTarget = null;
            }
        }

        UpdateCardSelectionVisuals();
        await HandlePostSwitchAsync();
    }

    private async Task HandlePostSwitchAsync()
    {
        if (_needsReboot || _pendingReboot)
        {
            ShowPendingRebootBanner();
            await PromptRestartConfirmationAsync();
        }
        else
        {
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = MainWindow.Loc("Graphics_AppliedTitle", "Graphics Mode Applied");
            StatusInfoBar.Message = MainWindow.Loc("Graphics_AppliedNoReboot", "Display mode updated dynamically.");
            RestartNowBannerButton.Visibility = Visibility.Collapsed;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void RestartNowBannerButton_Click(object sender, RoutedEventArgs e)
    {
        await PromptRestartConfirmationAsync();
    }

    private async Task PromptRestartConfirmationAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        ContentDialog dialog = new()
        {
            XamlRoot = XamlRoot,
            Title = MainWindow.Loc("Graphics_RestartDialogTitle", "Restart Required"),
            Content = MainWindow.Loc(
                "Graphics_RestartDialogBody",
                "Graphics MUX mode has been scheduled in BIOS. Your PC must restart for the change to take effect. Restart now?"),
            PrimaryButtonText = MainWindow.Loc("Graphics_RestartNow", "Restart Now"),
            CloseButtonText = MainWindow.Loc("Graphics_RestartLater", "Restart Later"),
            DefaultButton = ContentDialogButton.Close
        };

        ContentDialogResult result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            (bool ok, string? error) = await AppServiceLocator.PipeClient.RebootSystemAsync();
            if (!ok)
            {
                StatusInfoBar.Severity = InfoBarSeverity.Error;
                StatusInfoBar.Title = MainWindow.Loc("Graphics_RestartFailed", "Restart Failed");
                StatusInfoBar.Message = error ?? MainWindow.Loc("Common_UnknownError", "Failed to initiate reboot.");
                StatusInfoBar.IsOpen = true;
            }
        }
    }

    private void ShowPendingRebootBanner()
    {
        StatusInfoBar.Severity = InfoBarSeverity.Warning;
        StatusInfoBar.Title = MainWindow.Loc("Graphics_RestartPendingTitle", "Restart Pending");
        StatusInfoBar.Message = MainWindow.Loc(
            "Graphics_RestartPendingMsg",
            "A system restart is required to apply the selected MUX graphics mode.");
        RestartNowBannerButton.Visibility = Visibility.Visible;
        StatusInfoBar.IsOpen = true;
    }

    private void UpdateCardSelectionVisuals()
    {
        Brush accent = MainWindow.CreateAccentGradientBrush();
        Brush normalBorder = ResolveBrush("OmenCardBorderBrush", Color.FromArgb(255, 42, 42, 54));

        bool isHybrid = _currentMode == GpuMuxMode.Hybrid;
        bool isDiscrete = _currentMode == GpuMuxMode.Discrete;
        bool isOptimus = _currentMode == GpuMuxMode.Optimus;
        GpuMuxMode visualSelected = (_pendingReboot && _pendingMuxTarget.HasValue) ? _pendingMuxTarget.Value : _currentMode;

        HybridModeCard.BorderBrush = visualSelected == GpuMuxMode.Hybrid ? accent : normalBorder;
        DiscreteModeCard.BorderBrush = visualSelected == GpuMuxMode.Discrete ? accent : normalBorder;
        OptimusModeCard.BorderBrush = visualSelected == GpuMuxMode.Optimus ? accent : normalBorder;

        HybridActiveBadge.Background = accent;
        DiscreteActiveBadge.Background = accent;
        OptimusActiveBadge.Background = accent;

        HybridActiveBadge.Visibility = isHybrid ? Visibility.Visible : Visibility.Collapsed;
        DiscreteActiveBadge.Visibility = isDiscrete ? Visibility.Visible : Visibility.Collapsed;
        OptimusActiveBadge.Visibility = isOptimus ? Visibility.Visible : Visibility.Collapsed;

        bool allowNonDiscrete = !_bypassIrSensor;
        HybridModeCard.IsEnabled = allowNonDiscrete;
        HybridModeCard.Opacity = allowNonDiscrete ? 1.0 : 0.55;
        OptimusModeCard.IsEnabled = allowNonDiscrete;
        OptimusModeCard.Opacity = allowNonDiscrete ? 1.0 : 0.55;
        ResetDefaultButton.IsEnabled = allowNonDiscrete;
    }

    private void ApplyLocalization()
    {
        PageTitleText.Text = MainWindow.Loc("Nav_GraphicsSwitcher", "Graphics Switcher");
        PageSubtitleText.Text = MainWindow.Loc("Graphics_Subtitle", "Switch between Hybrid iGPU+dGPU routing and Discrete MUX bypass");
        ResetDefaultButton.Content = MainWindow.Loc("Common_ResetDefaultUpper", "RESET TO DEFAULT");
        RestartNowBannerButton.Content = MainWindow.Loc("Graphics_RestartNow", "Restart Now");

        string activeText = MainWindow.Loc("Common_ActiveUpper", "ACTIVE");
        HybridActiveLabel.Text = activeText;
        DiscreteActiveLabel.Text = activeText;
        OptimusActiveLabel.Text = activeText;

        HybridTitleText.Text = MainWindow.Loc("Graphics_HybridUpper", "HYBRID");
        HybridDescText.Text = MainWindow.Loc(
            "Graphics_HybridDesc",
            "Automatically switches between integrated Intel Iris Xe graphics for desktop/battery efficiency and the NVIDIA RTX 4060 discrete GPU for 3D workloads and games.");
        HybridBulletText.Text = MainWindow.Loc("Graphics_HybridBullet", "• Recommended for daily mixed use & battery life");

        DiscreteTitleText.Text = MainWindow.Loc("Graphics_DiscreteUpper", "DISCRETE");
        DiscreteDescText.Text = MainWindow.Loc(
            "Graphics_DiscreteDesc",
            "Routes the internal display directly to the NVIDIA discrete GPU via the MUX switch, eliminating Optimus copy overhead for maximum FPS, lowest latency, and full G-SYNC / NVIDIA Control Panel display features.");
        DiscreteBulletText.Text = MainWindow.Loc("Graphics_DiscreteBullet", "• Highest gaming performance; higher idle power draw");

        OptimusTitleText.Text = MainWindow.Loc("Graphics_OptimusUpper", "OPTIMUS");
        OptimusDescText.Text = MainWindow.Loc(
            "Graphics_OptimusDesc",
            "Enables Advanced Optimus dynamic display switching without requiring a system reboot when supported by the display panel.");

        DetectedAdaptersTitle.Text = MainWindow.Loc("Graphics_AdaptersUpper", "DETECTED DISPLAY ADAPTERS");
        if (DetectedAdaptersText.Text == "Loading hardware capabilities...")
        {
            DetectedAdaptersText.Text = MainWindow.Loc("Graphics_LoadingCapabilities", "Loading hardware capabilities...");
        }
        RebootRequirementNoteText.Text = MainWindow.Loc(
            "Graphics_RebootNote",
            "Note: Changing MUX state on Victus 16-r0xxx requires a Windows restart to rebind the display controller.");
    }

    private static Brush ResolveBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? res) && res is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}

