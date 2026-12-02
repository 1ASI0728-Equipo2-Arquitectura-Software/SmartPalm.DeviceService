using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using SmartPalm.DeviceService.Domain.Devices;
using SmartPalm.DeviceService.Infrastructure.Configuration;
using SmartPalm.DeviceService.Infrastructure.Persistence;

namespace SmartPalm.DeviceService.Infrastructure.Messaging;

internal sealed record SensorReadingsIngestedEvent(Guid BatchId, string GatewayMac, int ReadingCount, DateTime SyncedAt, DateTime IngestedAt, string? GenerationTag = null);

internal sealed class SensorReadingsIngestedConsumer(IServiceScopeFactory scopes, IOptions<RabbitMqOptions> options, ILogger<SensorReadingsIngestedConsumer> logger) : BackgroundService
{
    private readonly RabbitMqOptions settings = options.Value;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!settings.Enabled) return;
        while (!token.IsCancellationRequested)
        {
            try { await ConsumeAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogWarning(exception, "Ingestion connectivity consumer disconnected."); await Task.Delay(3000, token); }
        }
    }

    private async Task ConsumeAsync(CancellationToken token)
    {
        var factory = new ConnectionFactory { Uri = new Uri(settings.Uri), AutomaticRecoveryEnabled = true };
        await using var connection = await factory.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        await channel.ExchangeDeclareAsync(settings.Exchange, ExchangeType.Topic, true, false, cancellationToken: token);
        const string queue = "smartpalm.device.sensor-readings-ingested";
        await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: token);
        await channel.QueueBindAsync(queue, settings.Exchange, "ingestion.sensor-readings-ingested.v1", cancellationToken: token);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, args) =>
        {
            try
            {
                using var document = JsonDocument.Parse(args.Body.ToArray());
                var payload = document.RootElement.TryGetProperty("payload", out var value) ? value : document.RootElement;
                var message = payload.Deserialize<SensorReadingsIngestedEvent>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    ?? throw new JsonException("Invalid ingestion event.");
                if (message.BatchId == Guid.Empty || message.ReadingCount <= 0 || message.IngestedAt == default)
                    throw new JsonException("Invalid ingestion event fields.");
                var mac = EdgeGateway.NormalizeMac(message.GatewayMac);
                var ingestedAt = message.IngestedAt.ToUniversalTime();
                var receivedAt = DateTime.UtcNow;
                using var scope = scopes.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<DeviceDbContext>();
                var hash = await context.EdgeGateways.Where(g => g.MacAddress == mac)
                    .Select(g => g.CredentialHash).SingleOrDefaultAsync(token);
                if (!string.IsNullOrWhiteSpace(hash) && !string.IsNullOrWhiteSpace(message.GenerationTag) &&
                    ingestedAt <= receivedAt.AddMinutes(5))
                {
                    // Never let tolerated sender clock skew put connectivity in the future.
                    if (ingestedAt > receivedAt) ingestedAt = receivedAt;
                    var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                        "smartpalm.ingestion.gateway-generation.v1:" + hash.Trim().ToUpperInvariant())));
                    if (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tag), Encoding.UTF8.GetBytes(message.GenerationTag)))
                    {
                        // Recheck the hash atomically to exclude deletion and re-registration races.
                        await context.EdgeGateways.Where(g => g.MacAddress == mac && g.CredentialHash == hash &&
                                (g.LastIngestedAt == null || g.LastIngestedAt < ingestedAt))
                            .ExecuteUpdateAsync(setters => setters.SetProperty(g => g.LastIngestedAt, ingestedAt), token);
                    }
                }
                await channel.BasicAckAsync(args.DeliveryTag, false, token);
            }
            catch (Exception exception) { logger.LogError(exception, "Ingestion connectivity event failed."); await channel.BasicNackAsync(args.DeliveryTag, false, true, token); }
        };
        await channel.BasicConsumeAsync(queue, false, consumer, token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
}
