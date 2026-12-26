using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;

namespace Easydict.WinUI.Services;

/// <summary>
/// Sets transparent window icons in packaged and unpackaged WinUI3 applications.
/// Falls back to the embedded application icon or its file if the asset is unavailable.
/// </summary>
public static class WindowIconService
{
    /// <summary>
    /// Uses the unplated icon matching the window theme, with application icon fallbacks.
    /// </summary>
    /// <param name="appWindow">The AppWindow instance to set the icon for.</param>
    public static void SetWindowIcon(AppWindow? appWindow)
    {
        if (appWindow == null)
        {
            System.Diagnostics.Debug.WriteLine("[Icon] AppWindow is null, cannot set icon");
            return;
        }

        try
        {
            // The bundled tray-icon palette is also available for the app window
            // and taskbar. Default keeps the existing themed unplated app icon.
            var selectedIcon = TrayIconCatalog.Normalize(SettingsService.Instance.AppIconId);
            var selectedPath = selectedIcon == TrayIconCatalog.DefaultId
                ? null
                : TrayIconCatalog.ResolveExistingPath(selectedIcon, dark: ThemedIconService.IsWindowDark);
            if (!string.IsNullOrEmpty(selectedPath) && File.Exists(selectedPath))
            {
                appWindow.SetIcon(selectedPath);
                return;
            }

            var windowIconPath = ThemedIconService.WindowIconPath;
            if (File.Exists(windowIconPath))
            {
                appWindow.SetIcon(windowIconPath);
                return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Icon] Failed to load unplated icon: {ex.Message}");
        }

        try
        {
            // Fall back to the embedded application icon.
            var iconId = GetEmbeddedIconId();
            if (iconId != null)
            {
                appWindow.SetIcon(iconId.Value);
                System.Diagnostics.Debug.WriteLine("[Icon] Successfully set icon from embedded resource");
                return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Icon] Failed to load embedded icon: {ex.Message}");
        }

        try
        {
            // Fallback path: Try to load icon from file
            SetIconFromFile(appWindow);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Icon] Failed to load icon from file: {ex.Message}");
            // Continue without icon - non-critical failure
        }
    }

    /// <summary>
    /// Load icon from embedded resource using Win32 API.
    /// Returns IconId if successful, null otherwise.
    /// </summary>
    private static Microsoft.UI.IconId? GetEmbeddedIconId()
    {
        try
        {
            // Get handle to current module (the EXE)
            var hModule = NativeMethods.GetModuleHandle(null);
            if (hModule == IntPtr.Zero)
            {
                System.Diagnostics.Debug.WriteLine("[Icon] GetModuleHandle returned null");
                return null;
            }

            const int CustomIconResourceId = 1;      // MSBuild embeds ApplicationIcon as resource ID 1
            const int IDI_APPLICATION = 32512;        // System default app icon (fallback)

            // Try custom application icon first
            var hIcon = NativeMethods.LoadIcon(hModule, CustomIconResourceId);
            if (hIcon == IntPtr.Zero)
            {
                System.Diagnostics.Debug.WriteLine("[Icon] LoadIcon returned null for resource ID 1 (custom icon). Falling back to IDI_APPLICATION (32512).");
                hIcon = NativeMethods.LoadIcon(hModule, IDI_APPLICATION);
            }

            if (hIcon == IntPtr.Zero)
            {
                System.Diagnostics.Debug.WriteLine("[Icon] LoadIcon failed for both custom icon (1) and IDI_APPLICATION (32512)");
                return null;
            }

            // Convert HICON to IconId using WinUI3 interop
            var iconId = Microsoft.UI.Win32Interop.GetIconIdFromIcon(hIcon);
            return iconId;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Icon] Exception in GetEmbeddedIconId: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Fallback method to load icon from AppIcon.ico file.
    /// This file is generated and copied by the build process.
    /// </summary>
    private static void SetIconFromFile(AppWindow appWindow)
    {
        const string iconFileName = "AppIcon.ico";
        var iconPath = Path.Combine(AppContext.BaseDirectory, iconFileName);

        if (!File.Exists(iconPath))
        {
            System.Diagnostics.Debug.WriteLine($"[Icon] Icon file not found at: {iconPath}");
            return;
        }

        appWindow.SetIcon(iconPath);
        System.Diagnostics.Debug.WriteLine($"[Icon] Successfully set icon from file: {iconPath}");
    }

    /// <summary>
    /// Win32 interop methods for loading icons from resources.
    /// </summary>
    private static class NativeMethods
    {
        /// <summary>
        /// Retrieves a module handle for the specified module.
        /// </summary>
        /// <param name="lpModuleName">
        /// The name of the loaded module (DLL or EXE).
        /// If null, returns handle to the current process's executable.
        /// </param>
        /// <returns>Handle to the module, or IntPtr.Zero on failure.</returns>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string? lpModuleName);

        /// <summary>
        /// Loads an icon resource from the specified module.
        /// </summary>
        /// <param name="hInstance">Handle to the module containing the icon.</param>
        /// <param name="lpIconName">
        /// The icon resource ID.
        /// For custom application icon (ApplicationIcon in .csproj), use 1.
        /// 32512 (IDI_APPLICATION) is the system default icon and can be used as a fallback.
        /// </param>
        /// <returns>Handle to the icon, or IntPtr.Zero on failure.</returns>
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadIcon(IntPtr hInstance, int lpIconName);
    }
}
