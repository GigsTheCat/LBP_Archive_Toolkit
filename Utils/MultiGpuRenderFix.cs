using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Mitigates WPF's D3D9On12 / cross-adapter unmanaged memory leak (dotnet/wpf#7704)
    /// when a window is opened on or moved onto a monitor driven by an integrated GPU
    /// (e.g., Intel UHD/Iris or a secondary iGPU alongside a discrete NVIDIA/AMD GPU).
    /// Uses RenderMode.SoftwareOnly while on the iGPU/secondary adapter and restores
    /// RenderMode.Default on the primary discrete GPU.
    /// </summary>
    public static class MultiGpuRenderFix
    {
        private static readonly ConditionalWeakTable<Window, object> HookedWindows = new();

        internal static bool IsApplied(Window window) => HookedWindows.TryGetValue(window, out _);

        private const int MONITOR_DEFAULTTONEAREST = 0x00000002;
        private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
        private const int DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;

        public static void EnsureApplied(Window? window)
        {
            if (window == null) return;
            if (!HookedWindows.TryAdd(window, new object())) return;

            IntPtr lastMonitor = IntPtr.Zero;
            RenderMode? lastDesiredMode = null;

            void UpdateRenderMode()
            {
                try
                {
                    var handle = new WindowInteropHelper(window).Handle;
                    if (handle == IntPtr.Zero) return;

                    if ((PresentationSource.FromVisual(window) as HwndSource ?? HwndSource.FromHwnd(handle)) is not HwndSource hwndSource ||
                        hwndSource.IsDisposed ||
                        hwndSource.CompositionTarget is not HwndTarget hwndTarget)
                    {
                        return;
                    }

                    IntPtr hMonitor = MonitorFromWindow(handle, MONITOR_DEFAULTTONEAREST);
                    if (hMonitor == IntPtr.Zero) return;

                    RenderMode desiredMode;
                    if (hMonitor == lastMonitor && lastDesiredMode.HasValue)
                    {
                        desiredMode = lastDesiredMode.Value;
                    }
                    else
                    {
                        desiredMode = ShouldUseSoftwareRendering(hMonitor)
                            ? RenderMode.SoftwareOnly
                            : RenderMode.Default;
                        lastMonitor = hMonitor;
                        lastDesiredMode = desiredMode;
                    }

                    if (hwndTarget.RenderMode != desiredMode)
                    {
                        hwndTarget.RenderMode = desiredMode;
                    }
                }
                catch
                {
                    // Non-fatal: leave default render mode if display query fails
                }
            }

            void OnSourceInitialized(object? s, EventArgs e) => UpdateRenderMode();
            void OnLoaded(object? s, RoutedEventArgs e) => UpdateRenderMode();
            void OnLocationChanged(object? s, EventArgs e) => UpdateRenderMode();
            void OnSizeChanged(object? s, SizeChangedEventArgs e) => UpdateRenderMode();
            void OnClosed(object? s, EventArgs e)
            {
                window.SourceInitialized -= OnSourceInitialized;
                window.Loaded -= OnLoaded;
                window.LocationChanged -= OnLocationChanged;
                window.SizeChanged -= OnSizeChanged;
                window.Closed -= OnClosed;
            }

            window.SourceInitialized += OnSourceInitialized;
            window.Loaded += OnLoaded;
            window.LocationChanged += OnLocationChanged;
            window.SizeChanged += OnSizeChanged;
            window.Closed += OnClosed;

            // If the window already has an HWND (e.g. attached on Loaded), apply immediately
            if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            {
                UpdateRenderMode();
            }
        }

        private static bool ShouldUseSoftwareRendering(IntPtr hMonitor)
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = string.Empty };
            if (!GetMonitorInfo(hMonitor, ref mi) || string.IsNullOrEmpty(mi.szDevice))
            {
                return false;
            }

            string? primaryAdapterKey = null;
            string? currentAdapterKey = null;
            string? currentAdapterName = null;

            var dd = new DISPLAY_DEVICE
            {
                cb = Marshal.SizeOf<DISPLAY_DEVICE>(),
                DeviceName = string.Empty,
                DeviceString = string.Empty,
                DeviceID = string.Empty,
                DeviceKey = string.Empty
            };

            for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++)
            {
                if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0)
                {
                    string adapterKey = GetAdapterKey(dd.DeviceID, dd.DeviceString);

                    if ((dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
                    {
                        primaryAdapterKey = adapterKey;
                    }

                    if (string.Equals(dd.DeviceName, mi.szDevice, StringComparison.OrdinalIgnoreCase))
                    {
                        currentAdapterKey = adapterKey;
                        currentAdapterName = dd.DeviceString;
                    }
                }

                dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
            }

            if (string.IsNullOrEmpty(currentAdapterKey))
            {
                return false;
            }

            // Force software rendering when:
            // 1. The monitor is on an Intel GPU (known D3D9On12 leak in dotnet/wpf#7704), OR
            // 2. The monitor is on a different GPU adapter than the primary display (e.g., iGPU vs RTX 4090).
            bool isIntel = !string.IsNullOrEmpty(currentAdapterName) &&
                           currentAdapterName.Contains("Intel", StringComparison.OrdinalIgnoreCase);

            bool isSecondaryAdapter = !string.IsNullOrEmpty(primaryAdapterKey) &&
                                      !string.Equals(currentAdapterKey, primaryAdapterKey, StringComparison.OrdinalIgnoreCase);

            return isIntel || isSecondaryAdapter;
        }

        private static string GetAdapterKey(string? deviceId, string? deviceString)
        {
            if (!string.IsNullOrEmpty(deviceId))
            {
                int subsysIdx = deviceId.IndexOf("&SUBSYS", StringComparison.OrdinalIgnoreCase);
                return subsysIdx > 0 ? deviceId[..subsysIdx] : deviceId;
            }
            return deviceString ?? string.Empty;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }
    }
}