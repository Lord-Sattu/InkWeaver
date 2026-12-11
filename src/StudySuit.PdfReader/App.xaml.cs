using System.IO;
using System.Windows;
using System.Windows.Media;
using StudySuit.PdfReader.Models;
using StudySuit.PdfReader.Services;
using StudySuit.PdfReader.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace StudySuit.PdfReader;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    private static void Log(string msg)
    {
#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");
#endif
    }

    public App()
    {
        Log("App ctor started");
        DispatcherUnhandledException += (s, e) =>
        {
            Log($"DispatcherUnhandledException: {e.Exception}");
            string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StudySuit_crash.log");
            File.WriteAllText(logPath, e.Exception.ToString());
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Log($"AppDomain.UnhandledException: {e.ExceptionObject}");
            string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StudySuit_crash.log");
            File.WriteAllText(logPath, e.ExceptionObject?.ToString() ?? "Unknown crash");
        };
        Log("App ctor finished");
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log("OnStartup entered");

        try
        {
            Log("Creating services...");
            var pdfService = new PdfService();
            var recentFilesService = new RecentFilesService();
            var annotationService = new AnnotationService();
            var studyPlannerService = new StudyPlannerService();
            Log("Creating MainViewModel...");
            _mainViewModel = new MainViewModel(pdfService, recentFilesService, annotationService, studyPlannerService);

            Log("Applying personalisation...");
            var aiSettings = _mainViewModel.AiAssistant.Settings;
            ApplyPersonalisation(aiSettings.ThemeMode, aiSettings.SyncAccentWithSystem, aiSettings.CustomAccentColor, aiSettings.AdaptWebViewsTheme);
            _mainViewModel.ApplyThemeAction = isDark =>
            {
                var s = _mainViewModel.AiAssistant.Settings;
                s.ThemeMode = isDark ? AppThemeMode.Dark : AppThemeMode.Light;
                _mainViewModel.AiAssistant.UpdateSettings(s);
                ApplyPersonalisation(s.ThemeMode, s.SyncAccentWithSystem, s.CustomAccentColor, s.AdaptWebViewsTheme);
            };

            Log("Instantiating MainWindow...");
            var mainWindow = new MainWindow(_mainViewModel);
            MainWindow = mainWindow;
            Log("Showing MainWindow...");
            mainWindow.Show();
            Log("MainWindow.Show() returned");

            // Open any PDF or PowerPoint file passed on the command line (e.g., "Open with" or CLI).
            foreach (string arg in e.Args)
            {
                if (File.Exists(arg) &&
                    (string.Equals(Path.GetExtension(arg), ".pdf", StringComparison.OrdinalIgnoreCase) ||
                     Services.PptxPresentationService.IsPresentationFile(arg)))
                {
                    await _mainViewModel.OpenFileAsync(arg);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"OnStartup Exception: {ex}");
            string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StudySuit_crash.log");
            File.WriteAllText(logPath, ex.ToString());
            System.Windows.MessageBox.Show($"Startup error: {ex.Message}\n\nCheck {logPath} for details.", "InkWeaver Startup Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log($"OnExit called with ApplicationExitCode={e.ApplicationExitCode}");
        _mainViewModel?.Dispose();
        base.OnExit(e);
    }

    private static void ApplyTheme(bool isDark)
    {
        ApplyPersonalisation(isDark ? Models.AppThemeMode.Dark : Models.AppThemeMode.Light, syncAccentWithSystem: true, customAccentHex: string.Empty, adaptWebViews: true);
    }

    public static void ApplyPersonalisation(
        Models.AppThemeMode themeMode,
        bool syncAccentWithSystem,
        string customAccentHex,
        bool adaptWebViews = true,
        Window? targetWindow = null)
    {
        ApplicationTheme targetTheme;
        if (themeMode == AppThemeMode.System)
        {
            var sysTheme = ApplicationThemeManager.GetSystemTheme();
            targetTheme = sysTheme == SystemTheme.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;
        }
        else
        {
            targetTheme = themeMode == AppThemeMode.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;
        }

        // Apply theme mode to WPF-UI (do not let WPF-UI automatically overwrite our custom tuned accents)
        ApplicationThemeManager.Apply(targetTheme, WindowBackdropType.Mica, updateAccent: false);

        // Determine base accent color
        Color baseAccent;
        if (syncAccentWithSystem)
        {
            try
            {
                baseAccent = ApplicationAccentColorManager.GetColorizationColor();
                if (baseAccent.A == 0)
                {
                    baseAccent = (Color)ColorConverter.ConvertFromString("#7C4DFF");
                }
            }
            catch
            {
                baseAccent = (Color)ColorConverter.ConvertFromString("#7C4DFF");
            }
        }
        else if (!string.IsNullOrWhiteSpace(customAccentHex))
        {
            try
            {
                baseAccent = (Color)ColorConverter.ConvertFromString(customAccentHex.Trim());
            }
            catch
            {
                baseAccent = (Color)ColorConverter.ConvertFromString("#7C4DFF");
            }
        }
        else
        {
            baseAccent = (Color)ColorConverter.ConvertFromString("#7C4DFF");
        }

        // Generate theme-synchronized accent palette:
        // In Dark Mode: vibrant and luminous variants for high contrast on black.
        // In Light Mode: deep and saturated variants for high contrast on white.
        var palette = AccentColorHelper.GeneratePalette(baseAccent, targetTheme);

        try
        {
            ApplicationAccentColorManager.Apply(palette.defaultFill, palette.secondaryFill, palette.tertiaryFill, palette.textFill);
        }
        catch { }

        // Update application-wide dynamic resources for instant real-time binding update across all controls
        UpdateGlobalAccentBrushes(palette);

        if (Current is App app && app._mainViewModel is not null)
        {
            app._mainViewModel.IsDarkTheme = targetTheme == ApplicationTheme.Dark;
        }

        // Update Mica background on all open FluentWindows (Main window and any dialogs)
        if (Current is not null)
        {
            foreach (Window window in Current.Windows)
            {
                if (window is FluentWindow fw)
                {
                    try
                    {
                        WindowBackgroundManager.UpdateBackground(fw, targetTheme, WindowBackdropType.Mica);
                    }
                    catch { }
                }
            }
        }

        if (targetWindow is FluentWindow targetFw)
        {
            try
            {
                WindowBackgroundManager.UpdateBackground(targetFw, targetTheme, WindowBackdropType.Mica);
            }
            catch { }
        }

        if (Current?.MainWindow is MainWindow mw)
        {
            mw.AnimateThemeTransition();

            if (themeMode == Models.AppThemeMode.System)
            {
                try { SystemThemeWatcher.Watch(mw, WindowBackdropType.Mica, updateAccents: syncAccentWithSystem); } catch { }
            }
            else
            {
                try { SystemThemeWatcher.UnWatch(mw); } catch { }
            }

            mw.UpdateWebViewTheme(targetTheme, adaptWebViews);
        }
    }

    private static void UpdateGlobalAccentBrushes(
        (Color defaultFill, Color secondaryFill, Color tertiaryFill, Color textFill, Color onAccentText) palette)
    {
        if (Current is null) return;

        var res = Current.Resources;

        // Colors
        res["SystemAccentColor"] = palette.defaultFill;
        res["SystemAccentColorPrimary"] = palette.defaultFill;
        res["SystemAccentColorSecondary"] = palette.secondaryFill;
        res["SystemAccentColorTertiary"] = palette.tertiaryFill;

        res["AccentFillColorDefault"] = palette.defaultFill;
        res["AccentFillColorSecondary"] = palette.secondaryFill;
        res["AccentFillColorTertiary"] = palette.tertiaryFill;
        res["AccentFillColorDisabled"] = Color.FromArgb(0x40, palette.defaultFill.R, palette.defaultFill.G, palette.defaultFill.B);

        res["AccentTextFillColorPrimary"] = palette.textFill;
        res["AccentTextFillColorSecondary"] = palette.secondaryFill;
        res["AccentTextFillColorTertiary"] = palette.tertiaryFill;

        res["TextOnAccentFillColorPrimary"] = palette.onAccentText;
        res["TextOnAccentFillColorSecondary"] = palette.onAccentText;

        // Brushes (DynamicResource targets)
        res["SystemAccentBrush"] = new SolidColorBrush(palette.defaultFill);
        res["SystemAccentColorPrimaryBrush"] = new SolidColorBrush(palette.defaultFill);
        res["SystemAccentColorSecondaryBrush"] = new SolidColorBrush(palette.secondaryFill);
        res["SystemAccentColorTertiaryBrush"] = new SolidColorBrush(palette.tertiaryFill);

        res["AccentFillColorDefaultBrush"] = new SolidColorBrush(palette.defaultFill);
        res["AccentFillColorSecondaryBrush"] = new SolidColorBrush(palette.secondaryFill);
        res["AccentFillColorTertiaryBrush"] = new SolidColorBrush(palette.tertiaryFill);
        res["AccentFillColorDisabledBrush"] = new SolidColorBrush(Color.FromArgb(0x40, palette.defaultFill.R, palette.defaultFill.G, palette.defaultFill.B));

        res["AccentTextFillColorPrimaryBrush"] = new SolidColorBrush(palette.textFill);
        res["AccentTextFillColorSecondaryBrush"] = new SolidColorBrush(palette.secondaryFill);
        res["AccentTextFillColorTertiaryBrush"] = new SolidColorBrush(palette.tertiaryFill);

        res["TextOnAccentFillColorPrimaryBrush"] = new SolidColorBrush(palette.onAccentText);
        res["TextOnAccentFillColorSecondaryBrush"] = new SolidColorBrush(palette.onAccentText);
    }
}
