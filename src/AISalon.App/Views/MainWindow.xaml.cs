using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AISalon.App.ViewModels;

namespace AISalon.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _stickToBottom = true;

    // 首次显示窗口时就要停在最新一条：主窗口构造时初始消息已经加载完，错过了 TopicMessagesLoaded。
    private bool _scrollToLatestOnShow = true;
    private int _pendingNewMessages;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.MessageAppended += OnMessageAppended;
        _viewModel.TopicMessagesLoaded += OnTopicMessagesLoaded;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (Application.Current is App { IsExiting: false })
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void OnMessagesScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _stickToBottom = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 8;
        if (_stickToBottom)
        {
            SetPendingNewMessages(0);
        }
    }

    private void OnMessageAppended(object? sender, MessageItemViewModel item)
    {
        // 阅读模式的滚动跟随由 MessageReader 自己处理。
        if (_viewModel.IsReadingMode)
        {
            return;
        }

        if (_stickToBottom)
        {
            MessageList.ScrollIntoView(item);
            SetPendingNewMessages(0);
        }
        else
        {
            SetPendingNewMessages(_pendingNewMessages + 1);
        }
    }

    private void OnTopicMessagesLoaded(object? sender, EventArgs e)
    {
        _stickToBottom = true;
        SetPendingNewMessages(0);

        // 窗口还在托盘里时布局没有尺寸，这次滚动不会生效，留到窗口显示时再做。
        _scrollToLatestOnShow = !IsVisible;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ScrollToLastMessage));
    }

    private void OnWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var visible = e.NewValue is true;
        _viewModel.IsWindowVisible = visible;
        if (!visible)
        {
            return;
        }

        _viewModel.NotifyWindowShown();

        if (_scrollToLatestOnShow)
        {
            _scrollToLatestOnShow = false;
            _stickToBottom = true;
            SetPendingNewMessages(0);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ScrollToLastMessage));
        }
    }

    private void OnNewMessageHintClick(object sender, RoutedEventArgs e)
    {
        SetPendingNewMessages(0);
        _stickToBottom = true;
        ScrollToLastMessage();
    }

    private void OnNewTopicOverlayIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            NewTopicTitleBox.Focus();
        }
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedTopic is null)
        {
            MessageBox.Show(this, "请先选择一个主题。", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var initialFileName = BuildExportFileName(_viewModel.SelectedTopic.Title, ".md");
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出当前主题",
            Filter = "Markdown 文件 (*.md)|*.md|HTML 文件 (*.html)|*.html",
            DefaultExt = ".md",
            FilterIndex = 1,
            AddExtension = true,
            FileName = initialFileName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var (path, isHtml) = ResolveExportTarget(
            dialog.FileName,
            dialog.FilterIndex,
            System.IO.Path.GetFileNameWithoutExtension(initialFileName));

        try
        {
            if (isHtml)
            {
                _viewModel.ExportSelectedTopicHtml(path);
            }
            else
            {
                _viewModel.ExportSelectedTopicMarkdown(path);
            }

            AppLog.Write($"已导出主题 {_viewModel.SelectedTopic.Title} 到 {path}");
            MessageBox.Show(this, $"已导出到：\n{path}", "导出", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppLog.Write($"导出失败：{ex}");
            MessageBox.Show(this, $"导出失败：{ex.Message}", "导出", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>决定最终落盘路径与是否 HTML：文件名仍是默认主干时随下拉类型走，用户改过文件名则优先认输入的扩展名。</summary>
    public static (string Path, bool IsHtml) ResolveExportTarget(string selectedPath, int filterIndex, string initialBase)
    {
        var enteredBase = System.IO.Path.GetFileNameWithoutExtension(System.IO.Path.GetFileName(selectedPath));
        var extension = System.IO.Path.GetExtension(selectedPath);

        if (enteredBase.Equals(initialBase, StringComparison.OrdinalIgnoreCase))
        {
            var byFilterHtml = filterIndex == 2;
            return (System.IO.Path.ChangeExtension(selectedPath, byFilterHtml ? ".html" : ".md"), byFilterHtml);
        }

        if (extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            return (selectedPath, true);
        }

        if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            return (selectedPath, false);
        }

        var fallbackHtml = filterIndex == 2;
        return (System.IO.Path.ChangeExtension(selectedPath, fallbackHtml ? ".html" : ".md"), fallbackHtml);
    }

    private static string BuildExportFileName(string title, string extension)
    {
        var characters = title.ToCharArray();
        foreach (var invalid in System.IO.Path.GetInvalidFileNameChars())
        {
            for (var index = 0; index < characters.Length; index++)
            {
                if (characters[index] == invalid)
                {
                    characters[index] = '_';
                }
            }
        }

        var clean = new string(characters).Trim();
        if (clean.Length > 60)
        {
            clean = clean[..60];
        }

        return clean.Length == 0 ? $"AISalon-export{extension}" : $"AISalon-{clean}{extension}";
    }

    private void ScrollToLastMessage()
    {
        if (MessageList.Items.Count > 0)
        {
            MessageList.ScrollIntoView(MessageList.Items[MessageList.Items.Count - 1]);
        }
    }

    private void SetPendingNewMessages(int count)
    {
        _pendingNewMessages = count;
        NewMessageHint.Visibility = count > 0 && !_viewModel.IsReadingMode ? Visibility.Visible : Visibility.Collapsed;
        if (count > 0)
        {
            NewMessageHint.Content = $"↓ 有 {count} 条新消息";
        }
    }
}
