using System.Text.Json.Serialization;

namespace SmartPalm.DeviceService.Application.Contracts;

public record RegistryIotDeviceResponse(
    string IotDeviceMac,
    long OwnerUserId = 0,
    long PlantationId = 0,
    long SectorId = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BootstrapCredentialHash = null,
    bool IsProvisioned = false,
    bool IsActive = true);
