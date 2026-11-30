using Photino.NET;

namespace Yadbc.Host.Hosting;

public static class DesktopWindow
{
    static PhotinoWindow? _window;

    /// <summary>Closes the window as if the user did (restarting into an update); false when there's none.</summary>
    public static bool Close()
    {
        if (_window is not { } window) return false;
        window.Close();
        return true;
    }

    /// <summary>
    /// The OS's Save dialog over the window. Null when there's no window (headless: the UI asks for a
    /// typed path instead) or the user cancelled — <paramref name="hasWindow"/> tells which.
    /// </summary>
    public static async Task<(bool hasWindow, string? path)> ChooseSaveFileAsync(string title, string suggestedName, string filterName, string extension)
    {
        if (_window is not { } window) return (false, null);
        if (OperatingSystem.IsWindows())
            return (true, await WindowsSaveDialog.ShowAsync(window.WindowHandle, title, suggestedName, filterName, extension));
        // Photino's dialog can't pre-fill a name, and needs a folder that exists (a file path shows nothing).
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var path = await window.ShowSaveFileAsync(title, Directory.Exists(folder) ? folder : null, [(filterName, [$"*{extension}"])]);
        if (string.IsNullOrWhiteSpace(path)) return (true, null);
        // Some platforms hand back the name without the filter's extension.
        return (true, Path.HasExtension(path) ? path : path + extension);
    }

    public static void Run(string url)
    {
        var window = _window = new PhotinoWindow()
            // Photino logs every call, including Load(url) with the per-launch token in it.
            .SetLogVerbosity(0)
            .SetTitle("yadbc")
            // Title bar and taskbar; without it Windows shows the generic window icon. GTK takes the PNG.
            .SetIconFile(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "yadbc.ico" : "yadbc.png"))
            .SetUseOsDefaultSize(false)
            .SetSize(1440, 900)
            .SetResizable(true)
            .SetDevToolsEnabled(Environment.GetEnvironmentVariable("YADBC_DEV_URL") is not null)
            .Load(url);
        // First start: maximized (un-maximizing gives the centered default size).
        if (!WindowPlacement.Exists) window.Center().SetMaximized(true);
        // Where it was closed: restored once the native window exists, saved while it still does.
        window.RegisterWindowCreatedHandler((_, _) => WindowPlacement.Restore(window.WindowHandle));
        window.RegisterWindowClosingHandler((_, _) =>
        {
            WindowPlacement.Save(window.WindowHandle);
            return false; // don't cancel the close
        });

        window.WaitForClose();
        _window = null;
    }
}
