using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AISalon.App.ViewModels;
using H.NotifyIcon;

namespace AISalon.App.Tray;

public sealed class TrayIconController : IDisposable
{
    private readonly TaskbarIcon _icon;

    public TrayIconController(Action showWindow, Action newTopic, Action exit)
    {
        var showItem = new MenuItem { Header = "显示主窗口" };
        showItem.Click += (_, _) => showWindow();

        var newTopicItem = new MenuItem { Header = "新建主题" };
        newTopicItem.Click += (_, _) => newTopic();

        var exitItem = new MenuItem { Header = "退出" };
        exitItem.Click += (_, _) => exit();

        var menu = new ContextMenu();
        menu.Items.Add(showItem);
        menu.Items.Add(newTopicItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);

        _icon = new TaskbarIcon
        {
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Assets/aisalon.ico")),
            ToolTipText = "AISalon · AI 留言板",
            ContextMenu = menu,
            LeftClickCommand = new RelayCommand(_ => showWindow()),
            NoLeftClickDelay = true,
        };

        // 宿主要承载本地服务，不启用效率模式。
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    public void SetToolTip(string text) => _icon.ToolTipText = text;

    public void ShowNotification(string title, string message) =>
        _icon.ShowNotification(title, message, H.NotifyIcon.Core.NotificationIcon.Info);

    public void Dispose() => _icon.Dispose();
}
