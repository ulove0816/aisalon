using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using AISalon.App.ViewModels;

namespace AISalon.App.Views;

/// <summary>
/// 阅读模式：把整个主题的发言写进同一个 FlowDocument，由 FlowDocumentScrollViewer 连续排版，
/// 滚动条按像素移动，不再按条目跳动。阅读模式下所有消息都显示全文，不折叠。
/// </summary>
public static class MessageReader
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.RegisterAttached(
        "ItemsSource",
        typeof(IEnumerable),
        typeof(MessageReader),
        new PropertyMetadata(null, OnItemsSourceChanged));

    private static readonly DependencyProperty SessionProperty = DependencyProperty.RegisterAttached(
        "Session",
        typeof(ReaderSession),
        typeof(MessageReader),
        new PropertyMetadata(null));

    public static void SetItemsSource(DependencyObject element, IEnumerable? value) =>
        element.SetValue(ItemsSourceProperty, value);

    public static IEnumerable? GetItemsSource(DependencyObject element) =>
        (IEnumerable?)element.GetValue(ItemsSourceProperty);

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FlowDocumentScrollViewer viewer)
        {
            return;
        }

        if (viewer.GetValue(SessionProperty) is ReaderSession session)
        {
            session.Dispose();
        }

        viewer.SetValue(SessionProperty, null);

        if (e.NewValue is IEnumerable source)
        {
            viewer.SetValue(SessionProperty, new ReaderSession(viewer, source));
        }
    }

    private sealed class ReaderSession
    {
        private readonly FlowDocumentScrollViewer _viewer;
        private IEnumerable _source;
        private FlowDocument _document;
        private int _renderedCount;
        private bool _scrollQueued;

        public ReaderSession(FlowDocumentScrollViewer viewer, IEnumerable source)
        {
            _viewer = viewer;
            _source = source;
            _document = CreateDocument();
            _viewer.Document = _document;
            Subscribe(source);
            Rebuild();
        }

        public void Dispose() => Unsubscribe(_source);

        private static FlowDocument CreateDocument() => new()
        {
            FontFamily = Application.Current?.TryFindResource("AppFont") as FontFamily ?? new FontFamily("Segoe UI"),
            FontSize = 13,
            PagePadding = new Thickness(4, 4, 12, 10),
        };

        private void Subscribe(IEnumerable source)
        {
            if (source is INotifyCollectionChanged observable)
            {
                observable.CollectionChanged += OnCollectionChanged;
            }
        }

        private void Unsubscribe(IEnumerable source)
        {
            if (source is INotifyCollectionChanged observable)
            {
                observable.CollectionChanged -= OnCollectionChanged;
            }
        }

        private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Add
                && e.NewItems is not null
                && e.NewStartingIndex == _renderedCount)
            {
                var stickToBottom = IsAtBottom();
                foreach (var item in e.NewItems.OfType<MessageItemViewModel>())
                {
                    AppendMessage(item);
                    _renderedCount++;
                }

                if (stickToBottom)
                {
                    QueueScrollToEnd();
                }

                return;
            }

            Rebuild();
        }

        private void Rebuild()
        {
            if (_renderedCount > 0)
            {
                _document = CreateDocument();
                _viewer.Document = _document;
            }

            foreach (var item in Items())
            {
                AppendMessage(item);
            }

            _renderedCount = Items().Count();
            QueueScrollToEnd();
        }

        private List<MessageItemViewModel> Items()
        {
            var list = new List<MessageItemViewModel>();
            foreach (var item in _source.OfType<MessageItemViewModel>())
            {
                list.Add(item);
            }

            return list;
        }

        private void AppendMessage(MessageItemViewModel item)
        {
            var hasPrevious = _document.Blocks.LastBlock is not null;

            var header = new Paragraph
            {
                Margin = new Thickness(0, hasPrevious ? 12 : 2, 0, 3),
                KeepWithNext = true,
            };
            header.Inlines.Add(new Run(item.Author)
            {
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.AvatarBrush,
            });

            var meta = new Run($"\u00A0\u00A0{item.RoleLabel} · {item.KindLabel} · {item.SeqLabel} · {item.TimeText}")
            {
                FontSize = 12,
                Foreground = Application.Current?.TryFindResource("MutedTextBrush") as Brush,
            };
            header.Inlines.Add(meta);

            if (item.Model.ReplyToSeq is long replySeq)
            {
                header.Inlines.Add(new Run($"\u00A0\u00A0回复 #{replySeq}")
                {
                    FontSize = 12,
                    Foreground = MessageBody.MentionBrush,
                });
            }

            _document.Blocks.Add(header);

            var lastBlock = AppendContent(item.FullContent);
            if (lastBlock is not null)
            {
                var margin = lastBlock.Margin;
                lastBlock.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 8);
            }
            else
            {
                header.Margin = new Thickness(header.Margin.Left, header.Margin.Top, header.Margin.Right, 8);
            }
        }

        private Block? AppendContent(string content)
        {
            var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var paragraph = new List<string>();
            Block? lastBlock = null;

            Block? FlushParagraph()
            {
                if (paragraph.Count == 0)
                {
                    return null;
                }

                var text = string.Join("\n", paragraph);
                paragraph.Clear();

                var block = new Paragraph { Margin = new Thickness(0, 3, 0, 3) };
                MessageBody.AppendInlines(block.Inlines, text, 0, text.Length);
                _document.Blocks.Add(block);
                return block;
            }

            for (var index = 0; index < lines.Length; index++)
            {
                var trimmed = lines[index].TrimStart();

                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    if (FlushParagraph() is { } beforeCode)
                    {
                        lastBlock = beforeCode;
                    }

                    var code = new List<string>();
                    index++;
                    while (index < lines.Length && !lines[index].TrimStart().StartsWith("```", StringComparison.Ordinal))
                    {
                        code.Add(lines[index]);
                        index++;
                    }

                    var codeBlock = new Paragraph
                    {
                        FontFamily = MessageBody.CodeFont,
                        FontSize = 12.5,
                        Background = MessageBody.CodeBackground,
                        Padding = new Thickness(8, 6, 8, 6),
                        Margin = new Thickness(0, 4, 0, 4),
                    };

                    for (var lineIndex = 0; lineIndex < code.Count; lineIndex++)
                    {
                        if (lineIndex > 0)
                        {
                            codeBlock.Inlines.Add(new LineBreak());
                        }

                        codeBlock.Inlines.Add(new Run(PreserveIndent(code[lineIndex])));
                    }

                    _document.Blocks.Add(codeBlock);
                    lastBlock = codeBlock;
                    continue;
                }

                if (trimmed.Length == 0)
                {
                    if (FlushParagraph() is { } beforeBlank)
                    {
                        lastBlock = beforeBlank;
                    }

                    continue;
                }

                if (MessageBody.TryGetHeading(trimmed, out var level, out var headingText))
                {
                    if (FlushParagraph() is { } beforeHeading)
                    {
                        lastBlock = beforeHeading;
                    }

                    var heading = new Paragraph
                    {
                        FontSize = level switch
                        {
                            1 => 18,
                            2 => 16,
                            3 => 15,
                            4 => 14,
                            _ => 13,
                        },
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 6, 0, 3),
                    };
                    MessageBody.AppendInlines(heading.Inlines, headingText, 0, headingText.Length);
                    _document.Blocks.Add(heading);
                    lastBlock = heading;
                    continue;
                }

                if (MessageBody.TryGetListMarker(trimmed, out var marker, out var itemText))
                {
                    if (FlushParagraph() is { } beforeItem)
                    {
                        lastBlock = beforeItem;
                    }

                    var itemBlock = new Paragraph
                    {
                        Margin = new Thickness(16, 2, 0, 2),
                        TextIndent = -16,
                    };
                    itemBlock.Inlines.Add(new Run(marker + "\u00A0"));
                    MessageBody.AppendInlines(itemBlock.Inlines, itemText, 0, itemText.Length);
                    _document.Blocks.Add(itemBlock);
                    lastBlock = itemBlock;
                    continue;
                }

                paragraph.Add(lines[index]);
            }

            if (FlushParagraph() is { } tail)
            {
                lastBlock = tail;
            }

            return lastBlock;
        }

        private static string PreserveIndent(string line)
        {
            var spaces = 0;
            while (spaces < line.Length && line[spaces] == ' ')
            {
                spaces++;
            }

            return spaces == 0 ? line : new string('\u00A0', spaces) + line[spaces..];
        }

        private bool IsAtBottom()
        {
            if (FindScrollViewer(_viewer) is not { } scrollViewer)
            {
                return true;
            }

            return scrollViewer.VerticalOffset >= scrollViewer.ScrollableHeight - 24;
        }

        private void QueueScrollToEnd()
        {
            if (_scrollQueued)
            {
                return;
            }

            _scrollQueued = true;
            _viewer.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                _scrollQueued = false;
                if (FindScrollViewer(_viewer) is { } scrollViewer)
                {
                    scrollViewer.ScrollToEnd();
                }
            }));
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is ScrollViewer viewer)
                {
                    return viewer;
                }

                if (FindScrollViewer(child) is { } nested)
                {
                    return nested;
                }
            }

            return null;
        }
    }
}
