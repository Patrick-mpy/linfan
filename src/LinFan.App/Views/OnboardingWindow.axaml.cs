// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using LinFan.App.Controllers;
using LinFan.App.Services;

namespace LinFan.App.Views;

/// <summary>
/// The setup assistant. Code-behind keeps to pure UI concerns. Closing it by hand takes the controller's skip path while
/// the setup is not finished, so <c>OnboardingCompleted = true</c> is always sent then.
/// </summary>
public partial class OnboardingWindow : Window
{
    // Below these the case's zones get too small to read their fans, the fan list too short to pick from; the step
    // scrolls instead.
    private const double MinFansSchemaHeight = 220;
    private const double MinFanListHeight = 100;

    private readonly double _maxFansSchemaHeight;
    private bool _closeConfirmed;

    public OnboardingWindow()
    {
        InitializeComponent();
        // The primary-sensor menu is built as it opens, so its live values are current.
        if (PrimarySensorChip.Flyout is PopupFlyoutBase primaryMenu)
            primaryMenu.Opening += (_, _) => (DataContext as OnboardingController)?.RefreshPrimarySensorMenu();

        _maxFansSchemaHeight = FansSchema.CaseHeight;
        // The step's height changes with the calibration card, the tray of unplaced fans, the selected fan's card, the
        // language and the window (FitOnScreen). After every layout pass: content shorter than the viewport changes
        // neither the scroller's extent nor the schema's size, so neither event would let the case grow back.
        FansScroller.LayoutUpdated += (_, _) => FitFansStep();
    }

    // The window is fixed, so the fans step should fit it without scrolling - the tray of unplaced fans under the case
    // would be cut off otherwise. Each column gives up what it lacks below the viewport and takes it back as the step
    // shrinks again: the case its height (down to a floor), the fan list beside it its own (it scrolls then, the selected
    // fan kept in view) - the card of the selected fan under the list grows with a longer translation and wrapping buttons.
    private void FitFansStep()
    {
        double room = FansScroller.Viewport.Height;
        if (room <= 0 || FansScroller.Content is not Visual content)
            return;

        if (BottomIn(FansSchema, content) is { } schemaBottom)
        {
            double fitted = Math.Clamp(Math.Floor(FansSchema.CaseHeight - (schemaBottom - room)),
                MinFansSchemaHeight, _maxFansSchemaHeight);
            if (Math.Abs(fitted - FansSchema.CaseHeight) >= 1)
                FansSchema.CaseHeight = fitted;
        }
        if (BottomIn(FansSide, content) is { } sideBottom)
        {
            double fitted = Math.Max(Math.Floor(FanList.Bounds.Height - (sideBottom - room)), MinFanListHeight);
            if (Math.Abs(fitted - FanList.MaxHeight) >= 1)
                FanList.MaxHeight = fitted;
        }
    }

    // Where the control's content ends in the step - its desired height, not the cell it is stretched to.
    private static double? BottomIn(Control control, Visual content) =>
        control.IsEffectivelyVisible ? control.TranslatePoint(new Point(0, control.DesiredSize.Height), content)?.Y : null;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        FitOnScreen();
    }

    // The window cannot be resized: on a small screen (1366×768 with a taskbar) its fixed size would reach under the
    // taskbar and hide the buttons at the bottom - shrink it to the working area instead (the steps scroll), below its
    // minimum if need be. The minimum goes first: Avalonia clamps Height to the MinHeight set at that moment. Without a
    // known frame (a window manager that has not reported it yet) the client area at least fits.
    private void FitOnScreen()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
            return;
        var outer = new PixelRect(Position, PixelSize.FromSize(FrameSize ?? ClientSize, DesktopScaling));
        PixelRect fitted = WindowPlacement.FitInto(outer, screen.WorkingArea);
        if (fitted == outer)
            return;
        (Size client, Size minimum) = WindowPlacement.ShrinkClient(
            new Size(Width, Height), new Size(MinWidth, MinHeight), outer, fitted, DesktopScaling);
        MinWidth = minimum.Width;
        MinHeight = minimum.Height;
        Width = client.Width;
        Height = client.Height;
        Position = fitted.Position;
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // Only the user closing this window skips the setup. Closed with the main window (to the tray, a quit) or by the
        // system, it just goes - held up here it would refuse a quit, a logoff or a setup's Restart Manager - and the
        // assistant comes back with the next window or start. Closed by code, the controller ended it itself (Skip or the
        // done page) and has sent what it had to - a second Skip would send again.
        if (_closeConfirmed || e.IsProgrammatic || e.CloseReason != WindowCloseReason.WindowClosing
            || DataContext is not OnboardingController controller)
            return;

        // Held once until the skip path (OnboardingCompleted = true) is sent - otherwise sending would race the close. The
        // controller's latch keeps a finish or skip that already closed it from sending twice.
        e.Cancel = true;
        await controller.SkipCommand.ExecuteAsync(null);
        _closeConfirmed = true;
        Close();
    }
}
