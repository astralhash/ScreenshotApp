using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using ScreenshotApp.Capture;
using ScreenshotApp.Editor;
using ScreenshotApp.Preferences;
using ScreenshotApp.Services;
using ScreenshotApp.Sharing;
using ScreenshotApp.Updates;

namespace ScreenshotApp;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private MessageWindow? _window;
    private TrayService? _tray;
    private HotkeyService? _hotkeys;
    private readonly SettingsService _settings = new();
    private ClipStore? _clips;
    private EditorWindow? _editor;
    private SettingsWindow? _settingsWindow;
    private RegionShare? _share;
    private UpdateOffer? _update;
    private UpdateWindow? _updateWindow;
    private DispatcherQueueTimer? _updateTimer;
    private bool _checkingForUpdates;

    internal static SettingsService Settings => ((App)Current)._settings;

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
#if DEBUG
        // Developer check of the redaction guarantees; opens no window and ignores the single-instance rule.
        if (Environment.GetCommandLineArgs().Contains("--selftest-redaction", StringComparer.OrdinalIgnoreCase))
        {
            try { RedactionSelfTest.Run(); }
            catch (Exception ex) { Log.Error(ex); }
            Exit();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--selftest-scroll", StringComparer.OrdinalIgnoreCase))
        {
            try { ScrollSelfTest.Run(); }
            catch (Exception ex) { Log.Error(ex); }
            Exit();
            return;
        }
        if (Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--selftest-scroll-window=", StringComparison.OrdinalIgnoreCase)) is { } scrollWindow)
        {
            try { await ScrollSelfTest.RunOnWindowAsync(scrollWindow["--selftest-scroll-window=".Length..]); }
            catch (Exception ex) { Log.Error(ex); }
            Exit();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--selftest-scroll-live", StringComparer.OrdinalIgnoreCase))
        {
            try { await ScrollSelfTest.RunLiveAsync(); }
            catch (Exception ex) { Log.Error(ex); }
            Exit();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--selftest-share", StringComparer.OrdinalIgnoreCase))
        {
            try { await ShareSelfTest.RunAsync(); }
            catch (Exception ex) { Log.Error(ex); }
            Exit();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--selftest-ocr", StringComparer.OrdinalIgnoreCase))
        {
            try { await OcrSelfTest.RunAsync(); }
            catch (Exception ex) { Log.Error(ex); }
            Exit();
            return;
        }
#endif

        _singleInstance = new Mutex(true, "ScreenshotApp.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            Exit();
            return;
        }

        _settings.Load();

        _window = new MessageWindow();
        ClipboardService.Owner = _window.Handle;
        _tray = new TrayService(_window, OnTrayCommand);
        _hotkeys = new HotkeyService(_window);
        _clips = new ClipStore();

        // The editor window exists (hidden) from the start: WinUI exits when its last window closes, so this
        // keeps the app alive in the tray whatever other windows (like Settings) are opened and closed.
        GetEditor();
        if (_settings.Current.LaunchAtStartup) StartupService.Apply(true); // keep the Run entry pointing at this exe

        var failed = RegisterHotkeys();
        if (failed.Count > 0)
            _tray.ShowBalloon("Hotkeys unavailable", "Already in use by another app: " + string.Join(", ", failed));

        await RestoreClipsAsync();

        // Optional switches, e.g. for a shortcut: ScreenshotApp.exe --open-editor / --open-settings
        // (An unpackaged app does not get its switches in LaunchActivatedEventArgs, so read the process command line.)
        var switches = Environment.GetCommandLineArgs();
        if (switches.Contains("--open-editor", StringComparer.OrdinalIgnoreCase)) OpenEditor();
        if (switches.Contains("--open-settings", StringComparer.OrdinalIgnoreCase)) OpenSettings();

        // Started by ScreenshotApp.Updater.exe after it installed a new version.
        if (switches.Contains("--updated", StringComparer.OrdinalIgnoreCase))
            _tray.ShowBalloon("ScreenshotApp updated", $"You are now running version {UpdateService.CurrentVersionText}.");
        StartUpdateTimer();
#if DEBUG
        // Developer shortcut: --share-region=X,Y,W,H starts sharing that rectangle without the overlay.
        if (switches.FirstOrDefault(s => s.StartsWith("--share-region=", StringComparison.OrdinalIgnoreCase)) is { } share
            && share["--share-region=".Length..].Split(',') is [var x, var y, var w, var h])
            StartShare(new System.Drawing.Rectangle(int.Parse(x), int.Parse(y), int.Parse(w), int.Parse(h)));
#endif
    }

    /// <summary>(Re)registers every configured hotkey; returns the ones another app already owns, e.g. "Region: Print Screen".</summary>
    internal static List<string> ApplyHotkeys() => ((App)Current).RegisterHotkeys();

    /// <summary>Releases all hotkeys, so the Settings window can see the keys while one is being recorded.</summary>
    internal static void SuspendHotkeys() => ((App)Current)._hotkeys?.UnregisterAll();

    private List<string> RegisterHotkeys()
    {
        var failed = new List<string>();
        if (_hotkeys is null) return failed;
        _hotkeys.UnregisterAll();
        foreach (var action in HotkeyActions.All)
        {
            Action run = action switch
            {
                HotkeyAction.FullScreen => CaptureFullScreen,
                HotkeyAction.Window => CaptureWindow,
                HotkeyAction.ScrollingWindow => CaptureScrolling,
                HotkeyAction.Region => CaptureRegion,
                HotkeyAction.ShareRegion => ToggleShareRegion,
                _ => CaptureRegionRepeat,
            };
            if (Hotkey.Parse(_settings.Current.GetHotkey(action)) is not { } hotkey) continue;
            if (!_hotkeys.Register(hotkey, run)) failed.Add($"{HotkeyActions.Label(action)}: {hotkey}");
        }
        return failed;
    }

    /// <summary>Brings back unsaved clips from the previous run, silently; they are waiting in the editor when it is opened.</summary>
    private async Task RestoreClipsAsync()
    {
        try
        {
            var clips = await _clips!.LoadAsync();
            if (clips.Count == 0) return;
            GetEditor().Restore(clips);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }
    }

    private void OnTrayCommand(TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.OpenEditor: OpenEditor(); break;
            case TrayCommand.CaptureRegion: CaptureRegion(); break;
            case TrayCommand.CaptureWindow: CaptureWindow(); break;
            case TrayCommand.CaptureScrolling: CaptureScrolling(); break;
            case TrayCommand.CaptureFullScreen: CaptureFullScreen(); break;
            case TrayCommand.Settings: OpenSettings(); break;
            case TrayCommand.ShareRegion: ShareRegion(); break;
            case TrayCommand.StopSharing: StopSharing(); break;
            case TrayCommand.Update: OpenUpdateWindow(); break;
            case TrayCommand.Exit: Shutdown(); break;
        }
    }

    private EditorWindow GetEditor()
    {
        if (_editor is null)
        {
            _editor = new EditorWindow(_settings, _clips!);
            _editor.CaptureRequested += CaptureFromEditor;
            _editor.SettingsRequested += OpenSettings;
            _editor.AvoidArea = _share?.Region;
        }
        return _editor;
    }

    /// <summary>Opens the editor, with its clips or (when empty) its start page.</summary>
    private void OpenEditor() => GetEditor().ShowEditor();

    private void OpenSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_settings);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.Activate();
    }

    /// <summary>
    /// Runs a capture started from a hotkey or the tray. With <c>DuckEditorForCapture</c> a visible editor is hidden
    /// first (so it is not in the shot) and shown again afterwards, whether or not something was captured.
    /// </summary>
    private async Task<bool> RunDuckedAsync(Func<Task<bool>> capture)
    {
        var editor = _editor;
        bool ducked = editor is not null && _settings.Current.DuckEditorForCapture && editor.IsShown
                      && !CaptureOverlay.IsActive;
        if (ducked)
        {
            editor!.HideForCapture();
            await Task.Delay(150); // let the window leave the screen before it is frozen
        }
        try
        {
            return await capture();
        }
        finally
        {
            if (ducked) editor!.ShowEditor();
        }
    }

    private async void CaptureFullScreen() => await RunDuckedAsync(() => Task.FromResult(TryCaptureFullScreen()));

    private bool TryCaptureFullScreen() => TryCapture(ScreenCapture.CaptureMonitorUnderCursor);

    /// <summary>Captures the same screen rectangle as the last region capture, without the overlay.</summary>
    private async void CaptureRegionRepeat()
    {
        if (CaptureOverlay.IsActive) return;
        if (_settings.Current.LastRegion is { } last)
        {
            var area = new System.Drawing.Rectangle(last.X, last.Y, last.Width, last.Height);
            // Only when it still lies on the screen (a monitor may have been unplugged since).
            if (area.Width > 0 && area.Height > 0 && Monitors.VirtualScreen.Contains(area))
            {
                await RunDuckedAsync(() => Task.FromResult(TryCapture(() => ScreenCapture.CaptureRect(area))));
                return;
            }
        }
        CaptureRegion(); // nothing to repeat yet: pick a region now
    }

    private bool TryCapture(Func<CapturedImage> grab)
    {
        try
        {
            HandleCapture(grab());
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _tray?.ShowBalloon("Capture failed", ex.Message);
            return false;
        }
    }

    private async void CaptureRegion() => await RunDuckedAsync(() => RunOverlayAsync(OverlayMode.Region));

    private async void CaptureWindow() => await RunDuckedAsync(() => RunOverlayAsync(OverlayMode.Window));

    private async void CaptureScrolling() => await RunDuckedAsync(() => RunOverlayAsync(OverlayMode.Scroll));

    /// <summary>Runs the selection overlay; true when something was captured (false when cancelled or it failed).</summary>
    private async Task<bool> RunOverlayAsync(OverlayMode mode)
    {
        if (CaptureOverlay.IsActive || ScrollCapture.IsActive) return false;
        if (mode == OverlayMode.Scroll && !ScrollFrameSource.IsSupported)
        {
            _tray?.ShowBalloon("Scrolling capture unavailable", "Scrolling capture needs Windows 10 2004 or later.");
            return false;
        }
        try
        {
            // While a region is shared, viewers would see the dimming and crosshair: leave them out.
            bool sharing = _share is not null;
            var overlay = new CaptureOverlay(mode, dim: !sharing && _settings.Current.DimOverlay, crosshair: !sharing);
            var image = await overlay.RunAsync();
            if (image is null) return false;
            if (mode == OverlayMode.Region) RememberRegion(image);
            if (overlay.PickedScroll is { } target)
            {
                using (target) image = await ScrollCapture.RunAsync(target) ?? image;
            }
            HandleCapture(image);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _tray?.ShowBalloon("Capture failed", ex.Message);
            return false;
        }
    }

    private void RememberRegion(CapturedImage image)
    {
        _settings.Current.LastRegion = new RegionRect(image.ScreenX, image.ScreenY, image.Width, image.Height);
        try { _settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error(ex); }
    }

    /// <summary>A capture started from the editor's start page: hide the editor so it is not in the shot.</summary>
    private async void CaptureFromEditor(CaptureKind kind)
    {
        var editor = GetEditor();
        editor.HideForCapture();
        await Task.Delay(250); // let the window actually leave the screen before the screen is frozen

        bool captured = false;
        try
        {
            captured = kind switch
            {
                CaptureKind.FullScreen => TryCaptureFullScreen(),
                CaptureKind.Window => await RunOverlayAsync(OverlayMode.Window),
                CaptureKind.Scrolling => await RunOverlayAsync(OverlayMode.Scroll),
                _ => await RunOverlayAsync(OverlayMode.Region),
            };
        }
        finally
        {
            // Cancelled, failed, or the capture is not set to open in the editor: bring the editor back.
            if (!captured || !_settings.Current.CaptureTargets.HasFlag(CaptureTargets.Editor))
                editor.ShowEditor();
        }
    }

    /// <summary>Sends a fresh capture to every configured target (default: editor and clipboard).</summary>
    private async void HandleCapture(CapturedImage image)
    {
        var targets = _settings.Current.CaptureTargets;
        try
        {
            // Editor first so it appears immediately; clipboard and file work follow.
            EditorDocument? doc = targets.HasFlag(CaptureTargets.Editor) ? GetEditor().AddShot(image) : null;

            if (targets.HasFlag(CaptureTargets.Clipboard))
            {
                try
                {
                    // Reuse the clip's compressed copy when there is one (saves a second encode).
                    await ClipboardService.CopyImageAsync(image, doc is null ? null : await doc.GetPngAsync());
                    if (_editor is not null && doc is not null) _editor.ViewModel.ShowStatus("Copied to clipboard");
                    else _tray?.ShowBalloon("Screenshot copied", "The capture is on the clipboard.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex);
                    _tray?.ShowBalloon("Copy failed", ex.Message);
                }
            }

            if (targets.HasFlag(CaptureTargets.File))
            {
                // A PNG save reuses the clip's compressed copy too.
                byte[]? png = doc is null || ImageSaver.IsJpg(_settings.Current) ? null : await doc.GetPngAsync();
                string path = await ImageSaver.SaveAsync(image, _settings.Current, png);
                if (doc is not null)
                {
                    doc.SavedPath = path; // Ctrl+S in the editor then overwrites this file
                    _clips?.ScheduleSave();
                }
                if (doc is null) _tray?.ShowBalloon("Screenshot saved", path);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _tray?.ShowBalloon("Capture failed", ex.Message);
        }
    }

    /// <summary>
    /// Starts sharing a region: picks it with the region overlay, then mirrors it live in a hidden window that
    /// Teams (or any app that shares windows) lists in its window picker.
    /// </summary>
    private void ToggleShareRegion()
    {
        if (_share is null) ShareRegion();
        else StopSharing();
    }

    private async void ShareRegion()
    {
        if (_share is not null || !RegionFrameSource.IsSupported)
        {
            if (_share is null) _tray?.ShowBalloon("Sharing unavailable", "Region sharing needs Windows 10 2004 or later.");
            return;
        }
        if (await PickShareRegionAsync() is { } region) StartShare(region);
    }

    private void StartShare(System.Drawing.Rectangle region)
    {
        try
        {
            var share = new RegionShare(region);
            share.Ended += StopSharing;
            share.RegionChanged += () => { if (_editor is not null) _editor.AvoidArea = share.Region; };
            _share = share;
            _tray!.Sharing = true;
            if (_editor is not null) _editor.AvoidArea = share.Region;
            ShowShareIntroOnce();
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            _tray?.ShowBalloon("Sharing failed", ex.Message);
        }
    }

    /// <summary>The first time a region is set, explains what to do next (a balloon can be about 250 characters).</summary>
    private void ShowShareIntroOnce()
    {
        if (_settings.Current.ShareRegionIntroShown) return;
        _tray?.ShowBalloon("Region ready to share",
            "Now share the window \"Shared region\" in your screen sharing app.");
        _settings.Current.ShareRegionIntroShown = true;
        try { _settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error(ex); }
    }

    /// <summary>The selection overlay, used only for its rectangle; null when cancelled.</summary>
    private async Task<System.Drawing.Rectangle?> PickShareRegionAsync()
    {
        if (CaptureOverlay.IsActive) return null;
        try
        {
            bool sharing = _share is not null;
            var image = await new CaptureOverlay(OverlayMode.Region, allowLens: false,
                dim: !sharing && _settings.Current.DimOverlay, crosshair: !sharing).RunAsync();
            return image is null ? null : new System.Drawing.Rectangle(image.ScreenX, image.ScreenY, image.Width, image.Height);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return null;
        }
    }

    private void StopSharing()
    {
        _share?.Dispose();
        _share = null;
        if (_tray is not null) _tray.Sharing = false;
        if (_editor is not null) _editor.AvoidArea = null;
    }

    // ---------------------------------------------------------------- updates

    /// <summary>
    /// Fires 30 s after startup (when the updater of a previous update has exited, so its temp folder can go) and then
    /// hourly; checks GitHub only when <c>CheckForUpdates</c> is on and the last check is a day old.
    /// </summary>
    private void StartUpdateTimer()
    {
        _updateTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _updateTimer.Interval = TimeSpan.FromSeconds(30);
        bool first = true;
        _updateTimer.Tick += async (timer, _) =>
        {
            if (first)
            {
                first = false;
                timer.Interval = TimeSpan.FromHours(1);
                _ = Task.Run(UpdateService.CleanupLeftovers);
            }
            await AutoCheckForUpdatesAsync();
        };
        _updateTimer.Start();
    }

    /// <summary>The automatic check: silent unless it finds a version that was not skipped (then a balloon, once per version).</summary>
    private async Task AutoCheckForUpdatesAsync()
    {
        var s = _settings.Current;
        if (!s.CheckForUpdates || _checkingForUpdates) return;
        if (s.LastUpdateCheck is { } last && DateTimeOffset.Now - last < TimeSpan.FromHours(24)) return;
        try
        {
            var offer = await CheckForUpdatesAsync();
            string? version = offer is null ? null : UpdateService.Format(offer.Latest.Version);
            if (offer is null || version == s.SkippedUpdateVersion) return;
            SetAvailableUpdate(offer);
            if (s.UpdateNotifiedVersion != version)
            {
                _tray?.ShowBalloon("Update available",
                    $"ScreenshotApp {version} is available. Click here to see what's new.", OpenUpdateWindow);
                s.UpdateNotifiedVersion = version;
                SaveSettings();
            }
        }
        catch (Exception ex)
        {
            Log.Info("Update check failed: " + ex.Message); // offline etc.: try again on the next hourly tick
        }
    }

    private async Task<UpdateOffer?> CheckForUpdatesAsync()
    {
        _checkingForUpdates = true;
        try
        {
            var offer = await UpdateService.CheckAsync();
            _settings.Current.LastUpdateCheck = DateTimeOffset.Now;
            SaveSettings();
            return offer;
        }
        finally
        {
            _checkingForUpdates = false;
        }
    }

    /// <summary>"Check now" in Settings (works with the automatic check off). Opens the update window when there is one.</summary>
    internal static async Task<string> CheckForUpdatesNowAsync()
    {
        var app = (App)Current;
        try
        {
            var offer = await app.CheckForUpdatesAsync();
            if (offer is null)
            {
                app.SetAvailableUpdate(null);
                return $"You have the latest version ({UpdateService.CurrentVersionText}).";
            }
            app.SetAvailableUpdate(offer);
            app.OpenUpdateWindow();
            return $"Version {UpdateService.Format(offer.Latest.Version)} is available.";
        }
        catch (Exception ex)
        {
            Log.Info("Update check failed: " + ex.Message);
            return "Could not check for updates: " + ex.Message;
        }
    }

    /// <summary>The automatic check was switched on: check now (if the last check is more than a day old).</summary>
    internal static void UpdateCheckSettingChanged() => _ = ((App)Current).AutoCheckForUpdatesAsync();

    private void SetAvailableUpdate(UpdateOffer? offer)
    {
        _update = offer;
        if (_tray is not null) _tray.UpdateVersion = offer is null ? null : UpdateService.Format(offer.Latest.Version);
    }

    private void OpenUpdateWindow()
    {
        if (_update is null) return;
        if (_updateWindow is null)
        {
            var window = new UpdateWindow(_update)
            {
                IsSharing = () => _share is not null,
                Install = InstallUpdate,
            };
            window.Skipped += version =>
            {
                _settings.Current.SkippedUpdateVersion = UpdateService.Format(version);
                SaveSettings();
                SetAvailableUpdate(null);
            };
            window.Closed += (_, _) => _updateWindow = null;
            _updateWindow = window;
        }
        _updateWindow.Activate();
    }

    /// <summary>Starts the updater on the downloaded version, then exits (clips are flushed as on a normal exit).</summary>
    private bool InstallUpdate(string stagedRoot, Version version)
    {
        try
        {
            UpdateService.LaunchInstaller(stagedRoot, version, openEditor: _editor?.IsShown == true);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return false;
        }
        // Exit() called from inside the update window's click handler left the process running (seen in testing),
        // so close that window first and shut down on the next dispatcher turn. The updater waits for this process
        // to end, so as a last resort it is ended outright a few seconds later (clips are flushed by then).
        _updateWindow?.Close();
        DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
        {
            Shutdown();
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => Environment.Exit(0), TaskScheduler.Default);
        });
        return true;
    }

    private void SaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Error(ex); }
    }

    private void Shutdown()
    {
        _updateTimer?.Stop();
        StopSharing();
        _clips?.Flush(); // persist unsaved clips and their edits
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _window?.Dispose();
        _singleInstance?.Dispose();
        Exit();
    }
}
