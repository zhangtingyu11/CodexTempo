using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CodexTempo;

internal static class AntigravityUsageReader
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };

    internal static async Task<UsageSnapshot?> ReadLatestAsync()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "antigravity", "daemon");
        if (!Directory.Exists(directory)) return null;

        foreach (var file in new DirectoryInfo(directory).GetFiles("hub_*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc))
        {
            try
            {
                using var discovery = JsonDocument.Parse(await File.ReadAllTextAsync(file.FullName));
                var hub = discovery.RootElement;
                var port = hub.GetProperty("httpPort").GetInt32();
                using var process = Process.GetProcessById(hub.GetProperty("pid").GetInt32());
                if (process.ProcessName != "language_server" || port is < 1 or > 65535 ||
                    process.MainModule?.FileName?.Contains("antigravity", StringComparison.OrdinalIgnoreCase) != true ||
                    !await OwnsListenerAsync(process.Id, port) || process.HasExited) continue;

                using var request = new HttpRequestMessage(HttpMethod.Post,
                    $"http://127.0.0.1:{port}/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary");
                request.Headers.Add("Connect-Protocol-Version", "1");
                request.Headers.Add("X-Codeium-Csrf-Token", hub.GetProperty("csrfToken").GetString());
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var response = await Client.SendAsync(request);
                response.EnsureSuccessStatusCode();
                return Parse(await response.Content.ReadAsStringAsync());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException
                or System.ComponentModel.Win32Exception or HttpRequestException or OperationCanceledException)
            {
                // Discovery files can outlive a hub or be replaced while it restarts.
            }
        }
        return null;
    }

    private static async Task<bool> OwnsListenerAsync(int processId, int port)
    {
        using var command = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano -p TCP")
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        });
        if (command is null) return false;
        var output = await command.StandardOutput.ReadToEndAsync();
        await command.WaitForExitAsync();
        foreach (var line in output.Split('\n'))
        {
            var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length == 5 && columns[0] == "TCP" && columns[2] == "0.0.0.0:0" &&
                (columns[1] == $"127.0.0.1:{port}" || columns[1] == $"0.0.0.0:{port}") &&
                int.TryParse(columns[4], out var owner) && owner == processId) return true;
        }
        return false;
    }

    internal static bool RunSelfTest()
    {
        const string sample = """
            {"response":{"groups":[{"buckets":[
              {"bucketId":"gemini-weekly","remainingFraction":0.75,"resetTime":"2026-12-02T04:00:00Z"},
              {"bucketId":"gemini-5h","remainingFraction":0,"resetTime":"2026-11-25T09:00:00Z"},
              {"bucketId":"3p-5h","remainingFraction":1,"resetTime":"2026-11-25T10:00:00Z"}
            ]}]}}
            """;
        var value = Parse(sample);
        return value?.Week?.RemainingPercent == 75 && value.FiveHour?.RemainingPercent == 0
            && value.FiveHour.ResetsAt.Hour == 9
            && Parse(sample.Replace("gemini-weekly", "other"))?.Week is null
            && Parse(sample.Replace("gemini-", "3p-")) is null;
    }

    internal static UsageSnapshot? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("response", out var response)) root = response;
        if (!root.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return null;
        LimitWindow? five = null, week = null;
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
            foreach (var bucket in buckets.EnumerateArray())
            {
                if (!bucket.TryGetProperty("bucketId", out var id) ||
                    id.GetString() is not ("gemini-5h" or "gemini-weekly") ||
                    (bucket.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True) ||
                    !bucket.TryGetProperty("remainingFraction", out var fraction) ||
                    fraction.ValueKind != JsonValueKind.Number || !fraction.TryGetDouble(out var value) ||
                    !double.IsFinite(value) || value is < 0 or > 1 ||
                    !bucket.TryGetProperty("resetTime", out var time) ||
                    time.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(time.GetString(),
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var reset)) continue;
                if (id.GetString() == "gemini-5h") five = new((1 - value) * 100, 300, reset);
                else week = new((1 - value) * 100, 10080, reset);
            }
        }
        return five is null && week is null ? null : new(five, week, DateTimeOffset.Now, "Antigravity");
    }
}
