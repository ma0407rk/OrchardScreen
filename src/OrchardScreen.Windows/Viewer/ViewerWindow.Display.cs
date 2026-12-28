using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using OrchardScreen.Desktop.Display;
using OrchardScreen.Desktop.Rendering;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Windows;

/// <summary>The Display menu: what resizing the window does, and how the picture is scaled.</summary>
public sealed partial class ViewerWindow
{
    private void SetDisplayLabels()
    {
        ResizeHeading.Text = Strings.ViewerResizeHeading;
        FreeResizeText.Text = Strings.ViewerFreeResize;
        FreeResizeHint.Text = Strings.ViewerFreeResizeHint;
        LockResizeText.Text = Strings.SettingsLockAspect;
        LockResizeHint.Text = Strings.ViewerLockResizeHint;
        LockSwitchHint.Text = Strings.ViewerLockSwitchHint;
        FollowResizeText.Text = Strings.ViewerFollowResize;
        ScaleHeading.Text = Strings.ViewerScaleHeading;
        FitText.Text = Strings.ViewerFitWindow;
        ActualText.Text = Strings.ViewerActualSize;
        Describe(FreeResize, FreeResizeText.Text, FreeResizeHint.Text);
        Describe(FitButton, FitText.Text, Strings.ViewerFitHint);
    }

    private void SyncDisplayMenu()
    {
        var resize = viewModel.ResizeMode;
        bool actual = viewModel.Scale == ScaleMode.Actual;
        var match = viewModel.Match;
        DisplayButton.Content = BarDisplayButton.Content = actual ? Strings.ViewerDisplayActual : Strings.ViewerDisplay;
        LockSwitchHint.Visibility = actual ? Visibility.Visible : Visibility.Collapsed;
        FollowResizeHint.Text = match.Enabled ? Strings.ViewerFollowResizeHint : Strings.ViewerMatchWindowRefusedTip;
        FollowResize.IsEnabled = match.Enabled;
        FollowResize.Visibility = match.Visible ? Visibility.Visible : Visibility.Collapsed;
        FreeResize.IsChecked = resize == WindowResizeMode.Free;
        LockResize.IsChecked = resize == WindowResizeMode.LockAspect;
        FollowResize.IsChecked = resize == WindowResizeMode.MatchMac;

        FitButton.IsChecked = !actual;
        ActualButton.IsChecked = actual;
        ScaleHint.Text = resize == WindowResizeMode.LockAspect ? Strings.ViewerActualUnlockHint
            : actual ? Strings.ViewerActualSizeTip : Strings.ViewerFitHint;

        // The content is laid out text rather than a string, so name the controls for screen readers.
        Describe(LockResize, LockResizeText.Text, actual ? $"{LockResizeHint.Text} {LockSwitchHint.Text}" : LockResizeHint.Text);
        Describe(FollowResize, FollowResizeText.Text, FollowResizeHint.Text);
        Describe(ActualButton, ActualText.Text, resize == WindowResizeMode.LockAspect ? Strings.ViewerActualUnlockHint : Strings.ViewerActualSizeTip);
    }

    private static void Describe(DependencyObject control, string name, string help)
    {
        AutomationProperties.SetName(control, name);
        AutomationProperties.SetHelpText(control, help);
    }

    private void OnResizeChoice(object sender, RoutedEventArgs e)
    {
        var mode = ReferenceEquals(sender, LockResize) ? WindowResizeMode.LockAspect
            : ReferenceEquals(sender, FollowResize) ? WindowResizeMode.MatchMac
            : WindowResizeMode.Free;
        if (mode == viewModel.ResizeMode) return;
        viewModel.SelectResize(mode);
        ApplyDisplayChoice();
    }

    private void OnScaleChoice(object sender, RoutedEventArgs e)
    {
        var button = (ToggleButton)sender;
        var scale = ReferenceEquals(button, ActualButton) ? ScaleMode.Actual : ScaleMode.Fit;
        if (viewModel.Scale == scale)
        {
            // The active segment cannot be toggled off on its own.
            if (button.IsChecked != true) button.IsChecked = true;
            return;
        }
        if (button.IsChecked != true) return;
        viewModel.SelectScale(scale);
        ApplyDisplayChoice();
    }

    private void ApplyDisplayChoice()
    {
        // Zoom is a saved preference. Resize behavior belongs to this window, including reconnects.
        if (Remote.ScaleMode != viewModel.Scale)
        {
            Remote.ScaleMode = viewModel.Scale;
            SettingsStore.Update(s => s with { Scale = viewModel.Scale });
        }
        SyncDisplayMenu();
        UpdateAspectLock();
    }
}
