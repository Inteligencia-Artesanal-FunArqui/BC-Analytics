using OsitoPolar.Shared.Caching;
using System.Net.Http.Json;
using OsitoPolar.Analytics.Service.Shared.Interfaces.ACL;

namespace OsitoPolar.Analytics.Service.Application.ACL.Services;

/// <summary>
/// HTTP Facade for communicating with Equipment Service
/// Provides READ-ONLY access to equipment data for analytics purposes
/// </summary>
public class EquipmentHttpFacade : IEquipmentContextFacade
{
    private readonly LookupCache? _lookups;
    private readonly HttpClient _httpClient;
    private readonly ILogger<EquipmentHttpFacade> _logger;

    public EquipmentHttpFacade(HttpClient httpClient, ILogger<EquipmentHttpFacade> logger, LookupCache? lookups = null)
    {
        _lookups = lookups;
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<EquipmentDto?> GetEquipmentByIdAsync(int equipmentId)
    {
        try
        {
            _logger.LogInformation("Fetching Equipment {EquipmentId} from Equipment Service", equipmentId);

            var response = await _httpClient.GetAsync($"/api/v1/equipments/{equipmentId}");

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to fetch equipment {EquipmentId}: {StatusCode}", equipmentId, response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<EquipmentResponse>();

            if (result == null)
                return null;

            return new EquipmentDto(
                result.Id,
                result.Name,
                result.Type,
                result.Status,
                result.OwnerId,
                result.OptimalTemperatureMin,
                result.OptimalTemperatureMax,
                result.EnergyConsumptionRating
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while fetching equipment {EquipmentId}", equipmentId);
            return null;
        }
    }

    public Task<bool> EquipmentExists(int equipmentId) =>
        LookupCache.Cached(_lookups, $"EquipmentHttpFacade:EquipmentExists:{equipmentId}", () => EquipmentExistsCore(equipmentId));

    private async Task<bool> EquipmentExistsCore(int equipmentId)
    {
        try
        {
            _logger.LogInformation("Checking if equipment {EquipmentId} exists in Equipment Service", equipmentId);

            var response = await _httpClient.GetAsync($"/api/v1/equipment/exists/{equipmentId}");

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to check if equipment {EquipmentId} exists: {StatusCode}", equipmentId, response.StatusCode);
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<ExistsResponse>();
            return result?.Exists ?? false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while checking if equipment {EquipmentId} exists", equipmentId);
            return false;
        }
    }

    public Task<bool> IsEquipmentOwnedBy(int equipmentId, int ownerId) =>
        LookupCache.Cached(_lookups, $"EquipmentHttpFacade:IsEquipmentOwnedBy:{equipmentId}:{ownerId}", () => IsEquipmentOwnedByCore(equipmentId, ownerId));

    private async Task<bool> IsEquipmentOwnedByCore(int equipmentId, int ownerId)
    {
        try
        {
            _logger.LogInformation("Checking if equipment {EquipmentId} is owned by owner {OwnerId} in Equipment Service", equipmentId, ownerId);

            var response = await _httpClient.GetAsync($"/api/v1/equipment/is-owned-by/{equipmentId}/{ownerId}");

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to check equipment ownership for {EquipmentId} and owner {OwnerId}: {StatusCode}", equipmentId, ownerId, response.StatusCode);
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<OwnershipResponse>();
            return result?.IsOwned ?? false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while checking equipment ownership for {EquipmentId} and owner {OwnerId}", equipmentId, ownerId);
            return false;
        }
    }

    public async Task<IEnumerable<int>> FetchEquipmentIdsByOwnerId(int ownerId)
    {
        try
        {
            _logger.LogInformation("Fetching equipment IDs for owner {OwnerId} from Equipment Service", ownerId);

            // Call Equipment's EquipmentContextFacade directly via a dedicated endpoint
            var response = await _httpClient.GetAsync($"/api/v1/equipment/acl/by-owner/{ownerId}/ids");

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to fetch equipment IDs for owner {OwnerId}: {StatusCode}", ownerId, response.StatusCode);
                return Enumerable.Empty<int>();
            }

            var result = await response.Content.ReadFromJsonAsync<IdsResponse>();
            return result?.Ids ?? Enumerable.Empty<int>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while fetching equipment IDs for owner {OwnerId}", ownerId);
            return Enumerable.Empty<int>();
        }
    }

    public async Task<(decimal minTemp, decimal maxTemp)?> GetEquipmentOptimalTemperatureRange(int equipmentId)
    {
        try
        {
            _logger.LogInformation("Fetching optimal temperature range for equipment {EquipmentId} from Equipment Service", equipmentId);

            var response = await _httpClient.GetAsync($"/api/v1/equipment/acl/{equipmentId}/temperature-range");

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to fetch temperature range for equipment {EquipmentId}: {StatusCode}", equipmentId, response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<TemperatureRangeResponse>();
            if (result == null) return null;

            return (result.MinTemp, result.MaxTemp);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while fetching temperature range for equipment {EquipmentId}", equipmentId);
            return null;
        }
    }

    public async Task<(DateTimeOffset installationDate, decimal minTemp, decimal maxTemp)?> GetEquipmentMaintenanceData(int equipmentId)
    {
        try
        {
            _logger.LogInformation("Fetching maintenance data for equipment {EquipmentId} from Equipment Service", equipmentId);

            var response = await _httpClient.GetAsync($"/api/v1/equipment/acl/{equipmentId}/maintenance-data");

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to fetch maintenance data for equipment {EquipmentId}: {StatusCode}", equipmentId, response.StatusCode);
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<MaintenanceDataResponse>();
            if (result == null) return null;

            return (result.InstallationDate, result.MinTemp, result.MaxTemp);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while fetching maintenance data for equipment {EquipmentId}", equipmentId);
            return null;
        }
    }
}

// Response DTOs for HTTP communication
internal record EquipmentCountResponse(int Count);

internal record IdsResponse(List<int> Ids);

internal record EquipmentResponse(
    int Id,
    string Name,
    string Type,
    string Status,
    int OwnerId,
    decimal? OptimalTemperatureMin,
    decimal? OptimalTemperatureMax,
    decimal? EnergyConsumptionRating
);

internal record ExistsResponse(bool Exists);

internal record OwnershipResponse(bool IsOwned);

internal record TemperatureRangeResponse(decimal MinTemp, decimal MaxTemp);

internal record MaintenanceDataResponse(DateTimeOffset InstallationDate, decimal MinTemp, decimal MaxTemp);
