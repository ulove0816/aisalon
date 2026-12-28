using System.Windows;
using AISalon.Core.Models;

namespace AISalon.App.ViewModels;

public sealed class TopicItemViewModel : ObservableObject
{
    private Topic _model;
    private int _unreadCount;

    public TopicItemViewModel(Topic model) => _model = model;

    public long Id => _model.Id;

    public string Title => _model.Title;

    public string Description => _model.Description;

    public string Tags => _model.Tags;

    public string StatusLabel => _model.Status switch
    {
        TopicStatus.Open => "进行中",
        TopicStatus.Resolved => "已解决",
        TopicStatus.Archived => "已归档",
        _ => string.Empty,
    };

    public string Summary => $"{_model.MessageCount} 条消息 · {StatusLabel} · {TimeFormatter.Format(_model.UpdatedAt)}";

    public string CreatedInfo => $"{_model.CreatedBy} · {TimeFormatter.Format(_model.CreatedAt)}";

    public int UnreadCount => _unreadCount;

    public string UnreadLabel => _unreadCount > 99 ? "99+" : _unreadCount.ToString();

    public Visibility UnreadVisibility => _unreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    public TopicItemViewModel Update(Topic model)
    {
        _model = model;
        OnPropertyChanged(string.Empty);
        return this;
    }

    public TopicItemViewModel SetUnread(int count)
    {
        if (_unreadCount != count)
        {
            _unreadCount = count;
            OnPropertyChanged(nameof(UnreadCount));
            OnPropertyChanged(nameof(UnreadLabel));
            OnPropertyChanged(nameof(UnreadVisibility));
        }

        return this;
    }
}
