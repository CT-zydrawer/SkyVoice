using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SkyVoice.Views;
using SkyVoice.Service;

namespace SkyVoice
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            KeyDown += MainWindow_KeyDown;
            KeyUp += MainWindow_KeyUp;
            Closing += MainWindow_Closing;

            // [记忆] 恢复窗口尺寸与位置
            SkyVoice.Core.ClientConfig config = ClientService.Config;
            Width = config.WindowWidth;
            Height = config.WindowHeight;
            if (!double.IsNaN(config.WindowLeft) && !double.IsNaN(config.WindowTop))
            {
                Position = new Avalonia.PixelPoint((int)config.WindowLeft, (int)config.WindowTop);
            }

            // 启动时默认进入主页
            NavigateToPage(() => new Views.MainPage());
            SelectNav(MainPageBtn);
        }

        /// <summary>[记忆] 关闭时保存窗口尺寸/位置并通知服务端断开。</summary>
        private void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
        {
            _ = ClientService.Client.NotifyServerDisconnectAsync();
            SkyVoice.Core.ClientConfig config = ClientService.Config;
            if (WindowState == WindowState.Normal)
            {
                config.WindowWidth = Width;
                config.WindowHeight = Height;
                config.WindowLeft = Position.X;
                config.WindowTop = Position.Y;
                config.Save();
            }
        }

        private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
        {
            // 空格键 PTT：焦点在文本框时不触发按下（避免打字误触），松开始终清理
            if (e.Key == Key.Space && FocusManager?.GetFocusedElement() is not TextBox)
            {
                ClientService.Client.SetPttHeld(true);
            }
        }

        private void MainWindow_KeyUp(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Space)
            {
                ClientService.Client.SetPttHeld(false);
            }
        }
        private const int MAX_CACHED_PAGES = 3;
        private readonly Dictionary<string, UserControl> _pageCache = new Dictionary<string, UserControl>();
        private readonly List<string> _pageHistory = new List<string>();
        public void NavigateToPage<T>(Func<T> factory) where T : UserControl
        {
            string pageKey = typeof(T).FullName!;

            // 如果页面已经在缓存中
            if (_pageCache.TryGetValue(pageKey, out var existingPage))
            {
                // 把它从历史记录中移除，并重新推入队尾（更新活跃度）
                _pageHistory.Remove(pageKey);
                _pageHistory.Add(pageKey);

                ContentArea.Content = existingPage;
                return;
            }

            // 如果缓存满了，淘汰掉最早打开的页面
            if (_pageCache.Count >= MAX_CACHED_PAGES)
            {
                string oldestPageKey = _pageHistory[0];
                _pageHistory.RemoveAt(0);

                if (_pageCache.TryGetValue(oldestPageKey, out var pageToDispose))
                {
                    _pageCache.Remove(oldestPageKey);
                    //辅助GC，清空页面的内容和数据上下文，断开与UI的连接
                    pageToDispose.Content = null;
                    pageToDispose.DataContext = null;
                    // 调用 IDisposable.Dispose() 来释放资源，如果页面实现了这个接口
                    if (pageToDispose is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
            }

            // 创建新页面，加入缓存和历史记录
            T newPage = factory();
            _pageCache[pageKey] = newPage;
            _pageHistory.Add(pageKey);

            ContentArea.Content = newPage;
        }

        /// <summary>切换侧边导航高亮（选中态 + 左侧指示条）。</summary>
        private void SelectNav(Button selected)
        {
            SelectNavItem(MainPageBtn, MainInd, selected == MainPageBtn);
            SelectNavItem(SettingPageBtn, SettingInd, selected == SettingPageBtn);
            SelectNavItem(AboutPageBtn, AboutInd, selected == AboutPageBtn);
        }

        private static void SelectNavItem(Button btn, Avalonia.Controls.Border indicator, bool selected)
        {
            btn.Classes.Set("selected", selected);
            indicator.IsVisible = selected;
        }

        private void MainPageBtn_Click(object? sender, RoutedEventArgs e)
        {
            NavigateToPage(() => new Views.MainPage());
            SelectNav(MainPageBtn);
        }

        private void SettingPageBtn_Click(object? sender, RoutedEventArgs e)
        {
            NavigateToPage((()=>new Views.SettingPage()));
            SelectNav(SettingPageBtn);
        }

        private void AboutPageBtn_Click(object? sender, RoutedEventArgs e)
        {
            NavigateToPage((()=>new Views.AboutPage()));
            SelectNav(AboutPageBtn);
        }
    }
}
