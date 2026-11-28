using SmartPalm.DeviceService.Application.Contracts;
using SmartPalm.DeviceService.Domain.Devices;
using SmartPalm.DeviceService.Domain.Model.Queries;
using SmartPalm.DeviceService.Domain.Repositories;

namespace SmartPalm.DeviceService.Application.Services;

public class DeviceQueryService(IEdgeGatewayRepository gateways, IIotDeviceRepository devices)
{
    private static readonly TimeSpan ConnectivityTimeout = TimeSpan.FromMinutes(1);

    public async Task<IReadOnlyList<ConnectivityStatusResponse>> HandleAsync(
        GetAllEdgeGatewaysQuery query,
        CancellationToken cancellationToken,
        long? ownerUserId = null,
        IReadOnlySet<long>? plantations = null)
    {
        var now = DateTime.UtcNow;
        var result = new List<ConnectivityStatusResponse>();
        foreach (var gateway in await gateways.ListAsync(cancellationToken))
        {
            if (ownerUserId.HasValue && (ownerUserId.Value <= 0 || gateway.OwnerUserId != ownerUserId.Value)) continue;
            if (plantations != null && !(await devices.ListByGatewayAsync(gateway.MacAddress, cancellationToken)).Any(d => d.IsActive && plantations.Contains(d.PlantationId))) continue;
            result.Add(Map(gateway, now));
        }
        return result;
    }

    public async Task<ConnectivityStatusResponse> HandleAsync(
        GetGatewayConnectivityQuery query,
        CancellationToken cancellationToken)
    {
        var gateway = await RequiredGatewayAsync(query.GatewayMac, cancellationToken);
        return Map(gateway, DateTime.UtcNow);
    }

    public async Task<GatewayDevicesResponse> HandleAsync(
        GetGatewayDevicesQuery query,
        CancellationToken cancellationToken,
        bool includeCredentialHashes = true,
        IReadOnlySet<long>? plantations = null)
    {
        var gateway = await RequiredGatewayAsync(query.GatewayMac, cancellationToken);
        var registered = await devices.ListByGatewayAsync(gateway.MacAddress, cancellationToken);
        return new GatewayDevicesResponse(
            gateway.MacAddress,
            registered.Where(value => plantations == null || (value.IsActive && plantations.Contains(value.PlantationId))).Select(value => new GatewayDeviceResponse(
                value.MacAddress,
                value.OwnerUserId,
                value.PlantationId,
                value.SectorId,
                includeCredentialHashes ? value.BootstrapCredentialHash : null,
                value.IsProvisioned,
                value.IsActive)).ToArray());
    }

    public async Task<EdgeRegistryResponse> HandleAsync(
        GetEdgeRegistryQuery query,
        CancellationToken cancellationToken,
        bool includeCredentialHashes = true,
        IReadOnlySet<long>? plantations = null)
    {
        var registered = await HandleAsync(new GetGatewayDevicesQuery(query.GatewayMac), cancellationToken, includeCredentialHashes, plantations);
        return new EdgeRegistryResponse(
            registered.GatewayMac,
            registered.Devices.Select(value => new RegistryIotDeviceResponse(
                value.DeviceMac,
                value.OwnerUserId,
                value.PlantationId,
                value.SectorId,
                value.BootstrapCredentialHash,
                value.IsProvisioned,
                value.IsActive)).ToArray());
    }

    public async Task<bool> HasAuthorizedDeviceAsync(string mac, IReadOnlySet<long> plantations, CancellationToken cancellationToken)
    {
        var gateway = await RequiredGatewayAsync(mac, cancellationToken);
        return (await devices.ListByGatewayAsync(gateway.MacAddress, cancellationToken)).Any(d => d.IsActive && plantations.Contains(d.PlantationId));
    }

    public async Task<bool> IsGatewayOwnerAsync(string mac, long ownerUserId, CancellationToken cancellationToken) =>
        ownerUserId > 0 && (await RequiredGatewayAsync(mac, cancellationToken)).OwnerUserId == ownerUserId;

    private async Task<EdgeGateway> RequiredGatewayAsync(string mac, CancellationToken cancellationToken) =>
        await gateways.FindByMacAsync(EdgeGateway.NormalizeMac(mac), cancellationToken, tracking: false)
        ?? throw new KeyNotFoundException("Edge Device not found.");

    private static ConnectivityStatusResponse Map(EdgeGateway gateway, DateTime now)
    {
        var connected = gateway.IsConnectedAt(now, ConnectivityTimeout);
        return new ConnectivityStatusResponse(gateway.MacAddress, connected, connected ? "connected" : "offline");
    }
}
