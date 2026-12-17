using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Models.DebridClient;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;

namespace RdtClient.Service.Test.Services;

public class ArrInterlockTest
{
    private static Torrent TorrentWithFiles(params String[] paths)
    {
        var files = paths.Select((p, i) => new DebridClientFile
                         {
                             Id = i,
                             Path = p
                         })
                         .ToList();

        return new()
        {
            Hash = "ABCDEF",
            RdFiles = JsonSerializer.Serialize(files)
        };
    }

    private static Mock<ISettings> SettingsWith(Action<DbSettingsArr> configure)
    {
        var settings = new DbSettings();
        configure(settings.Arr);

        var mock = new Mock<ISettings>();
        mock.SetupGet(m => m.Current).Returns(settings);

        return mock;
    }

    [Fact]
    public void IsInfringingFile_RealDebridErrorCode35_ReturnsTrue()
    {
        Assert.True(ArrInterlock.IsInfringingFile(new RDNET.RealDebridException("Infringing file", 35)));
    }

    [Theory]
    [InlineData("Infringing file", true)]
    [InlineData("hoster reported infringement", true)]
    [InlineData("Too many requests", false)]
    public void IsInfringingFile_MatchesMessageIncludingInnerExceptions(String message, Boolean expected)
    {
        Assert.Equal(expected, ArrInterlock.IsInfringingFile(new InvalidOperationException("outer", new Exception(message))));
    }

    [Fact]
    public void FindRejectedFile_WhenRegexEmpty_ReturnsNull()
    {
        var interlock = new ArrInterlock(Mock.Of<ILogger<ArrInterlock>>(), SettingsWith(_ => { }).Object, Mock.Of<IHttpClientFactory>());

        Assert.Null(interlock.FindRejectedFile(TorrentWithFiles("Show/setup.exe")));
    }

    [Theory]
    [InlineData("Show/S01E01.mkv", null)]
    [InlineData("Show/S01E01.mkv|Show/Setup.EXE", "Show/Setup.EXE")]
    [InlineData("Show/readme.txt|Show/install.msi", "Show/install.msi")]
    [InlineData("Show/exe-guide.mkv", null)]
    public void FindRejectedFile_MatchesExecutableExtensions(String paths, String? expected)
    {
        var settings = SettingsWith(a => a.RejectFileRegex = @"(?i)\.(exe|scr|bat|msi|cmd)$");
        var interlock = new ArrInterlock(Mock.Of<ILogger<ArrInterlock>>(), settings.Object, Mock.Of<IHttpClientFactory>());

        Assert.Equal(expected, interlock.FindRejectedFile(TorrentWithFiles(paths.Split('|'))));
    }

    [Fact]
    public void FindRejectedFile_WhenRegexInvalid_ReturnsNull()
    {
        var settings = SettingsWith(a => a.RejectFileRegex = "(");
        var interlock = new ArrInterlock(Mock.Of<ILogger<ArrInterlock>>(), settings.Object, Mock.Of<IHttpClientFactory>());

        Assert.Null(interlock.FindRejectedFile(TorrentWithFiles("a.exe")));
    }

    [Fact]
    public async Task BlocklistAndResearch_WhenQueueItemMatches_DeletesWithBlocklistAndSearch()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Get
                                          ? """{"totalRecords":2,"records":[{"id":1,"downloadId":"OTHER","title":"x"},{"id":42,"downloadId":"abcdef","title":"Show"}]}"""
                                          : "{}");

        var interlock = CreateInterlock(handler, a =>
        {
            a.SonarrUrl = "http://sonarr:8989/";
            a.SonarrApiKey = "key";
        });

        var handled = await interlock.BlocklistAndResearch("ABCDEF");

        Assert.True(handled);
        var delete = Assert.Single(handler.Requests, m => m.Method == HttpMethod.Delete);
        Assert.Equal("http://sonarr:8989/api/v3/queue/42?removeFromClient=false&blocklist=true&skipRedownload=false", delete.RequestUri!.ToString());
        Assert.All(handler.Requests, m => Assert.Equal("key", m.Headers.GetValues("X-Api-Key").Single()));
    }

    [Fact]
    public async Task BlocklistAndResearch_WhenNoQueueItemMatches_ReturnsFalse()
    {
        var handler = new StubHandler(_ => """{"totalRecords":1,"records":[{"id":1,"downloadId":"OTHER","title":"x"}]}""");

        var interlock = CreateInterlock(handler, a =>
        {
            a.RadarrUrl = "http://radarr:7878";
            a.RadarrApiKey = "key";
        });

        Assert.False(await interlock.BlocklistAndResearch("ABCDEF"));
        Assert.DoesNotContain(handler.Requests, m => m.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task BlocklistAndResearch_WhenNoServiceConfigured_ReturnsFalseWithoutRequests()
    {
        var handler = new StubHandler(_ => "{}");
        var interlock = CreateInterlock(handler, _ => { });

        Assert.False(await interlock.BlocklistAndResearch("ABCDEF"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task BlocklistAndResearch_WhenServiceUnreachable_ReturnsFalse()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("down"));

        var interlock = CreateInterlock(handler, a =>
        {
            a.LidarrUrl = "http://lidarr:8686";
            a.LidarrApiKey = "key";
        });

        Assert.False(await interlock.BlocklistAndResearch("ABCDEF"));
    }

    private static ArrInterlock CreateInterlock(StubHandler handler, Action<DbSettingsArr> configure)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(m => m.CreateClient(It.IsAny<String>())).Returns(() => new HttpClient(handler, false));

        return new(Mock.Of<ILogger<ArrInterlock>>(), SettingsWith(configure).Object, factory.Object);
    }

    private class StubHandler(Func<HttpRequestMessage, String> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json")
            });
        }
    }
}
