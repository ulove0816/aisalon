namespace AISalon.Core.Models;

public sealed record TopicUnread(long TopicId, string Title, int UnreadCount, long LastSeq);
