using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace SmartPalm.DeviceService.Infrastructure.Configuration;

public sealed class CropServiceOptions
{
    public const string SectionName = "CropService";
    public string? BaseUrl { get; init; }
}

public sealed class CropAffiliationClient(HttpClient http, IOptions<CropServiceOptions> options)
{
    // Null means the authoritative lookup failed, not an empty affiliation set.
    public async Task<HashSet<long>?> GetActiveAsync(long actorId, string authorization, CancellationToken cancellationToken)
    {
        if (actorId <= 0 || !Uri.TryCreate(options.Value.BaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment) ||
            !AuthenticationHeaderValue.TryParse(authorization, out var bearer) ||
            !string.Equals(bearer.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(bearer.Parameter)) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, $"/api/v1/agronomists/{actorId}/plantation-affiliations"));
            request.Headers.Authorization = bearer;
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var result = new HashSet<long>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var recordId) || !recordId.TryGetInt64(out var affiliationId) || affiliationId <= 0 ||
                    !item.TryGetProperty("agronomistId", out var actor) || !actor.TryGetInt64(out var id) || id != actorId ||
                    !item.TryGetProperty("plantationId", out var plantation) || !plantation.TryGetInt64(out var plantationId) || plantationId <= 0 ||
                    !item.TryGetProperty("affiliatedAt", out var affiliated) || affiliated.ValueKind != JsonValueKind.String || !affiliated.TryGetDateTime(out _) ||
                    !item.TryGetProperty("detachedAt", out var detached) || (detached.ValueKind != JsonValueKind.Null && (detached.ValueKind != JsonValueKind.String || !detached.TryGetDateTime(out _)))) return null;
                if (detached.ValueKind == JsonValueKind.Null) result.Add(plantationId);
            }
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException or IOException)
        {
            return null;
        }
    }
}
