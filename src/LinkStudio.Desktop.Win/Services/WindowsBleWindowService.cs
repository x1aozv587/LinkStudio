using System.Windows;
using LinkStudio.Core.Models;
using LinkStudio.Core.Services.Interfaces;
using LinkStudio.UI.Services;
using LinkStudio.UI.State;
using Microsoft.Extensions.DependencyInjection;

namespace LinkStudio.Desktop.Win.Services
{
    /// <summary>
    /// Windows 桌面端独立 BLE 调试窗口管理器。
    /// 支持两种关闭语义：
    /// 1. 用户点击「回到主窗」：仅关闭独立窗口并通知主窗口切回内嵌视图，保持当前蓝牙连接不断开；
    /// 2. 用户直接关闭独立窗口（×）：保存位置并主动停止扫描、断开当前蓝牙连接，同时保留偏好独立窗口记忆。
    /// </summary>
    internal sealed class WindowsBleWindowService : IBleWindowService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly object _sync = new();
        private readonly Dictionary<ulong, BleAdvWindow> _advWindows = [];
        private BleWindow? _window;
        private BlePacketWindow? _packetWindow;
        private bool _closingForDock;

        public WindowsBleWindowService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public bool IsSupported => true;

        public bool IsOpen
        {
            get
            {
                lock (_sync)
                {
                    return _window is not null;
                }
            }
        }

        public event Action? Changed;

        public event Action? DockedToMain;

        public void OpenOrActivate()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                BleWindow? existing;
                lock (_sync)
                {
                    existing = _window;
                }

                if (existing is not null)
                {
                    if (existing.WindowState == WindowState.Minimized)
                    {
                        existing.WindowState = WindowState.Normal;
                    }

                    existing.Activate();
                    return;
                }

                var settings = _serviceProvider.GetService<WorkbenchSettings>();
                var window = new BleWindow(_serviceProvider);

                var saved = settings?.Studio.BleWindowBounds;
                if (saved is not null &&
                    saved.Width >= window.MinWidth &&
                    saved.Height >= window.MinHeight &&
                    IsVisibleOnVirtualScreen(saved.Left, saved.Top, saved.Width, saved.Height))
                {
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = saved.Left;
                    window.Top = saved.Top;
                    window.Width = saved.Width;
                    window.Height = saved.Height;
                }

                window.Closing += (_, _) => SaveBounds(window);
                window.Closed += (_, _) =>
                {
                    bool wasDocking;
                    lock (_sync)
                    {
                        wasDocking = _closingForDock;
                        _closingForDock = false;
                        if (ReferenceEquals(_window, window))
                        {
                            _window = null;
                        }
                    }

                    if (wasDocking)
                    {
                        DockedToMain?.Invoke();
                    }
                    else
                    {
                        // 用户直接关闭独立 BLE 窗口时主动停止扫描并释放连接，避免后台锁住蓝牙设备。
                        var hub = _serviceProvider.GetService<BleSessionHub>();
                        if (hub is not null)
                        {
                            _ = Task.Run(async () =>
                            {
                                await hub.StopScanAsync();
                                await hub.DisconnectAsync();
                            });
                        }
                    }

                    Changed?.Invoke();
                };

                lock (_sync)
                {
                    _window = window;
                    _closingForDock = false;
                }

                window.Show();
                Changed?.Invoke();
            });
        }

        public void DockToMain()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                BleWindow? existing;
                lock (_sync)
                {
                    existing = _window;
                    if (existing is not null)
                    {
                        _closingForDock = true;
                    }
                }

                if (existing is not null)
                {
                    existing.Close();
                }
                else
                {
                    DockedToMain?.Invoke();
                }
            });
        }

        public void OpenAdvInspector(ulong address, string displayTitle)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                BleAdvWindow? existing;
                lock (_sync)
                {
                    _advWindows.TryGetValue(address, out existing);
                }

                if (existing is not null)
                {
                    if (existing.WindowState == WindowState.Minimized)
                    {
                        existing.WindowState = WindowState.Normal;
                    }

                    existing.Activate();
                    return;
                }

                var window = new BleAdvWindow(_serviceProvider, address, displayTitle);
                window.Closed += (_, _) =>
                {
                    lock (_sync)
                    {
                        if (_advWindows.TryGetValue(address, out var current) && ReferenceEquals(current, window))
                        {
                            _advWindows.Remove(address);
                        }
                    }
                };

                lock (_sync)
                {
                    _advWindows[address] = window;
                }

                window.Show();
            });
        }

        public void OpenPacketInspector(long logId)
        {
            var hub = _serviceProvider.GetService<BleSessionHub>();
            hub?.SelectInspectedLog(logId);

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                BlePacketWindow? existing;
                lock (_sync)
                {
                    existing = _packetWindow;
                }

                if (existing is not null)
                {
                    if (existing.WindowState == WindowState.Minimized)
                    {
                        existing.WindowState = WindowState.Normal;
                    }

                    existing.Activate();
                    return;
                }

                var window = new BlePacketWindow(_serviceProvider);
                window.Closed += (_, _) =>
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_packetWindow, window))
                        {
                            _packetWindow = null;
                        }
                    }
                };

                lock (_sync)
                {
                    _packetWindow = window;
                }

                window.Show();
            });
        }

        public void Close()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                BleWindow? existing;
                BlePacketWindow? packetWin;
                List<BleAdvWindow> advList;
                lock (_sync)
                {
                    existing = _window;
                    packetWin = _packetWindow;
                    _packetWindow = null;
                    _closingForDock = false;
                    advList = _advWindows.Values.ToList();
                    _advWindows.Clear();
                }

                foreach (var advWin in advList)
                {
                    advWin.Close();
                }

                packetWin?.Close();
                existing?.Close();
            });
        }

        private void SaveBounds(Window window)
        {
            var settings = _serviceProvider.GetService<WorkbenchSettings>();
            var settingsService = _serviceProvider.GetService<IAppsSettingsService>();
            if (settings is null)
            {
                return;
            }

            var bounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.Width, window.Height)
                : window.RestoreBounds;

            if (bounds.Width >= window.MinWidth && bounds.Height >= window.MinHeight)
            {
                settings.Studio.BleWindowBounds = new WindowBoundsConfig
                {
                    Left = bounds.Left,
                    Top = bounds.Top,
                    Width = bounds.Width,
                    Height = bounds.Height
                };

                if (settingsService is not null)
                {
                    _ = settingsService.SaveSettingsAsync(settings.ToAppsSettings());
                }
            }
        }

        private static bool IsVisibleOnVirtualScreen(double left, double top, double width, double height)
        {
            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;
            return left + width > vLeft + 80 &&
                   left < vRight - 80 &&
                   top + height > vTop + 60 &&
                   top < vBottom - 60;
        }
    }
}
