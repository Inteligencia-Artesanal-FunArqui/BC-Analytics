using Microsoft.Extensions.Caching.Memory;
using OsitoPolar.Analytics.Service.Shared.Domain.Model;
using OsitoPolar.Analytics.Service.Shared.Infrastructure.Tokens.JWT.Services;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;

namespace OsitoPolar.Analytics.Service.Telemetry.Application;

/// <summary>
/// Who may write telemetry: service tokens, admins, or the equipment owner.
/// Ownership answers come from the Equipment facade and are cached for 5 minutes
/// (denials only 30 s so a freshly assigned device is not locked out for long).
/// </summary>
public class TelemetryAccess(IEquipmentContextFacade equipment, IProfilesContextFacade profiles, IMemoryCache cache)
{
    public static readonly TimeSpan OwnershipTtl = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DenialTtl = TimeSpan.FromSeconds(30);

    public async Task<bool> CanWriteAsync(User caller, IEnumerable<int> equipmentIds)
    {
        if (caller.Role == Roles.Service || caller.Role == Roles.Admin) return true;
        if (caller.Role != Roles.Owner) return false;
        foreach (var id in equipmentIds.Distinct())
            if (!await OwnsAsync(caller.Id, id)) return false;
        return true;
    }

    private async Task<bool> OwnsAsync(int userId, int equipmentId)
    {
        var key = $"telemetry:own:{userId}:{equipmentId}";
        if (cache.TryGetValue(key, out bool cached)) return cached;
        var ownerId = await profiles.FetchOwnerIdByUserId(userId);
        var owned = ownerId > 0 && await equipment.IsEquipmentOwnedBy(equipmentId, ownerId);
        cache.Set(key, owned, owned ? OwnershipTtl : DenialTtl);
        return owned;
    }
}
