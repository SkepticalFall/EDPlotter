using System.Net.Http;
using System.Text.Json;

namespace EDPlotter.Services;

public sealed class EdsmClient
{
    private static readonly Uri BaseUri = new("https://www.edsm.net");
    private readonly HttpClient _httpClient = new() { BaseAddress = BaseUri, Timeout = TimeSpan.FromSeconds(30) };

    public async Task<HashSet<string>> FindExistingSystemsAsync(
        IEnumerable<string> systemNames,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var names = systemNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int chunkSize = 80;
        var checkedCount = 0;

        foreach (var chunk in names.Chunk(chunkSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var queryParts = chunk
                .Select(name => $"systemName%5B%5D={Uri.EscapeDataString(name)}")
                .Append("showId=1");
            var uri = $"/api-v1/systems?{string.Join('&', queryParts)}";

            using var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"EDSM returned HTTP {(int)response.StatusCode}.");
            }

            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var nameProperty))
                    {
                        var name = nameProperty.GetString();
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            existing.Add(name);
                        }
                    }
                }
            }

            checkedCount += chunk.Length;
            progress?.Report($"Checked {checkedCount:N0}/{names.Count:N0} systems in EDSM; {existing.Count:N0} already known.");
        }

        return existing;
    }
}
