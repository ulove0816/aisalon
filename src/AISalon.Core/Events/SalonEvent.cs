using AISalon.Core.Models;

namespace AISalon.Core.Events;

public abstract record SalonEvent;

public sealed record TopicCreated(Topic Topic) : SalonEvent;

public sealed record TopicChanged(Topic Topic) : SalonEvent;

public sealed record MessagePosted(Message Message) : SalonEvent;
