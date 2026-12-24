using System.Windows;
using LinkStudio.Core.Models;
using LinkStudio.UI.Services;
using LinkStudio.UI.State;
using Microsoft.Extensions.DependencyInjection;

namespace LinkStudio.Desktop.Win.Services
{
    /// <summary>
    /// Windows 桌面端独立预设发送窗口管理器。
    /// </summary>
    internal sealed class WindowsPresetWindowService : IPresetWindowService
    {
        private readonly IServiceProvider _serviceProvider;
        private PresetWindow? _window;

        public WindowsPresetWindowService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public bool IsSupported => true;

        public void OpenOrActivate()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                if (_window is not null)
                {
                    if (_window.WindowState == WindowState.Minimized)
                    {
                        _window.WindowState = WindowState.Normal;
                    }

                    _window.Activate();
                    return;
                }

                var settings = _serviceProvider.GetService<WorkbenchSettings>();
                var window = new PresetWindow(_serviceProvider);
                RestoreBounds(window, settings?.Studio.PresetWindowBounds);

                void CaptureBounds(bool notifySave)
                {
                    if (settings is null || !window.IsLoaded)
                    {
                        return;
                    }

                    var rect = window.WindowState == WindowState.Normal
                        ? new Rect(window.Left, window.Top, window.Width, window.Height)
                        : window.RestoreBounds;
                    if (rect.Width >= window.MinWidth && rect.Height >= window.MinHeight &&
                        !double.IsNaN(rect.Left) && !double.IsNaN(rect.Top))
                    {
                        settings.Studio.PresetWindowBounds = new WindowBoundsConfig
                        {
                            Left = Math.Round(rect.Left),
                            Top = Math.Round(rect.Top),
                            Width = Math.Round(rect.Width),
                            Height = Math.Round(rect.Height)
                        };
                        if (notifySave)
                        {
                            settings.NotifyChanged();
                        }
                    }
                }

                window.LocationChanged += (_, _) => CaptureBounds(notifySave: false);
                window.SizeChanged += (_, _) => CaptureBounds(notifySave: false);
                window.Closing += (_, _) => CaptureBounds(notifySave: true);
                window.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_window, window))
                    {
                        _window = null;
                    }
                };

                _window = window;
                window.Show();
                window.Activate();
            });
        }

        private static void RestoreBounds(Window window, WindowBoundsConfig? saved)
        {
            if (saved is null)
            {
                return;
            }

            if (saved.Width >= window.MinWidth && saved.Width <= SystemParameters.VirtualScreenWidth)
            {
                window.Width = saved.Width;
            }

            if (saved.Height >= window.MinHeight && saved.Height <= SystemParameters.VirtualScreenHeight)
            {
                window.Height = saved.Height;
            }

            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;

            if (saved.Left >= vLeft - 40 && saved.Left <= vRight - 160 &&
                saved.Top >= vTop - 20 && saved.Top <= vBottom - 100)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = saved.Left;
                window.Top = saved.Top;
            }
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
                var window = _window;
                _window = null;
                window?.Close();
            });
        }
    }
}
