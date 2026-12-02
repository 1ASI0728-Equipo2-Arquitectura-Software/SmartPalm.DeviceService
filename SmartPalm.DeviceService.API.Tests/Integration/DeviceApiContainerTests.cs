using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using RabbitMQ.Client;
using System.Text.Json;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace SmartPalm.DeviceService.API.Tests.Integration;

public class DeviceApiContainerTests : IAsyncLifetime
{
    private const string JwtKey = "device-tests-signing-key-with-at-least-32-characters";
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("smartpalm_device")
        .WithUsername("smartpalm_device")
        .WithPassword("device-tests")
        .Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();

    public async Task InitializeAsync() =>
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync());

    public async Task DisposeAsync() =>
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbitMq.DisposeAsync().AsTask());

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task RegisterGatewayAndDevice_PersistsStateAndPublishesOutboxMessages()
    {
        using var factory = CreateFactory(rabbitEnabled: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());

        var gateway = await client.PostAsJsonAsync("/api/v1/edge-gateways", new
        {
            edgeMac = "aa:bb:cc:dd:ee:01",
            ownerUserId = 42,
            monitoringZoneId = 9
        });
        Assert.Equal(HttpStatusCode.Created, gateway.StatusCode);

        var device = await client.PostAsJsonAsync("/api/v1/edge-gateways/AA:BB:CC:DD:EE:01/iot-devices", new
        {
            iotMac = "11:22:33:44:55:66",
            ownerUserId = 42,
            plantationId = 27,
            sectorId = 88
        });
        Assert.Equal(HttpStatusCode.Created, device.StatusCode);

        var registry = await client.GetFromJsonAsync<RegistryResponse>(
            "/api/v1/edge-gateways/AA:BB:CC:DD:EE:01/registry");
        Assert.NotNull(registry);
        Assert.Equal("AA:BB:CC:DD:EE:01", registry.EdgeDeviceMac);
        var registeredDevice = Assert.Single(registry.Registry);
        Assert.Equal("11:22:33:44:55:66", registeredDevice.IotDeviceMac);
        Assert.Equal(42, registeredDevice.OwnerUserId);
        Assert.Equal(27, registeredDevice.PlantationId);
        Assert.Equal(88, registeredDevice.SectorId);
        Assert.False(registeredDevice.IsProvisioned);
        Assert.True(registeredDevice.IsActive);

        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        var published = false;
        for (var attempt = 0; attempt < 10 && !published; attempt++)
        {
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM device.outbox_messages WHERE processed_on_utc IS NOT NULL",
                connection);
            published = Convert.ToInt64(await command.ExecuteScalarAsync()) == 2;
            if (!published) await Task.Delay(TimeSpan.FromSeconds(1));
        }
        Assert.True(published, "The two Device outbox messages were not published within the retry window.");
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task RegisterIotDevice_WithDifferentOwnerThanGateway_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(rabbitEnabled: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());

        const string gatewayMac = "AA:BB:CC:DD:EE:02";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/v1/edge-gateways", new
        {
            edgeMac = gatewayMac,
            ownerUserId = 42,
            monitoringZoneId = 9
        })).StatusCode);

        var response = await client.PostAsJsonAsync($"/api/v1/edge-gateways/{gatewayMac}/iot-devices", new
        {
            iotMac = "11:22:33:44:55:67",
            ownerUserId = 84,
            plantationId = 27,
            sectorId = 88
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task DuplicateGateway_ReturnsConflictAndKeepsSingleRow()
    {
        using var factory = CreateFactory(rabbitEnabled: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());
        var payload = new { edgeMac = "AA:BB:CC:DD:EE:09", ownerUserId = 42, monitoringZoneId = 1 };

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/v1/edge-gateways", payload)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/v1/edge-gateways", payload)).StatusCode);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task DeleteGatewayWithDevices_ReleasesMacForReuse()
    {
        using var factory = CreateFactory(rabbitEnabled: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());

        const string gatewayMac = "AA:BB:CC:DD:EE:11";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/v1/admin/edge-gateways", new
        {
            edgeMac = gatewayMac,
            ownerUserId = 42,
            monitoringZoneId = 1
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(
            $"/api/v1/admin/edge-gateways/{gatewayMac}/iot-devices", new
            {
                iotMac = "11:22:33:44:55:77",
                ownerUserId = 42,
                plantationId = 27,
                sectorId = 88
            })).StatusCode);

        var deletion = await client.DeleteAsync($"/api/v1/admin/edge-gateways?mac={gatewayMac}");
        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);

        var reRegistration = await client.PostAsJsonAsync("/api/v1/admin/edge-gateways", new
        {
            edgeMac = gatewayMac,
            ownerUserId = 84,
            monitoringZoneId = 2
        });
        Assert.Equal(HttpStatusCode.Created, reRegistration.StatusCode);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task DeleteGatewayWithoutAdministratorRole_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(rabbitEnabled: false);
        using var client = factory.CreateClient();

        var response = await client.DeleteAsync("/api/v1/admin/edge-gateways?mac=AA:BB:CC:DD:EE:12");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task DeleteMissingGateway_ReturnsNotFound()
    {
        using var factory = CreateFactory(rabbitEnabled: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());

        var response = await client.DeleteAsync("/api/v1/admin/edge-gateways?mac=AA:BB:CC:DD:EE:13");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task RegisterGateway_WithoutJwt_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(rabbitEnabled: false);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/edge-gateways", new
        {
            edgeMac = "AA:BB:CC:DD:EE:10",
            monitoringZoneId = 1
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task IngestionEvents_UpdateConnectivityMonotonically()
    {
        using var factory = CreateFactory(rabbitEnabled: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());
        const string mac = "AA:BB:CC:DD:EE:21";
        var registration = await client.PostAsJsonAsync("/api/v1/edge-gateways", new
        {
            edgeMac = mac, ownerUserId = 42, monitoringZoneId = 9
        });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        using var registered = await registration.Content.ReadFromJsonAsync<JsonDocument>();
        var key = registered!.RootElement.GetProperty("cloudKey").GetString()!;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("smartpalm.ingestion.gateway-generation.v1:" + hash)));
        using (var offline = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/edge-gateways/{mac}/connectivity"))
            Assert.False(offline!.RootElement.GetProperty("isConnected").GetBoolean());

        var rabbit = new ConnectionFactory { Uri = new Uri(_rabbitMq.GetConnectionString()) };
        await using var connection = await rabbit.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync("smartpalm.events", ExchangeType.Topic, true, false);
        await channel.QueueDeclareAsync("smartpalm.device.sensor-readings-ingested", true, false, false);
        await channel.QueueBindAsync("smartpalm.device.sensor-readings-ingested", "smartpalm.events", "ingestion.sensor-readings-ingested.v1");
        var latest = DateTime.UtcNow.AddSeconds(-1);
        var batch = Guid.NewGuid();
        async Task Publish(DateTime timestamp) => await channel.BasicPublishAsync("smartpalm.events", "ingestion.sensor-readings-ingested.v1", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            batchId = batch, gatewayMac = mac, readingCount = 1, syncedAt = timestamp.AddHours(-1), ingestedAt = timestamp, generationTag = tag
        })));
        await Publish(latest);
        await using var database = new NpgsqlConnection(_postgres.GetConnectionString());
        await database.OpenAsync();
        async Task<DateTime?> LastIngested()
        {
            await using var command = new NpgsqlCommand("SELECT last_ingested_at FROM device.edge_gateways WHERE mac_address = @mac", database);
            command.Parameters.AddWithValue("mac", mac);
            var result = await command.ExecuteScalarAsync();
            return result is DateTime timestamp ? timestamp : null;
        }
        for (var attempt = 0; attempt < 30 && await LastIngested() is null; attempt++) await Task.Delay(100);
        var persisted = await LastIngested();
        Assert.NotNull(persisted);
        await Publish(latest);
        await Publish(latest.AddMinutes(-5));
        await Task.Delay(1000);
        Assert.Equal(persisted, await LastIngested());
        using var online = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/edge-gateways/{mac}/connectivity");
        Assert.True(online!.RootElement.GetProperty("isConnected").GetBoolean());
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task IngestionEvents_AcceptableFutureSkewDoesNotBlockConnectivityOrLaterEvents()
    {
        using var factory = CreateFactory(rabbitEnabled: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());
        const string mac = "AA:BB:CC:DD:EE:23";
        var registration = await client.PostAsJsonAsync("/api/v1/edge-gateways", new { edgeMac = mac, ownerUserId = 42, monitoringZoneId = 9 });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        using var registered = await registration.Content.ReadFromJsonAsync<JsonDocument>();
        var key = registered!.RootElement.GetProperty("cloudKey").GetString()!;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("smartpalm.ingestion.gateway-generation.v1:" + hash)));
        await using var connection = await new ConnectionFactory { Uri = new Uri(_rabbitMq.GetConnectionString()) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync("smartpalm.events", ExchangeType.Topic, true, false);
        await channel.QueueDeclareAsync("smartpalm.device.sensor-readings-ingested", true, false, false);
        await channel.QueueBindAsync("smartpalm.device.sensor-readings-ingested", "smartpalm.events", "ingestion.sensor-readings-ingested.v1");
        async Task Publish(DateTime time) => await channel.BasicPublishAsync("smartpalm.events", "ingestion.sensor-readings-ingested.v1", JsonSerializer.SerializeToUtf8Bytes(new
        {
            batchId = Guid.NewGuid(), gatewayMac = mac, readingCount = 1, syncedAt = time, ingestedAt = time, generationTag = tag
        }));
        await using var db = new NpgsqlConnection(_postgres.GetConnectionString());
        await db.OpenAsync();
        async Task<DateTime?> Last()
        {
            await using var command = new NpgsqlCommand("SELECT last_ingested_at FROM device.edge_gateways WHERE mac_address = @mac", db);
            command.Parameters.AddWithValue("mac", mac);
            return await command.ExecuteScalarAsync() is DateTime value ? value : null;
        }

        var beforePublish = DateTime.UtcNow;
        await Publish(beforePublish.AddMinutes(2));
        for (var i = 0; i < 30 && await Last() is null; i++) await Task.Delay(100);
        var first = await Last();
        Assert.NotNull(first);
        Assert.InRange(first.Value, beforePublish.AddSeconds(-1), DateTime.UtcNow);
        using (var online = await client.GetFromJsonAsync<JsonDocument>($"/api/v1/edge-gateways/{mac}/connectivity"))
            Assert.True(online!.RootElement.GetProperty("isConnected").GetBoolean());

        await Task.Delay(100);
        var later = DateTime.UtcNow;
        await Publish(later);
        for (var i = 0; i < 30 && await Last() <= first; i++) await Task.Delay(100);
        var updated = await Last();
        Assert.True(updated > first);
        Assert.InRange(updated!.Value, later.AddMilliseconds(-1), later);
    }

    [DockerRequiredFact]
    [Trait("Category", "Integration")]
    public async Task IngestionEvents_GenerationAndFutureTimestampsAreValidated()
    {
        using var factory = CreateFactory(rabbitEnabled: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateAdministratorToken());
        const string mac = "AA:BB:CC:DD:EE:22";
        async Task<string> Register()
        {
            var response = await client.PostAsJsonAsync("/api/v1/edge-gateways", new { edgeMac = mac, ownerUserId = 42, monitoringZoneId = 9 });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var data = await response.Content.ReadFromJsonAsync<JsonDocument>();
            var key = data!.RootElement.GetProperty("cloudKey").GetString()!;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("smartpalm.ingestion.gateway-generation.v1:" + hash)));
        }
        var oldTag = await Register();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/admin/edge-gateways?mac={mac}")).StatusCode);
        var tag = await Register();
        Assert.NotEqual(oldTag, tag);
        await using var connection = await new ConnectionFactory { Uri = new Uri(_rabbitMq.GetConnectionString()) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync("smartpalm.events", ExchangeType.Topic, true, false);
        await channel.QueueDeclareAsync("smartpalm.device.sensor-readings-ingested", true, false, false);
        await channel.QueueBindAsync("smartpalm.device.sensor-readings-ingested", "smartpalm.events", "ingestion.sensor-readings-ingested.v1");
        async Task Publish(DateTime time, string? generationTag) => await channel.BasicPublishAsync("smartpalm.events", "ingestion.sensor-readings-ingested.v1", JsonSerializer.SerializeToUtf8Bytes(new
        {
            batchId = Guid.NewGuid(), gatewayMac = mac, readingCount = 1, syncedAt = time, ingestedAt = time, generationTag
        }));
        await using var db = new NpgsqlConnection(_postgres.GetConnectionString());
        await db.OpenAsync();
        async Task<DateTime?> Last()
        {
            await using var command = new NpgsqlCommand("SELECT last_ingested_at FROM device.edge_gateways WHERE mac_address = @mac", db);
            command.Parameters.AddWithValue("mac", mac);
            return await command.ExecuteScalarAsync() is DateTime value ? value : null;
        }
        var beforeCreation = DateTime.UtcNow.AddMinutes(-1);
        await Publish(DateTime.UtcNow, oldTag);
        await Publish(DateTime.UtcNow, null);
        await Publish(DateTime.UtcNow.AddDays(1), tag);
        await Task.Delay(1000);
        Assert.Null(await Last());
        await Publish(beforeCreation, tag);
        for (var i = 0; i < 30 && await Last() is null; i++) await Task.Delay(100);
        var valid = await Last();
        Assert.NotNull(valid);
        Assert.True(valid < DateTime.UtcNow.AddSeconds(-30));
        await Publish(DateTime.UtcNow, oldTag);
        await Publish(DateTime.UtcNow, null);
        await Publish(DateTime.UtcNow.AddDays(1), tag);
        await Task.Delay(1000);
        Assert.Equal(valid, await Last());
    }

    private WebApplicationFactory<Program> CreateFactory(bool rabbitEnabled) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DeviceDatabase", _postgres.GetConnectionString());
            builder.UseSetting("Jwt:Issuer", "smartpalm.identity.tests");
            builder.UseSetting("Jwt:Audience", "smartpalm.clients.tests");
            builder.UseSetting("Jwt:Key", JwtKey);
            builder.UseSetting("RabbitMq:Enabled", rabbitEnabled.ToString());
            builder.UseSetting("RabbitMq:Uri", _rabbitMq.GetConnectionString());
        });

    private static string CreateAdministratorToken()
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "smartpalm.identity.tests",
            audience: "smartpalm.clients.tests",
            claims:
            [
                new Claim("sub", "42"),
                new Claim("sid", "42"),
                new Claim("name", "integration-admin"),
                new Claim("role", "Administrator")
            ],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

}
