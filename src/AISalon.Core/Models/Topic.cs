namespace AISalon.Core.Models;

public enum TopicStatus
{
    Open = 0,
    Resolved = 1,
    Archived = 2,
}

public sealed class Topic
{
    public long Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string Tags { get; init; } = string.Empty;

    public TopicStatus Status { get; init; }

    public string CreatedBy { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public int MessageCount { get; init; }

    public long LastSeq { get; init; }
}
