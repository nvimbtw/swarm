using NetCord;
using NetCord.Rest;

namespace DiscordBot.Commands;

internal static class ProjectCommandAuthorization
{
    public static bool CanManageProjectChannels(ulong ownerId, ulong userId, Permissions permissions,
        IEnumerable<(ulong Id, string Name)> guildRoles, IEnumerable<ulong> userRoleIds)
    {
        if (ownerId == userId || permissions.HasFlag(Permissions.ManageChannels) ||
            permissions.HasFlag(Permissions.Administrator))
            return true;

        var managementRoleIds = guildRoles
            .Where(role => role.Name.Equals("Owner", StringComparison.OrdinalIgnoreCase) ||
                role.Name.Equals("Admin", StringComparison.OrdinalIgnoreCase))
            .Select(role => role.Id)
            .ToHashSet();
        return userRoleIds.Any(managementRoleIds.Contains);
    }

    public static async Task<bool> IsAuthorizedAsync(RestClient rest, ulong guildId, ulong ownerId,
        ulong userId, CancellationToken ct)
    {
        if (ownerId == userId)
            return true;

        var guild = await rest.GetGuildAsync(guildId, cancellationToken: ct);
        var member = await rest.GetGuildUserAsync(guildId, userId, cancellationToken: ct);
        var roles = await rest.GetGuildRolesAsync(guildId, cancellationToken: ct);
        return CanManageProjectChannels(ownerId, userId, member.GetPermissions(guild),
            roles.Select(role => (role.Id, role.Name)), member.RoleIds);
    }
}
