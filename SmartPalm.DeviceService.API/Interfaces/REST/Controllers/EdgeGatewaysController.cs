using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartPalm.DeviceService.Api.Resources;
using SmartPalm.DeviceService.Api.Transform;
using SmartPalm.DeviceService.Application.Contracts;
using SmartPalm.DeviceService.Application.Services;
using SmartPalm.DeviceService.Domain.Model.Queries;
using SmartPalm.DeviceService.Infrastructure.Configuration;

namespace SmartPalm.DeviceService.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/edge-gateways")]
public class EdgeGatewaysController(
    DeviceCommandService commands,
    DeviceQueryService queries,
    CropAffiliationClient? affiliations = null) : ControllerBase
{
    [HttpPost]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> RegisterEdgeDevice(
        EdgeDeviceRegistrationResource resource,
        CancellationToken cancellationToken)
    {
        var registration = await commands.RegisterGatewayAsync(resource.ToCommand(), cancellationToken);
        return Created($"/api/v1/edge-gateways/{resource.EdgeMac}", registration);
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ConnectivityStatusResponse>>> GetAllGateways(CancellationToken cancellationToken)
    {
        if (IsAgronomist)
        {
            var plantations = await GetAffiliations(cancellationToken);
            if (plantations == null) return Forbid();
            return Ok(await queries.HandleAsync(new GetAllEdgeGatewaysQuery(), cancellationToken, plantations: plantations));
        }
        if (!User.IsInRole("Administrator") && !IsGrower) return Forbid();
        return Ok(await queries.HandleAsync(new GetAllEdgeGatewaysQuery(), cancellationToken, IsGrower ? ActorId : null));
    }

    [HttpPost("{gatewayMac}/iot-devices")]
    [Authorize(Roles = "Administrator")]
    public async Task<IActionResult> RegisterIotDevice(
        string gatewayMac,
        IotDeviceRegistrationResource resource,
        CancellationToken cancellationToken)
    {
        var registration = await commands.RegisterIotDeviceAsync(resource.ToCommand(gatewayMac), cancellationToken);
        return Created($"/api/v1/edge-gateways/{gatewayMac}/iot-devices/{resource.IotMac}", registration);
    }

    [HttpGet("{gatewayMac}/devices")]
    public async Task<ActionResult<GatewayDevicesResponse>> GetGatewayDevices(
        string gatewayMac,
        CancellationToken cancellationToken)
    {
        if (IsAgronomist)
        {
            var plantations = await GetAffiliations(cancellationToken);
            if (plantations == null || !await queries.HasAuthorizedDeviceAsync(gatewayMac, plantations, cancellationToken)) return Forbid();
            return Ok(await queries.HandleAsync(new GetGatewayDevicesQuery(gatewayMac), cancellationToken, false, plantations));
        }
        if (!User.IsInRole("Administrator") &&
            (!IsGrower || !await queries.IsGatewayOwnerAsync(gatewayMac, ActorId, cancellationToken))) return Forbid();
        return Ok(await queries.HandleAsync(new GetGatewayDevicesQuery(gatewayMac), cancellationToken, User.IsInRole("Administrator")));
    }

    [HttpGet("{gatewayMac}/registry")]
    public async Task<ActionResult<EdgeRegistryResponse>> GetDeviceRegistry(
        string gatewayMac,
        CancellationToken cancellationToken)
    {
        if (IsAgronomist)
        {
            var plantations = await GetAffiliations(cancellationToken);
            if (plantations == null || !await queries.HasAuthorizedDeviceAsync(gatewayMac, plantations, cancellationToken)) return Forbid();
            return Ok(await queries.HandleAsync(new GetEdgeRegistryQuery(gatewayMac), cancellationToken, false, plantations));
        }
        if (!User.IsInRole("Administrator") &&
            (!IsGrower || !await queries.IsGatewayOwnerAsync(gatewayMac, ActorId, cancellationToken))) return Forbid();
        return Ok(await queries.HandleAsync(new GetEdgeRegistryQuery(gatewayMac), cancellationToken, User.IsInRole("Administrator")));
    }

    private bool IsAgronomist => User.IsInRole("Agronomist") && !User.IsInRole("Administrator") && !User.IsInRole("PalmGrower");
    private Task<HashSet<long>?> GetAffiliations(CancellationToken cancellationToken) =>
        affiliations == null ? Task.FromResult<HashSet<long>?>(null) : affiliations.GetActiveAsync(ActorId, Request.Headers.Authorization.ToString(), cancellationToken);

    private bool IsGrower => User.IsInRole("PalmGrower") && !User.IsInRole("Administrator");
    private long ActorId => long.TryParse(User.FindFirst("sub")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) && id > 0 ? id : 0;

    [HttpGet("{gatewayMac}/connectivity")]
    public async Task<ActionResult<ConnectivityStatusResponse>> GetGatewayConnectivityStatus(
        string gatewayMac,
        CancellationToken cancellationToken)
    {
        if (IsAgronomist)
        {
            var plantations = await GetAffiliations(cancellationToken);
            if (plantations == null || !await queries.HasAuthorizedDeviceAsync(gatewayMac, plantations, cancellationToken)) return Forbid();
        }
        else if (!User.IsInRole("Administrator"))
        {
            if (!IsGrower || !await queries.IsGatewayOwnerAsync(gatewayMac, ActorId, cancellationToken)) return Forbid();
        }
        return Ok(await queries.HandleAsync(new GetGatewayConnectivityQuery(gatewayMac), cancellationToken));
    }
}
