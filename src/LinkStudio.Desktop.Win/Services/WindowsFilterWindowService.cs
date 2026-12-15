using System.Windows;
using LinkStudio.UI.Services;
using LinkStudio.UI.State;
using Microsoft.Extensions.DependencyInjection;

namespace LinkStudio.Desktop.Win.Services
{
    /// <summary>
    /// Windows 桌面端独立搜索/过滤窗口管理器。
    /// 支持多开独立搜索窗口，每个窗口维护独立规则与命中缓存，主窗口退出时统一关闭。
    /// </summary>
    internal sealed class WindowsFilterWindowService : IFilterWindowService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly List<FilterWindow> _windows = [];
        private readonly object _sync = new();
        private int _sequence;

        public WindowsFilterWindowService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public bool IsSupported => true;

        public int OpenCount
        {
            get
            {
                lock (_sync)
                {
                    return _windows.Count;
                }
            }
        }

        public event Action? Changed;

        public void OpenOrActivate()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() =>
            {
                FilterWindow? latest;
                lock (_sync)
                {
                    latest = _windows.Count > 0 ? _windows[^1] : null;
                }

                if (latest is not null)
                {
                    if (latest.WindowState == WindowState.Minimized)
                    {
                        latest.WindowState = WindowState.Normal;
                    }

                    latest.Activate();
                    return;
                }

                CreateWindowOnDispatcher(null, false, false, false);
            });
        }

        public void OpenNew(string? initialPattern = null, bool isRegex = false, bool matchCase = false, bool wholeWord = false)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            dispatcher.InvokeAsync(() => CreateWindowOnDispatcher(initialPattern, isRegex, matchCase, wholeWord));
        }

        private void CreateWindowOnDispatcher(string? initialPattern, bool isRegex, bool matchCase, bool wholeWord)
        {
            var windowId = Guid.NewGuid();
            var number = ++_sequence;
            var window = new FilterWindow(_serviceProvider, windowId, number, initialPattern, isRegex, matchCase, wholeWord);

            // 轻微错位级联，避免多开搜索窗完全叠在一起。
            var offset = ((number - 1) % 6) * 28;
            var main = Application.Current?.MainWindow;
            if (main is not null && main.IsLoaded)
            {
                var baseLeft = main.WindowState == WindowState.Normal ? main.Left : main.RestoreBounds.Left;
                var baseTop = main.WindowState == WindowState.Normal ? main.Top : main.RestoreBounds.Top;
                var targetLeft = baseLeft + 60 + offset;
                var targetTop = baseTop + 56 + offset;
                if (targetLeft >= SystemParameters.VirtualScreenLeft &&
                    targetLeft <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 200 &&
                    targetTop >= SystemParameters.VirtualScreenTop &&
                    targetTop <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120)
                {
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = targetLeft;
                    window.Top = targetTop;
                }
            }

            window.Closed += (_, _) =>
            {
                lock (_sync)
                {
                    _windows.Remove(window);
                }

                _serviceProvider.GetService<TerminalSessionHub>()?.RemoveWindowCompiledRules(windowId);
                Changed?.Invoke();
            };

            lock (_sync)
            {
                _windows.Add(window);
            }

            Changed?.Invoke();
            window.Show();
            window.Activate();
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
                List<FilterWindow> snapshot;
                lock (_sync)
                {
                    snapshot = _windows.ToList();
                    _windows.Clear();
                }

                foreach (var win in snapshot)
                {
                    try
                    {
                        win.Close();
                    }
                    catch
                    {
                        // 忽略关闭过程中的重复关闭异常。
                    }
                }

                Changed?.Invoke();
            });
        }
    }
}
