using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using RdtClient.Data.Models.Data;

namespace RdtClient.Service.Services;

public interface IArrInterlock
{
    /// <summary>
    ///     Returns the first file path of the torrent that matches the configured reject regex, or null.
    /// </summary>
    public String? FindRejectedFile(Torrent torrent);

    /// <summary>
    ///     Asks every configured arr service to blocklist the release with this hash and search again.
    ///     Returns true when an arr service handled it.
    /// </summary>
    public Task<Boolean> BlocklistAndResearch(String hash);
}

public class ArrInterlock(ILogger<ArrInterlock> logger, ISettings settings, IHttpClientFactory httpClientFactory) : IArrInterlock
{
    /// <summary>
    ///     Real-Debrid refuses copyright-infringing files with error code 35 ("Infringing file"). Other providers use similar wording.
    /// </summary>
    public static Boolean IsInfringingFile(Exception ex)
    {
        for (var inner = ex; inner != null; inner = inner.InnerException)
        {
            if (inner is RDNET.RealDebridException {ErrorCode: 35})
            {
                return true;
            }

            if (inner.Message.Contains("infringing", StringComparison.OrdinalIgnoreCase) ||
                inner.Message.Contains("infringement", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public String? FindRejectedFile(Torrent torrent)
    {
        var pattern = settings.Current.Arr.RejectFileRegex;

        if (String.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        Regex regex;

        try
        {
            regex = new(pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            logger.LogError(ex, "Invalid reject file regex {pattern}", pattern);

            return null;
        }

        foreach (var file in torrent.Files)
        {
            try
            {
                if (regex.IsMatch(file.Path))
                {
                    return file.Path;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                logger.LogWarning("Reject file regex timed out on {path}", file.Path);
            }
        }

        return null;
    }

    public async Task<Boolean> BlocklistAndResearch(String hash)
    {
        var arr = settings.Current.Arr;

        var services = new List<(String Name, String? Url, String? Key, String Api)>
        {
            ("Sonarr", arr.SonarrUrl, arr.SonarrApiKey, "v3"),
            ("Radarr", arr.RadarrUrl, arr.RadarrApiKey, "v3"),
            ("Lidarr", arr.LidarrUrl, arr.LidarrApiKey, "v1"),
            ("Readarr/Chaptarr", arr.ReadarrUrl, arr.ReadarrApiKey, "v1")
        };

        var handled = false;

        foreach (var (name, url, key, api) in services)
        {
            if (String.IsNullOrWhiteSpace(url) || String.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            try
            {
                if (await BlocklistInService(name, url.TrimEnd('/'), key, api, hash))
                {
                    handled = true;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not reach {name} to blocklist {hash}", name, hash);
            }
        }

        return handled;
    }

    private async Task<Boolean> BlocklistInService(String name, String url, String key, String api, String hash)
    {
        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);

        var page = 1;
        const Int32 pageSize = 500;

        while (true)
        {
            using var listRequest = new HttpRequestMessage(HttpMethod.Get, $"{url}/api/{api}/queue?page={page}&pageSize={pageSize}&includeUnknownSeriesItems=true");
            listRequest.Headers.Add("X-Api-Key", key);

            using var listResponse = await client.SendAsync(listRequest);
            listResponse.EnsureSuccessStatusCode();

            var queue = await listResponse.Content.ReadFromJsonAsync<ArrQueue>();

            if (queue?.Records == null)
            {
                return false;
            }

            var match = queue.Records.FirstOrDefault(m => String.Equals(m.DownloadId, hash, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                // removeFromClient=false: this client removes the torrent itself. blocklist=true and skipRedownload=false
                // make the arr service add the release to its blocklist and search for a replacement.
                using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete,
                                                                 $"{url}/api/{api}/queue/{match.Id}?removeFromClient=false&blocklist=true&skipRedownload=false");

                deleteRequest.Headers.Add("X-Api-Key", key);

                using var deleteResponse = await client.SendAsync(deleteRequest);
                deleteResponse.EnsureSuccessStatusCode();

                logger.LogInformation("{name} blocklisted queue item {id} ({title}) and will search for a replacement", name, match.Id, match.Title);

                return true;
            }

            if (page * pageSize >= queue.TotalRecords)
            {
                return false;
            }

            page++;
        }
    }

    private class ArrQueue
    {
        [JsonPropertyName("totalRecords")]
        public Int32 TotalRecords { get; set; }

        [JsonPropertyName("records")]
        public List<ArrQueueItem>? Records { get; set; }
    }

    private class ArrQueueItem
    {
        [JsonPropertyName("id")]
        public Int32 Id { get; set; }

        [JsonPropertyName("downloadId")]
        public String? DownloadId { get; set; }

        [JsonPropertyName("title")]
        public String? Title { get; set; }
    }
}
