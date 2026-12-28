using System.Windows;
using System.Windows.Media;
using AISalon.Core.Models;

namespace AISalon.App.ViewModels;

public sealed class MessageItemViewModel : ObservableObject
{
    private const int LongCharacterThreshold = 200;
    private const int LongLineThreshold = 6;
    private const int PreviewCharacterLimit = 180;
    private const int PreviewLineLimit = 5;

    private static readonly string[] AvatarColors =
    [
        "#0F766E", "#2563EB", "#7C3AED", "#C2410C",
        "#B45309", "#4D7C0F", "#0E7490", "#9333EA",
    ];

    private bool _isExpanded;

    public MessageItemViewModel(Message model)
    {
        Model = model;
        AvatarBrush = CreateAvatarBrush(model);
        IsLong = IsLongContent(model.Content);
        CollapsedContent = IsLong ? BuildPreview(model.Content) : model.Content;
        ToggleCommand = new RelayCommand(_ => IsExpanded = !IsExpanded);
    }

    public Message Model { get; }

    public long Id => Model.Id;

    public long Seq => Model.Seq;

    public string Author => Model.Author;

    public string Initial => Author.Length > 0 ? Author[..1].ToUpperInvariant() : "?";

    public Brush AvatarBrush { get; }

    public string RoleLabel => Model.Role == AuthorRole.Agent ? "AI" : "人类";

    public string KindLabel => Model.Kind switch
    {
        MessageKind.Question => "提问",
        MessageKind.Answer => "回答",
        MessageKind.Proposal => "提议",
        MessageKind.Decision => "决议",
        MessageKind.Note => "备注",
        _ => "陈述",
    };

    public string SeqLabel => $"#{Model.Seq}";

    public string TimeText => TimeFormatter.Format(Model.CreatedAt);

    public string ReplyText => Model.ReplyToSeq is long seq ? $"回复 #{seq}" : string.Empty;

    public Visibility ReplyVisibility => Model.ReplyToSeq is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>超过字符数或行数阈值的消息才需要折叠。</summary>
    public bool IsLong { get; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(DisplayContent));
                OnPropertyChanged(nameof(ToggleLabel));
                OnPropertyChanged(nameof(PreviewVisibility));
                OnPropertyChanged(nameof(RenderedVisibility));
            }
        }
    }

    /// <summary>折叠时只显示正文开头的一段，展开后显示全文。</summary>
    public string DisplayContent => _isExpanded ? Model.Content : CollapsedContent;

    /// <summary>渲染器使用的全文；折叠预览不走渲染，避免截断的标记被当成 Markdown。</summary>
    public string FullContent => Model.Content;

    public Visibility PreviewVisibility => IsCollapsed ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RenderedVisibility => IsCollapsed ? Visibility.Collapsed : Visibility.Visible;

    public string ToggleLabel => _isExpanded ? "收起" : "展开";

    public Visibility ToggleVisibility => IsLong ? Visibility.Visible : Visibility.Collapsed;

    public RelayCommand ToggleCommand { get; }

    private bool IsCollapsed => IsLong && !_isExpanded;

    private string CollapsedContent { get; }

    private static bool IsLongContent(string content) =>
        content.Length > LongCharacterThreshold || CountLines(content) > LongLineThreshold;

    private static int CountLines(string content)
    {
        var lines = 1;
        foreach (var character in content)
        {
            if (character == '\n')
            {
                lines++;
            }
        }

        return lines;
    }

    private static string BuildPreview(string content)
    {
        var normalized = content.Replace("\r\n", "\n");
        var limit = Math.Min(normalized.Length, PreviewCharacterLimit);

        var cut = limit;
        var lineBreaks = 0;
        for (var i = 0; i < limit; i++)
        {
            if (normalized[i] != '\n')
            {
                continue;
            }

            lineBreaks++;
            if (lineBreaks == PreviewLineLimit)
            {
                cut = i;
                break;
            }
        }

        // 不要把一个代理对从中间切开。
        if (cut > 0 && cut < normalized.Length &&
            char.IsHighSurrogate(normalized[cut - 1]) && char.IsLowSurrogate(normalized[cut]))
        {
            cut--;
        }

        var head = normalized[..cut].TrimEnd();
        if (head.Length == 0)
        {
            head = normalized[..cut];
        }

        return head + "…";
    }

    private static Brush CreateAvatarBrush(Message model)
    {
        if (model.Role == AuthorRole.Human)
        {
            return CreateBrush("#171717");
        }

        // string.GetHashCode 每次进程启动都会变，这里用固定算法保证同一作者颜色稳定。
        var hash = 17;
        foreach (var character in model.Author)
        {
            hash = (hash * 31) + character;
        }

        return CreateBrush(AvatarColors[(hash & int.MaxValue) % AvatarColors.Length]);
    }

    private static Brush CreateBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
