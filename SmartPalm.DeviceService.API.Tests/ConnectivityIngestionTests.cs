using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using SmartPalm.DeviceService.Api.Controllers;
using SmartPalm.DeviceService.Domain.Devices;

namespace SmartPalm.DeviceService.API.Tests;

public class ConnectivityIngestionTests
{
    [Fact]
    public void RegistrationAndHeartbeat_DoNotEstablishIngestionConnectivity()
    {
        var now = DateTime.UtcNow;
        var gateway = new EdgeGateway("AA:BB", 1, now);
        gateway.RegisterHeartbeat(now);
        Assert.False(gateway.IsConnectedAt(now, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void ConnectivityEndpoint_IsNotAnonymous()
    {
        var method = typeof(EdgeGatewaysController).GetMethod(nameof(EdgeGatewaysController.GetGatewayConnectivityStatus))!;
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
    }
}
