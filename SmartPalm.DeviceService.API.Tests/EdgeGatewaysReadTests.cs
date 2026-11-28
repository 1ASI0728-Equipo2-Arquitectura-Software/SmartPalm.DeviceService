using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SmartPalm.DeviceService.Infrastructure.Configuration;
using System.Net;
using System.Net.Http;
using SmartPalm.DeviceService.Api.Controllers;
using SmartPalm.DeviceService.Application.Contracts;
using SmartPalm.DeviceService.Application.Services;
using SmartPalm.DeviceService.Domain.Devices;
using SmartPalm.DeviceService.Domain.Repositories;

namespace SmartPalm.DeviceService.API.Tests;

public class EdgeGatewaysReadTests
{
    private const string Own = "AA:BB:CC:DD:EE:01";
    private const string Other = "AA:BB:CC:DD:EE:02";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Agronomist_WithActiveAffiliation_CanListEligibleGateways()
    {
        var controller = Create("Agronomist", new CropAffiliationClient(new FakeHttpClientFactory().CreateClient(""),
            Options.Create(new CropServiceOptions { BaseUrl = "http://crop-api:8080" })));
        controller.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        var result = Assert.IsType<OkObjectResult>((await controller.GetAllGateways(default)).Result);
        Assert.NotEmpty(Assert.IsAssignableFrom<IReadOnlyList<ConnectivityStatusResponse>>(result.Value));
    }

    [Fact]
    public async Task Agronomist_MixedGateway_FiltersDevicesAndRegistryAndDeniesOtherGateway()
    {
        var factory = new FakeHttpClientFactory();
        var controller = Create("Agronomist", new CropAffiliationClient(factory.CreateClient(""), Options.Create(new CropServiceOptions { BaseUrl = "http://crop-api:8080" })), mixed: true);
        controller.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        var list = Assert.IsType<OkObjectResult>((await controller.GetAllGateways(default)).Result);
        Assert.Equal(Own, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ConnectivityStatusResponse>>(list.Value)).Mac);
        var devices = Assert.IsType<GatewayDevicesResponse>(Assert.IsType<OkObjectResult>((await controller.GetGatewayDevices(Own, default)).Result).Value);
        Assert.Equal(1, Assert.Single(devices.Devices).PlantationId);
        var registry = Assert.IsType<EdgeRegistryResponse>(Assert.IsType<OkObjectResult>((await controller.GetDeviceRegistry(Own, default)).Result).Value);
        Assert.Equal(1, Assert.Single(registry.Registry).PlantationId);
        Assert.DoesNotContain("bootstrapCredentialHash", JsonSerializer.Serialize(registry, JsonOptions));
        Assert.IsType<OkObjectResult>((await controller.GetGatewayConnectivityStatus(Own, default)).Result);
        Assert.IsType<ForbidResult>((await controller.GetGatewayDevices(Other, default)).Result);
        Assert.IsType<ForbidResult>((await controller.GetDeviceRegistry(Other, default)).Result);
        Assert.IsType<ForbidResult>((await controller.GetGatewayConnectivityStatus(Other, default)).Result);
        Assert.Equal("http://crop-api:8080/api/v1/agronomists/1/plantation-affiliations", factory.LastUri);
        Assert.Equal("Bearer test-token", factory.LastAuthorization);
    }

    [Fact]
    public async Task Agronomist_DetachAndUnavailable_AreCheckedOnEveryRequest()
    {
        var factory = new FakeHttpClientFactory();
        var controller = Create("Agronomist", new CropAffiliationClient(factory.CreateClient(""), Options.Create(new CropServiceOptions { BaseUrl = "http://crop-api:8080" })), mixed: true);
        controller.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        Assert.IsType<OkObjectResult>((await controller.GetGatewayConnectivityStatus(Own, default)).Result);
        factory.Response = "[]";
        Assert.IsType<ForbidResult>((await controller.GetGatewayConnectivityStatus(Own, default)).Result);
        var list = Assert.IsType<OkObjectResult>((await controller.GetAllGateways(default)).Result);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ConnectivityStatusResponse>>(list.Value));
        factory.Status = HttpStatusCode.ServiceUnavailable;
        Assert.IsType<ForbidResult>((await controller.GetAllGateways(default)).Result);
        Assert.IsType<ForbidResult>((await controller.GetGatewayDevices(Own, default)).Result);
        factory.Status = HttpStatusCode.OK;
        factory.Response = "{}";
        Assert.IsType<ForbidResult>((await controller.GetDeviceRegistry(Own, default)).Result);
    }

    [Fact]
    public async Task GrowerResponses_OmitCredentialHash()
    {
        var controller = Create("PalmGrower");
        var devices = Assert.IsType<OkObjectResult>((await controller.GetGatewayDevices(Own, default)).Result);
        var registry = Assert.IsType<OkObjectResult>((await controller.GetDeviceRegistry(Own, default)).Result);
        Assert.DoesNotContain("bootstrapCredentialHash", JsonSerializer.Serialize(devices.Value, JsonOptions));
        Assert.DoesNotContain("bootstrapCredentialHash", JsonSerializer.Serialize(registry.Value, JsonOptions));
        Assert.Single(Assert.IsType<GatewayDevicesResponse>(devices.Value).Devices);
        Assert.Single(Assert.IsType<EdgeRegistryResponse>(registry.Value).Registry);
    }

    [Fact]
    public async Task PalmGrower_OnlyListsOwnGateway_AndCannotReadOther()
    {
        var controller = Create("PalmGrower");
        var list = Assert.IsType<OkObjectResult>((await controller.GetAllGateways(default)).Result);
        Assert.Equal(Own, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ConnectivityStatusResponse>>(list.Value)).Mac);
        Assert.IsType<ForbidResult>((await controller.GetGatewayDevices(Other, default)).Result);
        Assert.IsType<ForbidResult>((await controller.GetDeviceRegistry(Other, default)).Result);
    }

    [Fact]
    public async Task Administrator_CanReadAllGatewaysAndDevices()
    {
        var controller = Create("Administrator");
        var list = (await controller.GetAllGateways(default)).Result;
        Assert.Equal(2, Assert.IsAssignableFrom<IReadOnlyList<ConnectivityStatusResponse>>(Assert.IsType<OkObjectResult>(list).Value).Count);
        var devices = Assert.IsType<OkObjectResult>((await controller.GetGatewayDevices(Other, default)).Result);
        var registry = Assert.IsType<OkObjectResult>((await controller.GetDeviceRegistry(Other, default)).Result);
        Assert.Contains("bootstrapCredentialHash", JsonSerializer.Serialize(devices.Value, JsonOptions));
        Assert.Contains("bootstrapCredentialHash", JsonSerializer.Serialize(registry.Value, JsonOptions));
    }

    [Theory]
    [InlineData("Agronomist", Own, false)]
    [InlineData("Agronomist", Other, false)]
    [InlineData("Other", Own, false)]
    [InlineData("Other", Other, false)]
    [InlineData("Agronomist", Own, true)]
    [InlineData("Agronomist", Other, true)]
    [InlineData("Other", Own, true)]
    [InlineData("Other", Other, true)]
    public async Task UnverifiedRoles_CannotReadGatewayDevicesOrRegistry(string role, string gatewayMac, bool registry)
    {
        var controller = Create(role);
        IActionResult? result = registry
            ? (await controller.GetDeviceRegistry(gatewayMac, default)).Result
            : (await controller.GetGatewayDevices(gatewayMac, default)).Result;
        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task AdminController_StillReturnsCredentialHashes()
    {
        var controller = new AdminEdgeGatewaysController(null!, new DeviceQueryService(new Gateways(), new Devices()));
        var response = Assert.IsType<OkObjectResult>((await controller.ListGatewayDevices(Other, default)).Result);
        Assert.Contains("bootstrapCredentialHash", JsonSerializer.Serialize(response.Value, JsonOptions));
    }

    [Fact]
    public async Task Grower_UsesNameIdentifierFallback()
    {
        var controller = Create("PalmGrower");
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Role, "PalmGrower")], "test"));
        var list = Assert.IsType<OkObjectResult>((await controller.GetAllGateways(default)).Result);
        Assert.Equal(Own, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ConnectivityStatusResponse>>(list.Value)).Mac);
        Assert.IsType<OkObjectResult>((await controller.GetGatewayDevices(Own, default)).Result);
    }

    [Fact]
    public async Task Connectivity_RequiresOwnerOrAdministrator_AndDeniesAgronomist()
    {
        var grower = Create("PalmGrower");
        Assert.IsType<OkObjectResult>((await grower.GetGatewayConnectivityStatus(Own, default)).Result);
        Assert.IsType<ForbidResult>((await grower.GetGatewayConnectivityStatus(Other, default)).Result);
        Assert.IsType<OkObjectResult>((await Create("Administrator").GetGatewayConnectivityStatus(Other, default)).Result);
        Assert.IsType<ForbidResult>((await Create("Agronomist").GetGatewayConnectivityStatus(Other, default)).Result);
        Assert.IsType<ForbidResult>((await Create("Agronomist").GetAllGateways(default)).Result);
        Assert.IsType<ForbidResult>((await Create("Other").GetAllGateways(default)).Result);
    }

    private static EdgeGatewaysController Create(string role, CropAffiliationClient? affiliations = null, bool mixed = false)
    {
        var queries = new DeviceQueryService(new Gateways(), new Devices(mixed));
        return new EdgeGatewaysController(null!, queries, affiliations)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "1"), new Claim(ClaimTypes.Role, role)], "test"))
            } }
        };
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        public string Response { get; set; } = "[{\"id\":1,\"agronomistId\":1,\"plantationId\":1,\"affiliatedAt\":\"2026-01-01T00:00:00Z\",\"detachedAt\":null}]";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? LastUri { get; set; }
        public string? LastAuthorization { get; set; }
        public HttpClient CreateClient(string name) => new(new Handler(this));
        private sealed class Handler(FakeHttpClientFactory owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.LastUri = request.RequestUri?.ToString();
                owner.LastAuthorization = request.Headers.Authorization?.ToString();
                return Task.FromResult(new HttpResponseMessage(owner.Status) { Content = new StringContent(owner.Response) });
            }
        }
    }

    private sealed class Gateways : IEdgeGatewayRepository
    {
        private readonly EdgeGateway[] _items = [new(Own, 1, 1, "hash"), new(Other, 2, 1, "hash")];
        public Task<IReadOnlyList<EdgeGateway>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<EdgeGateway>>(_items);
        public Task<EdgeGateway?> FindByMacAsync(string mac, CancellationToken ct, bool tracking = true) => Task.FromResult(_items.SingleOrDefault(x => x.MacAddress == mac));
        public Task AddAsync(EdgeGateway gateway, CancellationToken ct) => throw new NotSupportedException();
        public void Remove(EdgeGateway gateway) => throw new NotSupportedException();
    }

    private sealed class Devices(bool mixed = false) : IIotDeviceRepository
    {
        public Task<IReadOnlyList<IotDevice>> ListByGatewayAsync(string mac, CancellationToken ct) => Task.FromResult<IReadOnlyList<IotDevice>>(
            !mixed ? [new(mac, "11:22:33:44:55:66", 1, 1, 1, "secret-hash")] :
            mac == Own ? [new(mac, "11:22:33:44:55:66", 1, 1, 1, "secret-hash"), new(mac, "11:22:33:44:55:77", 2, 2, 1, "secret-hash")] :
            [new(mac, "11:22:33:44:55:88", 2, 2, 1, "secret-hash")]);
        public Task AddAsync(IotDevice device, CancellationToken ct) => throw new NotSupportedException();
        public Task<IotDevice?> FindByMacAsync(string mac, CancellationToken ct) => throw new NotSupportedException();
        public Task<IotDevice?> FindForUpdateAsync(string mac, CancellationToken ct) => throw new NotSupportedException();
        public void RemoveRange(IEnumerable<IotDevice> devices) => throw new NotSupportedException();
    }
}
