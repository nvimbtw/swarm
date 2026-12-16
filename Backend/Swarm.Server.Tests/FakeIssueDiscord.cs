using Swarm.Server.Issues;

/// <summary>
/// In-memory Discord for issue threads: channels, forum tags, posts, embeds and pins. Nothing is ever sent
/// to Discord. Set <see cref="Down"/> to make every call fail like an outage.
/// </summary>
sealed class FakeIssueDiscord : IIssueThreadDiscord
{
    public const ulong Guild = 1, Category = 500, General = 600, ExistingThread = 700;

    private readonly object gate = new();
    private ulong nextId = 10_000;
    public Dictionary<ulong, IssueChannel> Channels { get; } = new();
    public Dictionary<ulong, List<ForumTag>> Tags { get; } = new();
    public Dictionary<(ulong Channel, ulong Message), IssueEmbed> Embeds { get; } = new();
    public HashSet<(ulong Channel, ulong Message)> Pins { get; } = new();
    public List<string> Calls { get; } = new();
    public bool Down { get; set; }

    public FakeIssueDiscord()
    {
        Channels[Category] = new(Category, Guild, IssueChannelKind.Category, "Swarm");
        Channels[General] = new(General, Guild, IssueChannelKind.Text, "general", Category);
        Channels[ExistingThread] = new(ExistingThread, Guild, IssueChannelKind.Thread, "planning", General, []);
    }

    public ulong AddThread(ulong parent, string name)
    {
        lock (gate)
        {
            ulong id = nextId++;
            Channels[id] = new(id, Guild, IssueChannelKind.Thread, name, parent, []);
            return id;
        }
    }

    public int Count(string call) { lock (gate) return Calls.Count(c => c == call); }

    private void Call(string name)
    {
        lock (gate)
        {
            Calls.Add(name);
            if (Down) throw new HttpRequestException("Discord is down (fake).");
        }
    }

    public Task<IssueChannel?> GetChannelAsync(ulong channelId, CancellationToken ct)
    {
        Call("get");
        lock (gate) return Task.FromResult(Channels.GetValueOrDefault(channelId));
    }

    public Task<ulong> CreateForumAsync(ulong guildId, ulong categoryId, string name, CancellationToken ct)
    {
        Call("create-forum");
        lock (gate)
        {
            if (!Channels.TryGetValue(categoryId, out var category) || category.Kind != IssueChannelKind.Category)
                throw new HttpRequestException("Unknown category (fake).");
            ulong id = nextId++;
            Channels[id] = new(id, guildId, IssueChannelKind.Forum, name, categoryId);
            Tags[id] = [];
            return Task.FromResult(id);
        }
    }

    public Task<ulong> CreateTextChannelAsync(ulong guildId, ulong categoryId, string name, CancellationToken ct)
    {
        Call("create-text");
        lock (gate)
        {
            if (!Channels.TryGetValue(categoryId, out var category) || category.Kind != IssueChannelKind.Category)
                throw new HttpRequestException("Unknown category (fake).");
            ulong id = nextId++;
            Channels[id] = new(id, guildId, IssueChannelKind.Text, name, categoryId);
            return Task.FromResult(id);
        }
    }

    public Task<IReadOnlyList<ForumTag>> GetForumTagsAsync(ulong forumId, CancellationToken ct)
    {
        Call("get-tags");
        lock (gate) return Task.FromResult<IReadOnlyList<ForumTag>>(Tags[forumId].ToList());
    }

    public Task<IReadOnlyList<ForumTag>> AddForumTagsAsync(ulong forumId, IReadOnlyList<string> names, CancellationToken ct)
    {
        Call("add-tags");
        lock (gate)
        {
            if (names.Any(name => name.Length > IssueThreadService.MaxTagName))
                throw new HttpRequestException("Tag name too long (fake Discord 400).");
            if (Tags[forumId].Count + names.Count > IssueThreadService.MaxForumTags)
                throw new HttpRequestException("Too many tags (fake Discord 400).");
            Tags[forumId].AddRange(names.Select(name => new ForumTag(nextId++, name)));
            return Task.FromResult<IReadOnlyList<ForumTag>>(Tags[forumId].ToList());
        }
    }

    public Task<(ulong ThreadId, ulong MessageId)> CreateForumPostAsync(ulong forumId, string name, IssueEmbed embed,
        IReadOnlyList<ulong> tags, CancellationToken ct)
    {
        Call("create-post");
        lock (gate)
        {
            if (Channels[forumId].Kind != IssueChannelKind.Forum) throw new HttpRequestException("Not a forum (fake).");
            if (tags.Count > IssueThreadService.MaxAppliedTags || tags.Any(tag => Tags[forumId].All(t => t.Id != tag)))
                throw new HttpRequestException("Invalid applied tags (fake Discord 400).");
            ulong id = nextId++;
            Channels[id] = new(id, Channels[forumId].GuildId, IssueChannelKind.Thread, name, forumId, tags.ToList());
            Embeds[(id, id)] = embed;
            return Task.FromResult((id, id));
        }
    }

    public Task<ulong> SendEmbedAsync(ulong channelId, IssueEmbed embed, CancellationToken ct)
    {
        Call("send");
        lock (gate)
        {
            if (!Channels.ContainsKey(channelId)) throw new HttpRequestException("Unknown channel (fake).");
            ulong id = nextId++;
            Embeds[(channelId, id)] = embed;
            return Task.FromResult(id);
        }
    }

    public Task PinAsync(ulong channelId, ulong messageId, CancellationToken ct)
    {
        Call("pin");
        lock (gate) Pins.Add((channelId, messageId));
        return Task.CompletedTask;
    }

    public Task<EmbedEditResult> EditEmbedAsync(ulong channelId, ulong messageId, IssueEmbed embed, CancellationToken ct)
    {
        Call("edit");
        lock (gate)
        {
            if (!Channels.ContainsKey(channelId)) return Task.FromResult(EmbedEditResult.ChannelMissing);
            if (!Embeds.ContainsKey((channelId, messageId))) return Task.FromResult(EmbedEditResult.MessageMissing);
            Embeds[(channelId, messageId)] = embed;
            return Task.FromResult(EmbedEditResult.Edited);
        }
    }

    public Task ModifyThreadAsync(ulong threadId, string? name, IReadOnlyList<ulong>? tags, CancellationToken ct)
    {
        Call("modify-thread");
        lock (gate)
        {
            var thread = Channels[threadId];
            if (tags is not null && (tags.Count > IssueThreadService.MaxAppliedTags ||
                tags.Any(tag => Tags[thread.ParentId!.Value].All(t => t.Id != tag))))
                throw new HttpRequestException("Invalid applied tags (fake Discord 400).");
            Channels[threadId] = thread with { Name = name ?? thread.Name, AppliedTags = tags ?? thread.AppliedTags };
        }
        return Task.CompletedTask;
    }

    public string[] TagNames(ulong threadId)
    {
        lock (gate)
        {
            var thread = Channels[threadId];
            return (thread.AppliedTags ?? []).Select(id => Tags[thread.ParentId!.Value].Single(t => t.Id == id).Name).ToArray();
        }
    }
}
