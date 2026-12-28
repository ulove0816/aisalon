using System.IO;
using System.Windows;
using System.Windows.Threading;
using AISalon.App.Server;
using AISalon.App.Tray;
using AISalon.App.ViewModels;
using AISalon.App.Views;
using AISalon.Core.Events;
using AISalon.Core.Messaging;
using AISalon.Core.Models;
using AISalon.Core.Storage;

namespace AISalon.App;

public partial class App : Application
{
    private const string MutexName = @"Local\AISalon.SingleInstance";
    private const string ShowSignalName = @"Local\AISalon.ShowWindow";
    private const int DefaultPort = 5173;
    private static readonly TimeSpan NotificationQuietPeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NotificationDebounce = TimeSpan.FromMilliseconds(500);

    private Mutex? _mutex;
    private EventWaitHandle? _showSignal;
    private SalonStore? _store;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private TrayIconController? _tray;
    private SalonServer? _server;
    private IDisposable? _busSubscription;
    private DispatcherTimer? _notificationTimer;
    private Message? _latestMessage;
    private int _pendingNotifications;
    private DateTimeOffset _lastNotificationAt = DateTimeOffset.MinValue;

    public bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, MutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            SignalRunningInstance();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var databasePath = ResolveDatabasePath(e.Args);
        var port = ResolvePort(e.Args);
        AppLog.LogPath = Path.Combine(Path.GetDirectoryName(databasePath)!, "aisalon.log");
        AppLog.Write("宿主启动");

        _showSignal = new EventWaitHandle(false, EventResetMode.ManualReset, ShowSignalName);
        StartShowSignalListener();

        var bus = new SalonEventBus();
        bus.HandlerFailed = (exception, evt) => AppLog.Write($"事件订阅者处理 {evt.GetType().Name} 失败：{exception}");
        var settingsPath = Path.Combine(Path.GetDirectoryName(databasePath)!, "aisalon-settings.json");
        var settings = SalonSettings.Load(settingsPath);
        _store = new SalonStore(databasePath, bus, settings);
        var inbox = new MessageInbox(_store, bus);
        _viewModel = new MainViewModel(_store, bus, Dispatcher, port);
        _mainWindow = new MainWindow(_viewModel);
        _tray = new TrayIconController(ShowMainWindow, NewTopicFromTray, ExitApp);
        _busSubscription = bus.Subscribe(OnSalonEvent);

        var endpoint = $"http://127.0.0.1:{port}/mcp";
        if (TryStartServer(_store, bus, inbox, port))
        {
            _tray.SetToolTip($"AISalon · {endpoint}");
            _tray.ShowNotification("AISalon 已启动", $"关闭窗口会收进托盘，左键单击图标可重新打开。本地服务：{endpoint}");
        }

        // 启动后直接打开主窗口；用户关闭窗口时再收进托盘常驻。
        ShowMainWindow();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _notificationTimer?.Stop();
        _busSubscription?.Dispose();
        _tray?.Dispose();
        _server?.Dispose();
        _store?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    private void OnSalonEvent(SalonEvent evt)
    {
        if (evt is MessagePosted posted)
        {
            Dispatcher.BeginInvoke(() => NotifyNewMessage(posted.Message));
        }
    }

    private void NotifyNewMessage(Message message)
    {
        // 人类自己的发言不必提醒；窗口在前台且正在看这个主题时也不必提醒。
        if (message.Role == AuthorRole.Human || IsWatching(message.TopicId))
        {
            return;
        }

        _latestMessage = message;
        _pendingNotifications++;

        if (_notificationTimer is not null)
        {
            return;
        }

        var wait = NotificationQuietPeriod - (DateTimeOffset.UtcNow - _lastNotificationAt);
        if (wait < NotificationDebounce)
        {
            // 冷却期已过也稍等一下，把同一瞬间到达的消息并成一条。
            wait = NotificationDebounce;
        }

        _notificationTimer = new DispatcherTimer { Interval = wait };
        _notificationTimer.Tick += OnNotificationTick;
        _notificationTimer.Start();
    }

    private void OnNotificationTick(object? sender, EventArgs e)
    {
        _notificationTimer!.Stop();
        _notificationTimer = null;
        ShowPendingNotification();
    }

    private void ShowPendingNotification()
    {
        if (_pendingNotifications == 0 || _latestMessage is null)
        {
            return;
        }

        var title = _pendingNotifications == 1 ? "AISalon 新消息" : $"AISalon 有 {_pendingNotifications} 条新消息";
        _tray?.ShowNotification(title, $"{_latestMessage.Author}：{Summarize(_latestMessage.Content)}");
        _pendingNotifications = 0;
        _latestMessage = null;
        _lastNotificationAt = DateTimeOffset.UtcNow;
    }

    private bool IsWatching(long topicId) =>
        _mainWindow is { IsVisible: true, IsActive: true, WindowState: not WindowState.Minimized }
        && _viewModel?.SelectedTopic?.Id == topicId;

    private static string Summarize(string content)
    {
        var line = content.Replace("\r\n", "\n")
            .Split('\n')
            .FirstOrDefault(item => item.Trim().Length > 0)?
            .Trim() ?? string.Empty;

        return line.Length <= 60 ? line : line[..60] + "…";
    }

    private bool TryStartServer(SalonStore store, SalonEventBus bus, MessageInbox inbox, int port)
    {
        try
        {
            _server = new SalonServer(store, bus, inbox, port);
            _server.Start();
            AppLog.Write($"本地服务已启动：http://127.0.0.1:{port}");
            return true;
        }
        catch (IOException ex)
        {
            _server = null;
            AppLog.Write($"本地服务启动失败：{ex.Message}");
            _tray?.ShowNotification("本地服务启动失败", $"端口 {port} 不可用，智能体暂时无法接入。");
            return false;
        }
    }

    private static string ResolveDatabasePath(string[] args)
    {
        var index = Array.IndexOf(args, "--db");
        if (index >= 0 && index + 1 < args.Length && !string.IsNullOrWhiteSpace(args[index + 1]))
        {
            return Path.GetFullPath(args[index + 1]);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AISalon",
            "aisalon.db");
    }

    private static int ResolvePort(string[] args)
    {
        var index = Array.IndexOf(args, "--port");
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var port) && port is > 0 and < 65536)
        {
            return port;
        }

        return DefaultPort;
    }

    private static void SignalRunningInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowSignalName, out var signal))
            {
                using (signal)
                {
                    signal.Set();
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 已有实例正在退出，忽略即可。
        }
    }

    private void StartShowSignalListener()
    {
        var signal = _showSignal!;
        var thread = new Thread(() =>
        {
            while (true)
            {
                signal.WaitOne();
                signal.Reset();
                Dispatcher.BeginInvoke(ShowMainWindow);
            }
        })
        {
            IsBackground = true,
            Name = "AISalon.ShowSignal",
        };
        thread.Start();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void NewTopicFromTray()
    {
        ShowMainWindow();
        _viewModel?.OpenNewTopic();
    }

    private void ExitApp()
    {
        IsExiting = true;
        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Write($"未处理异常：{e.Exception}");
        MessageBox.Show(
            $"AISalon 发生未处理异常：{e.Exception.Message}",
            "AISalon",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
