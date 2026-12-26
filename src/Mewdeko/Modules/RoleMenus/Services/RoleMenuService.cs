using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using DataModel;
using Humanizer;
using LinqToDB;
using LinqToDB.Async;
using Mewdeko.Common.ModuleBehaviors;
using Mewdeko.Database.DbContextStuff;
using Mewdeko.Modules.Administration.Services;
using Mewdeko.Modules.RoleMenus.Common;
using Mewdeko.Services.Analytics;
using Mewdeko.Services.Strings;

namespace Mewdeko.Modules.RoleMenus.Services;

/// <summary>
///     Stores role menus, posts and edits their messages, and gives and takes roles when members use them.
/// </summary>
public class RoleMenuService : INService, IReadyExecutor, IUnloadableService
{
    /// <summary>
    ///     Most options one menu can have, one reaction each.
    /// </summary>
    public const int MaxOptions = 20;

    /// <summary>
    ///     Longest menu name.
    /// </summary>
    public const int NameLength = 100;

    /// <summary>
    ///     Longest option label.
    /// </summary>
    public const int LabelLength = 80;

    /// <summary>
    ///     Longest option description.
    /// </summary>
    public const int DescriptionLength = 100;

    /// <summary>
    ///     Longest plain text message.
    /// </summary>
    public const int PlainMessageLength = 2000;

    /// <summary>
    ///     Longest raw message source, including embed builder JSON.
    /// </summary>
    public const int MessageSourceLength = 12000;

    /// <summary>
    ///     Longest a temporary role can last, in seconds.
    /// </summary>
    public const int MaxTempSeconds = 365 * 24 * 60 * 60;

    /// <summary>
    ///     Most roles that can be blocked from one menu.
    /// </summary>
    public const int MaxBlockedRoles = 25;

    /// <summary>
    ///     Role problem text for roles at or above the bot's highest role.
    /// </summary>
    public const string ProblemAboveBot = "Above the bot's highest role";

    /// <summary>
    ///     Role problem text for roles at or above the editor's highest role.
    /// </summary>
    public const string ProblemAboveActor = "Above your highest role";

    /// <summary>
    ///     Role problem text for when the bot lacks Manage Roles.
    /// </summary>
    public const string ProblemBotMissingManageRoles = "The bot is missing Manage Roles";

    /// <summary>
    ///     Option problem text for roles that were deleted.
    /// </summary>
    public const string ProblemRoleDeleted = "This role was deleted";

    /// <summary>
    ///     Channel problem text for channels the bot can't see.
    /// </summary>
    public const string ProblemCantSee = "The bot can't see this channel";

    /// <summary>
    ///     Channel problem text for channels the bot can't send messages in.
    /// </summary>
    public const string ProblemCantSend = "The bot can't send messages here";

    /// <summary>
    ///     Channel problem text for channels the bot can't embed links in.
    /// </summary>
    public const string ProblemCantEmbed = "The bot can't embed links here";

    /// <summary>
    ///     Channel problem text for channels the bot can't read history in.
    /// </summary>
    public const string ProblemCantReadHistory = "The bot can't read message history here";

    /// <summary>
    ///     Channel problem text for channels the bot can't add reactions in.
    /// </summary>
    public const string ProblemCantReact = "The bot can't add reactions here";

    /// <summary>
    ///     Analytics feature key.
    /// </summary>
    private const string FeatureKey = "role_menus";

    /// <summary>
    ///     Name this service subscribes to events under.
    /// </summary>
    private const string EventModuleName = "RoleMenuService";

    /// <summary>
    ///     Number of member lock stripes.
    /// </summary>
    private const int MemberLockStripes = 64;

    /// <summary>
    ///     How often expired roles and menus are checked.
    /// </summary>
    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Stops the expiry loop when the service unloads.
    /// </summary>
    private readonly CancellationTokenSource expiryCts = new();

    /// <summary>
    ///     Every menu group by ID.
    /// </summary>
    private readonly ConcurrentDictionary<int, RoleMenuGroup> groups = new();

    /// <summary>
    ///     How long the bot trusts its own record of a member's role change over the gateway cache.
    /// </summary>
    private static readonly TimeSpan RecentChangeWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     How long the bot remembers taking a reaction off a member.
    /// </summary>
    private static readonly TimeSpan BotRemovalWindow = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     Seconds a note about a role change stays in the channel.
    /// </summary>
    private const int NoteSeconds = 10;

    /// <summary>
    ///     Serializer settings for copied messages: omit nulls.
    /// </summary>
    private static readonly JsonSerializerOptions CopyJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    ///     Handler for the ChannelDestroyed event, kept so it can be unsubscribed.
    /// </summary>
    private readonly Func<Channel, Task> channelDestroyedHandler;

    /// <summary>
    ///     The Fluxer client.
    /// </summary>
    private readonly FluxerClient client;

    /// <summary>
    ///     Analytics collector.
    /// </summary>
    private readonly IAnalyticsCollector collector;

    /// <summary>
    ///     Database connection factory.
    /// </summary>
    private readonly IDataConnectionFactory dbFactory;

    /// <summary>
    ///     Event handler used for message, channel, and role cleanup.
    /// </summary>
    private readonly EventHandler eventHandler;

    /// <summary>
    ///     Guild settings, used for prefixes.
    /// </summary>
    private readonly GuildSettingsService guildSettings;

    /// <summary>
    ///     Logger instance.
    /// </summary>
    private readonly ILogger<RoleMenuService> logger;

    /// <summary>
    ///     Stripes that serialize role changes for one member.
    /// </summary>
    private readonly SemaphoreSlim[] memberLocks;

    /// <summary>
    ///     Every menu with its options sorted, by menu ID.
    /// </summary>
    private readonly ConcurrentDictionary<int, RoleMenu> menus = new();

    /// <summary>
    ///     Handler for the MessageDeleted event, kept so it can be unsubscribed.
    /// </summary>
    private readonly Func<Cacheable<Message>, Channel, Task> messageDeletedHandler;

    /// <summary>
    ///     Posted message ID to menu ID, used to notice when a menu's message is deleted.
    /// </summary>
    private readonly ConcurrentDictionary<ulong, int> messageIndex = new();

    /// <summary>
    ///     Handler for the MessagesBulkDeleted event, kept so it can be unsubscribed.
    /// </summary>
    private readonly Func<IReadOnlyCollection<Cacheable<Message>>, Channel, Task>
        messagesBulkDeletedHandler;

    /// <summary>
    ///     Role changes the bot made recently, by guild and member, so rapid clicks see the latest state
    ///     before the gateway cache catches up.
    /// </summary>
    private readonly ConcurrentDictionary<(ulong GuildId, ulong UserId), RecentRoleChange> recentChanges = new();

    /// <summary>
    ///     The older emoji role setup service, used for imports.
    /// </summary>
    private readonly RoleCommandsService roleCommands;

    /// <summary>
    ///     Handler for the RoleDeleted event, kept so it can be unsubscribed.
    /// </summary>
    private readonly Func<SocketRole, Task> roleDeletedHandler;

    /// <summary>
    ///     Handler for the ReactionAdded event, kept so it can be unsubscribed.
    /// </summary>
    private readonly Func<Cacheable<Message>, Channel, SocketReaction, Task>
        reactionAddedHandler;

    /// <summary>
    ///     Handler for the ReactionRemoved event, kept so it can be unsubscribed.
    /// </summary>
    private readonly Func<Cacheable<Message>, Channel, SocketReaction, Task>
        reactionRemovedHandler;

    /// <summary>
    ///     Reactions the bot took off a member itself, so removing them does not take the role away.
    /// </summary>
    private readonly ConcurrentDictionary<(ulong MessageId, ulong UserId, string Emoji), DateTime> botRemovedReactions =
        new();

    /// <summary>
    ///     Localized bot strings.
    /// </summary>
    private readonly GeneratedBotStrings strings;

    /// <summary>
    ///     Serializes every menu write.
    /// </summary>
    private readonly SemaphoreSlim writeLock = new(1, 1);

    /// <summary>
    ///     Initializes a new instance of the <see cref="RoleMenuService" /> class.
    /// </summary>
    /// <param name="client">The Fluxer client.</param>
    /// <param name="dbFactory">Database connection factory.</param>
    /// <param name="strings">Localized bot strings.</param>
    /// <param name="eventHandler">Event handler for cleanup events.</param>
    /// <param name="roleCommands">The older emoji role setup service.</param>
    /// <param name="guildSettings">Guild settings service.</param>
    /// <param name="collector">Analytics collector.</param>
    /// <param name="logger">Logger instance.</param>
    public RoleMenuService(
        FluxerClient client,
        IDataConnectionFactory dbFactory,
        GeneratedBotStrings strings,
        EventHandler eventHandler,
        RoleCommandsService roleCommands,
        GuildSettingsService guildSettings,
        IAnalyticsCollector collector,
        ILogger<RoleMenuService> logger)
    {
        this.client = client;
        this.dbFactory = dbFactory;
        this.strings = strings;
        this.eventHandler = eventHandler;
        this.roleCommands = roleCommands;
        this.guildSettings = guildSettings;
        this.collector = collector;
        this.logger = logger;

        memberLocks = new SemaphoreSlim[MemberLockStripes];
        for (var i = 0; i < MemberLockStripes; i++)
            memberLocks[i] = new SemaphoreSlim(1, 1);

        messageDeletedHandler = OnMessageDeletedAsync;
        messagesBulkDeletedHandler = OnMessagesBulkDeletedAsync;
        channelDestroyedHandler = OnChannelDestroyedAsync;
        roleDeletedHandler = OnRoleDeletedAsync;
        reactionAddedHandler = OnReactionAddedAsync;
        reactionRemovedHandler = OnReactionRemovedAsync;

        eventHandler.MessageDeleted.Subscribe(EventModuleName, messageDeletedHandler);
        eventHandler.MessagesBulkDeleted.Subscribe(EventModuleName, messagesBulkDeletedHandler);
        eventHandler.ChannelDestroyed.Subscribe(EventModuleName, channelDestroyedHandler);
        eventHandler.RoleDeleted.Subscribe(EventModuleName, roleDeletedHandler);
        eventHandler.ReactionAdded.Subscribe(EventModuleName, reactionAddedHandler);
        eventHandler.ReactionRemoved.Subscribe(EventModuleName, reactionRemovedHandler);
    }

    /// <summary>
    ///     Loads every menu into the cache when the bot is ready.
    /// </summary>
    /// <returns>A task that completes when the cache is filled.</returns>
    public async Task OnReadyAsync()
    {
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var all = await db.RoleMenus.LoadWith(x => x.Options).ToListAsync();
            foreach (var menu in all)
            {
                SortOptions(menu);
                CacheMenu(menu);
            }

            foreach (var group in await db.RoleMenuGroups.ToListAsync())
                groups[group.Id] = group;

            logger.LogInformation("Loaded {Count} role menus", all.Count);

            foreach (var menu in all.Where(m => m.Options.Any(o => string.IsNullOrWhiteSpace(o.Emoji))))
            {
                var result = await UpdateAsync(menu.GuildId, menu.Id, null, RoleMenuDraft.From(menu));
                if (!result.Success)
                    logger.LogWarning("Role menu {MenuId} has options without a reaction emoji: {Error}", menu.Id,
                        result.Error);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load role menus");
        }

        _ = Task.Run(RunExpiryLoopAsync);
    }

    /// <summary>
    ///     Drops a guild's cached menus and message index entries and reloads them from the database.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <returns>A task that completes when the cache is refilled.</returns>
    public async Task ReloadGuildAsync(ulong guildId)
    {
        foreach (var menu in menus.Values.Where(m => m.GuildId == guildId).ToList())
        {
            menus.TryRemove(menu.Id, out _);
            if (menu.MessageId is { } messageId)
                messageIndex.TryRemove(messageId, out _);
        }

        await using var db = await dbFactory.CreateConnectionAsync();
        var all = await db.RoleMenus.LoadWith(x => x.Options).Where(x => x.GuildId == guildId).ToListAsync();
        foreach (var menu in all)
        {
            SortOptions(menu);
            CacheMenu(menu);
        }

        foreach (var group in groups.Values.Where(g => g.GuildId == guildId).ToList())
            groups.TryRemove(group.Id, out _);
        foreach (var group in await db.RoleMenuGroups.Where(x => x.GuildId == guildId).ToListAsync())
            groups[group.Id] = group;
    }

    /// <summary>
    ///     Stops the expiry loop and unsubscribes from the cleanup events.
    /// </summary>
    /// <returns>A completed task.</returns>
    public Task Unload()
    {
        expiryCts.Cancel();
        eventHandler.MessageDeleted.Unsubscribe(EventModuleName, messageDeletedHandler);
        eventHandler.MessagesBulkDeleted.Unsubscribe(EventModuleName, messagesBulkDeletedHandler);
        eventHandler.ChannelDestroyed.Unsubscribe(EventModuleName, channelDestroyedHandler);
        eventHandler.RoleDeleted.Unsubscribe(EventModuleName, roleDeletedHandler);
        eventHandler.ReactionAdded.Unsubscribe(EventModuleName, reactionAddedHandler);
        eventHandler.ReactionRemoved.Unsubscribe(EventModuleName, reactionRemovedHandler);
        return Task.CompletedTask;
    }

    #region Reading

    /// <summary>
    ///     Gets a guild's command prefix.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <returns>The prefix.</returns>
    public Task<string> GetPrefixAsync(SocketGuild guild)
    {
        return guildSettings.GetPrefix(guild);
    }

    /// <summary>
    ///     Lists a guild's menus with their options, ordered by ID.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <returns>The menus.</returns>
    public async Task<List<RoleMenu>> GetMenusAsync(ulong guildId)
    {
        await using var db = await dbFactory.CreateConnectionAsync();
        var list = await db.RoleMenus
            .LoadWith(x => x.Options)
            .Where(x => x.GuildId == guildId)
            .OrderBy(x => x.Id)
            .ToListAsync();
        foreach (var menu in list)
            SortOptions(menu);
        return list;
    }

    /// <summary>
    ///     Gets a menu by ID from the cache, falling back to the database.
    /// </summary>
    /// <param name="menuId">The menu ID.</param>
    /// <returns>The menu, or null when it does not exist.</returns>
    public async Task<RoleMenu?> GetMenuAsync(int menuId)
    {
        if (menus.TryGetValue(menuId, out var cached))
            return cached;

        await using var db = await dbFactory.CreateConnectionAsync();
        var menu = await LoadMenuAsync(db, menuId);
        if (menu is not null)
            CacheMenu(menu);
        return menu;
    }

    /// <summary>
    ///     Gets a menu by ID when it belongs to the given guild.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <returns>The menu, or null when it does not exist in this guild.</returns>
    public async Task<RoleMenu?> GetGuildMenuAsync(ulong guildId, int menuId)
    {
        var menu = await GetMenuAsync(menuId);
        return menu is not null && menu.GuildId == guildId ? menu : null;
    }

    /// <summary>
    ///     Lists a guild's older emoji role setups that can be imported.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <returns>The older setups, in their stored order.</returns>
    public async Task<List<ReactionRoleMessage>> GetImportSourcesAsync(ulong guildId)
    {
        var (_, messages) = await roleCommands.Get(guildId);
        return messages ?? [];
    }

    /// <summary>
    ///     Works out a menu's status.
    /// </summary>
    /// <param name="guild">The menu's guild, or null when the bot is not in it.</param>
    /// <param name="menu">The menu.</param>
    /// <returns>The status.</returns>
    public static RoleMenuStatus GetStatus(SocketGuild? guild, RoleMenu menu)
    {
        if (guild?.GetTextChannel(menu.ChannelId) is null)
            return RoleMenuStatus.ChannelMissing;
        if (menu.MessageId is null)
            return RoleMenuStatus.NotPosted;
        return menu.Enabled ? RoleMenuStatus.Live : RoleMenuStatus.Paused;
    }

    /// <summary>
    ///     Builds the jump link to a menu's message.
    /// </summary>
    /// <param name="menu">The menu.</param>
    /// <returns>The link, or null when the menu is not posted.</returns>
    public static string? GetJumpUrl(RoleMenu menu)
    {
        return menu.MessageId is { } messageId
            ? $"{FluxerContext.WebUrl}/channels/{menu.GuildId}/{menu.ChannelId}/{messageId}"
            : null;
    }

    #endregion

    #region Validation

    /// <summary>
    ///     Checks whether a role can be offered on a menu.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="actor">The person editing the menu, or null to skip the editor check.</param>
    /// <param name="roleId">The role ID.</param>
    /// <returns>The problem, or None.</returns>
    public RoleMenuRoleProblem CheckRole(SocketGuild guild, SocketGuildMember? actor, ulong roleId)
    {
        var role = guild.GetRole(roleId);
        if (role is null)
            return RoleMenuRoleProblem.Missing;
        if (role.Id == guild.Id)
            return RoleMenuRoleProblem.Everyone;
        if (!guild.CurrentUser.GuildPermissions.ManageRoles || role.Position >= guild.CurrentUser.Hierarchy)
            return RoleMenuRoleProblem.AboveBot;
        if (actor is not null && actor.Id != guild.OwnerId && role.Position >= ActorHierarchy(guild, actor))
            return RoleMenuRoleProblem.AboveActor;
        return RoleMenuRoleProblem.None;
    }

    /// <summary>
    ///     Gets the text shown for a role problem.
    /// </summary>
    /// <param name="problem">The problem.</param>
    /// <param name="botCanManageRoles">Whether the bot has Manage Roles in the guild.</param>
    /// <returns>The text, or null when there is no problem.</returns>
    public static string? RoleProblemText(RoleMenuRoleProblem problem, bool botCanManageRoles)
    {
        return problem switch
        {
            RoleMenuRoleProblem.None => null,
            RoleMenuRoleProblem.Missing => ProblemRoleDeleted,
            RoleMenuRoleProblem.AboveActor => ProblemAboveActor,
            _ when !botCanManageRoles => ProblemBotMissingManageRoles,
            _ => ProblemAboveBot
        };
    }

    /// <summary>
    ///     Finds the first permission the bot is missing to post a menu in a channel.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>The problem text, or null when the bot can post there.</returns>
    public static string? ChannelProblem(SocketGuild guild, Channel channel)
    {
        var perms = guild.CurrentUser.GetPermissions(channel);
        if (!perms.ViewChannel)
            return ProblemCantSee;
        if (!perms.SendMessages)
            return ProblemCantSend;
        if (!perms.EmbedLinks)
            return ProblemCantEmbed;
        if (!perms.ReadMessageHistory)
            return ProblemCantReadHistory;
        return !perms.AddReactions ? ProblemCantReact : null;
    }

    /// <summary>
    ///     Checks that a channel can hold a menu.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="channelId">The channel ID.</param>
    /// <param name="channel">The channel when it is valid.</param>
    /// <returns>The error and detail, or None.</returns>
    public (RoleMenuError Error, string? Detail) ValidateChannel(SocketGuild guild, ulong channelId,
        out Channel? channel)
    {
        channel = guild.GetTextChannel(channelId);
        if (channel is null or { ThreadMetadata: not null } or { Type: ChannelType.GuildVoice })
        {
            channel = null;
            return (RoleMenuError.InvalidChannel, null);
        }

        var problem = ChannelProblem(guild, channel);
        return problem is null ? (RoleMenuError.None, null) : (RoleMenuError.InvalidChannel, problem);
    }

    /// <summary>
    ///     Checks whether a channel is a text or announcement channel that can hold a menu.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <returns>True when the channel type is allowed.</returns>
    public static bool IsMenuChannel(Channel channel)
    {
        return channel is not ({ ThreadMetadata: not null } or { Type: ChannelType.GuildVoice });
    }

    /// <summary>
    ///     Clamps a menu's limits to what its mode and option count allow.
    /// </summary>
    /// <param name="mode">Pick any or pick one.</param>
    /// <param name="min">Requested minimum.</param>
    /// <param name="max">Requested maximum, zero for no limit.</param>
    /// <param name="optionCount">Number of options on the menu.</param>
    /// <returns>The clamped limits.</returns>
    public static (int Min, int Max) ClampLimits(RoleMenuMode mode, int min, int max, int optionCount)
    {
        if (mode == RoleMenuMode.Exclusive)
            return (min >= 1 ? 1 : 0, 1);

        var clampedMax = Math.Clamp(max, 0, Math.Max(optionCount, 0));
        var clampedMin = Math.Clamp(min, 0, clampedMax == 0 ? Math.Max(optionCount, 0) : clampedMax);
        return (clampedMin, clampedMax);
    }

    /// <summary>
    ///     Normalizes a draft in place and rejects values that can't be stored.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="draft">The draft to normalize.</param>
    /// <returns>The error and detail, or None.</returns>
    private (RoleMenuError Error, string? Detail) ValidateDraft(SocketGuild guild, RoleMenuDraft draft)
    {
        if (!Enum.IsDefined(draft.Mode))
            draft.Mode = RoleMenuMode.Multi;
        if (!Enum.IsDefined(draft.ReplyMode))
            draft.ReplyMode = RoleMenuReplyMode.Silent;

        var name = draft.Name?.Trim();
        if (string.IsNullOrEmpty(name))
            name = strings.RolemenuDefaultName(guild.Id);
        if (name.Length > NameLength)
            return (RoleMenuError.NameInvalid, null);
        draft.Name = name;

        if (string.IsNullOrWhiteSpace(draft.Message))
        {
            draft.Message = null;
        }
        else
        {
            if (draft.Message.Length > MessageSourceLength)
                return (RoleMenuError.TextTooLong, "message");
            if (!draft.Message.TrimStart().StartsWith('{') && draft.Message.Length > PlainMessageLength)
                return (RoleMenuError.TextTooLong, "message");
        }

        draft.Options ??= [];
        if (draft.Options.Count == 0)
            return (RoleMenuError.NoOptions, null);
        if (draft.Options.Count > MaxOptions)
            return (RoleMenuError.TooManyOptions, null);

        var seen = new HashSet<ulong>();
        var usedEmojis = new HashSet<string>();
        foreach (var option in draft.Options)
        {
            var role = guild.GetRole(option.RoleId);
            if (!seen.Add(option.RoleId))
                return (RoleMenuError.DuplicateRole, role?.Name ?? option.RoleId.ToString());

            var label = option.Label?.Trim();
            if (string.IsNullOrEmpty(label))
                label = role is null ? option.RoleId.ToString() : role.Name.Trim().TrimTo(LabelLength, true);
            if (string.IsNullOrEmpty(label))
                label = option.RoleId.ToString();
            if (label.Length > LabelLength)
                return (RoleMenuError.TextTooLong, "label");
            option.Label = label;

            var description = option.Description?.Trim();
            if (string.IsNullOrEmpty(description))
                description = null;
            if (description is { Length: > DescriptionLength })
                return (RoleMenuError.TextTooLong, "description");
            option.Description = description;

            var emojiText = option.Emoji?.Trim();
            if (string.IsNullOrEmpty(emojiText))
            {
                option.Emoji = null;
                continue;
            }

            if (!emojiText.TryToIEmote(out var emote) || emote is null)
                return (RoleMenuError.InvalidEmoji, emojiText);

            switch (emote)
            {
                case Emoji { IsCustom: true } custom:
                    if (!client.Guilds.Any(g => g.Emotes.Any(e => e.Id == custom.Id)))
                        return (RoleMenuError.InvalidEmoji, emojiText);
                    option.Emoji = custom.ToString();
                    break;
                case Emoji unicode:
                    option.Emoji = unicode.Name;
                    break;
                default:
                    return (RoleMenuError.InvalidEmoji, emojiText);
            }

            if (!usedEmojis.Add(option.Emoji))
                return (RoleMenuError.InvalidEmoji, emojiText);
        }

        foreach (var option in draft.Options.Where(o => o.Emoji is null))
        {
            option.Emoji = NumberEmojis.All.First(e => !usedEmojis.Contains(e));
            usedEmojis.Add(option.Emoji);
        }

        (draft.MinRoles, draft.MaxRoles) = ClampLimits(draft.Mode, draft.MinRoles, draft.MaxRoles,
            draft.Options.Count);

        if (draft.RequiredRoleId is 0)
            draft.RequiredRoleId = null;
        if (draft.RequiredRoleId is { } requiredId &&
            (requiredId == guild.Id || guild.GetRole(requiredId) is null))
            return (RoleMenuError.InvalidRequiredRole, requiredId.ToString());

        draft.BlockedRoleIds = (draft.BlockedRoleIds ?? []).Where(x => x != 0).Distinct().ToList();
        if (draft.BlockedRoleIds.Count > MaxBlockedRoles)
            return (RoleMenuError.InvalidRequiredRole, draft.BlockedRoleIds.Count.ToString());
        foreach (var blockedId in draft.BlockedRoleIds)
        {
            if (blockedId == guild.Id || guild.GetRole(blockedId) is null)
                return (RoleMenuError.InvalidRequiredRole, blockedId.ToString());
        }

        if (draft.GroupId is 0)
            draft.GroupId = null;
        if (draft.GroupId is { } groupId && !(groups.TryGetValue(groupId, out var group) && group.GuildId == guild.Id))
            return (RoleMenuError.InvalidGroup, groupId.ToString());

        if (draft.AccentColor is < 0 or > 0xFFFFFF)
            return (RoleMenuError.InvalidColor, null);

        if (draft.TempRoleSeconds is < 0 or > MaxTempSeconds || draft.Options.Any(o =>
                o.TempRoleSeconds is < 0 or > MaxTempSeconds || o.MaxHolders < 0))
            return (RoleMenuError.InvalidDuration, null);

        if (draft.ExpiresAt is { } expiresAt)
        {
            draft.ExpiresAt = expiresAt.Kind == DateTimeKind.Local ? expiresAt.ToUniversalTime() : expiresAt;
            if (draft.ExpiresAt <= DateTime.UtcNow)
                return (RoleMenuError.InvalidDuration, null);
        }

        return (RoleMenuError.None, null);
    }

    /// <summary>
    ///     Parses stored comma separated role IDs.
    /// </summary>
    /// <param name="stored">The stored text.</param>
    /// <returns>The role IDs.</returns>
    public static List<ulong> ParseRoleIds(string? stored)
    {
        return (stored ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => ulong.TryParse(x, out var id) ? id : 0)
            .Where(x => x != 0)
            .ToList();
    }

    /// <summary>
    ///     Checks every role on a draft. The editor check only covers roles the stored menu does not have yet.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="actor">The person saving the menu, or null.</param>
    /// <param name="draft">The normalized draft.</param>
    /// <param name="stored">The stored menu when updating, or null when creating.</param>
    /// <returns>The error and the offending role name, or None.</returns>
    private (RoleMenuError Error, string? Detail) ValidateRoles(SocketGuild guild, SocketGuildMember? actor,
        RoleMenuDraft draft, RoleMenu? stored)
    {
        var storedRoles = stored?.Options.Select(x => x.RoleId).ToHashSet() ?? [];
        foreach (var option in draft.Options)
        {
            var checkActor = !storedRoles.Contains(option.RoleId);
            var problem = CheckRole(guild, checkActor ? actor : null, option.RoleId);
            var roleName = guild.GetRole(option.RoleId)?.Name ?? option.RoleId.ToString();
            switch (problem)
            {
                case RoleMenuRoleProblem.None:
                    continue;
                case RoleMenuRoleProblem.Missing:
                    return (RoleMenuError.RoleMissing, roleName);
                case RoleMenuRoleProblem.AboveActor:
                    return (RoleMenuError.RoleAboveActor, roleName);
                default:
                    return (RoleMenuError.RoleNotAssignable, roleName);
            }
        }

        return (RoleMenuError.None, null);
    }

    /// <summary>
    ///     Gets the position of an editor's highest role.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="actor">The editor.</param>
    /// <returns>The highest role position.</returns>
    private static int ActorHierarchy(SocketGuild guild, SocketGuildMember actor)
    {
        if (actor is SocketGuildMember socketUser)
            return socketUser.Hierarchy;

        return actor.RoleIds
            .Select(guild.GetRole)
            .Where(r => r is not null)
            .Select(r => r!.Position)
            .DefaultIfEmpty(0)
            .Max();
    }

    #endregion

    #region Writing

    /// <summary>
    ///     Creates a menu and posts its message.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="actor">The person creating the menu, or null.</param>
    /// <param name="draft">The menu to create.</param>
    /// <returns>The created menu or the reason it was refused.</returns>
    public async Task<RoleMenuResult> CreateAsync(ulong guildId, SocketGuildMember? actor, RoleMenuDraft draft)
    {
        var guild = client.GetGuild(guildId);
        if (guild is null)
            return RoleMenuResult.Fail(RoleMenuError.NotFound);

        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();

            var (error, detail) = ValidateDraft(guild, draft);
            if (error != RoleMenuError.None)
                return RoleMenuResult.Fail(error, detail);

            (error, detail) = ValidateChannel(guild, draft.ChannelId, out var channel);
            if (error != RoleMenuError.None || channel is null)
                return RoleMenuResult.Fail(RoleMenuError.InvalidChannel, detail);

            (error, detail) = ValidateRoles(guild, actor, draft, null);
            if (error != RoleMenuError.None)
                return RoleMenuResult.Fail(error, detail);

            var now = DateTime.UtcNow;
            var menu = new RoleMenu
            {
                GuildId = guildId,
                CreatedBy = actor?.Id ?? 0,
                DateAdded = now
            };
            ApplyDraft(menu, draft, now);

            await using var tx = await db.BeginTransactionAsync();
            menu.Id = await db.InsertWithInt32IdentityAsync(menu);

            var options = new List<RoleMenuOption>();
            for (var i = 0; i < draft.Options.Count; i++)
            {
                var option = NewOption(menu.Id, draft.Options[i], i, now);
                option.Id = await db.InsertWithInt32IdentityAsync(option);
                options.Add(option);
            }

            menu.Options = options;

            Message posted;
            try
            {
                posted = await PostAsync(guild, channel, menu);
            }
            catch (FluxerApiException ex)
            {
                await tx.RollbackAsync();
                return RoleMenuResult.Fail(RoleMenuError.PostFailed, ex.Reason ?? ex.Message);
            }

            try
            {
                menu.MessageId = posted.Id;
                await db.RoleMenus
                    .Where(x => x.Id == menu.Id)
                    .Set(x => x.MessageId, (ulong?)posted.Id)
                    .UpdateAsync();
                await tx.CommitAsync();
            }
            catch
            {
                await DeleteMessageQuietlyAsync(guild, channel.Id, posted.Id);
                throw;
            }

            CacheMenu(menu);
            return RoleMenuResult.Ok(menu);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Replaces a menu with a draft and rebuilds its message in place. A new message is posted only when the
    ///     channel changed or the old message is gone.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <param name="actor">The person editing the menu, or null.</param>
    /// <param name="draft">The desired state.</param>
    /// <returns>The updated menu or the reason it was refused.</returns>
    public async Task<RoleMenuResult> UpdateAsync(ulong guildId, int menuId, SocketGuildMember? actor,
        RoleMenuDraft draft)
    {
        var guild = client.GetGuild(guildId);
        if (guild is null)
            return RoleMenuResult.Fail(RoleMenuError.NotFound);

        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var stored = await LoadMenuAsync(db, menuId);
            if (stored is null || stored.GuildId != guildId)
                return RoleMenuResult.Fail(RoleMenuError.NotFound);

            var (error, detail) = ValidateDraft(guild, draft);
            if (error != RoleMenuError.None)
                return RoleMenuResult.Fail(error, detail);

            (error, detail) = ValidateChannel(guild, draft.ChannelId, out var channel);
            if (error != RoleMenuError.None || channel is null)
                return RoleMenuResult.Fail(RoleMenuError.InvalidChannel, detail);

            (error, detail) = ValidateRoles(guild, actor, draft, stored);
            if (error != RoleMenuError.None)
                return RoleMenuResult.Fail(error, detail);

            var now = DateTime.UtcNow;
            var oldChannelId = stored.ChannelId;
            var oldMessageId = stored.MessageId;
            var oldGroupId = stored.GroupId;

            await using var tx = await db.BeginTransactionAsync();

            var storedById = stored.Options.ToDictionary(x => x.Id);
            var kept = new HashSet<int>();
            var options = new List<RoleMenuOption>();
            for (var i = 0; i < draft.Options.Count; i++)
            {
                var source = draft.Options[i];
                if (source.Id is { } optionId && optionId > 0 && storedById.TryGetValue(optionId, out var existing) &&
                    kept.Add(optionId))
                {
                    existing.RoleId = source.RoleId;
                    existing.Label = source.Label!;
                    existing.Emoji = source.Emoji;
                    existing.Description = source.Description;
                    existing.TempRoleSeconds = source.TempRoleSeconds;
                    existing.MaxHolders = source.MaxHolders;
                    existing.Position = i;
                    await db.UpdateAsync(existing);
                    options.Add(existing);
                    continue;
                }

                var option = NewOption(menuId, source, i, now);
                option.Id = await db.InsertWithInt32IdentityAsync(option);
                options.Add(option);
            }

            var removed = storedById.Keys.Where(id => !kept.Contains(id)).ToList();
            if (removed.Count > 0)
            {
                var removedRoleIds = removed.Select(id => storedById[id].RoleId).ToList();
                await db.RoleMenuReverseStates
                    .Where(x => x.MenuId == menuId && removedRoleIds.Contains(x.RoleId))
                    .DeleteAsync();
                await db.RoleMenuOptions
                    .Where(x => x.RoleMenuId == menuId && removed.Contains(x.Id))
                    .DeleteAsync();
            }

            ApplyDraft(stored, draft, now);
            stored.Options = options;

            Message? posted = null;
            ulong? staleChannelId = null;
            try
            {
                if (oldChannelId == channel.Id && oldMessageId is { } currentId &&
                    await FetchOwnMessageAsync(channel, currentId) is { } current)
                {
                    await ModifyAsync(guild, channel, current, stored);
                }
                else
                {
                    posted = await PostAsync(guild, channel, stored);
                    stored.MessageId = posted.Id;
                    if (oldChannelId != channel.Id)
                        staleChannelId = oldChannelId;
                }
            }
            catch (FluxerApiException ex)
            {
                await tx.RollbackAsync();
                return RoleMenuResult.Fail(RoleMenuError.PostFailed, ex.Reason ?? ex.Message);
            }

            try
            {
                await db.UpdateAsync(stored);
                await tx.CommitAsync();
            }
            catch
            {
                if (posted is not null)
                    await DeleteMessageQuietlyAsync(guild, channel.Id, posted.Id);
                throw;
            }

            if (oldMessageId is { } previous && previous != stored.MessageId)
                messageIndex.TryRemove(previous, out _);
            CacheMenu(stored);
            if (oldGroupId != stored.GroupId)
                await PruneGroupAsync(db, oldGroupId);

            if (staleChannelId is { } staleChannel && oldMessageId is { } staleMessage)
                await DeleteMessageQuietlyAsync(guild, staleChannel, staleMessage);

            return RoleMenuResult.Ok(stored);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Deletes a menu and its message. Members keep the roles they already have.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <returns>The deleted menu or NotFound.</returns>
    public async Task<RoleMenuResult> DeleteAsync(ulong guildId, int menuId)
    {
        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var stored = await LoadMenuAsync(db, menuId);
            if (stored is null || stored.GuildId != guildId)
                return RoleMenuResult.Fail(RoleMenuError.NotFound);

            if (stored.MessageId is { } messageId)
                messageIndex.TryRemove(messageId, out _);

            await db.RoleMenus.Where(x => x.Id == menuId).DeleteAsync();
            menus.TryRemove(menuId, out _);
            await PruneGroupAsync(db, stored.GroupId);

            if (stored.MessageId is { } postedId && client.GetGuild(guildId) is { } guild)
                await DeleteMessageQuietlyAsync(guild, stored.ChannelId, postedId);

            return RoleMenuResult.Ok(stored);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Pauses or resumes a menu and edits its message so the controls match.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <param name="enabled">False to pause, true to resume.</param>
    /// <returns>The updated menu or the reason it was refused.</returns>
    public async Task<RoleMenuResult> SetEnabledAsync(ulong guildId, int menuId, bool enabled)
    {
        var guild = client.GetGuild(guildId);
        if (guild is null)
            return RoleMenuResult.Fail(RoleMenuError.NotFound);

        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var stored = await LoadMenuAsync(db, menuId);
            if (stored is null || stored.GuildId != guildId)
                return RoleMenuResult.Fail(RoleMenuError.NotFound);

            stored.Enabled = enabled;
            stored.DateModified = DateTime.UtcNow;

            await using var tx = await db.BeginTransactionAsync();
            await db.UpdateAsync(stored);

            try
            {
                await EditInPlaceAsync(guild, stored);
            }
            catch (FluxerApiException ex)
            {
                await tx.RollbackAsync();
                return RoleMenuResult.Fail(RoleMenuError.PostFailed, ex.Reason ?? ex.Message);
            }

            await tx.CommitAsync();
            CacheMenu(stored);
            return RoleMenuResult.Ok(stored);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Reorders a menu's options and edits its message.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <param name="optionIds">Every option ID of the menu, exactly once, in the new order.</param>
    /// <returns>The updated menu or the reason it was refused.</returns>
    public async Task<RoleMenuResult> ReorderAsync(ulong guildId, int menuId, IReadOnlyList<int> optionIds)
    {
        var guild = client.GetGuild(guildId);
        if (guild is null)
            return RoleMenuResult.Fail(RoleMenuError.NotFound);

        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var stored = await LoadMenuAsync(db, menuId);
            if (stored is null || stored.GuildId != guildId)
                return RoleMenuResult.Fail(RoleMenuError.NotFound);

            var byId = stored.Options.ToDictionary(x => x.Id);
            if (optionIds.Count != byId.Count || optionIds.Distinct().Count() != optionIds.Count ||
                !optionIds.All(byId.ContainsKey))
                return RoleMenuResult.Fail(RoleMenuError.InvalidOrder);

            await using var tx = await db.BeginTransactionAsync();
            for (var i = 0; i < optionIds.Count; i++)
            {
                var option = byId[optionIds[i]];
                option.Position = i;
                var position = i;
                await db.RoleMenuOptions
                    .Where(x => x.Id == option.Id)
                    .Set(x => x.Position, position)
                    .UpdateAsync();
            }

            stored.DateModified = DateTime.UtcNow;
            SortOptions(stored);
            await db.UpdateAsync(stored);

            try
            {
                await EditInPlaceAsync(guild, stored);
            }
            catch (FluxerApiException ex)
            {
                await tx.RollbackAsync();
                return RoleMenuResult.Fail(RoleMenuError.PostFailed, ex.Reason ?? ex.Message);
            }

            await tx.CommitAsync();
            CacheMenu(stored);
            return RoleMenuResult.Ok(stored);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Posts a fresh copy of a menu and deletes the old message.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <param name="channelId">The target channel, or null or zero for the menu's channel.</param>
    /// <returns>The updated menu or the reason it was refused.</returns>
    public async Task<RoleMenuResult> RepostAsync(ulong guildId, int menuId, ulong? channelId)
    {
        var guild = client.GetGuild(guildId);
        if (guild is null)
            return RoleMenuResult.Fail(RoleMenuError.NotFound);

        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var stored = await LoadMenuAsync(db, menuId);
            if (stored is null || stored.GuildId != guildId)
                return RoleMenuResult.Fail(RoleMenuError.NotFound);

            if (stored.Options.Count == 0)
                return RoleMenuResult.Fail(RoleMenuError.NoOptions);

            var targetId = channelId is > 0 ? channelId.Value : stored.ChannelId;
            var (error, detail) = ValidateChannel(guild, targetId, out var channel);
            if (error != RoleMenuError.None || channel is null)
                return RoleMenuResult.Fail(RoleMenuError.InvalidChannel, detail);

            var oldChannelId = stored.ChannelId;
            var oldMessageId = stored.MessageId;

            stored.ChannelId = channel.Id;
            stored.DateModified = DateTime.UtcNow;

            await using var tx = await db.BeginTransactionAsync();

            Message posted;
            try
            {
                posted = await PostAsync(guild, channel, stored);
            }
            catch (FluxerApiException ex)
            {
                await tx.RollbackAsync();
                return RoleMenuResult.Fail(RoleMenuError.PostFailed, ex.Reason ?? ex.Message);
            }

            try
            {
                stored.MessageId = posted.Id;
                await db.UpdateAsync(stored);
                await tx.CommitAsync();
            }
            catch
            {
                await DeleteMessageQuietlyAsync(guild, channel.Id, posted.Id);
                throw;
            }

            if (oldMessageId is { } previous)
                messageIndex.TryRemove(previous, out _);
            CacheMenu(stored);

            if (oldMessageId is { } stale)
                await DeleteMessageQuietlyAsync(guild, oldChannelId, stale);

            return RoleMenuResult.Ok(stored);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Moves an older emoji role setup into a new menu, then optionally retires the older setup.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="actor">The person importing, or null.</param>
    /// <param name="import">Import settings.</param>
    /// <returns>The created menu or the reason it was refused.</returns>
    public async Task<RoleMenuResult> ImportAsync(ulong guildId, SocketGuildMember? actor, RoleMenuImportDraft import)
    {
        var guild = client.GetGuild(guildId);
        if (guild is null)
            return RoleMenuResult.Fail(RoleMenuError.NotFound);

        var sources = await GetImportSourcesAsync(guildId);
        var source = sources.FirstOrDefault(x => x.Id == import.SourceId);
        if (source is null)
            return RoleMenuResult.Fail(RoleMenuError.ImportSourceNotFound, import.SourceId.ToString());

        var pairs = (source.ReactionRoles ?? [])
            .Where(x => guild.GetRole(x.RoleId) is not null && x.RoleId != guild.Id)
            .DistinctBy(x => x.RoleId)
            .Take(MaxOptions)
            .ToList();
        if (pairs.Count == 0)
            return RoleMenuResult.Fail(RoleMenuError.ImportNoRoles);

        var channelId = import.ChannelId is > 0 ? import.ChannelId.Value : source.ChannelId;

        var sourceChannel = guild.GetTextChannel(source.ChannelId);
        Message? original = null;
        if (sourceChannel is not null)
        {
            try
            {
                original = await sourceChannel.GetMessageAsync(source.MessageId) as Message;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not fetch the older role setup message {MessageId}", source.MessageId);
            }
        }

        string? message = null;
        if (import.CopyMessage && original is not null)
        {
            message = SerializeForBuilder(original);
            if (message is { Length: > MessageSourceLength })
                message = null;
        }

        var isExclusive = source.Exclusive;
        var draft = new RoleMenuDraft
        {
            Name = import.Name,
            ChannelId = channelId,
            Message = message,
            Mode = isExclusive ? RoleMenuMode.Exclusive : RoleMenuMode.Multi,
            MaxRoles = isExclusive ? 1 : 0,
            ReplyMode = RoleMenuReplyMode.Silent,
            Enabled = true,
            Options = pairs.Select(x => new RoleMenuOptionDraft
            {
                RoleId = x.RoleId,
                Label = guild.GetRole(x.RoleId)!.Name.Trim().TrimTo(LabelLength, true),
                Emoji = ResolveLegacyEmoji(guild, x.EmoteName)
            }).ToList()
        };

        var result = await CreateAsync(guildId, actor, draft);
        if (!result.Success || !import.RetireOriginal)
            return result;

        await roleCommands.RemoveByIdAsync(guildId, source.Id);

        if (original is null || sourceChannel is null)
            return result;

        try
        {
            if (original.Author.Id == client.CurrentUser.Id)
            {
                await original.DeleteAsync();
            }
            else if (guild.CurrentUser.GetPermissions(sourceChannel).ManageMessages)
            {
                await original.RemoveAllReactionsAsync();
            }
            else
            {
                foreach (var pair in source.ReactionRoles ?? [])
                {
                    var emote = ResolveLegacyEmoji(guild, pair.EmoteName);
                    if (emote is not null && emote.TryToIEmote(out var parsed) && parsed is not null)
                        await original.RemoveReactionAsync(parsed, client.CurrentUser.Id);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not retire the older role setup message {MessageId}", source.MessageId);
        }

        return result;
    }

    /// <summary>
    ///     Resolves an emoji stored by the older setup into text the menu can use.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="emoteName">The stored emoji text, which may be a bare custom emoji name.</param>
    /// <returns>Usable emoji text, or null.</returns>
    private static string? ResolveLegacyEmoji(SocketGuild guild, string? emoteName)
    {
        if (string.IsNullOrWhiteSpace(emoteName))
            return null;

        var trimmed = emoteName.Trim();
        if (trimmed.TryToIEmote(out var parsed) && parsed is not null)
            return trimmed;

        var match = guild.Emotes.FirstOrDefault(e => e.Name == trimmed);
        return match?.ToString();
    }

    /// <summary>
    ///     Converts a message's text and embeds into embed builder JSON.
    /// </summary>
    /// <param name="message">The message to copy.</param>
    /// <returns>The JSON source, or null when the message has nothing to copy.</returns>
    private static string? SerializeForBuilder(Message message)
    {
        var content = string.IsNullOrWhiteSpace(message.Content) ? null : message.Content;
        var embeds = (message.Embeds ?? [])
            .Where(e => e.RawType == "rich")
            .Select(e => new
            {
                title = e.Title,
                description = e.Description,
                url = e.Url,
                color = e.Color is { } color ? $"#{color:X6}" : null,
                author = e.Author is { } author
                    ? new
                    {
                        name = author.Name, url = author.Url, icon_url = author.IconUrl
                    }
                    : null,
                thumbnail = e.Thumbnail is { } thumbnail
                    ? new
                    {
                        url = thumbnail.Url
                    }
                    : null,
                image = e.Image is { } image
                    ? new
                    {
                        url = image.Url
                    }
                    : null,
                footer = e.Footer is { } footer
                    ? new
                    {
                        text = footer.Text, icon_url = footer.IconUrl
                    }
                    : null,
                fields = e.Fields is null || e.Fields.Length == 0
                    ? null
                    : e.Fields.Select(f => new
                    {
                        name = f.Name, value = f.Value, inline = f.IsInline
                    }).ToList()
            })
            .ToList();

        if (content is null && embeds.Count == 0)
            return null;

        var payload = new
        {
            content, embeds = embeds.Count == 0 ? null : embeds
        };
        return JsonSerializer.Serialize(payload, CopyJsonOptions);
    }

    /// <summary>
    ///     Copies a draft's menu level fields onto a stored menu.
    /// </summary>
    /// <param name="menu">The menu to update.</param>
    /// <param name="draft">The normalized draft.</param>
    /// <param name="now">The modification time.</param>
    private static void ApplyDraft(RoleMenu menu, RoleMenuDraft draft, DateTime now)
    {
        menu.Name = draft.Name!;
        menu.ChannelId = draft.ChannelId;
        menu.Message = draft.Message;
        menu.Mode = (int)draft.Mode;
        menu.MinRoles = draft.MinRoles;
        menu.MaxRoles = draft.MaxRoles;
        menu.RequiredRoleId = draft.RequiredRoleId;
        menu.BlockedRoleIds = string.Join(',', draft.BlockedRoleIds);
        menu.TempRoleSeconds = draft.TempRoleSeconds;
        menu.ExpiresAt = draft.ExpiresAt;
        menu.GroupId = draft.GroupId;
        menu.AccentColor = draft.AccentColor;
        menu.ReplyMode = (int)draft.ReplyMode;
        menu.Enabled = draft.Enabled;
        menu.DateModified = now;
    }

    /// <summary>
    ///     Creates a new option row from a normalized option draft.
    /// </summary>
    /// <param name="menuId">The owning menu ID.</param>
    /// <param name="source">The normalized option draft.</param>
    /// <param name="position">The 0-based position.</param>
    /// <param name="now">The creation time.</param>
    /// <returns>The option row, not yet inserted.</returns>
    private static RoleMenuOption NewOption(int menuId, RoleMenuOptionDraft source, int position, DateTime now)
    {
        return new RoleMenuOption
        {
            RoleMenuId = menuId,
            RoleId = source.RoleId,
            Label = source.Label!,
            Emoji = source.Emoji,
            Description = source.Description,
            TempRoleSeconds = source.TempRoleSeconds,
            MaxHolders = source.MaxHolders,
            Position = position,
            DateAdded = now
        };
    }

    #endregion

    #region Messages

    /// <summary>
    ///     Builds the text and embeds for a menu's message. A custom message gets the option list added as a last embed.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="channel">The channel the message lives in.</param>
    /// <param name="menu">The menu with its options sorted.</param>
    /// <returns>Plain text and embeds.</returns>
    public (string? Text, EmbedRequest[]? Embeds) BuildMessage(SocketGuild guild, Channel channel,
        RoleMenu menu)
    {
        string? text;
        EmbedRequest[]? embeds;

        if (!string.IsNullOrWhiteSpace(menu.Message))
        {
            var replacer = new ReplacementBuilder()
                .WithDefault(client.CurrentUser, channel, guild, client)
                .Build();
            var rendered = replacer.Replace(menu.Message) ?? menu.Message;
            rendered = ReplaceOptionsPlaceholder(rendered, menu);
            if (SmartEmbed.TryParse(rendered, guild.Id, out var parsedEmbeds, out var plain))
            {
                text = string.IsNullOrWhiteSpace(plain) ? null : plain;
                embeds = parsedEmbeds is { Length: > 0 } ? parsedEmbeds : null;
            }
            else
            {
                text = rendered.TrimTo(PlainMessageLength);
                embeds = null;
            }

            if (text is null && embeds is null)
                embeds = [BuildOptionsEmbed(guild, menu, true)];
        }
        else
        {
            text = null;
            embeds = [BuildOptionsEmbed(guild, menu, true)];
        }

        return (text, embeds);
    }

    private static string ReplaceOptionsPlaceholder(string rendered, RoleMenu menu)
    {
        if (!rendered.Contains("%rolemenu.options%", StringComparison.OrdinalIgnoreCase))
            return rendered;

        var lines = FormatOptionsLines(menu);
        var replacement = rendered.TrimStart().StartsWith('{')
            ? System.Text.Json.JsonEncodedText.Encode(lines).ToString()
            : lines;
        return rendered.Replace("%rolemenu.options%", replacement, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatOptionsLines(RoleMenu menu)
    {
        return string.Join("\n", menu.Options.Select(o =>
            (string.IsNullOrEmpty(o.Emoji) ? "" : o.Emoji + " ") + "**" + o.Label + "**" +
            (o.Description is null ? "" : ": " + o.Description)));
    }

    /// <summary>
    ///     Builds the option list: one line per option with its reaction emoji, and the menu name above it when asked.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="menu">The menu.</param>
    /// <param name="withHeader">Whether to add the menu name and the intro line.</param>
    /// <returns>The embed.</returns>
    private EmbedRequest BuildOptionsEmbed(SocketGuild guild, RoleMenu menu, bool withHeader)
    {
        var lines = FormatOptionsLines(menu);
        var builder = new EmbedBuilder();
        if (menu.AccentColor is { } accent)
            builder.WithColor(new Color((uint)accent));
        else
            builder.WithOkColor(guild.Id);
        if (withHeader)
        {
            var intro = strings.RolemenuDefaultDescription(guild.Id);
            builder.WithTitle(menu.Name.TrimTo(256)).WithDescription((intro + "\n\n" + lines).TrimTo(4096));
        }
        else
        {
            builder.WithDescription(lines.TrimTo(4096));
        }

        if (!menu.Enabled)
            builder.WithFooter(strings.RolemenuPaused(guild.Id));
        return builder.Build();
    }

    /// <summary>
    ///     Parses stored emoji text.
    /// </summary>
    /// <param name="emoji">The stored emoji text.</param>
    /// <returns>The emote, or null.</returns>
    private static Emoji? ParseEmote(string? emoji)
    {
        if (string.IsNullOrWhiteSpace(emoji))
            return null;
        return emoji.TryToIEmote(out var emote) ? emote : null;
    }

    /// <summary>
    ///     Posts a menu's message again in its channel when it has none, and saves the new message id.
    /// </summary>
    /// <param name="menu">The menu, with its options.</param>
    /// <returns>Whether the menu was posted.</returns>
    public async Task<bool> RepostAsync(RoleMenu menu)
    {
        var guild = client.GetGuild(menu.GuildId);
        if (guild?.GetTextChannel(menu.ChannelId) is not { } channel)
            return false;

        SortOptions(menu);
        var message = await PostAsync(guild, channel, menu);
        await using var db = await dbFactory.CreateConnectionAsync();
        await db.RoleMenus.Where(x => x.Id == menu.Id).Set(x => x.MessageId, message.Id).UpdateAsync();
        menu.MessageId = message.Id;
        CacheMenu(menu);
        return true;
    }

    /// <summary>
    ///     Posts a menu's message.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="menu">The menu.</param>
    /// <returns>The posted message.</returns>
    private async Task<Message> PostAsync(SocketGuild guild, Channel channel, RoleMenu menu)
    {
        var (text, embeds) = BuildMessage(guild, channel, menu);
        var message = await channel.SendAsync(text, embeds: embeds, allowedMentions: AllowedMentions.None);
        try
        {
            await SyncReactionsAsync(message, menu);
        }
        catch
        {
            await DeleteMessageQuietlyAsync(guild, channel.Id, message.Id);
            throw;
        }

        return message;
    }

    /// <summary>
    ///     Makes the reactions on a menu's message match its options: extra reactions go and missing ones are added.
    /// </summary>
    /// <param name="message">The menu's message.</param>
    /// <param name="menu">The menu with its options sorted.</param>
    /// <returns>A task that completes when the reactions match.</returns>
    private async Task SyncReactionsAsync(Message message, RoleMenu menu)
    {
        var wanted = menu.Options.Select(o => ParseEmote(o.Emoji)).OfType<Emoji>().ToList();
        var wantedKeys = wanted.Select(EmoteKey).ToHashSet();

        foreach (var present in (message.Reactions ?? []).Select(r => r.Emoji).Where(e => !wantedKeys.Contains(EmoteKey(e))).ToList())
            await message.RemoveAllReactionsForEmojiAsync(present);

        foreach (var emote in wanted)
        {
            if ((message.Reactions ?? []).Any(r => r.Me == true && EmoteKey(r.Emoji) == EmoteKey(emote)))
                continue;
            await message.AddReactionAsync(emote);
        }
    }

    /// <summary>
    ///     Gets the text that identifies an emoji: the ID of a custom emoji, or the name of a unicode one.
    /// </summary>
    /// <param name="emote">The emoji.</param>
    /// <returns>The identifying text.</returns>
    private static string EmoteKey(IEmoji emote)
    {
        return emote.Id is { } id ? id.ToString() : emote.Name;
    }

    /// <summary>
    ///     Rebuilds a posted message in place.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="message">The message to edit.</param>
    /// <param name="menu">The menu.</param>
    /// <returns>A task that completes when the edit is done.</returns>
    private async Task ModifyAsync(SocketGuild guild, Channel channel, Message message, RoleMenu menu)
    {
        var (text, embeds) = BuildMessage(guild, channel, menu);
        await message.ModifyAsync(p =>
        {
            p.Content = text ?? "";
            p.Embeds = embeds ?? [];
            p.AllowedMentions = AllowedMentions.None;
        });
        await SyncReactionsAsync(message, menu);
    }

    /// <summary>
    ///     Rebuilds a menu's message in place when it still exists.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="menu">The menu.</param>
    /// <returns>True when the message was edited, false when it is missing.</returns>
    private async Task<bool> EditInPlaceAsync(SocketGuild guild, RoleMenu menu)
    {
        if (menu.MessageId is not { } messageId)
            return false;
        var channel = guild.GetTextChannel(menu.ChannelId);
        if (channel is null)
            return false;
        var message = await FetchOwnMessageAsync(channel, messageId);
        if (message is null)
            return false;
        await ModifyAsync(guild, channel, message, menu);
        return true;
    }

    /// <summary>
    ///     Fetches a message when it exists and the bot wrote it.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="messageId">The message ID.</param>
    /// <returns>The message, or null when it is gone or not the bot's.</returns>
    private async Task<Message?> FetchOwnMessageAsync(Channel channel, ulong messageId)
    {
        Message? message;
        try
        {
            message = await channel.GetMessageAsync(messageId);
        }
        catch (FluxerApiException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return message is Message userMessage && userMessage.Author.Id == client.CurrentUser.Id
            ? userMessage
            : null;
    }

    /// <summary>
    ///     Deletes a message and ignores any error.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="channelId">The channel ID.</param>
    /// <param name="messageId">The message ID.</param>
    /// <returns>A task that completes when the attempt is done.</returns>
    private async Task DeleteMessageQuietlyAsync(SocketGuild guild, ulong channelId, ulong messageId)
    {
        try
        {
            var channel = guild.GetTextChannel(channelId);
            if (channel is not null)
                await channel.DeleteMessageAsync(messageId);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not delete role menu message {MessageId}", messageId);
        }
    }

    #endregion

    #region Reactions

    /// <summary>
    ///     Gives a member the role of the option they reacted with.
    /// </summary>
    /// <param name="message">The message that was reacted to.</param>
    /// <param name="channel">The channel it is in.</param>
    /// <param name="reaction">The reaction.</param>
    /// <returns>A task that completes when the reaction has been handled.</returns>
    private async Task OnReactionAddedAsync(Cacheable<Message> message,
        Channel channel, SocketReaction reaction)
    {
        try
        {
            await HandleReactionAsync(message, reaction, true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Role menu failed to handle a reaction on message {MessageId}", message.Id);
        }
    }

    /// <summary>
    ///     Takes the role of an option from a member who removed their reaction.
    /// </summary>
    /// <param name="message">The message the reaction was removed from.</param>
    /// <param name="channel">The channel it is in.</param>
    /// <param name="reaction">The reaction.</param>
    /// <returns>A task that completes when the removal has been handled.</returns>
    private async Task OnReactionRemovedAsync(Cacheable<Message> message,
        Channel channel, SocketReaction reaction)
    {
        try
        {
            await HandleReactionAsync(message, reaction, false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Role menu failed to handle a removed reaction on message {MessageId}", message.Id);
        }
    }

    /// <summary>
    ///     Applies a reaction on a menu message: adding grants the option's role and removing takes it away.
    /// </summary>
    /// <param name="cached">The message.</param>
    /// <param name="reaction">The reaction.</param>
    /// <param name="add">True when the reaction was added, false when it was removed.</param>
    /// <returns>A task that completes when the roles have been updated.</returns>
    private async Task HandleReactionAsync(Cacheable<Message> cached, SocketReaction reaction, bool add)
    {
        if (reaction.UserId == client.CurrentUser.Id || !messageIndex.TryGetValue(cached.Id, out var menuId))
            return;

        var menu = await GetMenuAsync(menuId);
        var guild = menu is null ? null : client.GetGuild(menu.GuildId);
        if (menu is null || guild is null)
            return;

        var member = guild.GetUser(reaction.UserId) ?? reaction.Member;
        if (member is null || member.IsBot)
            return;

        var option = menu.Options.FirstOrDefault(o =>
            ParseEmote(o.Emoji) is { } emote && EmoteKey(emote) == EmoteKey(reaction.Emoji));

        if (!add)
        {
            if (option is null || !menu.Enabled || TakeBotRemoval(cached.Id, member.Id, reaction.Emoji))
                return;

            await SendNoteAsync(guild, menu, member, await ApplyAsync(menu, member, option, false));
            return;
        }

        if (option is null)
        {
            await RemoveMemberReactionAsync(cached, reaction.Emoji, member.Id);
            return;
        }

        var blocked = AccessProblem(guild, member, menu);
        if (blocked is not null)
        {
            await RemoveMemberReactionAsync(cached, reaction.Emoji, member.Id);
            await SendTextAsync(guild, menu, member, blocked);
            return;
        }

        var outcome = await ApplyAsync(menu, member, option, true);
        foreach (var other in menu.Options.Where(o => outcome.Removed.Contains(o.RoleId) && o.Id != option.Id))
        {
            if (ParseEmote(other.Emoji) is { } otherEmote)
                await RemoveMemberReactionAsync(cached, otherEmote, member.Id);
        }

        if ((RoleMenuMode)menu.Mode is not (RoleMenuMode.Reverse or RoleMenuMode.RemoveOnly) &&
            !CurrentRoleIds(guild.Id, member).Contains(option.RoleId))
            await RemoveMemberReactionAsync(cached, reaction.Emoji, member.Id);

        await SendNoteAsync(guild, menu, member, outcome);
    }

    /// <summary>
    ///     Takes a member's reaction off a menu message and remembers it, so the removal does not count as the
    ///     member giving the role up.
    /// </summary>
    /// <param name="cached">The message.</param>
    /// <param name="emote">The reaction to remove.</param>
    /// <param name="memberId">The member whose reaction it is.</param>
    /// <returns>A task that completes when the attempt is done.</returns>
    private async Task RemoveMemberReactionAsync(Cacheable<Message> cached, IEmoji emote, ulong memberId)
    {
        var key = (cached.Id, memberId, EmoteKey(emote));
        var now = DateTime.UtcNow;
        botRemovedReactions[key] = now + BotRemovalWindow;
        if (botRemovedReactions.Count > 1000)
        {
            foreach (var (staleKey, expires) in botRemovedReactions)
            {
                if (expires < now)
                    botRemovedReactions.TryRemove(staleKey, out _);
            }
        }

        try
        {
            var message = await cached.GetOrDownloadAsync();
            await message.RemoveReactionAsync(Emoji.From(emote), memberId);
        }
        catch (Exception ex)
        {
            botRemovedReactions.TryRemove(key, out _);
            logger.LogDebug(ex, "Could not remove a reaction from role menu message {MessageId}", cached.Id);
        }
    }

    /// <summary>
    ///     Checks whether the bot itself took a reaction off, and forgets that it did.
    /// </summary>
    /// <param name="messageId">The message ID.</param>
    /// <param name="userId">The member ID.</param>
    /// <param name="emote">The removed reaction.</param>
    /// <returns>True when the bot removed it just now.</returns>
    private bool TakeBotRemoval(ulong messageId, ulong userId, IEmoji emote)
    {
        return botRemovedReactions.TryRemove((messageId, userId, EmoteKey(emote)), out var expires) &&
               expires >= DateTime.UtcNow;
    }

    /// <summary>
    ///     Checks whether a member may use a menu right now.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="member">The member.</param>
    /// <param name="menu">The menu.</param>
    /// <returns>The text explaining why not, or null when they may.</returns>
    private string? AccessProblem(SocketGuild guild, SocketGuildMember member, RoleMenu menu)
    {
        if (!menu.Enabled || menu.ExpiresAt is { } expiresAt && expiresAt <= DateTime.UtcNow)
            return strings.RolemenuPaused(guild.Id);

        if (ParseRoleIds(menu.BlockedRoleIds).Any(id => member.Roles.Any(r => r.Id == id)))
            return strings.RolemenuBlocked(guild.Id);

        if (menu.RequiredRoleId is { } requiredId && guild.GetRole(requiredId) is { } required &&
            member.Roles.All(r => r.Id != required.Id))
            return strings.RolemenuRequiresRole(guild.Id, required.Mention);

        return null;
    }

    /// <summary>
    ///     Posts a short note about an outcome in the menu's channel when the menu or the outcome calls for one.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="menu">The menu.</param>
    /// <param name="member">The member.</param>
    /// <param name="outcome">The outcome.</param>
    /// <returns>A task that completes when the note is sent.</returns>
    private async Task SendNoteAsync(SocketGuild guild, RoleMenu menu, SocketGuildMember member,
        RoleMenuOutcome outcome)
    {
        var silent = (RoleMenuReplyMode)menu.ReplyMode == RoleMenuReplyMode.Silent;
        var changed = outcome.Added.Count > 0 || outcome.Removed.Count > 0;
        if (outcome.Notes.Count == 0 && !outcome.Failed && (silent || !changed))
            return;

        var text = RenderOutcome(guild.Id, outcome, !silent);
        if (string.IsNullOrWhiteSpace(text))
            return;

        await SendTextAsync(guild, menu, member, text);
    }

    /// <summary>
    ///     Posts a line addressed to a member in the menu's channel and deletes it a few seconds later.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="menu">The menu.</param>
    /// <param name="member">The member.</param>
    /// <param name="text">The text.</param>
    /// <returns>A task that completes when the note is sent.</returns>
    private async Task SendTextAsync(SocketGuild guild, RoleMenu menu, SocketGuildMember member, string text)
    {
        if (guild.GetTextChannel(menu.ChannelId) is not { } channel)
            return;

        try
        {
            var note = member.Mention + "\n" + text;
            var sent = await channel.SendAsync(note,
                allowedMentions: new AllowedMentions(AllowedMentionTypes.Users));
            sent.DeleteAfter(NoteSeconds);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not post a role menu note in {ChannelId}", menu.ChannelId);
        }
    }

    /// <summary>
    ///     Turns an outcome into the lines shown to the member.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="outcome">The outcome.</param>
    /// <param name="includeChanges">Whether to include added and removed role lines.</param>
    /// <returns>The note text.</returns>
    private string RenderOutcome(ulong guildId, RoleMenuOutcome outcome, bool includeChanges = true)
    {
        var lines = new List<string>();
        if (includeChanges)
        {
            if (outcome.Added.Count > 0)
                lines.Add(strings.RolemenuAdded(guildId, RoleMentions(outcome.Added)));
            if (outcome.Removed.Count > 0)
                lines.Add(strings.RolemenuRemoved(guildId, RoleMentions(outcome.Removed)));
        }
        lines.AddRange(outcome.Notes);
        return string.Join('\n', lines);
    }

    /// <summary>
    ///     Joins role mentions with commas.
    /// </summary>
    /// <param name="roleIds">The role IDs.</param>
    /// <returns>The mentions.</returns>
    public static string RoleMentions(IEnumerable<ulong> roleIds)
    {
        return string.Join(", ", roleIds.Select(MentionUtils.MentionRole));
    }

    /// <summary>
    ///     Gives or takes the role of an option for a member, following the menu's mode and limits.
    /// </summary>
    /// <param name="menu">The menu.</param>
    /// <param name="member">The member.</param>
    /// <param name="picked">The option the member reacted with.</param>
    /// <param name="add">True when the member added the reaction, false when they removed it.</param>
    /// <returns>What changed and any notes.</returns>
    private async Task<RoleMenuOutcome> ApplyAsync(RoleMenu menu, SocketGuildMember member, RoleMenuOption picked,
        bool add)
    {
        var guild = member.Guild;
        var outcome = new RoleMenuOutcome();
        var gate = memberLocks[(int)((guild.Id ^ member.Id) % MemberLockStripes)];

        await gate.WaitAsync();
        try
        {
            var current = CurrentRoleIds(guild.Id, member);
            var canManage = guild.CurrentUser.GuildPermissions.ManageRoles;
            var botTop = guild.CurrentUser.Hierarchy;

            bool UsableRole(ulong roleId)
            {
                var role = guild.GetRole(roleId);
                return canManage && role is not null && role.Id != guild.Id &&
                       role.Position < botTop;
            }

            bool Usable(RoleMenuOption option)
            {
                return UsableRole(option.RoleId);
            }

            string Display(RoleMenuOption option)
            {
                return guild.GetRole(option.RoleId)?.Mention ?? option.Label;
            }

            var held = menu.Options
                .Where(o => current.Contains(o.RoleId) && guild.GetRole(o.RoleId) is not null)
                .ToList();

            var toAdd = new List<ulong>();
            var toRemove = new List<ulong>();
            var reverseSet = new List<ulong>();
            var reverseClear = new List<ulong>();
            var holds = current.Contains(picked.RoleId);
            var mode = (RoleMenuMode)menu.Mode;

            if (!UsableRole(picked.RoleId))
            {
                outcome.Notes.Add(strings.RolemenuRoleUnavailable(guild.Id, Display(picked)));
            }
            else if (picked.MaxHolders > 0 && add && !holds && mode != RoleMenuMode.RemoveOnly &&
                     await CountHoldersAsync(guild, picked.RoleId) >= picked.MaxHolders)
            {
                outcome.Notes.Add(strings.RolemenuRoleFull(guild.Id, Display(picked)));
            }
            else if (mode == RoleMenuMode.Reverse)
            {
                bool opted;
                await using (var db = await dbFactory.CreateConnectionAsync())
                {
                    opted = await db.RoleMenuReverseStates
                        .AnyAsync(x => x.MenuId == menu.Id && x.UserId == member.Id && x.RoleId == picked.RoleId);
                }

                if (!add)
                {
                    reverseClear.Add(picked.RoleId);
                    if (!holds)
                        toAdd.Add(picked.RoleId);
                }
                else if (!opted || holds)
                {
                    reverseSet.Add(picked.RoleId);
                    if (holds)
                        toRemove.Add(picked.RoleId);
                }
            }
            else if (mode == RoleMenuMode.Exclusive)
            {
                if (add && !holds)
                {
                    toAdd.Add(picked.RoleId);
                    foreach (var other in held.Where(h => h.RoleId != picked.RoleId))
                    {
                        if (Usable(other))
                            toRemove.Add(other.RoleId);
                        else
                            outcome.Notes.Add(strings.RolemenuRoleUnavailable(guild.Id, Display(other)));
                    }
                }
                else if (!add && holds)
                {
                    if (menu.MinRoles >= 1)
                        outcome.Notes.Add(strings.RolemenuKeepOne(guild.Id));
                    else
                        toRemove.Add(picked.RoleId);
                }
            }
            else if (mode == RoleMenuMode.RemoveOnly)
            {
                if (holds)
                    toRemove.Add(picked.RoleId);
            }
            else if (add && !holds)
            {
                if (menu.MaxRoles > 0 && held.Count >= menu.MaxRoles)
                    outcome.Notes.Add(strings.RolemenuMaxReached(guild.Id, menu.MaxRoles, RoleMentions([picked.RoleId])));
                else
                    toAdd.Add(picked.RoleId);
            }
            else if (!add && holds && mode != RoleMenuMode.Verify)
            {
                if (menu.MinRoles > 0 && held.Count <= menu.MinRoles)
                    outcome.Notes.Add(strings.RolemenuMinReached(guild.Id, menu.MinRoles, RoleMentions([picked.RoleId])));
                else
                    toRemove.Add(picked.RoleId);
            }

            if (toAdd.Count > 0 && menu.GroupId is { } groupId && groups.TryGetValue(groupId, out var group) &&
                group.MaxRoles > 0)
            {
                var groupHeld = menus.Values
                    .Where(m => m.GroupId == groupId && m.GuildId == guild.Id)
                    .SelectMany(m => m.Options)
                    .Select(o => o.RoleId)
                    .Where(id => current.Contains(id) && guild.GetRole(id) is not null)
                    .Distinct()
                    .ToList();

                if (group.MaxRoles == 1)
                {
                    foreach (var roleId in groupHeld.Where(id => !toAdd.Contains(id) && !toRemove.Contains(id)))
                    {
                        if (UsableRole(roleId))
                            toRemove.Add(roleId);
                        else
                            outcome.Notes.Add(strings.RolemenuRoleUnavailable(guild.Id,
                                MentionUtils.MentionRole(roleId)));
                    }
                }
                else if (groupHeld.Count(id => !toRemove.Contains(id)) >= group.MaxRoles)
                {
                    outcome.Notes.Add(strings.RolemenuMaxReached(guild.Id, group.MaxRoles, RoleMentions(toAdd)));
                    toAdd.Clear();
                }
            }

            try
            {
                var options = new RequestOptions
                {
                    AuditLogReason = strings.RolemenuAuditReason(guild.Id, menu.Name)
                };

                if (toRemove.Count > 0)
                {
                    try
                    {
                        foreach (var id in toRemove)
                            await member.RemoveRoleAsync(id, options);
                        outcome.Removed.AddRange(toRemove);
                    }
                    catch (FluxerApiException ex) when (IsPermissionFailure(ex))
                    {
                        foreach (var id in toRemove)
                            outcome.Notes.Add(strings.RolemenuRoleUnavailable(guild.Id, MentionUtils.MentionRole(id)));
                    }
                }

                if (toAdd.Count > 0)
                {
                    try
                    {
                        foreach (var id in toAdd)
                            await member.AddRoleAsync(id, options);
                        outcome.Added.AddRange(toAdd);
                    }
                    catch (FluxerApiException ex) when (IsPermissionFailure(ex))
                    {
                        foreach (var id in toAdd)
                            outcome.Notes.Add(strings.RolemenuRoleUnavailable(guild.Id, MentionUtils.MentionRole(id)));
                    }
                }

                await TrackTempGrantsAsync(menu, member, outcome);
                await SaveReverseStatesAsync(menu, member.Id,
                    reverseSet.Where(id => !current.Contains(id) || outcome.Removed.Contains(id)).ToList(),
                    reverseClear.Where(id => current.Contains(id) || outcome.Added.Contains(id)).ToList());
                collector.Feature(FeatureKey, guild.Id);
            }
            catch (Exception ex)
            {
                outcome.Failed = true;
                outcome.Notes.Add(strings.RolemenuFailed(guild.Id));
                logger.LogWarning(ex, "Role menu {MenuId} failed to update roles for {UserId} in {GuildId}",
                    menu.Id, member.Id, guild.Id);
                collector.Feature(FeatureKey, guild.Id, false, ex.GetType().Name);
            }

            RecordChange(guild.Id, member.Id, outcome.Added, outcome.Removed);
        }
        finally
        {
            gate.Release();
        }

        return outcome;
    }

    /// <summary>
    ///     Counts the members who hold a role, downloading the member list first when the cache is incomplete.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="roleId">The role ID.</param>
    /// <returns>The number of holders.</returns>
    private static async Task<int> CountHoldersAsync(SocketGuild guild, ulong roleId)
    {
        await EnsureMembersAsync(guild);
        return guild.Members.Values.Count(m => m.RoleIds.Contains(roleId));
    }

    /// <summary>
    ///     Downloads a guild's members when the cache is incomplete.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <returns>A task that completes when the members are cached.</returns>
    public static async Task EnsureMembersAsync(SocketGuild guild)
    {
        if (!guild.HasAllMembers)
            await guild.DownloadMembersAsync();
    }

    /// <summary>
    ///     Records which roles a member has made the first pick on and forgets the ones they picked again.
    /// </summary>
    /// <param name="menu">The reverse menu.</param>
    /// <param name="userId">The member's ID.</param>
    /// <param name="set">The roles taken by a first pick.</param>
    /// <param name="clear">The roles given back by a second pick.</param>
    /// <returns>A task that completes when the states are saved.</returns>
    private async Task SaveReverseStatesAsync(RoleMenu menu, ulong userId, IReadOnlyCollection<ulong> set,
        IReadOnlyCollection<ulong> clear)
    {
        if (set.Count == 0 && clear.Count == 0)
            return;

        await using var db = await dbFactory.CreateConnectionAsync();
        if (clear.Count > 0)
        {
            await db.RoleMenuReverseStates
                .Where(x => x.MenuId == menu.Id && x.UserId == userId && clear.Contains(x.RoleId))
                .DeleteAsync();
        }

        if (set.Count == 0)
            return;

        var existing = await db.RoleMenuReverseStates
            .Where(x => x.MenuId == menu.Id && x.UserId == userId && set.Contains(x.RoleId))
            .Select(x => x.RoleId)
            .ToListAsync();
        foreach (var roleId in set.Except(existing))
        {
            await db.InsertAsync(new RoleMenuReverseState
            {
                GuildId = menu.GuildId,
                UserId = userId,
                RoleId = roleId,
                MenuId = menu.Id,
                DateAdded = DateTime.UtcNow
            });
        }
    }

    /// <summary>
    ///     Stores an expiry for each temporary role just given and forgets the ones just taken.
    /// </summary>
    /// <param name="menu">The menu.</param>
    /// <param name="member">The member.</param>
    /// <param name="outcome">What changed.</param>
    /// <returns>A task that completes when the grants are saved.</returns>
    private async Task TrackTempGrantsAsync(RoleMenu menu, SocketGuildMember member, RoleMenuOutcome outcome)
    {
        if (outcome.Added.Count == 0 && outcome.Removed.Count == 0)
            return;

        var now = DateTime.UtcNow;
        await using var db = await dbFactory.CreateConnectionAsync();
        var guildId = member.Guild.Id;

        if (outcome.Removed.Count > 0)
        {
            var removed = outcome.Removed.ToList();
            await db.RoleMenuTempGrants
                .Where(x => x.GuildId == guildId && x.UserId == member.Id && removed.Contains(x.RoleId))
                .DeleteAsync();
        }

        foreach (var roleId in outcome.Added)
        {
            var option = menu.Options.FirstOrDefault(o => o.RoleId == roleId);
            var seconds = option is { TempRoleSeconds: > 0 } ? option.TempRoleSeconds : menu.TempRoleSeconds;
            if (seconds <= 0)
                continue;

            await db.RoleMenuTempGrants
                .Where(x => x.GuildId == guildId && x.UserId == member.Id && x.RoleId == roleId)
                .DeleteAsync();
            await db.InsertAsync(new RoleMenuTempGrant
            {
                GuildId = guildId,
                UserId = member.Id,
                RoleId = roleId,
                MenuId = menu.Id,
                ExpiresAt = now.AddSeconds(seconds)
            });
        }
    }

    /// <summary>
    ///     Checks whether a Fluxer error means the bot lacks permission for a role.
    /// </summary>
    /// <param name="ex">The error.</param>
    /// <returns>True for a permission failure.</returns>
    private static bool IsPermissionFailure(FluxerApiException ex)
    {
        return ex.ErrorCode == FluxerErrorCodes.MissingPermissions;
    }

    /// <summary>
    ///     Gets a member's role IDs, overlaid with changes the bot made in the last few seconds.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="member">The member.</param>
    /// <returns>The role IDs.</returns>
    private HashSet<ulong> CurrentRoleIds(ulong guildId, SocketGuildMember member)
    {
        var ids = member.Roles.Select(r => r.Id).ToHashSet();
        var key = (guildId, member.Id);
        if (!recentChanges.TryGetValue(key, out var change))
            return ids;

        if (change.Expires < DateTime.UtcNow)
        {
            recentChanges.TryRemove(key, out _);
            return ids;
        }

        ids.UnionWith(change.Added);
        ids.ExceptWith(change.Removed);
        return ids;
    }

    /// <summary>
    ///     Remembers a role change so the next click sees it before the gateway cache does.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="userId">The member ID.</param>
    /// <param name="added">Roles added.</param>
    /// <param name="removed">Roles removed.</param>
    private void RecordChange(ulong guildId, ulong userId, IReadOnlyCollection<ulong> added,
        IReadOnlyCollection<ulong> removed)
    {
        if (added.Count == 0 && removed.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var key = (guildId, userId);
        var addedSet = new HashSet<ulong>();
        var removedSet = new HashSet<ulong>();
        if (recentChanges.TryGetValue(key, out var previous) && previous.Expires >= now)
        {
            addedSet.UnionWith(previous.Added);
            removedSet.UnionWith(previous.Removed);
        }

        addedSet.ExceptWith(removed);
        removedSet.ExceptWith(added);
        addedSet.UnionWith(added);
        removedSet.UnionWith(removed);
        recentChanges[key] = new RecentRoleChange(addedSet, removedSet, now + RecentChangeWindow);

        if (recentChanges.Count <= 1000)
            return;
        foreach (var (staleKey, value) in recentChanges)
        {
            if (value.Expires < now)
                recentChanges.TryRemove(staleKey, out _);
        }
    }

    #endregion

    #region Expiry

    /// <summary>
    ///     Takes back expired temporary roles and shuts down expired menus until the service unloads.
    /// </summary>
    /// <returns>A task that completes when the loop stops.</returns>
    private async Task RunExpiryLoopAsync()
    {
        using var timer = new PeriodicTimer(ExpiryInterval);
        try
        {
            do
            {
                try
                {
                    await ExpireGrantsAsync();
                    await ExpireMenusAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Role menu expiry check failed");
                }
            } while (await timer.WaitForNextTickAsync(expiryCts.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    ///     Removes every temporary role that has run out.
    /// </summary>
    /// <returns>A task that completes when the batch is done.</returns>
    private async Task ExpireGrantsAsync()
    {
        await using var db = await dbFactory.CreateConnectionAsync();
        var due = await db.RoleMenuTempGrants
            .Where(x => x.ExpiresAt <= DateTime.UtcNow)
            .OrderBy(x => x.ExpiresAt)
            .Take(200)
            .ToListAsync();

        foreach (var grant in due)
        {
            var done = true;
            var guild = client.GetGuild(grant.GuildId);
            var member = guild?.GetUser(grant.UserId);
            var role = guild?.GetRole(grant.RoleId);
            if (guild is not null && member is not null && role is not null && member.RoleIds.Contains(role.Id))
            {
                try
                {
                    await member.RemoveRoleAsync(role.Id, new RequestOptions
                    {
                        AuditLogReason = strings.RolemenuTempExpiredReason(guild.Id)
                    });
                    RecordChange(guild.Id, member.Id, [], [role.Id]);
                }
                catch (FluxerApiException ex) when (ex.HttpCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    logger.LogDebug(ex, "Could not take back temporary role {RoleId} from {UserId}", role.Id,
                        member.Id);
                }
                catch (Exception ex)
                {
                    done = false;
                    logger.LogWarning(ex, "Failed to take back temporary role {RoleId} from {UserId}", role.Id,
                        member.Id);
                }
            }

            if (done)
                await db.RoleMenuTempGrants.Where(x => x.Id == grant.Id).DeleteAsync();
        }
    }

    /// <summary>
    ///     Deletes the message of every menu past its expiry and turns the menu off.
    /// </summary>
    /// <returns>A task that completes when the batch is done.</returns>
    private async Task ExpireMenusAsync()
    {
        var due = menus.Values
            .Where(x => x.ExpiresAt is { } at && at <= DateTime.UtcNow)
            .Select(x => x.Id)
            .ToList();

        foreach (var menuId in due)
        {
            await writeLock.WaitAsync();
            try
            {
                await using var db = await dbFactory.CreateConnectionAsync();
                var stored = await LoadMenuAsync(db, menuId);
                if (stored is null)
                {
                    menus.TryRemove(menuId, out _);
                    continue;
                }

                if (stored.ExpiresAt is not { } at || at > DateTime.UtcNow)
                {
                    CacheMenu(stored);
                    continue;
                }

                if (stored.MessageId is { } messageId)
                {
                    messageIndex.TryRemove(messageId, out _);
                    if (client.GetGuild(stored.GuildId) is { } guild)
                        await DeleteMessageQuietlyAsync(guild, stored.ChannelId, messageId);
                }

                stored.MessageId = null;
                stored.Enabled = false;
                stored.ExpiresAt = null;
                stored.DateModified = DateTime.UtcNow;
                await db.UpdateAsync(stored);
                CacheMenu(stored);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to expire role menu {MenuId}", menuId);
            }
            finally
            {
                writeLock.Release();
            }
        }
    }

    #endregion

    #region Cleanup

    /// <summary>
    ///     Removes a menu when its message is deleted by someone other than the bot.
    /// </summary>
    /// <param name="message">The deleted message.</param>
    /// <param name="channel">The channel it was in.</param>
    /// <returns>A task that completes when cleanup is done.</returns>
    private async Task OnMessageDeletedAsync(Cacheable<Message> message,
        Channel channel)
    {
        if (!messageIndex.TryRemove(message.Id, out var menuId))
            return;
        await RemoveForDeletedMessageAsync(menuId, message.Id);
    }

    /// <summary>
    ///     Removes menus whose messages were bulk deleted.
    /// </summary>
    /// <param name="messages">The deleted messages.</param>
    /// <param name="channel">The channel they were in.</param>
    /// <returns>A task that completes when cleanup is done.</returns>
    private async Task OnMessagesBulkDeletedAsync(IReadOnlyCollection<Cacheable<Message>> messages,
        Channel channel)
    {
        foreach (var message in messages)
        {
            if (messageIndex.TryRemove(message.Id, out var menuId))
                await RemoveForDeletedMessageAsync(menuId, message.Id);
        }
    }

    /// <summary>
    ///     Deletes a menu whose message was deleted.
    /// </summary>
    /// <param name="menuId">The menu ID.</param>
    /// <param name="messageId">The deleted message ID.</param>
    /// <returns>A task that completes when the row is gone.</returns>
    private async Task RemoveForDeletedMessageAsync(int menuId, ulong messageId)
    {
        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var deleted = await db.RoleMenus
                .Where(x => x.Id == menuId && x.MessageId == messageId)
                .DeleteAsync();
            if (deleted == 0)
                return;
            menus.TryRemove(menuId, out _);
            logger.LogInformation("Role menu {MenuId} removed because its message was deleted", menuId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to remove role menu {MenuId} after its message was deleted", menuId);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Removes every menu in a deleted channel.
    /// </summary>
    /// <param name="channel">The deleted channel.</param>
    /// <returns>A task that completes when cleanup is done.</returns>
    private async Task OnChannelDestroyedAsync(Channel channel)
    {
        if (channel.Guild is not { } guildOfChannel)
            return;

        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var affected = await db.RoleMenus
                .Where(x => x.GuildId == guildOfChannel.Id && x.ChannelId == channel.Id)
                .Select(x => new
                {
                    x.Id, x.MessageId
                })
                .ToListAsync();
            if (affected.Count == 0)
                return;

            var ids = affected.Select(x => x.Id).ToList();
            await db.RoleMenus.Where(x => ids.Contains(x.Id)).DeleteAsync();
            foreach (var item in affected)
            {
                if (item.MessageId is { } messageId)
                    messageIndex.TryRemove(messageId, out _);
                menus.TryRemove(item.Id, out _);
            }

            logger.LogInformation("Removed {Count} role menus because channel {ChannelId} was deleted",
                affected.Count, channel.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to remove role menus for deleted channel {ChannelId}", channel.Id);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Drops a deleted role from every menu that used it, rebuilding or unposting those menus.
    /// </summary>
    /// <param name="role">The deleted role.</param>
    /// <returns>A task that completes when cleanup is done.</returns>
    private async Task OnRoleDeletedAsync(SocketRole role)
    {
        var guild = role.Guild;
        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            var optionMenus = await db.RoleMenuOptions
                .Where(x => x.RoleId == role.Id)
                .Select(x => x.RoleMenuId)
                .ToListAsync();
            var requiredMenus = await db.RoleMenus
                .Where(x => x.GuildId == guild.Id && x.RequiredRoleId == role.Id)
                .Select(x => x.Id)
                .ToListAsync();

            var guildMenuIds = await db.RoleMenus
                .Where(x => x.GuildId == guild.Id && optionMenus.Contains(x.Id))
                .Select(x => x.Id)
                .ToListAsync();

            await db.RoleMenuTempGrants
                .Where(x => x.GuildId == guild.Id && x.RoleId == role.Id)
                .DeleteAsync();

            var blockingMenus = (await db.RoleMenus
                    .Where(x => x.GuildId == guild.Id && x.BlockedRoleIds != "")
                    .ToListAsync())
                .Where(x => ParseRoleIds(x.BlockedRoleIds).Contains(role.Id))
                .ToList();
            foreach (var blocking in blockingMenus)
            {
                var remaining = ParseRoleIds(blocking.BlockedRoleIds).Where(x => x != role.Id);
                await db.RoleMenus
                    .Where(x => x.Id == blocking.Id)
                    .Set(x => x.BlockedRoleIds, string.Join(',', remaining))
                    .UpdateAsync();
            }

            var affected = guildMenuIds.Concat(requiredMenus).Concat(blockingMenus.Select(x => x.Id)).Distinct()
                .ToList();
            if (affected.Count == 0)
                return;

            await db.RoleMenuOptions
                .Where(x => x.RoleId == role.Id && guildMenuIds.Contains(x.RoleMenuId))
                .DeleteAsync();
            await db.RoleMenus
                .Where(x => x.GuildId == guild.Id && x.RequiredRoleId == role.Id)
                .Set(x => x.RequiredRoleId, (ulong?)null)
                .UpdateAsync();

            foreach (var menuId in affected)
            {
                var menu = await LoadMenuAsync(db, menuId);
                if (menu is null)
                    continue;

                if (menu.Options.Count > 0)
                {
                    (menu.MinRoles, menu.MaxRoles) = ClampLimits((RoleMenuMode)menu.Mode, menu.MinRoles,
                        menu.MaxRoles, menu.Options.Count);
                    for (var i = 0; i < menu.Options.Count; i++)
                        menu.Options[i].Position = i;
                    foreach (var option in menu.Options)
                        await db.UpdateAsync(option);
                    menu.DateModified = DateTime.UtcNow;
                    await db.UpdateAsync(menu);

                    try
                    {
                        await EditInPlaceAsync(guild, menu);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Could not rebuild role menu {MenuId} after a role was deleted", menuId);
                    }
                }
                else if (menu.MessageId is { } messageId)
                {
                    messageIndex.TryRemove(messageId, out _);
                    await DeleteMessageQuietlyAsync(guild, menu.ChannelId, messageId);
                    menu.MessageId = null;
                    menu.DateModified = DateTime.UtcNow;
                    await db.UpdateAsync(menu);
                }

                CacheMenu(menu);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to clean up role menus for deleted role {RoleId}", role.Id);
        }
        finally
        {
            writeLock.Release();
        }
    }

    #endregion

    #region Groups

    /// <summary>
    ///     Lists a guild's menu groups, ordered by name.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <returns>The groups.</returns>
    public List<RoleMenuGroup> GetGroups(ulong guildId)
    {
        return groups.Values.Where(x => x.GuildId == guildId).OrderBy(x => x.Name).ToList();
    }

    /// <summary>
    ///     Gets a group by name, creating it with a limit of one role when it does not exist yet.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="name">The group name.</param>
    /// <returns>The group, or null when the name is blank or too long.</returns>
    public async Task<RoleMenuGroup?> EnsureGroupAsync(ulong guildId, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > NameLength)
            return null;

        await writeLock.WaitAsync();
        try
        {
            var existing = groups.Values.FirstOrDefault(x =>
                x.GuildId == guildId && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
                return existing;

            await using var db = await dbFactory.CreateConnectionAsync();
            var group = new RoleMenuGroup
            {
                GuildId = guildId, Name = name, MaxRoles = 1, DateAdded = DateTime.UtcNow
            };
            group.Id = await db.InsertWithInt32IdentityAsync(group);
            groups[group.Id] = group;
            return group;
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Sets how many roles a member can hold across a group's menus.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="groupId">The group ID.</param>
    /// <param name="maxRoles">The limit, zero for none.</param>
    /// <returns>The updated group, or null when it does not exist or the limit is negative.</returns>
    public async Task<RoleMenuGroup?> SetGroupMaxAsync(ulong guildId, int groupId, int maxRoles)
    {
        if (maxRoles < 0)
            return null;

        await writeLock.WaitAsync();
        try
        {
            if (!groups.TryGetValue(groupId, out var group) || group.GuildId != guildId)
                return null;

            await using var db = await dbFactory.CreateConnectionAsync();
            await db.RoleMenuGroups.Where(x => x.Id == groupId).Set(x => x.MaxRoles, maxRoles).UpdateAsync();
            group.MaxRoles = maxRoles;
            return group;
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Deletes a group and unlinks its menus.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="groupId">The group ID.</param>
    /// <returns>True when the group existed.</returns>
    public async Task<bool> DeleteGroupAsync(ulong guildId, int groupId)
    {
        await writeLock.WaitAsync();
        try
        {
            if (!groups.TryGetValue(groupId, out var group) || group.GuildId != guildId)
                return false;

            await using var db = await dbFactory.CreateConnectionAsync();
            await db.RoleMenus.Where(x => x.GroupId == groupId).Set(x => x.GroupId, (int?)null).UpdateAsync();
            await db.RoleMenuGroups.Where(x => x.Id == groupId).DeleteAsync();
            groups.TryRemove(groupId, out _);
            foreach (var menu in menus.Values.Where(x => x.GroupId == groupId))
                menu.GroupId = null;
            return true;
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Deletes a group if no menu uses it.
    /// </summary>
    /// <param name="groupId">The group ID.</param>
    /// <returns>A task that completes when the check is done.</returns>
    public async Task PruneUnusedGroupAsync(int groupId)
    {
        await writeLock.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateConnectionAsync();
            await PruneGroupAsync(db, groupId);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>
    ///     Deletes a group once no menu uses it. Callers hold the write lock.
    /// </summary>
    /// <param name="db">The connection.</param>
    /// <param name="groupId">The group ID, or null for none.</param>
    /// <returns>A task that completes when the check is done.</returns>
    private async Task PruneGroupAsync(MewdekoDb db, int? groupId)
    {
        if (groupId is not { } id || await db.RoleMenus.AnyAsync(x => x.GroupId == id))
            return;

        await db.RoleMenuGroups.Where(x => x.Id == id).DeleteAsync();
        groups.TryRemove(id, out _);
    }

    #endregion

    #region Cache

    /// <summary>
    ///     Loads one menu with its options sorted.
    /// </summary>
    /// <param name="db">The connection.</param>
    /// <param name="menuId">The menu ID.</param>
    /// <returns>The menu, or null.</returns>
    private static async Task<RoleMenu?> LoadMenuAsync(MewdekoDb db, int menuId)
    {
        var menu = await db.RoleMenus
            .LoadWith(x => x.Options)
            .FirstOrDefaultAsync(x => x.Id == menuId);
        if (menu is not null)
            SortOptions(menu);
        return menu;
    }

    /// <summary>
    ///     Sorts a menu's options by position, then ID.
    /// </summary>
    /// <param name="menu">The menu.</param>
    private static void SortOptions(RoleMenu menu)
    {
        menu.Options = (menu.Options ?? []).OrderBy(x => x.Position).ThenBy(x => x.Id).ToList();
    }

    /// <summary>
    ///     Stores a menu in the cache and indexes its message.
    /// </summary>
    /// <param name="menu">The menu.</param>
    private void CacheMenu(RoleMenu menu)
    {
        menus[menu.Id] = menu;
        if (menu.MessageId is { } messageId)
            messageIndex[messageId] = menu.Id;
    }

    #endregion

    #region Display

    /// <summary>
    ///     Gets the localized status word for a menu.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="status">The status.</param>
    /// <returns>The text.</returns>
    public string StatusText(ulong guildId, RoleMenuStatus status)
    {
        return status switch
        {
            RoleMenuStatus.Live => strings.RolemenuStatusLive(guildId),
            RoleMenuStatus.Paused => strings.RolemenuStatusPaused(guildId),
            RoleMenuStatus.NotPosted => strings.RolemenuStatusNotPosted(guildId),
            _ => strings.RolemenuStatusChannelMissing(guildId)
        };
    }

    /// <summary>
    ///     Gets the localized name of a mode.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The text.</returns>
    public string ModeText(ulong guildId, RoleMenuMode mode)
    {
        return mode switch
        {
            RoleMenuMode.Exclusive => strings.RolemenuModeOne(guildId),
            RoleMenuMode.Verify => strings.RolemenuModeVerify(guildId),
            RoleMenuMode.RemoveOnly => strings.RolemenuModeRemoveOnly(guildId),
            RoleMenuMode.Reverse => strings.RolemenuModeReverse(guildId),
            _ => strings.RolemenuModeAny(guildId)
        };
    }

    /// <summary>
    ///     Gets the localized text for a duration in seconds, or the off text.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="seconds">The duration, zero for none.</param>
    /// <returns>The text.</returns>
    public string DurationText(ulong guildId, int seconds)
    {
        return seconds <= 0 ? strings.RolemenuOff(guildId) : TimeSpan.FromSeconds(seconds).Humanize(3);
    }

    /// <summary>
    ///     Formats an RGB value as hex text.
    /// </summary>
    /// <param name="rgb">The colour value.</param>
    /// <returns>Text like #5865F2.</returns>
    public static string ColorText(int rgb)
    {
        return $"#{rgb & 0xFFFFFF:X6}";
    }

    /// <summary>
    ///     Parses a colour typed by a person into an RGB value.
    /// </summary>
    /// <param name="input">A name, hex code, or RGB text.</param>
    /// <param name="rgb">The RGB value when parsing worked.</param>
    /// <returns>True when the input is a colour.</returns>
    public static bool TryParseAccent(string? input, out int rgb)
    {
        rgb = 0;
        if (string.IsNullOrWhiteSpace(input) || !ColorUtils.TryParseColor(input, out var color))
            return false;

        rgb = (int)(color.RawValue & 0xFFFFFF);
        return true;
    }

    /// <summary>
    ///     Gets the localized name of a reply mode.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="mode">The reply mode.</param>
    /// <returns>The text.</returns>
    public string ReplyText(ulong guildId, RoleMenuReplyMode mode)
    {
        return mode == RoleMenuReplyMode.Silent
            ? strings.RolemenuReplySilent(guildId)
            : strings.RolemenuReplyNote(guildId);
    }

    /// <summary>
    ///     Gets the localized maximum for a menu, or the no limit text.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="maxRoles">The maximum, zero for no limit.</param>
    /// <returns>The text.</returns>
    public string MaxText(ulong guildId, int maxRoles)
    {
        return maxRoles == 0 ? strings.RolemenuNoLimit(guildId) : maxRoles.ToString();
    }

    /// <summary>
    ///     Creates a text channel for role menus: members can read and react, the bot can post.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="name">The channel name.</param>
    /// <param name="categoryId">The category to put it in, or null for none.</param>
    /// <returns>The channel, or null when Fluxer refused.</returns>
    public async Task<Channel?> CreateMenuChannelAsync(SocketGuild guild, string name, ulong? categoryId)
    {
        try
        {
            return await guild.CreateTextChannelAsync(new CreateTextChannelRequest
            {
                Name = name,
                ParentCategoryId = categoryId,
                PermissionOverwrites =
                [
                    OverwritePermissions.ToRequest(guild.Id, OverwriteRequestType.Role,
                        OverwritePermissions.InheritAll.Modify(
                            viewChannel: PermValue.Allow,
                            readMessageHistory: PermValue.Allow,
                            addReactions: PermValue.Allow,
                            sendMessages: PermValue.Deny)),
                    OverwritePermissions.ToRequest(client.CurrentUser.Id, OverwriteRequestType.Member,
                        OverwritePermissions.InheritAll.Modify(
                            viewChannel: PermValue.Allow,
                            sendMessages: PermValue.Allow,
                            embedLinks: PermValue.Allow,
                            addReactions: PermValue.Allow,
                            readMessageHistory: PermValue.Allow,
                            manageMessages: PermValue.Allow))
                ]
            });
        }
        catch (FluxerApiException ex)
        {
            logger.LogWarning(ex, "Failed to create a role menu channel in {GuildId}", guild.Id);
            return null;
        }
    }

    /// <summary>
    ///     Explains a refused write for command replies.
    /// </summary>
    /// <param name="guildId">The guild ID.</param>
    /// <param name="result">The refused result.</param>
    /// <param name="menuId">The menu ID, when there is one.</param>
    /// <param name="channelId">The channel involved, when there is one.</param>
    /// <returns>The localized text.</returns>
    public string DescribeError(ulong guildId, RoleMenuResult result, int? menuId = null, ulong? channelId = null)
    {
        var detail = result.Detail ?? "";
        var channelMention = channelId is { } id ? MentionUtils.MentionChannel(id) : detail;
        return result.Error switch
        {
            RoleMenuError.NotFound => strings.RolemenuNotFound(guildId, menuId?.ToString() ?? detail),
            RoleMenuError.NameInvalid => strings.RolemenuNameInvalid(guildId),
            RoleMenuError.NoOptions => strings.RolemenuNeedsOption(guildId),
            RoleMenuError.TooManyOptions => strings.RolemenuTooManyOptions(guildId),
            RoleMenuError.DuplicateRole => strings.RolemenuOptionExists(guildId, detail),
            RoleMenuError.RoleMissing => strings.RolemenuRoleNotAssignable(guildId, detail),
            RoleMenuError.RoleNotAssignable => strings.RolemenuRoleNotAssignable(guildId, detail),
            RoleMenuError.RoleAboveActor => strings.RolemenuRoleAboveYou(guildId, detail),
            RoleMenuError.InvalidEmoji => strings.RolemenuInvalidEmoji(guildId, detail),
            RoleMenuError.InvalidChannel when result.Detail is null => strings.RolemenuChannelInvalid(guildId),
            RoleMenuError.InvalidChannel => strings.RolemenuPostFailed(guildId, channelMention),
            RoleMenuError.PostFailed => strings.RolemenuPostFailed(guildId, channelMention),
            RoleMenuError.TextTooLong => strings.RolemenuMessageTooLong(guildId),
            RoleMenuError.InvalidRequiredRole => strings.RolemenuRoleNotAssignable(guildId, detail),
            RoleMenuError.InvalidDuration => strings.RolemenuDurationInvalid(guildId),
            RoleMenuError.InvalidGroup => strings.RolemenuGroupInvalid(guildId),
            RoleMenuError.InvalidColor => strings.RolemenuColorInvalid(guildId),
            RoleMenuError.ImportSourceNotFound => strings.RolemenuImportNotFound(guildId, detail),
            RoleMenuError.ImportNoRoles => strings.RolemenuImportNoRoles(guildId),
            _ => strings.RolemenuFailed(guildId)
        };
    }

    /// <summary>
    ///     Builds the list embed for a guild's menus.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="list">The menus.</param>
    /// <returns>The embed.</returns>
    public EmbedBuilder BuildListEmbed(SocketGuild guild, IReadOnlyList<RoleMenu> list)
    {
        var lines = list.Select(menu => strings.RolemenuListEntry(guild.Id, menu.Id, menu.Name,
            MentionUtils.MentionChannel(menu.ChannelId), menu.Options.Count, StatusText(guild.Id, GetStatus(guild, menu))));
        var title = strings.RolemenuListTitle(guild.Id);
        var body = string.Join('\n', lines).TrimTo(4096);
        return new EmbedBuilder().WithOkColor(guild.Id).WithTitle(title).WithDescription(body);
    }

    /// <summary>
    ///     Builds the list embed for a guild's menu groups.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="list">The groups.</param>
    /// <returns>The embed.</returns>
    public EmbedBuilder BuildGroupListEmbed(SocketGuild guild, IReadOnlyList<RoleMenuGroup> list)
    {
        var lines = list.Select(group => strings.RolemenuGroupListEntry(guild.Id, group.Name,
            MaxText(guild.Id, group.MaxRoles),
            string.Join(", ", menus.Values.Where(m => m.GroupId == group.Id).OrderBy(m => m.Id).Select(m => m.Id))));
        return new EmbedBuilder()
            .WithOkColor(guild.Id)
            .WithTitle(strings.RolemenuGroupListTitle(guild.Id))
            .WithDescription(string.Join('\n', lines).TrimTo(4096));
    }

    /// <summary>
    ///     Builds the info embed for one menu.
    /// </summary>
    /// <param name="guild">The guild.</param>
    /// <param name="menu">The menu.</param>
    /// <returns>The embed.</returns>
    public EmbedBuilder BuildInfoEmbed(SocketGuild guild, RoleMenu menu)
    {
        var guildId = guild.Id;
        var status = GetStatus(guild, menu);
        var required = menu.RequiredRoleId is { } requiredId
            ? MentionUtils.MentionRole(requiredId)
            : strings.RolemenuInfoAnyone(guildId);
        var blocked = ParseRoleIds(menu.BlockedRoleIds);
        var blockedText = blocked.Count == 0 ? strings.RolemenuOff(guildId) : RoleMentions(blocked);
        var expiresText = menu.ExpiresAt is { } expiresAt
            ? TimestampTag.FromDateTime(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc), TimestampTagStyles.Relative)
                .ToString()
            : strings.RolemenuOff(guildId);
        var optionLines = menu.Options.Select(o =>
            (o.Emoji is null ? "" : o.Emoji + " ") + o.Label + " " + MentionUtils.MentionRole(o.RoleId) +
            (o.TempRoleSeconds > 0
                ? " " + strings.RolemenuInfoOptionTemp(guildId, DurationText(guildId, o.TempRoleSeconds))
                : "") +
            (o.MaxHolders > 0 ? " " + strings.RolemenuInfoOptionCap(guildId, o.MaxHolders) : ""));
        var optionsText = string.Join('\n', optionLines).TrimTo(1024);
        if (string.IsNullOrWhiteSpace(optionsText))
            optionsText = strings.RolemenuNeedsOption(guildId);
        var groupText = menu.GroupId is { } groupId && groups.TryGetValue(groupId, out var group)
            ? strings.RolemenuInfoGroupValue(guildId, group.Name, MaxText(guildId, group.MaxRoles))
            : strings.RolemenuOff(guildId);
        var colorText = menu.AccentColor is { } accent ? ColorText(accent) : strings.RolemenuOff(guildId);
        var messageText = GetJumpUrl(menu) ?? StatusText(guildId, RoleMenuStatus.NotPosted);
        var title = strings.RolemenuInfoTitle(guildId, menu.Name, menu.Id).TrimTo(256);

        return new EmbedBuilder()
            .WithOkColor(guildId)
            .WithTitle(title)
            .AddField(strings.RolemenuInfoChannel(guildId), MentionUtils.MentionChannel(menu.ChannelId), true)
            .AddField(strings.RolemenuInfoPicking(guildId), ModeText(guildId, (RoleMenuMode)menu.Mode), true)
            .AddField(strings.RolemenuInfoLimits(guildId),
                strings.RolemenuInfoLimitsValue(guildId, menu.MinRoles, MaxText(guildId, menu.MaxRoles)), true)
            .AddField(strings.RolemenuInfoRequired(guildId), required, true)
            .AddField(strings.RolemenuInfoBlocked(guildId), blockedText.TrimTo(1024), true)
            .AddField(strings.RolemenuInfoTemp(guildId), DurationText(guildId, menu.TempRoleSeconds), true)
            .AddField(strings.RolemenuInfoExpires(guildId), expiresText, true)
            .AddField(strings.RolemenuInfoGroup(guildId), groupText, true)
            .AddField(strings.RolemenuInfoColor(guildId), colorText, true)
            .AddField(strings.RolemenuInfoConfirmation(guildId),
                ReplyText(guildId, (RoleMenuReplyMode)menu.ReplyMode), true)
            .AddField(strings.RolemenuInfoStatus(guildId), StatusText(guildId, status), true)
            .AddField(strings.RolemenuInfoOptions(guildId), optionsText)
            .AddField(strings.RolemenuInfoMessage(guildId), messageText);
    }

    #endregion

    /// <summary>
    ///     A role change the bot made for a member, trusted until it expires.
    /// </summary>
    /// <param name="Added">Roles added.</param>
    /// <param name="Removed">Roles removed.</param>
    /// <param name="Expires">When the record stops being trusted.</param>
    private sealed record RecentRoleChange(HashSet<ulong> Added, HashSet<ulong> Removed, DateTime Expires);
}
