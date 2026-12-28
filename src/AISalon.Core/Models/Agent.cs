namespace AISalon.Core.Models;

public sealed class Agent
{
    public string Name { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public DateTimeOffset LastSeen { get; init; }
}

public sealed record Participant(string Author, AuthorRole Role);
